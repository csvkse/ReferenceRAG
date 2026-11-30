/**
 * 图谱重载后的选中节点与聚焦模式状态协调器（State Reconciliation Policy）：
 * - 若原选中节点仍存在于新数据集中，保留选中态及隔离深度（1跳/2跳）；
 * - 若原选中节点已被过滤移除，则同步清空选中并退出 isolate 回到 highlight，杜绝状态撕裂。
 */
export function reconcileGraphSelectionAfterReload({
    nodes = [],
    prevSelectedId = null,
    prevFocusMode = 'highlight',
    prevFocusDepth = 1
} = {}) {
    if (!prevSelectedId || !Array.isArray(nodes) || nodes.length === 0) {
        return {
            selectedNode: null,
            focusMode: 'highlight',
            focusDepth: 1,
            preserved: false
        };
    }

    const matched = nodes.find(n => n && n.id === prevSelectedId) || null;
    if (matched) {
        return {
            selectedNode: matched,
            focusMode: prevFocusMode === 'isolate' ? 'isolate' : 'highlight',
            focusDepth: prevFocusDepth === 2 ? 2 : 1,
            preserved: true
        };
    }

    return {
        selectedNode: null,
        focusMode: 'highlight',
        focusDepth: 1,
        preserved: false
    };
}

/**
 * 中心锚点豁免可见性判定（Pivot Anchor Exemption）：
 * 在 isolate 聚焦态下，中心锚点节点自身不受类型过滤影响，仅过滤其邻域节点。
 */
export function isNodeVisibleWithAnchorExemption({
    node,
    selectedNodeId = null,
    focusMode = 'highlight',
    isoSet = null,
    hiddenTypes = null
} = {}) {
    if (!node) return false;
    if (isoSet && !isoSet.has(node.id)) return false;
    if (focusMode === 'isolate' && selectedNodeId && node.id === selectedNodeId) {
        return true;
    }
    if (hiddenTypes && hiddenTypes.size > 0 && hiddenTypes.has(node.type)) {
        return false;
    }
    return true;
}
