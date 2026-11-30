/**
 * ReaderSearchEngine.js: 阅读器多模态检索与标注计算引擎 (Strategy & Adapter Pattern)
 * 统一处理：
 * 1. 内存全文/正则关键字搜索 (Find Widget) 与命中行导航
 * 2. 基于 Trie 前缀树 (O(N) 单次线性扫描) 的文本实体标注抽取 (NER Annotation)
 * 3. 实体类型色彩映射与 Hover 卡片 payload
 */

export const EntityType = Object.freeze({
    PERSON: 'PERSON',     // 人名
    LOCATION: 'LOCATION', // 地名/地点
    ORG: 'ORG',           // 组织机构/门派
    TERM: 'TERM'          // 专业术语/概念
});

export const EntityTypeLabels = Object.freeze({
    [EntityType.PERSON]: { label: '人名', color: '#18a058', bg: 'rgba(24, 160, 88, 0.10)', tagType: 'success' },
    [EntityType.LOCATION]: { label: '地名', color: '#2080f0', bg: 'rgba(32, 128, 240, 0.10)', tagType: 'info' },
    [EntityType.ORG]: { label: '机构/门派', color: '#f0a020', bg: 'rgba(240, 160, 32, 0.10)', tagType: 'warning' },
    [EntityType.TERM]: { label: '术语/概念', color: '#8a2be2', bg: 'rgba(138, 43, 226, 0.10)', tagType: 'default' }
});

export function resolveEntityMeta(type = 'TERM') {
    const key = String(type || 'TERM').toUpperCase();
    return EntityTypeLabels[key] || EntityTypeLabels[EntityType.TERM];
}

/**
 * 轻量级 Trie 前缀树多模式匹配器：
 * 将数百个实体的匹配复杂度从 O(N * E) 降至 O(N)，并支持最长匹配优先。
 */
export class EntityTrieMatcher {
    constructor(entityList = []) {
        this.root = Object.create(null);
        this.size = 0;
        for (const ent of entityList) {
            const name = ent?.name;
            if (!name || name.length < 2) continue;
            let node = this.root;
            for (let i = 0; i < name.length; i++) {
                const ch = name[i];
                if (!node[ch]) node[ch] = Object.create(null);
                node = node[ch];
            }
            node.$entity = ent;
            this.size++;
        }
    }

    /**
     * 在单行文本中线性扫描所有不重叠的实体区间（最长匹配优先）
     * @param {string} str
     * @returns {Array<{start: number, end: number, entity: Object}>}
     */
    matchAll(str) {
        if (!str || this.size === 0) return [];
        const matches = [];
        let i = 0;
        const len = str.length;

        while (i < len) {
            let node = this.root[str[i]];
            if (!node) {
                i++;
                continue;
            }
            let bestEnd = -1;
            let bestEntity = null;
            let j = i + 1;
            if (node.$entity) {
                bestEnd = j;
                bestEntity = node.$entity;
            }
            while (j < len && node[str[j]]) {
                node = node[str[j]];
                j++;
                if (node.$entity) {
                    bestEnd = j;
                    bestEntity = node.$entity;
                }
            }
            if (bestEntity) {
                matches.push({ start: i, end: bestEnd, entity: bestEntity });
                i = bestEnd;
            } else {
                i++;
            }
        }
        return matches;
    }
}

export class ReaderSearchEngine {
    /**
     * 在行列表集合中高效执行内存关键字/正则搜索
     * @param {Array<{line: number, text: string}>} lines
     * @param {string} query
     * @param {boolean} isRegex
     * @param {number} maxHits
     * @returns {Array<{line: number, lineIndex: number, matchText: string, charOffset: number}>}
     */
    static findKeywordMatches(lines = [], query = '', isRegex = false, maxHits = 1000) {
        const q = typeof query === 'string' ? query.trim() : '';
        if (!q || !Array.isArray(lines) || lines.length === 0) {
            return [];
        }

        let regex;
        try {
            const pattern = isRegex ? q : q.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
            regex = new RegExp(pattern, 'gi');
        } catch {
            const escaped = q.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
            regex = new RegExp(escaped, 'gi');
        }

        const hits = [];
        for (let i = 0; i < lines.length; i++) {
            const item = lines[i];
            const text = item.text || '';
            regex.lastIndex = 0;
            let m;
            while ((m = regex.exec(text)) !== null) {
                if (m[0].length === 0) {
                    regex.lastIndex += 1;
                    continue;
                }
                hits.push({
                    line: item.line,
                    lineIndex: i,
                    matchText: m[0],
                    charOffset: m.index
                });
                if (hits.length >= maxHits) {
                    return hits;
                }
            }
        }
        return hits;
    }

