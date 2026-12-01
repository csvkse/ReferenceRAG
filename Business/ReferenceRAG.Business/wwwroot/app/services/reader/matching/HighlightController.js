/**
 * HighlightController: 高亮任务生命周期状态机（State Machine）+ 渲染调度。
 *
 * 状态：Idle → Building → Scanning → Rendering → Watching；任一步失败 → Error。
 * 解决三类竞态：
 * 1. 字典/内容切换后旧异步结果回写（generation 递增，旧任务结果直接丢弃）
 * 2. 关闭高亮后范围未释放（clear 统一删除 HighlightRegistry 与 DOM 标记）
 * 3. 重复渲染（同一 generation 只提交一次）
 *
 * 纯逻辑 + 注入依赖（document/CSS），可在 Node 中以 stub 测试。
 */
import { extractTextBlocks, mapBlockRangeToNodes } from './TextBlockExtractor.js';
import { HighlightApiRenderer, MarkRenderer, supportsHighlightApi } from './HighlightRenderer.js';
import { normalizeWithMap, mapNormalizedRange } from './Normalizer.js';
import { applyMatchPolicy, isWholeWord, OverlapMode, BoundaryMode } from './MatchPolicy.js';
import { HighlightScheduler } from './HighlightScheduler.js';

export const HighlightPhase = Object.freeze({
    IDLE: 'idle',
    BUILDING: 'building',
    SCANNING: 'scanning',
    RENDERING: 'rendering',
    WATCHING: 'watching',
    ERROR: 'error'
});

const TRANSITIONS = Object.freeze({
    [HighlightPhase.IDLE]: { BUILD: HighlightPhase.BUILDING },
    [HighlightPhase.BUILDING]: { BUILT: HighlightPhase.SCANNING, FAILED: HighlightPhase.ERROR, RESET: HighlightPhase.IDLE },
    [HighlightPhase.SCANNING]: { SCANNED: HighlightPhase.RENDERING, FAILED: HighlightPhase.ERROR, RESET: HighlightPhase.IDLE },
    [HighlightPhase.RENDERING]: { RENDERED: HighlightPhase.WATCHING, FAILED: HighlightPhase.ERROR, RESET: HighlightPhase.IDLE },
    [HighlightPhase.WATCHING]: { BUILD: HighlightPhase.BUILDING, RESET: HighlightPhase.IDLE },
    [HighlightPhase.ERROR]: { RESET: HighlightPhase.IDLE, BUILD: HighlightPhase.BUILDING }
});

export class HighlightController {
    /**
     * @param {Object} options
     * @param {any} options.document 浏览器 document 或测试 stub
     * @param {any} [options.api] 提供 CSS.highlights / Highlight 的对象
     * @param {string} [options.name] 注册名
     * @param {number} [options.limit] 单块命中上限
     */
    constructor({ document: doc, api = globalThis, name = 'dictionary', limit = 1000 } = {}) {
        this.doc = doc;
        this.api = api;
        this.name = name;
        this.limit = limit;
        this.phase = HighlightPhase.IDLE;
        this.generation = 0;
        this.stats = { blocks: 0, hits: 0, truncated: false, mode: 'none' };
        this.highlightApi = new HighlightApiRenderer({ name, api });
        this.mark = new MarkRenderer({ document: doc });
    }

    can(event) {
        return Boolean(TRANSITIONS[this.phase]?.[event]);
    }

    dispatch(event) {
        const next = TRANSITIONS[this.phase]?.[event];
        if (!next) return false;
        this.phase = next;
        return true;
    }

    begin() {
        if (!this.dispatch('BUILD') && this.phase !== HighlightPhase.BUILDING) {
            this.phase = HighlightPhase.BUILDING;
        }
        this.generation += 1;
        this.stats = { blocks: 0, hits: 0, truncated: false, mode: 'none' };
        return this.generation;
    }

