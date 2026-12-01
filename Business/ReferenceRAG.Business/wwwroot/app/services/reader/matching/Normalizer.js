/**
 * Normalizer: 匹配前的文本归一化与"归一化偏移 → 原始偏移"映射。
 *
 * 为什么需要映射：NFKC/大小写折叠会改变长度（如 'ﬁ' → 'fi'、'İ' → 'i̇'），
 * 直接把归一化后的下标当 DOM 下标会错位，导致高亮位置漂移。
 *
 * 约定：
 * - starts[j] = 归一化文本第 j 个 UTF-16 码元对应的原始起始下标
 * - ends[j]   = 归一化文本第 j 个 UTF-16 码元对应的原始结束下标（不含）
 * - 命中 [s,e) 的原始区间 = [starts[s], ends[e-1])
 */

/**
 * @param {string} text
 * @param {{caseFold?: boolean, form?: string}} [options]
 * @returns {{text: string, starts: Int32Array, ends: Int32Array, mapped: boolean}}
 */
export function normalizeWithMap(text, options = {}) {
    const source = text == null ? '' : String(text);
    const caseFold = options.caseFold !== false;
    const form = options.form || 'NFKC';

    let out = '';
    const starts = [];
    const ends = [];
    let mapped = false;
    let originalIndex = 0;

    for (const ch of source) {
        const charStart = originalIndex;
        const charEnd = originalIndex + ch.length;
        originalIndex = charEnd;

        let piece = ch;
        try {
            piece = piece.normalize(form);
        } catch { /* 老环境或非法序列：保留原样 */ }
        if (caseFold) piece = piece.toLowerCase();

        if (piece !== ch) mapped = true;
        // 单字符可能展开成多码元（如 ﬁ → fi）：全部映射回同一原始字符
        if (piece.length === 0) continue;
        out += piece;
        for (let i = 0; i < piece.length; i++) {
            starts.push(charStart);
            ends.push(charEnd);
        }
    }

    return {
        text: out,
        starts: Int32Array.from(starts),
        ends: Int32Array.from(ends),
        mapped
    };
}

/**
 * 快速路径：调用方能让字典与文本都使用同一归一化策略时，仅比较 text 即可。
 */
export function normalizeForMatch(text, options = {}) {
    return normalizeWithMap(text, options).text;
}

/**
 * 将归一化区间映射回原始文本区间。
 * @param {{starts: Int32Array, ends: Int32Array}} map
 * @param {number} start 归一化起始（含）
 * @param {number} end 归一化结束（不含）
 * @param {number} originalLength 原始文本长度（用于空区间兜底）
 * @returns {{start:number, end:number}|null}
 */
export function mapNormalizedRange(map, start, end, originalLength) {
    if (!map || end <= start) return null;
    const starts = map.starts;
    const ends = map.ends;
    if (start < 0 || end > starts.length || end > ends.length) return null;
    const originalStart = starts[start];
    const originalEnd = ends[end - 1];
    if (!Number.isFinite(originalStart) || !Number.isFinite(originalEnd)) return null;
    return {
        start: Math.max(0, Math.min(originalLength, originalStart)),
        end: Math.max(0, Math.min(originalLength, originalEnd))
    };
}
