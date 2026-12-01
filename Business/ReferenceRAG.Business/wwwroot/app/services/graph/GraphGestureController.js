/**
 * GraphGestureController: 统一接管图谱画布（Canvas2D 与 WebGL2）的桌面鼠标与移动端多点触控手势。
 * 支持：
 * - 单指拖拽节点 / 单指拖动画布平移（含轻量松手惯性）
 * - 双指捏合缩放（以双指中心为锚点）+ 双指同步平移
 * - 触控热区放大与容差防抖（tapMoveThreshold: touch 12px / mouse 5px）
 * - 触控双击识别（< 320ms 且位移 < 28px）+ 桌面 dblclick 兼容
 * - pointercancel 与销毁期完整资源/定时器清理
 */

export class GraphGestureController {
    constructor(canvas, host, options = {}) {
        this.canvas = canvas;
        this.host = host;
        this.minScale = options.minScale ?? 0.12;
        this.maxScale = options.maxScale ?? 4.5;
        this.touchTapTolerancePx = options.touchTapTolerancePx ?? 12;
        this.mouseTapTolerancePx = options.mouseTapTolerancePx ?? 5;
        this.touchHitExtraPadPx = options.touchHitExtraPadPx ?? 12;
        this.doubleTapWindowMs = options.doubleTapWindowMs ?? 320;
        this.doubleTapMaxDistPx = options.doubleTapMaxDistPx ?? 28;

        this.activePointers = new Map();
        this.pinching = false;
        this.prevPinchDist = 0;
        this.prevPinchMid = null;
        this.suppressTap = false;

        this.draggingNode = null;
        this.dragStarted = false;
        this.panning = false;
        this.panButton = 0;
        this.pointerDownPos = null;
        this.lastPointerPos = null;
        this.activePointerType = 'mouse';

        // 触控双击与惯性状态
        this.lastTap = null;
        this.lastDblActivateTime = 0;
        this.velocity = { x: 0, y: 0 };
        this.lastMoveTime = 0;
        this.inertiaRafId = 0;
        this.destroyed = false;

        this._onPointerDown = (e) => this.handlePointerDown(e);
        this._onPointerMove = (e) => this.handlePointerMove(e);
        this._onPointerUp = (e) => this.handlePointerUp(e);
        this._onPointerCancel = (e) => this.handlePointerCancel(e);
        this._onDblClick = (e) => this.handleDblClick(e);
        this._onWheel = (e) => this.handleWheel(e);
        this._onMouseDown = (e) => { if (e.button === 1) e.preventDefault(); };
        this._onAuxClick = (e) => { if (e.button === 1) e.preventDefault(); };

        this._bind();
    }

    _bind() {
        const c = this.canvas;
        c.addEventListener('pointerdown', this._onPointerDown);
        c.addEventListener('pointermove', this._onPointerMove);
        c.addEventListener('pointerup', this._onPointerUp);
        c.addEventListener('pointercancel', this._onPointerCancel);
        c.addEventListener('mousedown', this._onMouseDown);
        c.addEventListener('auxclick', this._onAuxClick);
        c.addEventListener('dblclick', this._onDblClick);
        c.addEventListener('wheel', this._onWheel, { passive: false });
    }

    destroy() {
        this.destroyed = true;
        this._stopInertia();
        this.activePointers.clear();
        const c = this.canvas;
        c.removeEventListener('pointerdown', this._onPointerDown);
        c.removeEventListener('pointermove', this._onPointerMove);
        c.removeEventListener('pointerup', this._onPointerUp);
        c.removeEventListener('pointercancel', this._onPointerCancel);
        c.removeEventListener('mousedown', this._onMouseDown);
        c.removeEventListener('auxclick', this._onAuxClick);
        c.removeEventListener('dblclick', this._onDblClick);
        c.removeEventListener('wheel', this._onWheel);
    }

    _getLocalPos(e) {
        const rect = this.canvas.getBoundingClientRect();
        return {
            x: e.clientX - rect.left,
            y: e.clientY - rect.top
        };
    }

    _stopInertia() {
        if (this.inertiaRafId) {
            cancelAnimationFrame(this.inertiaRafId);
            this.inertiaRafId = 0;
        }
    }

    _getTwoPointerMetrics() {
        const pts = Array.from(this.activePointers.values());
        if (pts.length < 2) return null;
        const [a, b] = pts;
        const dx = b.x - a.x;
        const dy = b.y - a.y;
        return {
            dist: Math.max(1, Math.hypot(dx, dy)),
            mid: { x: (a.x + b.x) * 0.5, y: (a.y + b.y) * 0.5 }
        };
    }

    _endActiveNodeDrag(releasePin = true) {
        if (!this.draggingNode) return;
        const node = this.draggingNode;
        const started = this.dragStarted;
        this.draggingNode = null;
        this.dragStarted = false;
        this.host.onEndNodeDrag?.(node, started, releasePin);
    }

