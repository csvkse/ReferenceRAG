/**
 * 仿真翻页模式目标页码纯决策器：
 * 显式锚点意图（targetPage / anchorOffsetLeft）优先级高于比例恢复（keepPageRatio），
 * 防止跨窗口跳转时响应式 watch 的旧比例覆盖目标章节页码。
 */
export function resolvePagedTargetIndex({
    targetPage = null,
    anchorOffsetLeft = null,
    stride = 1,
    measuredPages = 1,
    keepPageRatio = false,
    prevRatio = 0,
    currentPageIndex = 0
} = {}) {
    const total = Math.max(1, Number(measuredPages) || 1);
    const clampPage = (idx) => Math.min(total - 1, Math.max(0, Math.floor(idx)));

    if (targetPage === 'last') {
        return total - 1;
    }
    if (typeof targetPage === 'number' && Number.isFinite(targetPage)) {
        return clampPage(targetPage);
    }
    if (typeof anchorOffsetLeft === 'number' && Number.isFinite(anchorOffsetLeft)) {
        const safeStride = Math.max(1, Number(stride) || 1);
        return clampPage(Math.max(0, anchorOffsetLeft) / safeStride);
    }
    if (keepPageRatio) {
        const safeRatio = Math.min(1, Math.max(0, Number(prevRatio) || 0));
        return clampPage(Math.round(safeRatio * (total - 1)));
    }
    return clampPage(Number(currentPageIndex) || 0);
}
