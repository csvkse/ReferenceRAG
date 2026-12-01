/**
 * DictionaryMatcher: 字典匹配门面（Facade + Strategy 选择）。
 *
 * 对外只暴露"文本 → 命中"的语义，内部按字典规模选择实现：
 * - 小字典（< SMALL_DICT_THRESHOLD 条）：轻量 Trie（构建快，无 fail 链，够用）；
 * - 大字典：AcMatcher（O(N+Z)，输出不可合并）。
 *
 * 归一化策略在构建与扫描两侧必须一致，否则大小写/全半角会造成"看起来一样但匹配不上"。
 */
import { AcMatcher } from './AcMatcher.js';
import { normalizeForMatch } from './Normalizer.js';
import { MatcherCache, normalizeDictionaryEntries, mergeEntryWithSource } from './DictionaryStore.js';

export const SMALL_DICT_THRESHOLD = 2048;

/**
 * 小字典 Trie：与参考实现一致的最长优先扫描，但仅在构建期和扫描期使用
 * 归一化后的词条；不合并输出（无 fail 链，天然无输出爆炸）。
 */
export class TrieMatcher {
    constructor(patterns = [], options = {}) {
        this.id = 'trie';
        this.caseFold = options.caseFold === true;
        this.build(patterns);
    }

    build(patterns) {
        const root = Object.create(null);
        const words = [];
        const seen = new Set();
        for (const raw of patterns) {
            if (typeof raw !== 'string' || raw.length === 0) continue;
            const w = this.caseFold ? raw.toLowerCase() : raw;
            if (seen.has(w)) continue;
            seen.add(w);
            const pid = words.length;
            words.push(w);
            let node = root;
            for (let i = 0; i < w.length; i++) {
                const ch = w[i];
                if (!node[ch]) node[ch] = Object.create(null);
                node = node[ch];
            }
            node.$p = pid;
        }
        this.root = root;
        this.words = words;
        this.size = words.length;
        this.maxWordLength = words.reduce((m, w) => Math.max(m, w.length), 0);
        return this;
    }

    /**
     * 最长优先、不重叠扫描（与 AC 的 leftmost-longest 语义一致）。
     * @param {string} text
     * @param {(start:number,end:number,patternIndex:number)=>boolean|void} sink
     */
    scan(text, sink) {
        if (this.size === 0 || !text) return;
        const root = this.root;
        const len = text.length;
        let i = 0;
        while (i < len) {
            let node = root[text[i]];
            if (!node) { i++; continue; }
            let bestEnd = -1;
            let bestPid = -1;
            let j = i + 1;
            if (node.$p !== undefined) { bestEnd = j; bestPid = node.$p; }
            while (j < len && node[text[j]]) {
                node = node[text[j]];
                j++;
                if (node.$p !== undefined) { bestEnd = j; bestPid = node.$p; }
            }
            if (bestPid !== -1) {
                if (sink(i, bestEnd, bestPid) === false) return;
                i = bestEnd;
            } else {
                i++;
            }
        }
    }

    matchAll(text) {
        const out = [];
        this.scan(text, (start, end, patternIndex) => {
            out.push({ start, end, patternIndex, keyword: this.words[patternIndex] });
        });
        return out;
    }

    hasContinuation(prefix) {
        let node = this.root;
        for (let i = 0; i < prefix.length; i++) {
            node = node[prefix[i]];
            if (!node) return false;
        }
        for (const _ in node) {
            if (_ !== '$p') return true;
        }
        return false;
    }
}

const defaultCache = new MatcherCache(4);

/**
 * 构建字典匹配器（带指纹缓存：字典未变时直接复用自动机，避免重复构建）。
 *
 * @param {Array<object|string>} entries 支持 {name}/{key}/{Key}/{Name} 与纯字符串
 * @param {{caseFold?: boolean, forceLarge?: boolean, cache?: MatcherCache|null, wholeWordByDefault?: boolean}} [options]
 */
export function createDictionaryMatcher(entries, options = {}) {
    const caseFold = options.caseFold === true;
    const normalized = normalizeDictionaryEntries(entries, { wholeWordByDefault: options.wholeWordByDefault });
    const names = [];
    const index = [];
    for (const entry of normalized) {
        names.push(entry.key);
        index.push(mergeEntryWithSource(entry));
    }

    const cache = options.cache === null ? null : (options.cache || defaultCache);
    const useAc = options.forceLarge === true || names.length >= SMALL_DICT_THRESHOLD;
    const build = () => (useAc ? new AcMatcher(names, { caseFold }) : new TrieMatcher(names, { caseFold }));

    let matcher;
    if (cache) {
        const fingerprint = `${useAc ? 'ac' : 'trie'}|${caseFold ? 'fold' : 'raw'}|${MatcherCache.fingerprint(names)}`;
        matcher = cache.getOrCreate(fingerprint, build);
    } else {
        matcher = build();
    }

    const defaultMode = options.wholeWordByDefault ? 'whole-word' : 'any';
    return { matcher, entries: index, names, caseFold, matchMode: defaultMode, cache: cache || null };
}

/**
 * 将字典命中与"用户搜索关键词"命中合并为按位置排序的片段。关键词优先。
 * 返回片段带 `kind`：'keyword' | 'entity' | 'plain'。
 *
 * @param {string} text 原始文本（用于切片）
 * @param {object} matcherBundle createDictionaryMatcher 的返回值
 * @param {Array<{start:number,end:number,kind:string,entry?:object}>} extra 额外命中（如搜索词）
 * @param {{caseFold?: boolean, mapRanges?: (r:{start:number,end:number})=>{start:number,end:number}}} [options]
 */
export function buildSegments(text, matcherBundle, extra = [], options = {}) {
    const original = text == null ? '' : String(text);
    if (!original) return [];

    const caseFold = options.caseFold === true;
    const normalized = normalizeForMatch(original, { caseFold });
    const ranges = [];

    for (const item of extra) {
        if (!item || item.end <= item.start) continue;
        ranges.push({ start: item.start, end: item.end, kind: item.kind || 'plain', entry: item.entry });
    }

    if (matcherBundle && matcherBundle.matcher.size > 0) {
        matcherBundle.matcher.scan(normalized, (start, end, pid) => {
            const entry = matcherBundle.entries[pid];
            if (!entry) return;
            ranges.push({ start, end, kind: 'entity', entry });
        });
    }

    if (ranges.length === 0) {
        return [{ text: original, kind: 'plain', entry: null }];
    }

    // 关键词优先：先占位，实体命中若与关键词重叠则丢弃
    ranges.sort((a, b) => a.start - b.start || (b.end - b.start) - (a.end - a.start));
    const accepted = [];
    let lastEnd = -1;
    for (const r of ranges) {
        if (r.start < lastEnd) continue;
        accepted.push(r);
        lastEnd = r.end;
    }

    const segments = [];
    let cursor = 0;
    for (const r of accepted) {
        if (r.start > cursor) {
            segments.push({ text: original.slice(cursor, r.start), kind: 'plain', entry: null });
        }
        segments.push({
            text: original.slice(r.start, r.end),
            kind: r.kind,
            entry: r.entry || null
        });
        cursor = r.end;
    }
    if (cursor < original.length) {
        segments.push({ text: original.slice(cursor), kind: 'plain', entry: null });
    }
    return segments;
}