    handlePointerDown(e) {
        if (this.destroyed) return;
        if (e.button === 1) e.preventDefault();
        this._stopInertia();

        const pos = this._getLocalPos(e);
        const pointerType = e.pointerType || 'mouse';
        this.activePointerType = pointerType;
        this.activePointers.set(e.pointerId, { x: pos.x, y: pos.y, pointerType });
        this.canvas.setPointerCapture?.(e.pointerId);

        if (this.activePointers.size >= 2) {
            // 切换到双指捏合缩放 + 双指平移，取消单指节点拖拽与轻触判定
            this._endActiveNodeDrag(true);
            this.panning = false;
            this.pinching = true;
            this.suppressTap = true;
            const metrics = this._getTwoPointerMetrics();
            if (metrics) {
                this.prevPinchDist = metrics.dist;
                this.prevPinchMid = metrics.mid;
            }
            return;
        }

        this.pinching = false;
        this.suppressTap = false;
        this.pointerDownPos = { x: pos.x, y: pos.y };
        this.lastPointerPos = { x: pos.x, y: pos.y };
        this.panButton = e.button ?? 0;
        this.velocity = { x: 0, y: 0 };
        this.lastMoveTime = performance.now();

        if (e.button === 1) {
            this.panning = true;
            this.canvas.style.cursor = 'grabbing';
            return;
        }

        const extraPad = pointerType === 'touch' ? this.touchHitExtraPadPx : 0;
        const hit = this.host.findNodeAt(pos.x, pos.y, extraPad);
        if (hit) {
            this.draggingNode = hit;
            this.dragStarted = false;
            if (pointerType !== 'touch') {
                // 桌面端鼠标按下即准备拖拽（保留原有 Canvas2D 即时 pin 或 WebGL 阈值）
                this.host.onPrepareNodeDrag?.(hit);
            }
        } else {
            this.panning = true;
            this.canvas.style.cursor = 'grabbing';
        }
    }

    handlePointerMove(e) {
        if (this.destroyed) return;
        const pos = this._getLocalPos(e);

        if (this.activePointers.has(e.pointerId)) {
            this.activePointers.set(e.pointerId, {
                x: pos.x,
                y: pos.y,
                pointerType: e.pointerType || this.activePointerType
            });
        }

        if (this.pinching && this.activePointers.size >= 2) {
            const metrics = this._getTwoPointerMetrics();
            if (!metrics || !this.prevPinchMid) return;

            this.host.markUserInteracted?.();
            const transform = this.host.getTransform();
            const scaleFactor = metrics.dist / Math.max(1, this.prevPinchDist);
            const nextScale = Math.min(this.maxScale, Math.max(this.minScale, transform.scale * scaleFactor));
            const ratio = nextScale / transform.scale;

            // 以双指中心为锚点缩放，同时叠加中点位移实现双指平移
            transform.x = metrics.mid.x - (this.prevPinchMid.x - transform.x) * ratio;
            transform.y = metrics.mid.y - (this.prevPinchMid.y - transform.y) * ratio;
            transform.scale = nextScale;

            this.prevPinchDist = metrics.dist;
            this.prevPinchMid = metrics.mid;
            this.host.draw();
            return;
        }

        if (this.draggingNode) {
            const threshold = this.activePointerType === 'touch' ? 6 : 4;
            const distFromDown = this.pointerDownPos
                ? Math.hypot(pos.x - this.pointerDownPos.x, pos.y - this.pointerDownPos.y)
                : 0;
            if (!this.dragStarted && (this.host.immediateDragOnMouse && this.activePointerType !== 'touch' || distFromDown >= threshold)) {
                this.dragStarted = true;
                this.host.onStartNodeDrag?.(this.draggingNode);
            }
            if (this.dragStarted) {
                this.host.onMoveNodeDrag?.(this.draggingNode, pos.x, pos.y);
            }
            return;
        }

        if (this.panning && this.lastPointerPos) {
            this.host.markUserInteracted?.();
            const dx = pos.x - this.lastPointerPos.x;
            const dy = pos.y - this.lastPointerPos.y;
            const now = performance.now();
            const dt = Math.max(1, now - this.lastMoveTime);
            this.velocity = {
                x: (dx / dt) * 16,
                y: (dy / dt) * 16
            };
            this.lastMoveTime = now;

            const transform = this.host.getTransform();
            transform.x += dx;
            transform.y += dy;
            this.lastPointerPos = { x: pos.x, y: pos.y };
            this.host.draw();
            return;
        }

        // 非触控指针更新悬停高亮
        if ((e.pointerType || 'mouse') !== 'touch') {
            this.host.onPointerHover?.(pos.x, pos.y);
        }
    }