    isCurrent(generation) {
        return generation === this.generation;
    }

    /**
     * 扫描并渲染。
     * @param {any} root 渲染容器
     * @param {Object} params
     * @param {{matcher: {size:number, scan:Function}, entries:any[], caseFold?:boolean}} [params.bundle] 字典匹配器
     * @param {string} [params.keyword] 用户搜索关键词（可选）
     * @param {boolean} [params.isRegex]
     * @param {number} [params.generation]
     * @param {string} [params.overlap]
     * @param {string} [params.boundary]
     * @param {(range:any)=>void} [params.onRange] 每个 Range 的回调（用于导航）
     */
    run(root, params = {}) {
        const generation = params.generation ?? this.begin();
        if (!this.isCurrent(generation)) return { generation, applied: false, stale: true };
        if (!root) {
            this.dispatch('FAILED');
            return { generation, applied: false, reason: 'no-root' };
        }

        try {
            if (this.phase === HighlightPhase.IDLE) this.dispatch('BUILD');
            this.dispatch('BUILT');

            let blocks = Array.isArray(params.blocks)
                ? params.blocks
                : extractTextBlocks(root, { perTextNode: params.crossNode === false });
            // 视口优先：先处理用户正在看的块，长文档首屏命中更早可用
            if (params.prioritize === true && !Array.isArray(params.blocks)) {
                blocks = HighlightScheduler.prioritize(blocks, params.env || globalThis);
            }
            this.stats.blocks = blocks.length;

            const matched = this.scanBlocks(blocks, params, generation, this.limit);
            if (matched.stale) return { generation, applied: false, stale: true };
            this.dispatch('SCANNED');
            const applied = this.commit(root, matched.parts, matched.byNode, generation, params);
            return { generation, applied, stats: this.stats };
        } catch (err) {
            this.phase = HighlightPhase.ERROR;
            return { generation, applied: false, error: err?.message || String(err) };
        }
    }

    /**
     * 阶段 A：扫描 blocks 并产出"待渲染片段"（不触碰渲染后端）。
     * 供同步渲染与分片/Worker 调度复用。
     * @param {any[]} blocks extractTextBlocks 的结果
     * @param {Object} params 同 run()
     * @param {number} [originalLengthFor] 传入时按该函数取块原始长度（默认 block.text.length）
     */
    scanBlocks(blocks, params = {}, generation = this.generation, limit = this.limit, originalLengthFor = (b) => b.text.length) {
        const byNode = new Map();
        const parts = [];
        const overlap = params.overlap || OverlapMode.LEFTMOST_LONGEST;
        const boundary = params.boundary || BoundaryMode.NONE;
        const bundle = params.bundle;
        const caseFold = bundle?.caseFold === true;
        const keywordRanges = buildKeywordRanges(params.keyword, params.isRegex);
        const remaining = limit > 0 ? limit : Infinity;
        let used = 0;

        for (const block of blocks || []) {
            if (!this.isCurrent(generation)) return { stale: true, parts, byNode };
            if (used >= remaining) { this.stats.truncated = true; break; }
            const normalizedMap = normalizeWithMap(block.text, { caseFold });
            const normalized = normalizedMap.text;
            const raw = [];
            for (const r of keywordRanges) {
                const re = r.regex;
                re.lastIndex = 0;
                let m;
                while ((m = re.exec(normalized)) !== null) {
                    if (m[0].length === 0) { re.lastIndex += 1; continue; }
                    raw.push({ start: m.index, end: m.index + m[0].length, kind: 'keyword' });
                }
            }
            if (bundle && bundle.matcher && bundle.matcher.size > 0) {
                bundle.matcher.scan(normalized, (start, end, pid) => {
                    const entry = bundle.entries[pid];
                    // 词条级整词策略：英文术语可要求边界，中文不受影响（DICT-009 matchMode）
                    if (entry?.matchMode === 'whole-word' && !isWholeWord(normalized, start, end)) return undefined;
                    raw.push({ start, end, kind: 'entity', entry });
                    return raw.length < limit * 4 || limit <= 0;
                });
            }
            if (raw.length === 0) continue;

            const localLimit = Math.max(0, remaining - used);
            const resolved = applyMatchPolicy(normalized, raw, { overlap, boundary, limit: localLimit });
            if (resolved.length === 0 && localLimit === 0) { this.stats.truncated = true; break; }
            used += resolved.length;
            this.stats.hits += resolved.length;
            const originalLength = originalLengthFor(block);
            for (const r of resolved) {
                // 归一化区间 → 原始块偏移（NFKC 展开等会改变长度）
                const originalRange = mapNormalizedRange(normalizedMap, r.start, r.end, originalLength);
                if (!originalRange) continue;
                for (const part of mapBlockRangeToNodes(block, originalRange.start, originalRange.end)) {
                    const piece = { ...part, kind: r.kind, entity: r.entry };
                    parts.push(piece);
                    const list = byNode.get(part.node) || [];
                    list.push(piece);
                    byNode.set(part.node, list);
                }
            }
        }
        return { stale: false, parts, byNode };
    }

