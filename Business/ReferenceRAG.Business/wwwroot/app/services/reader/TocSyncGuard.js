/**
 * TocSyncGuard: 编程式跳转保护锁与 Markdown 视口锚点解析器
 *
 * 解决点击目录或行号跳转后，虚拟列表重测 / 惯性滚动 / 过渡帧空锚点
 * 触发 syncReadingProgressFromViewport 反向覆写 targetLine 与 activeHeadingIndex 的问题。
 */

export const DEFAULT_JUMP_LOCK_MS = 600;

export class TocSyncGuard {
    constructor({ defaultDurationMs = DEFAULT_JUMP_LOCK_MS } = {}) {
        this.defaultDurationMs = defaultDurationMs;
        this._pinnedLine = null;
        this._lockUntil = 0;
        this._seq = 0;
    }

    /** 开始一次编程式跳转，返回单调递增序号用于并发/乱序防呆 */
    beginJump(lineNum, { now = Date.now(), durationMs = this.defaultDurationMs } = {}) {
        const line = Number(lineNum);
        this._seq += 1;
        if (Number.isFinite(line) && line > 0) {
            this._pinnedLine = line;
            this._lockUntil = now + Math.max(0, durationMs);
        }
        return this._seq;
    }

    /** 检查当前是否处于编程跳转保护窗口内 */
    isLocked(now = Date.now()) {
        return this._pinnedLine !== null && now < this._lockUntil;
    }

    /** 检查序号是否已被更新的跳转取代 */
    isStale(seq) {
        return seq !== this._seq;
    }

    getPinnedLine() {
        return this._pinnedLine;
    }

    /** 用户主动滚动/触控/按键时立即解除跳转保护锁 */
    cancelLock() {
        this._pinnedLine = null;
        this._lockUntil = 0;
    }

    /** 切换文件或卸载组件时重置全部状态 */
    reset() {
        this._pinnedLine = null;
        this._lockUntil = 0;
        this._seq += 1;
    }
}

/**
 * 纯函数：从一组带 data-line 属性的渲染节点几何信息中选出视口顶部锚点行号。
 * 按 top 升序排列后取首个底边进入视口（bottom > containerTop + 1）的有效节点。
 * @param {Array<{line: number, top: number, bottom: number}>} nodes
 * @param {number} containerTop
 * @returns {number|null}
 */
export function pickMarkdownAnchorLine(nodes, containerTop) {
    if (!Array.isArray(nodes) || nodes.length === 0) return null;
    const sorted = nodes
        .filter(n => Number.isFinite(n?.line) && n.line > 0 && Number.isFinite(n?.top) && Number.isFinite(n?.bottom))
        .slice()
        .sort((a, b) => a.top - b.top);
    for (const node of sorted) {
        if (node.bottom > containerTop + 1) {
            return node.line;
        }
    }
    return null;
}

/**
 * 从 Markdown 渲染容器中捕获当前视口顶部可见的源码行号。
 * @param {HTMLElement|null} container
 * @returns {number|null}
 */
export function captureMarkdownAnchor(container) {
    if (!container || typeof container.getBoundingClientRect !== 'function') return null;
    const rect = container.getBoundingClientRect();
    const rawNodes = container.querySelectorAll('[data-line]');
    if (!rawNodes || rawNodes.length === 0) return null;
    const nodes = Array.from(rawNodes).map((el) => {
        const r = el.getBoundingClientRect();
        return {
            line: Number(el.getAttribute('data-line') || 0),
            top: r.top,
            bottom: r.bottom
        };
    });
    return pickMarkdownAnchorLine(nodes, rect.top);
}