    handlePointerUp(e) {
        if (this.destroyed) return;
        const pos = this._getLocalPos(e);
        const pointerType = e.pointerType || this.activePointerType || 'mouse';
        this.activePointers.delete(e.pointerId);

        if (this.pinching) {
            if (this.activePointers.size >= 2) {
                const metrics = this._getTwoPointerMetrics();
                if (metrics) {
                    this.prevPinchDist = metrics.dist;
                    this.prevPinchMid = metrics.mid;
                }
                return;
            }
            // 从双指回落到单指：平滑接管剩余手指为平移起点，不触发误点击
            this.pinching = false;
            this.prevPinchDist = 0;
            this.prevPinchMid = null;
            if (this.activePointers.size === 1) {
                const remaining = this.activePointers.values().next().value;
                this.panning = true;
                this.lastPointerPos = { x: remaining.x, y: remaining.y };
                this.pointerDownPos = { x: remaining.x, y: remaining.y };
            } else {
                this.panning = false;
                this.lastPointerPos = null;
                this.pointerDownPos = null;
            }
            return;
        }

        const moved = this.pointerDownPos
            ? Math.hypot(pos.x - this.pointerDownPos.x, pos.y - this.pointerDownPos.y)
            : 0;
        const tapTolerance = pointerType === 'touch' ? this.touchTapTolerancePx : this.mouseTapTolerancePx;

        if (this.draggingNode) {
            const node = this.draggingNode;
            this._endActiveNodeDrag(true);
            if (!this.suppressTap && moved < tapTolerance) {
                this.host.onSelectNode?.(node);
                this._checkTouchDoubleTap(pointerType, pos, node);
            }
        } else if (this.panning && !this.suppressTap && moved < tapTolerance && this.panButton !== 1) {
            this.host.onSelectNode?.(null);
            this.lastTap = null;
        } else if (this.panning && pointerType === 'touch' && moved >= tapTolerance) {
            this._startInertia();
        }

        this.panning = false;
        this.panButton = 0;
        this.pointerDownPos = null;
        this.lastPointerPos = null;
        this.canvas.style.cursor = this.host.getIdleCursor?.() || 'grab';
    }

    handlePointerCancel(e) {
        if (this.destroyed) return;
        this.activePointers.delete(e.pointerId);
        this._stopInertia();
        this._endActiveNodeDrag(true);
        if (this.activePointers.size < 2) {
            this.pinching = false;
            this.prevPinchDist = 0;
            this.prevPinchMid = null;
        }
        if (this.activePointers.size === 0) {
            this.panning = false;
            this.pointerDownPos = null;
            this.lastPointerPos = null;
            this.canvas.style.cursor = this.host.getIdleCursor?.() || 'grab';
        }
    }

    _checkTouchDoubleTap(pointerType, pos, node) {
        if (pointerType !== 'touch' || !node) return;
        const now = performance.now();
        if (
            this.lastTap &&
            this.lastTap.nodeId === node.id &&
            (now - this.lastTap.time) <= this.doubleTapWindowMs &&
            Math.hypot(pos.x - this.lastTap.x, pos.y - this.lastTap.y) <= this.doubleTapMaxDistPx
        ) {
            this.lastTap = null;
            this.lastDblActivateTime = now;
            this.host.onActivateNode?.(node);
        } else {
            this.lastTap = { time: now, x: pos.x, y: pos.y, nodeId: node.id };
        }
    }

    handleDblClick(e) {
        if (this.destroyed) return;
        const now = performance.now();
        // 避免触控端自研双击刚触发后紧接着又触发原生 dblclick
        if (now - this.lastDblActivateTime < 400) return;
        const pos = this._getLocalPos(e);
        const hit = this.host.findNodeAt(pos.x, pos.y, 0);
        if (hit) {
            this.host.onActivateNode?.(hit);
        }
    }

    handleWheel(e) {
        if (this.destroyed) return;
        e.preventDefault();
        this._stopInertia();
        this.host.markUserInteracted?.();
        const pos = this._getLocalPos(e);
        const transform = this.host.getTransform();
        const factor = e.deltaY < 0 ? 1.12 : 0.89;
        const nextScale = Math.min(this.maxScale, Math.max(this.minScale, transform.scale * factor));
        const ratio = nextScale / transform.scale;
        transform.x = pos.x - (pos.x - transform.x) * ratio;
        transform.y = pos.y - (pos.y - transform.y) * ratio;
        transform.scale = nextScale;
        this.host.draw();
    }

    _startInertia() {
        const speed = Math.hypot(this.velocity.x, this.velocity.y);
        if (speed < 2.5 || typeof requestAnimationFrame === 'undefined') return;
        let vx = Math.max(-36, Math.min(36, this.velocity.x));
        let vy = Math.max(-36, Math.min(36, this.velocity.y));
        const step = () => {
            if (this.destroyed || this.panning || this.pinching || this.draggingNode) {
                this.inertiaRafId = 0;
                return;
            }
            vx *= 0.9;
            vy *= 0.9;
            if (Math.hypot(vx, vy) < 0.35) {
                this.inertiaRafId = 0;
                return;
            }
            const transform = this.host.getTransform();
            transform.x += vx;
            transform.y += vy;
            this.host.draw();
            this.inertiaRafId = requestAnimationFrame(step);
        };
        this.inertiaRafId = requestAnimationFrame(step);
    }
}
