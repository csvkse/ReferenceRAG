/**
 * MatchPolicy: 边界与重叠策略（Strategy）。
 *
 * 匹配引擎只负责"找出所有命中"，展示规则放在这里，
 * 避免把 UI 语义（最长优先、整词）耦合进算法。
 */

/**
 * 重叠消解模式：
 * - all             保留全部命中（调试/诊断）
 * - longest-same-start 同起点保留最长
 * - leftmost-longest  从左到右贪心，同起点最长（默认）
 * - merge            合并相互重叠的区间
 */
export const OverlapMode = Object.freeze({
    ALL: 'all',
    LONGEST_SAME_START: 'longest-same-start',
    LEFTMOST_LONGEST: 'leftmost-longest',
    MERGE: 'merge',
    /** 区间互不重叠时直接接受；一旦重叠就丢弃后者（用于纯实体标注的保守模式） */
    FIRST_WINS: 'first-wins'
});

function sortByStartThenLengthDesc(a, b) {
    if (a.start !== b.start) return a.start - b.start;
    return (b.end - b.start) - (a.end - a.start);
}

/**
 * @param {Array<{start:number,end:number}>} matches
 * @param {string} mode
 */
export function resolveOverlaps(matches, mode = OverlapMode.LEFTMOST_LONGEST) {
    if (!Array.isArray(matches) || matches.length === 0) return [];
    if (mode === OverlapMode.ALL) return matches.slice();

    const sorted = matches.slice().sort(sortByStartThenLengthDesc);

    if (mode === OverlapMode.FIRST_WINS) {
        const out = [];
        let lastEnd = -1;
        for (const m of sorted) {
            if (m.start >= lastEnd) {
                out.push(m);
                lastEnd = m.end;
            }
        }
        return out;
    }

    if (mode === OverlapMode.LONGEST_SAME_START) {
        const out = [];
        let lastStart = -1;
        for (const m of sorted) {
            if (m.start === lastStart) continue;
            out.push(m);
            lastStart = m.start;
        }
        return out;
    }

    if (mode === OverlapMode.MERGE) {
        const merged = [];
        for (const m of sorted) {
            const last = merged[merged.length - 1];
            if (last && m.start < last.end) {
                if (m.end > last.end) last.end = m.end;
            } else {
                merged.push({ ...m });
            }
        }
        return merged;
    }

    // 默认 LEFTMOST_LONGEST：排序后已保证"同起点最长在前"，
    // 贪心接受 start >= lastEnd 的区间即为"从左到右最长非重叠"。
    const out = [];
    let lastEnd = -1;
    for (const m of sorted) {
        if (m.start >= lastEnd) {
            out.push(m);
            lastEnd = m.end;
        }
    }
    return out;
}

const WORD_CHAR = /[\p{L}\p{N}_]/u;

/**
 * 判断是否是"整词"边界。
 * - CJK（汉字/假名/谚文）不要求空格分隔，直接视为整词；
 * - 拉丁等表音文字要求两侧不是字母/数字/下划线。
 */
export function isWholeWord(text, start, end) {
    if (!text) return true;
    if (start > 0) {
        const prev = text[start - 1];
        if (WORD_CHAR.test(prev) && !isCjk(prev)) return false;
    }
    if (end < text.length) {
        const next = text[end];
        if (WORD_CHAR.test(next) && !isCjk(next)) return false;
    }
    return true;
}

function isCjk(ch) {
    const code = ch.codePointAt(0) || 0;
    return (code >= 0x3040 && code <= 0x30ff)   // 平假名/片假名
        || (code >= 0x3400 && code <= 0x4dbf)   // 扩展 A
        || (code >= 0x4e00 && code <= 0x9fff)   // 基本汉字
        || (code >= 0xf900 && code <= 0xfaff)   // 兼容汉字
        || (code >= 0xac00 && code <= 0xd7af);  // 谚文
}

export const BoundaryMode = Object.freeze({
    NONE: 'none',
    WHOLE_WORD: 'whole-word'
});

/**
 * 组合策略：先过滤边界，再按重叠模式消解。
 * @param {string} text 归一化后的文本
 * @param {Array<{start:number,end:number,patternIndex:number}>} matches
 * @param {{overlap?: string, boundary?: string, limit?: number}} [options]
 */
export function applyMatchPolicy(text, matches, options = {}) {
    const boundary = options.boundary || BoundaryMode.NONE;
    const overlap = options.overlap || OverlapMode.LEFTMOST_LONGEST;
    const limit = Number.isFinite(options.limit) && options.limit > 0 ? options.limit : 0;

    let filtered = matches;
    if (boundary === BoundaryMode.WHOLE_WORD) {
        filtered = matches.filter(m => isWholeWord(text, m.start, m.end));
    }
    let result = resolveOverlaps(filtered, overlap);
    if (limit > 0 && result.length > limit) {
        result = result.slice(0, limit);
    }
    return result;
}