    /**
     * 将单行文本按关键词与实体词典（支持传入预构建 Trie 或数组）切分为安全的渲染片段列表
     * @param {string} text
     * @param {string} query
     * @param {boolean} isRegex
     * @param {Array|EntityTrieMatcher} entitySource
     * @returns {Array<{text: string, isKeyword: boolean, entity?: Object}>}
     */
    static splitSegmentsWithEntities(text = '', query = '', isRegex = false, entitySource = []) {
        const str = text == null ? '' : String(text);
        if (!str) return [];

        const q = typeof query === 'string' ? query.trim() : '';
        const hasQuery = Boolean(q);
        const matcher = entitySource instanceof EntityTrieMatcher
            ? entitySource
            : (Array.isArray(entitySource) && entitySource.length > 0 ? new EntityTrieMatcher(entitySource) : null);

        if (!hasQuery && (!matcher || matcher.size === 0)) {
            return [{ text: str, isKeyword: false }];
        }

        const ranges = [];

        // 1. 关键词命中区间 (最高优先级)
        if (hasQuery) {
            let regex;
            try {
                const pattern = isRegex ? q : q.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
                regex = new RegExp(pattern, 'gi');
            } catch {
                regex = new RegExp(q.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), 'gi');
            }
            let m;
            while ((m = regex.exec(str)) !== null) {
                if (m[0].length === 0) {
                    regex.lastIndex += 1;
                    continue;
                }
                ranges.push({
                    start: m.index,
                    end: m.index + m[0].length,
                    isKeyword: true
                });
            }
        }

        // 2. Trie O(N) 实体字典匹配区间 (跳过已被关键词覆盖的区间)
        if (matcher && matcher.size > 0) {
            const entityMatches = matcher.matchAll(str);
            for (const em of entityMatches) {
                const overlap = ranges.some(r => Math.max(r.start, em.start) < Math.min(r.end, em.end));
                if (!overlap) {
                    ranges.push({
                        start: em.start,
                        end: em.end,
                        isKeyword: false,
                        entity: em.entity
                    });
                }
            }
        }

        if (ranges.length === 0) {
            return [{ text: str, isKeyword: false }];
        }

        ranges.sort((a, b) => a.start - b.start);

        const segments = [];
        let cur = 0;
        for (const r of ranges) {
            if (r.start > cur) {
                segments.push({ text: str.slice(cur, r.start), isKeyword: false });
            }
            if (r.end > r.start && r.start >= cur) {
                segments.push({
                    text: str.slice(r.start, r.end),
                    isKeyword: r.isKeyword,
                    entity: r.entity
                });
                cur = r.end;
            }
        }
        if (cur < str.length) {
            segments.push({ text: str.slice(cur), isKeyword: false });
        }

        return segments;
    }

    /**
     * 使用 marked.lexer 逐块计算源码行号并注入 id="line-N" 与 data-line="N"，
     * 使 Markdown 渲染模式与源码行号、TOC 大纲实现精确双向锚定。
     * @param {Object} markedInstance - marked 库实例
     * @param {string} content - Markdown 原始文本
     * @returns {string} 注入行号锚点后的 HTML
     */
    static renderMarkdownWithLineAnchors(markedInstance, content = '', baseLine = 1) {
        if (!markedInstance || !content) return '';
        const normalized = String(content).replace(/\r\n/g, '\n');
        const tokens = markedInstance.lexer(normalized);
        let lineCursor = Math.max(1, Number(baseLine) || 1);
        const htmlParts = [];

        for (const token of tokens) {
            const startLine = lineCursor;
            const raw = token.raw || '';
            for (let i = 0; i < raw.length; i++) {
                if (raw.charCodeAt(i) === 10) lineCursor++;
            }
            if (token.type === 'space') continue;

            const subTokens = [token];
            subTokens.links = tokens.links || {};
            const html = markedInstance.parser(subTokens);
            if (!html) continue;

            const anchored = html.replace(
                /^<([a-z0-9]+)/i,
                (full, tag) => `<${tag} id="line-${startLine}" data-line="${startLine}"`
            );
            htmlParts.push(anchored);
        }

        return htmlParts.join('');
    }

    /**
     * 在渲染模式容器内二分查找 <= targetLine 的最近锚点元素（解决行号落在长段落内部时找不到精确 ID 的问题）。
     * @param {HTMLElement} container
     * @param {number} targetLine
     * @returns {HTMLElement|null}
     */
    static findNearestMarkdownAnchor(container, targetLine) {
        if (!container || !targetLine) return null;
        const exact = container.querySelector(`#line-${targetLine}`);
        if (exact) return exact;

        const nodes = container.querySelectorAll('[data-line]');
        if (!nodes || nodes.length === 0) return null;

        let lo = 0;
        let hi = nodes.length - 1;
        let best = nodes[0];
        while (lo <= hi) {
            const mid = (lo + hi) >> 1;
            const line = Number(nodes[mid].getAttribute('data-line') || 0);
            if (line <= targetLine) {
                best = nodes[mid];
                lo = mid + 1;
            } else {
                hi = mid - 1;
            }
        }
        return best;
    }
}
