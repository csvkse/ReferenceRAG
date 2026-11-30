/**
 * 阅读器搜索导航与目录热力聚合引擎（Strategy + Adapter 纯函数集合）
 */

export function findHitIndexByNumber(hits, oneBasedIndex) {
    if (!Array.isArray(hits) || hits.length === 0) return -1;
    const n = Math.floor(Number(oneBasedIndex) || 1);
    return Math.min(hits.length - 1, Math.max(0, n - 1));
}

/**
 * O(log M) 按行号二分查找最近命中索引
 * @param {Array<{line: number}>} hits 按 line 升序排列的命中列表
 * @param {number} targetLine 目标行号
 * @param {'forward'|'backward'} direction forward 返回首个 >= targetLine；backward 返回最后 <= targetLine
 */
export function findNearestHitIndexByLine(hits, targetLine, direction = 'forward') {
    if (!Array.isArray(hits) || hits.length === 0) return -1;
    const line = Math.max(1, Math.floor(Number(targetLine) || 1));
    let lo = 0;
    let hi = hits.length - 1;

    if (direction === 'backward') {
        let ans = -1;
        while (lo <= hi) {
            const mid = (lo + hi) >> 1;
            if ((hits[mid]?.line || 0) <= line) {
                ans = mid;
                lo = mid + 1;
            } else {
                hi = mid - 1;
            }
        }
        return ans >= 0 ? ans : hits.length - 1;
    }

    let ans = -1;
    while (lo <= hi) {
        const mid = (lo + hi) >> 1;
        if ((hits[mid]?.line || 0) >= line) {
            ans = mid;
            hi = mid - 1;
        } else {
            lo = mid + 1;
        }
    }
    return ans >= 0 ? ans : 0;
}

/**
 * O(M + H) 单遍双指针归并计算每个大纲章节的搜索命中统计
 * 注意：headings 与 hits 均需按行号升序；函数无副作用，确保 computed 依赖隔离。
 */
export function computeTocHitHeatmap(headings, hits) {
    const byHeadingIndex = new Map();
    if (!Array.isArray(headings) || headings.length === 0 || !Array.isArray(hits) || hits.length === 0) {
        return { byHeadingIndex, hitChapterCount: 0, totalOccurrences: 0, totalLines: 0 };
    }

    let hIdx = 0;
    let totalOccurrences = 0;
    let totalLines = 0;
    const hLen = headings.length;

    for (let i = 0; i < hits.length; i++) {
        const hit = hits[i];
        const hitLine = hit?.line || 0;
        const occ = Math.max(1, hit?.hitCount || 1);

        // 跳过位于第一个标题之前的导语/前言行
        if (hitLine < (headings[0]?.lineNumber || 0)) {
            continue;
        }

        // 双指针前进到满足 headings[hIdx].lineNumber <= hitLine < headings[hIdx+1].lineNumber 的章节
        while (hIdx + 1 < hLen && (headings[hIdx + 1]?.lineNumber || 0) <= hitLine) {
            hIdx++;
        }

        let stat = byHeadingIndex.get(hIdx);
        if (!stat) {
            stat = { hitOccurrences: 0, hitLines: 0, firstHitIndex: i };
            byHeadingIndex.set(hIdx, stat);
        }
        stat.hitOccurrences += occ;
        stat.hitLines += 1;
        totalOccurrences += occ;
        totalLines += 1;
    }

    return {
        byHeadingIndex,
        hitChapterCount: byHeadingIndex.size,
        totalOccurrences,
        totalLines
    };
}

/**
 * 判断游标是否偏离当前阅读视口，触发自动对齐（Cursor Auto-Sync）
 */
export function shouldAutoSyncCursor(activeHitLine, targetLine, isStreamingWindow, windowStartLine, windowEndLine) {
    if (!activeHitLine || !targetLine) return false;
    if (isStreamingWindow && (activeHitLine < windowStartLine || activeHitLine > windowEndLine)) {
        return Math.abs(activeHitLine - targetLine) > 150;
    }
    return false;
}