    commit(root, parts, rangesByNode, generation, params) {
        // 优先 Highlight API：零 DOM 改动；不支持或需要交互时退回 mark 分段。
        const useApi = params.preferDom !== true && this.highlightApi.isSupported();
        if (useApi) {
            const doc = this.doc;
            if (!doc || typeof doc.createRange !== 'function') {
                this.dispatch('RENDERED');
                this.stats.mode = 'none';
                return false;
            }
            const ranges = [];
            for (const part of parts) {
                const range = doc.createRange();
                range.setStart(part.node, part.start);
                range.setEnd(part.node, part.end);
                ranges.push(range);
                params.onRange?.(range);
            }
            if (!this.isCurrent(generation)) return false;
            this.highlightApi.render(ranges);
            this.stats.mode = 'highlight-api';
            this.dispatch('RENDERED');
            return true;
        }

        if (!this.mark.isSupported()) {
            this.stats.mode = 'none';
            return false;
        }
        const entries = [...rangesByNode.entries()].sort((a, b) => {
            const pos = (n) => { let i = 0; let cur = n; while (cur?.previousSibling) { cur = cur.previousSibling; i++; } return i; };
            return pos(a[0]) - pos(b[0]);
        });
        for (const [node, list] of entries) {
            if (!this.isCurrent(generation)) return false;
            this.mark.applyToTextNode(node, list, (el, entity) => {
                if (entity) {
                    el.className = 'reader-ner-entity';
                    el.setAttribute('data-entity-name', entity.name || '');
                    el.setAttribute('data-entity-type', entity.type || '');
                    if (typeof params.onEntity === 'function') params.onEntity(el, entity);
                }
            });
        }
        this.stats.mode = 'mark';
        this.dispatch('RENDERED');
        return true;
    }

    /** 清除所有已注册高亮与内部状态 */
    clear() {
        this.generation += 1;
        try { this.highlightApi.clear(); } catch { /* ignore */ }
        this.stats = { blocks: 0, hits: 0, truncated: false, mode: 'none' };
        this.phase = HighlightPhase.IDLE;
    }

    get supported() {
        return this.highlightApi.isSupported() || this.mark.isSupported();
    }
}

function buildKeywordRanges(keyword, isRegex) {
    const q = typeof keyword === 'string' ? keyword.trim() : '';
    if (!q) return [];
    const escape = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    try {
        const source = isRegex ? q : escape(q);
        return [{ regex: new RegExp(source, 'gi'), isEmpty: false }];
    } catch {
        try {
            return [{ regex: new RegExp(escape(q), 'gi'), isEmpty: false }];
        } catch {
            return [];
        }
    }
}

export { supportsHighlightApi };
