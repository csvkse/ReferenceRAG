/**
 * GraphCanvasEngine: Obsidian 风格 Canvas 2D 力导向关系图谱引擎
 *
 * 设计模式：
 * - Adapter Pattern (GraphViewAdapter): 将后端 GraphViewNode/GraphEdge 适配为视觉模型与邻接表。
 * - Strategy Pattern (ForceLayoutStrategy): 基于空间网格加速的力导向布局与自动休眠收敛策略。
 * - State Machine (GraphVisualStateMachine): idle -> loading -> layout -> settled -> error。
 */
import { stepGraphPhysics, cullOverlappingLabels } from './graph-physics-core.js';
import { isNodeVisibleWithAnchorExemption } from './GraphSelectionPolicy.js';

export const NODE_PALETTE = Object.freeze({
    document: '#18a058',
    person: '#f0a020',
    location: '#3b82f6',
    org: '#a855f7',
    term: '#06b6d4',
    tag: '#ec4899',
    heading: '#94a3b8',
    external: '#f97316'
});

export class GraphVisualStateMachine {
    constructor(onChange = null) {
        this.state = 'idle';
        this.error = '';
        this.onChange = onChange;
    }

    setState(next, error = '') {
        this.state = next;
        this.error = error || '';
        if (this.onChange) this.onChange(this.state, this.error);
    }
}

export function applyNodeSizing(nodes, mode = 'weight') {
    if (!nodes || nodes.length === 0) return;
    let maxScore = 10;
    for (let i = 0; i < nodes.length; i++) {
        const n = nodes[i];
        const s = mode === 'weight' ? Math.max(n.degree, n.weight || 0) : n.degree;
        if (s > maxScore) maxScore = s;
    }
    const denom = Math.log1p(maxScore);
    for (let i = 0; i < nodes.length; i++) {
        const n = nodes[i];
        const s = mode === 'weight' ? Math.max(n.degree, n.weight || 0) : n.degree;
        const norm = denom > 0 ? Math.log1p(Math.max(0, s)) / denom : 0;
        n.radius = 3.5 + Math.pow(norm, 1.35) * 24.5;
    }
}

function computeFocusSet(rootNode, neighborsMap, depth = 1) {
    if (!rootNode) return null;
    const allowed = new Set([rootNode.id]);
    let frontier = [rootNode.id];
    const maxDepth = Math.max(1, Math.min(3, depth));
    for (let d = 0; d < maxDepth; d++) {
        const next = [];
        for (let i = 0; i < frontier.length; i++) {
            const nb = neighborsMap.get(frontier[i]);
            if (!nb) continue;
            for (const nid of nb) {
                if (!allowed.has(nid)) {
                    allowed.add(nid);
                    next.push(nid);
                }
            }
        }
        frontier = next;
        if (frontier.length === 0) break;
    }
    return allowed;
}

function computeBounds(nodes, usePercentiles = true) {
    if (!nodes || nodes.length === 0) return { minX: -60, maxX: 60, minY: -60, maxY: 60 };
    if (!usePercentiles || nodes.length < 40) {
        let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
        for (let i = 0; i < nodes.length; i++) {
            const n = nodes[i];
            if (n.x < minX) minX = n.x;
            if (n.x > maxX) maxX = n.x;
            if (n.y < minY) minY = n.y;
            if (n.y > maxY) maxY = n.y;
        }
        return { minX, maxX, minY, maxY };
    }
    const xs = new Float64Array(nodes.length);
    const ys = new Float64Array(nodes.length);
    for (let i = 0; i < nodes.length; i++) {
        xs[i] = nodes[i].x;
        ys[i] = nodes[i].y;
    }
    xs.sort();
    ys.sort();
    const lo = Math.floor(nodes.length * 0.02);
    const hi = Math.min(nodes.length - 1, Math.ceil(nodes.length * 0.98) - 1);
    return { minX: xs[lo], maxX: xs[hi], minY: ys[lo], maxY: ys[hi] };
}

export class GraphViewAdapter {
    static adapt(rawNodes = [], rawEdges = [], sizingMode = 'weight') {
        const nodes = [];
        const nodeById = new Map();
        const total = Math.max(1, rawNodes.length);

        // 语义类型扇区引导角 + 黄金角螺旋初始分布，避免不同类型节点在原点堆叠成毛线球
        const TYPE_SECTOR_ANGLE = {
            document: 0,
            person: (Math.PI * 2) / 6,
            location: (Math.PI * 4) / 6,
            organization: (Math.PI * 6) / 6,
            org: (Math.PI * 6) / 6,
            concept: (Math.PI * 8) / 6,
            term: (Math.PI * 8) / 6,
            tag: (Math.PI * 10) / 6,
            heading: (Math.PI * 11) / 6
        };
        const goldenAngle = Math.PI * (3 - Math.sqrt(5));
        for (let i = 0; i < rawNodes.length; i++) {
            const rn = rawNodes[i];
            const degree = Math.max(0, Number(rn.degree ?? rn.Degree ?? 0));
            const weight = Math.max(degree, Number(rn.weight ?? rn.Weight ?? 0));
            const baseSector = TYPE_SECTOR_ANGLE[rn.type] ?? 0;
            const angle = baseSector + (i * goldenAngle) * 0.45;
            const spread = 24 * Math.sqrt(i + 1) * (total > 800 ? 0.85 : 1);
            const node = {
                id: rn.id,
                title: rn.title || rn.id,
                type: rn.type || 'document',
                degree,
                weight,
                mass: 1 + Math.sqrt(degree) * 0.75,
                radius: 5,
                color: NODE_PALETTE[rn.type] || '#64748b',
                x: Math.cos(angle) * spread,
                y: Math.sin(angle) * spread,
                vx: 0,
                vy: 0,
                pinned: false
            };
            nodes.push(node);
            nodeById.set(node.id, node);
        }

        applyNodeSizing(nodes, sizingMode);
        // 半径升序排列，保证大权重核心节点最后绘制（置于顶层）
        nodes.sort((a, b) => a.radius - b.radius);

        const edges = [];
        const neighbors = new Map();
        for (const n of nodes) neighbors.set(n.id, new Set());

        for (const re of rawEdges) {
            const fromId = re.fromId || re.FromId;
            const toId = re.toId || re.ToId;
            const src = nodeById.get(fromId);
            const dst = nodeById.get(toId);
            if (!src || !dst || src === dst) continue;
            edges.push({
                source: src,
                target: dst,
                type: re.type || re.Type || 'link',
                weight: Math.max(1, Number(re.lineNumber || re.LineNumber || 1))
            });
            neighbors.get(src.id)?.add(dst.id);
            neighbors.get(dst.id)?.add(src.id);
        }

        return { nodes, edges, nodeById, neighbors };
    }
}

export class ForceLayoutStrategy {
    constructor() {
        this.simState = { alpha: 1.0 };
    }

    reheat(alpha = 0.85) {
        this.simState.alpha = Math.max(this.simState.alpha, alpha);
    }

    step(nodes, edges) {
        return stepGraphPhysics(nodes, edges, null, this.simState);
    }
}

export class Canvas2DGraphRenderer {
    constructor(canvas, { onSelectNode = null, onActivateNode = null, onHoverNode = null, onStateChange = null, dark = true } = {}) {
        this.canvas = canvas;
        this.ctx = canvas.getContext('2d');
        this.onSelectNode = onSelectNode;
        this.onActivateNode = onActivateNode;
        this.onHoverNode = onHoverNode;
        this.dark = dark;
        this.stateMachine = new GraphVisualStateMachine(onStateChange);
        this.layout = new ForceLayoutStrategy();

        this.nodes = [];
        this.edges = [];
        this.nodeById = new Map();
        this.neighbors = new Map();

        this.transform = { x: 0, y: 0, scale: 1 };
        this.hoveredNode = null;
        this.selectedNode = null;
        this.focusMode = 'highlight'; // 'highlight' | 'isolate'
        this.focusDepth = 1;
        this.hiddenTypes = new Set();
        this.sizingMode = 'weight';   // 'weight' | 'degree'
        this.draggingNode = null;
        this.panning = false;
        this.userInteracted = false;
        this.frameCount = 0;
        this.pointerDownPos = null;
        this.lastPointerPos = null;
        this.rafId = 0;
        this.destroyed = false;

        this._bindEvents();
        this._resizeObserver = typeof ResizeObserver !== 'undefined'
            ? new ResizeObserver(() => this.resize())
            : null;
        if (this._resizeObserver && canvas.parentElement) {
            this._resizeObserver.observe(canvas.parentElement);
        }
        this.resize();
    }

    setTheme(dark) {
        this.dark = Boolean(dark);
        this.draw();
    }

    setSizingMode(mode) {
        this.sizingMode = mode === 'degree' ? 'degree' : 'weight';
        applyNodeSizing(this.nodes, this.sizingMode);
        this.draw();
    }

    setHiddenTypes(types) {
        this.hiddenTypes = new Set(types || []);
        this.draw();
    }

    setFocusMode(mode, depth = 1) {
        this.focusMode = mode === 'isolate' ? 'isolate' : 'highlight';
        this.focusDepth = Math.max(1, Math.min(3, Number(depth || 1)));
        if (this.focusMode === 'isolate' && this.selectedNode) {
            this.stateMachine.setState('isolated');
            this.fitToView(false);
        } else if (this.selectedNode) {
            this.stateMachine.setState('focused');
        } else if (this.stateMachine.state === 'isolated' || this.stateMachine.state === 'focused') {
            this.stateMachine.setState('settled');
        }
        this.draw();
    }

    setData(rawNodes, rawEdges, options = {}) {
        const adapted = GraphViewAdapter.adapt(rawNodes, rawEdges, this.sizingMode);
        this.nodes = adapted.nodes;
        this.edges = adapted.edges;
        this.nodeById = adapted.nodeById;
        this.neighbors = adapted.neighbors;
        this.hoveredNode = null;
        const restored = options?.preserveSelectionId ? (this.nodeById.get(options.preserveSelectionId) || null) : null;
        this.selectedNode = restored;
        this.userInteracted = false;
        this.frameCount = 0;

        this.layout.reheat(1.0);
        this.fitToView(false);
        if (restored) {
            this.focusMode = options.focusMode === 'isolate' ? 'isolate' : 'highlight';
            this.focusDepth = Math.max(1, Math.min(3, Number(options.focusDepth || 1)));
            this.stateMachine.setState(this.focusMode === 'isolate' ? 'isolated' : 'focused');
        } else {
            this.focusMode = 'highlight';
            this.focusDepth = 1;
            this.stateMachine.setState(this.nodes.length > 0 ? 'layout' : 'idle');
        }
        this._startLoop();
    }

    reheat() {
        this.userInteracted = false;
        this.frameCount = 0;
        this.layout.reheat(0.95);
        this.stateMachine.setState('layout');
        this._startLoop();
    }

    fitToView(redraw = true) {
        const rect = this.canvas.getBoundingClientRect();
        const w = Math.max(1, rect.width || this.canvas.clientWidth || 800);
        const h = Math.max(1, rect.height || this.canvas.clientHeight || 500);
        const isoSet = (this.focusMode === 'isolate' && this.selectedNode)
            ? computeFocusSet(this.selectedNode, this.neighbors, this.focusDepth)
            : null;
        const targetNodes = this.nodes.filter(n => isNodeVisibleWithAnchorExemption({
            node: n,
            selectedNodeId: this.selectedNode?.id || null,
            focusMode: this.focusMode,
            isoSet,
            hiddenTypes: this.hiddenTypes
        }));
        if (targetNodes.length === 0) {
            this.transform = { x: w / 2, y: h / 2, scale: 1 };
            if (redraw) this.draw();
            return;
        }
        const { minX, maxX, minY, maxY } = computeBounds(targetNodes, !isoSet);
        const spanX = Math.max(120, maxX - minX);
        const spanY = Math.max(120, maxY - minY);
        const scale = Math.min(2.2, Math.max(0.015, Math.min((w * 0.82) / spanX, (h * 0.82) / spanY)));
        const cx = (minX + maxX) / 2;
        const cy = (minY + maxY) / 2;
        this.transform = {
            x: w / 2 - cx * scale,
            y: h / 2 - cy * scale,
            scale
        };
        if (redraw) this.draw();
    }

    resize() {
        const parent = this.canvas.parentElement;
        if (!parent) return;
        const dpr = Math.min(2, window.devicePixelRatio || 1);
        const w = Math.max(200, parent.clientWidth);
        const h = Math.max(240, parent.clientHeight);
        this.canvas.width = Math.floor(w * dpr);
        this.canvas.height = Math.floor(h * dpr);
        this.canvas.style.width = `${w}px`;
        this.canvas.style.height = `${h}px`;
        this.ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        if (this.transform.x === 0 && this.transform.y === 0) {
            this.transform.x = w / 2;
            this.transform.y = h / 2;
        }
        this.draw();
    }

    _screenToWorld(sx, sy) {
        return {
            x: (sx - this.transform.x) / this.transform.scale,
            y: (sy - this.transform.y) / this.transform.scale
        };
    }

    _findNodeAt(sx, sy) {
        const { x, y } = this._screenToWorld(sx, sy);
        const hitPad = 6 / this.transform.scale;
        const isoSet = (this.focusMode === 'isolate' && this.selectedNode)
            ? computeFocusSet(this.selectedNode, this.neighbors, this.focusDepth)
            : null;
        for (let i = this.nodes.length - 1; i >= 0; i--) {
            const n = this.nodes[i];
            if (!isNodeVisibleWithAnchorExemption({
                node: n,
                selectedNodeId: this.selectedNode?.id || null,
                focusMode: this.focusMode,
                isoSet,
                hiddenTypes: this.hiddenTypes
            })) continue;
            const dx = x - n.x;
            const dy = y - n.y;
            const r = n.radius + hitPad;
            if (dx * dx + dy * dy <= r * r) return n;
        }
        return null;
    }

    _startLoop() {
        if (this.rafId || this.destroyed) return;
        const tick = () => {
            this.rafId = 0;
            if (this.destroyed) return;
            const active = this.layout.step(this.nodes, this.edges);
            this.frameCount++;
            if (!this.userInteracted && (this.frameCount === 12 || this.frameCount === 35 || !active)) {
                this.fitToView(false);
            }
            this.draw();
            if (active || this.draggingNode) {
                this.rafId = requestAnimationFrame(tick);
            } else if (this.stateMachine.state === 'layout') {
                this.stateMachine.setState('settled');
            }
        };
        this.rafId = requestAnimationFrame(tick);
    }

    draw() {
        const ctx = this.ctx;
        if (!ctx) return;
        const w = this.canvas.clientWidth || 800;
        const h = this.canvas.clientHeight || 500;

        ctx.clearRect(0, 0, w, h);
        ctx.fillStyle = this.dark ? '#111216' : '#f8fafc';
        ctx.fillRect(0, 0, w, h);

        ctx.save();
        ctx.translate(this.transform.x, this.transform.y);
        ctx.scale(this.transform.scale, this.transform.scale);

        const focusNode = this.hoveredNode || this.selectedNode;
        const isoSet = (this.focusMode === 'isolate' && this.selectedNode)
            ? computeFocusSet(this.selectedNode, this.neighbors, this.focusDepth)
            : null;
        const focusNeighbors = focusNode ? this.neighbors.get(focusNode.id) : null;

        // 1. 绘制边
        const dimEdgeColor = this.dark ? 'rgba(148, 163, 184, 0.04)' : 'rgba(100, 116, 139, 0.05)';
        ctx.lineWidth = Math.max(0.6, 1 / Math.sqrt(this.transform.scale));

        for (let i = 0; i < this.edges.length; i++) {
            const e = this.edges[i];
            const visS = isNodeVisibleWithAnchorExemption({
                node: e.source,
                selectedNodeId: this.selectedNode?.id || null,
                focusMode: this.focusMode,
                isoSet,
                hiddenTypes: this.hiddenTypes
            });
            const visT = visS && isNodeVisibleWithAnchorExemption({
                node: e.target,
                selectedNodeId: this.selectedNode?.id || null,
                focusMode: this.focusMode,
                isoSet,
                hiddenTypes: this.hiddenTypes
            });
            if (!visS || !visT) continue;
            const isHighlighted = focusNode && (e.source === focusNode || e.target === focusNode);
            if (isHighlighted) {
                ctx.strokeStyle = this.dark ? 'rgba(99, 226, 183, 0.78)' : 'rgba(24, 160, 88, 0.82)';
            } else if (focusNode && !isoSet) {
                ctx.strokeStyle = dimEdgeColor;
            } else {
                const wAlpha = Math.min(0.42, 0.08 + Math.log10((e.weight || 1) + 1) * 0.14);
                ctx.strokeStyle = this.dark
                    ? `rgba(148, 163, 184, ${wAlpha.toFixed(3)})`
                    : `rgba(100, 116, 139, ${(wAlpha + 0.04).toFixed(3)})`;
            }
            ctx.beginPath();
            ctx.moveTo(e.source.x, e.source.y);
            ctx.lineTo(e.target.x, e.target.y);
            ctx.stroke();
        }

        // 2. 绘制节点
        for (let i = 0; i < this.nodes.length; i++) {
            const n = this.nodes[i];
            if (!isNodeVisibleWithAnchorExemption({
                node: n,
                selectedNodeId: this.selectedNode?.id || null,
                focusMode: this.focusMode,
                isoSet,
                hiddenTypes: this.hiddenTypes
            })) continue;
            const isFocus = focusNode === n;
            const isNeighbor = focusNeighbors && focusNeighbors.has(n.id);
            const dimmed = !isoSet && focusNode && !isFocus && !isNeighbor;

            ctx.globalAlpha = dimmed ? 0.14 : 1;
            if (isFocus || (!dimmed && n.radius >= 12)) {
                ctx.beginPath();
                ctx.arc(n.x, n.y, n.radius + (isFocus ? 4 : 2.5), 0, Math.PI * 2);
                ctx.fillStyle = n.color + '33';
                ctx.fill();
            }

            ctx.beginPath();
            ctx.arc(n.x, n.y, n.radius, 0, Math.PI * 2);
            ctx.fillStyle = n.color;
            ctx.fill();

            if (isFocus) {
                ctx.lineWidth = 2 / Math.sqrt(this.transform.scale);
                ctx.strokeStyle = '#ffffff';
                ctx.stroke();
            }
        }

        // 3. 缩放自适应文字标签（高权重优先 + 屏幕空间防重叠剔除）
        const scale = this.transform.scale;
        const fontSize = Math.max(9, Math.min(13, 11 / Math.sqrt(Math.max(0.35, scale))));
        ctx.font = `${fontSize}px -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif`;
        ctx.textAlign = 'center';
        ctx.textBaseline = 'top';
        ctx.fillStyle = this.dark ? '#e2e8f0' : '#1e293b';

        const candidates = [];
        const padX = 6 / scale;
        const padY = 3 / scale;
        const charW = (fontSize * 0.85) / scale;
        const lineH = (fontSize + 2) / scale;
        for (let i = 0; i < this.nodes.length; i++) {
            const n = this.nodes[i];
            if (!isNodeVisibleWithAnchorExemption({
                node: n,
                selectedNodeId: this.selectedNode?.id || null,
                focusMode: this.focusMode,
                isoSet,
                hiddenTypes: this.hiddenTypes
            })) continue;
            const isFocus = focusNode === n;
            const isNeighbor = focusNeighbors && focusNeighbors.has(n.id);
            const showLabel = isFocus || (isoSet && n.radius >= 8) || (isNeighbor && (scale >= 0.45 || n.radius >= 10)) || n.radius >= 15 || (scale >= 0.65 && n.radius >= 9) || (scale >= 1.3);
            if (!showLabel) continue;
            const label = n.title.length > 16 ? n.title.slice(0, 15) + '…' : n.title;
            const topY = n.y + n.radius + 3 / scale;
            candidates.push({
                n, label, isFocus, isNeighbor,
                x: n.x, y: topY - padY,
                halfW: (label.length * charW) * 0.5 + padX,
                height: lineH + padY * 2,
                topY,
                forceKeep: isFocus,
                prio: (isFocus ? 10000 : 0) + (isNeighbor ? 1000 : 0) + n.radius
            });
        }
        const accepted = cullOverlappingLabels(candidates, 140);
        for (let i = 0; i < accepted.length; i++) {
            const item = accepted[i];
            ctx.globalAlpha = (!isoSet && focusNode && !item.isFocus && !item.isNeighbor) ? 0.15 : (item.isFocus ? 1 : 0.9);
            ctx.fillText(item.label, item.x, item.topY);
        }

        ctx.globalAlpha = 1;
        ctx.restore();
    }

    _bindEvents() {
        const c = this.canvas;
        this._onPointerDown = (e) => {
            if (e.button === 1) e.preventDefault();
            const rect = c.getBoundingClientRect();
            const sx = e.clientX - rect.left;
            const sy = e.clientY - rect.top;
            this.pointerDownPos = { x: sx, y: sy };
            this.lastPointerPos = { x: sx, y: sy };
            this.panButton = e.button;
            if (e.button === 1) {
                // 鼠标滚轮按下：无论是否命中节点均平移画布
                this.panning = true;
                c.style.cursor = 'grabbing';
            } else {
                const hit = this._findNodeAt(sx, sy);
                if (hit) {
                    this.draggingNode = hit;
                    hit.pinned = true;
                    this.layout.reheat(0.3);
                    this._startLoop();
                } else {
                    this.panning = true;
                    c.style.cursor = 'grabbing';
                }
            }
            c.setPointerCapture?.(e.pointerId);
        };

        this._onPointerMove = (e) => {
            const rect = c.getBoundingClientRect();
            const sx = e.clientX - rect.left;
            const sy = e.clientY - rect.top;

            if (this.draggingNode) {
                const wPos = this._screenToWorld(sx, sy);
                this.draggingNode.x = wPos.x;
                this.draggingNode.y = wPos.y;
                this.draw();
                return;
            }
            if (this.panning && this.lastPointerPos) {
                this.userInteracted = true;
                this.transform.x += sx - this.lastPointerPos.x;
                this.transform.y += sy - this.lastPointerPos.y;
                this.lastPointerPos = { x: sx, y: sy };
                this.draw();
                return;
            }

            const hit = this._findNodeAt(sx, sy);
            if (hit !== this.hoveredNode) {
                this.hoveredNode = hit;
                c.style.cursor = hit ? 'pointer' : 'grab';
                if (this.onHoverNode) this.onHoverNode(hit);
                this.draw();
            }
        };

        this._onPointerUp = (e) => {
            const rect = c.getBoundingClientRect();
            const sx = e.clientX - rect.left;
            const sy = e.clientY - rect.top;
            const moved = this.pointerDownPos
                ? Math.hypot(sx - this.pointerDownPos.x, sy - this.pointerDownPos.y)
                : 0;

            if (this.draggingNode) {
                this.draggingNode.pinned = false;
                if (moved < 5) {
                    this.selectedNode = this.draggingNode;
                    if (this.onSelectNode) this.onSelectNode(this.draggingNode);
                    this.draw();
                }
                this.draggingNode = null;
            } else if (this.panning && moved < 5 && this.panButton !== 1) {
                this.selectedNode = null;
                if (this.onSelectNode) this.onSelectNode(null);
                this.draw();
            }
            this.panning = false;
            this.panButton = 0;
            this.pointerDownPos = null;
            this.lastPointerPos = null;
            c.style.cursor = this.hoveredNode ? 'pointer' : 'grab';
        };

        this._onDblClick = (e) => {
            const rect = c.getBoundingClientRect();
            const hit = this._findNodeAt(e.clientX - rect.left, e.clientY - rect.top);
            if (hit && this.onActivateNode) {
                this.onActivateNode(hit);
            }
        };

        this._onWheel = (e) => {
            e.preventDefault();
            this.userInteracted = true;
            this.userInteracted = true;
            const rect = c.getBoundingClientRect();
            const sx = e.clientX - rect.left;
            const sy = e.clientY - rect.top;
            const factor = e.deltaY < 0 ? 1.12 : 0.89;
            const nextScale = Math.min(4.5, Math.max(0.12, this.transform.scale * factor));
            const ratio = nextScale / this.transform.scale;
            this.transform.x = sx - (sx - this.transform.x) * ratio;
            this.transform.y = sy - (sy - this.transform.y) * ratio;
            this.transform.scale = nextScale;
            this.draw();
        };

        this._onMouseDown = (e) => {
            if (e.button === 1) e.preventDefault();
        };
        this._onAuxClick = (e) => {
            if (e.button === 1) e.preventDefault();
        };

        c.addEventListener('pointerdown', this._onPointerDown);
        c.addEventListener('pointermove', this._onPointerMove);
        c.addEventListener('pointerup', this._onPointerUp);
        c.addEventListener('mousedown', this._onMouseDown);
        c.addEventListener('auxclick', this._onAuxClick);
        c.addEventListener('dblclick', this._onDblClick);
        c.addEventListener('wheel', this._onWheel, { passive: false });
    }

    destroy() {
        this.destroyed = true;
        if (this.rafId) cancelAnimationFrame(this.rafId);
        this._resizeObserver?.disconnect();
        const c = this.canvas;
        c.removeEventListener('pointerdown', this._onPointerDown);
        c.removeEventListener('pointermove', this._onPointerMove);
        c.removeEventListener('pointerup', this._onPointerUp);
        c.removeEventListener('mousedown', this._onMouseDown);
        c.removeEventListener('auxclick', this._onAuxClick);
        c.removeEventListener('dblclick', this._onDblClick);
        c.removeEventListener('wheel', this._onWheel);
    }
}

function hexToRgb01(hex) {
    const clean = String(hex || '#64748b').replace('#', '');
    const num = parseInt(clean.length === 3
        ? clean.split('').map(c => c + c).join('')
        : clean, 16);
    if (!Number.isFinite(num)) return [0.4, 0.45, 0.55];
    return [(num >> 16 & 255) / 255, (num >> 8 & 255) / 255, (num & 255) / 255];
}

/**
 * WebGLGraphRenderer: 基于原生 WebGL GPU 顶点批量渲染 + 2D 标签叠加层 + Web Worker 物理布局
 * 轻松支撑 5,000 ~ 15,000+ 节点与 30,000+ 连边 60fps 流畅缩放交互。
 */
export class WebGLGraphRenderer {
    constructor(containerEl, { onSelectNode = null, onActivateNode = null, onHoverNode = null, onStateChange = null, dark = true } = {}) {
        this.container = containerEl;
        this.onSelectNode = onSelectNode;
        this.onActivateNode = onActivateNode;
        this.onHoverNode = onHoverNode;
        this.dark = dark;
        this.stateMachine = new GraphVisualStateMachine(onStateChange);
        this.fallbackLayout = new ForceLayoutStrategy();

        this.glCanvas = document.createElement('canvas');
        this.labelCanvas = document.createElement('canvas');
        this.glCanvas.style.cssText = 'position:absolute;inset:0;width:100%;height:100%;display:block;touch-action:none;';
        this.labelCanvas.style.cssText = 'position:absolute;inset:0;width:100%;height:100%;display:block;pointer-events:none;';
        this.container.appendChild(this.glCanvas);
        this.container.appendChild(this.labelCanvas);

        this.gl = this.glCanvas.getContext('webgl', { antialias: true, alpha: false, powerPreference: 'high-performance' });
        this.labelCtx = this.labelCanvas.getContext('2d');
        if (!this.gl) {
            throw new Error('WebGL context unavailable');
        }

        this.nodes = [];
        this.edges = [];
        this.nodeIndexMap = new Map();
        this.neighbors = new Map();
        this.transform = { x: 0, y: 0, scale: 1 };
        this.hoveredNode = null;
        this.selectedNode = null;
        this.focusMode = 'highlight'; // 'highlight' | 'isolate'
        this.focusDepth = 1;
        this.hiddenTypes = new Set();
        this.sizingMode = 'weight';   // 'weight' | 'degree'
        this.draggingNode = null;
        this.panning = false;
        this.userInteracted = false;
        this.frameCount = 0;
        this.pointerDownPos = null;
        this.lastPointerPos = null;
        this.destroyed = false;
        this.rafId = 0;

        this._initShaders();
        this._initWorker();
        this._bindEvents();

        this._resizeObserver = typeof ResizeObserver !== 'undefined'
            ? new ResizeObserver(() => this.resize())
            : null;
        if (this._resizeObserver) this._resizeObserver.observe(this.container);
        this.resize();
    }

    _initShaders() {
        const gl = this.gl;
        const compile = (type, src) => {
            const s = gl.createShader(type);
            gl.shaderSource(s, src);
            gl.compileShader(s);
            return s;
        };
        const link = (vsSrc, fsSrc) => {
            const prog = gl.createProgram();
            gl.attachShader(prog, compile(gl.VERTEX_SHADER, vsSrc));
            gl.attachShader(prog, compile(gl.FRAGMENT_SHADER, fsSrc));
            gl.linkProgram(prog);
            return prog;
        };

        this.edgeProg = link(`
            attribute vec2 a_pos;
            attribute vec4 a_color;
            uniform vec2 u_res;
            uniform vec3 u_trans;
            varying vec4 v_color;
            void main() {
                vec2 sp = a_pos * u_trans.z + u_trans.xy;
                vec2 clip = (sp / u_res) * 2.0 - 1.0;
                gl_Position = vec4(clip.x, -clip.y, 0.0, 1.0);
                v_color = a_color;
            }
        `, `
            precision mediump float;
            varying vec4 v_color;
            void main() { gl_FragColor = v_color; }
        `);

        this.nodeProg = link(`
            attribute vec2 a_pos;
            attribute float a_size;
            attribute vec4 a_color;
            uniform vec2 u_res;
            uniform vec3 u_trans;
            uniform float u_dpr;
            varying vec4 v_color;
            void main() {
                vec2 sp = a_pos * u_trans.z + u_trans.xy;
                vec2 clip = (sp / u_res) * 2.0 - 1.0;
                gl_Position = vec4(clip.x, -clip.y, 0.0, 1.0);
                gl_PointSize = a_size * u_dpr;
                v_color = a_color;
            }
        `, `
            precision mediump float;
            varying vec4 v_color;
            void main() {
                vec2 d = gl_PointCoord - vec2(0.5);
                float dist = length(d) * 2.0;
                if (dist > 1.0) discard;
                float edge = 1.0 - smoothstep(0.68, 1.0, dist);
                gl_FragColor = vec4(v_color.rgb, v_color.a * edge);
            }
        `);

        this.edgeBuffer = gl.createBuffer();
        this.nodeBuffer = gl.createBuffer();
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
    }

    _initWorker() {
        try {
            this.worker = new Worker('/app/services/graph/graph-layout.worker.js', { type: 'module' });
            this.worker.onmessage = (e) => {
                if (this.destroyed || e.data?.type !== 'positions') return;
                const coords = e.data.coords;
                for (let i = 0; i < this.nodes.length; i++) {
                    const n = this.nodes[i];
                    if (n.pinned) continue;
                    n.x = coords[i * 2];
                    n.y = coords[i * 2 + 1];
                }
                this.frameCount++;
                if (!this.userInteracted && (this.frameCount === 1 || !e.data.active)) {
                    this.fitToView(false);
                }
                this.draw();
                if (!e.data.active && this.stateMachine.state === 'layout') {
                    this.stateMachine.setState('settled');
                }
            };
        } catch {
            this.worker = null;
        }
    }

    setTheme(dark) {
        this.dark = Boolean(dark);
        this.draw();
    }

    setSizingMode(mode) {
        this.sizingMode = mode === 'degree' ? 'degree' : 'weight';
        applyNodeSizing(this.nodes, this.sizingMode);
        this.draw();
    }

    setHiddenTypes(types) {
        this.hiddenTypes = new Set(types || []);
        this.draw();
    }

    setFocusMode(mode, depth = 1) {
        this.focusMode = mode === 'isolate' ? 'isolate' : 'highlight';
        this.focusDepth = Math.max(1, Math.min(3, Number(depth || 1)));
        if (this.focusMode === 'isolate' && this.selectedNode) {
            this.stateMachine.setState('isolated');
            this.fitToView(false);
        } else if (this.selectedNode) {
            this.stateMachine.setState('focused');
        } else if (this.stateMachine.state === 'isolated' || this.stateMachine.state === 'focused') {
            this.stateMachine.setState('settled');
        }
        this.draw();
    }

    setData(rawNodes, rawEdges, options = {}) {
        const adapted = GraphViewAdapter.adapt(rawNodes, rawEdges, this.sizingMode);
        this.nodes = adapted.nodes;
        this.edges = adapted.edges;
        this.neighbors = adapted.neighbors;
        this.nodeIndexMap = new Map();
        this.nodes.forEach((n, idx) => {
            n._idx = idx;
            n._rgb = hexToRgb01(n.color);
            this.nodeIndexMap.set(n.id, idx);
        });
        this.hoveredNode = null;
        const restoredIdx = options?.preserveSelectionId != null ? this.nodeIndexMap.get(options.preserveSelectionId) : undefined;
        const restored = restoredIdx !== undefined ? this.nodes[restoredIdx] : null;
        this.selectedNode = restored;
        this.userInteracted = false;
        this.frameCount = 0;
        this.fitToView(false);
        if (restored) {
            this.focusMode = options.focusMode === 'isolate' ? 'isolate' : 'highlight';
            this.focusDepth = Math.max(1, Math.min(3, Number(options.focusDepth || 1)));
            this.stateMachine.setState(this.focusMode === 'isolate' ? 'isolated' : 'focused');
        } else {
            this.focusMode = 'highlight';
            this.focusDepth = 1;
            this.stateMachine.setState(this.nodes.length > 0 ? 'layout' : 'idle');
        }

        if (this.worker && this.nodes.length > 0) {
            const edgeIdxArr = new Int32Array(this.edges.length * 2);
            const edgeWeightArr = new Float32Array(this.edges.length);
            for (let i = 0; i < this.edges.length; i++) {
                edgeIdxArr[i * 2] = this.edges[i].source._idx;
                edgeIdxArr[i * 2 + 1] = this.edges[i].target._idx;
                edgeWeightArr[i] = this.edges[i].weight || 1;
            }
            this.worker.postMessage({
                type: 'init',
                nodes: this.nodes.map(n => ({ x: n.x, y: n.y, degree: n.degree, radius: n.radius })),
                edges: edgeIdxArr,
                edgeWeights: edgeWeightArr
            }, [edgeIdxArr.buffer, edgeWeightArr.buffer]);
        } else {
            this.fallbackLayout.reheat(1.0);
            this._startFallbackLoop();
        }
        this.draw();
    }

    reheat() {
        this.userInteracted = false;
        this.frameCount = 0;
        this.stateMachine.setState('layout');
        if (this.worker) {
            this.worker.postMessage({ type: 'reheat', alpha: 0.95 });
        } else {
            this.fallbackLayout.reheat(0.95);
            this._startFallbackLoop();
        }
    }

    _startFallbackLoop() {
        if (this.rafId || this.destroyed) return;
        const tick = () => {
            this.rafId = 0;
            if (this.destroyed) return;
            const active = this.fallbackLayout.step(this.nodes, this.edges);
            this.draw();
            if (active || this.draggingNode) {
                this.rafId = requestAnimationFrame(tick);
            } else if (this.stateMachine.state === 'layout') {
                this.stateMachine.setState('settled');
            }
        };
        this.rafId = requestAnimationFrame(tick);
    }

    fitToView(redraw = true) {
        const w = Math.max(1, this.container.clientWidth || 800);
        const h = Math.max(1, this.container.clientHeight || 500);
        const isoSet = (this.focusMode === 'isolate' && this.selectedNode)
            ? computeFocusSet(this.selectedNode, this.neighbors, this.focusDepth)
            : null;
        const targetNodes = this.nodes.filter(n => isNodeVisibleWithAnchorExemption({
            node: n,
            selectedNodeId: this.selectedNode?.id || null,
            focusMode: this.focusMode,
            isoSet,
            hiddenTypes: this.hiddenTypes
        }));
        if (targetNodes.length === 0) {
            this.transform = { x: w / 2, y: h / 2, scale: 1 };
            if (redraw) this.draw();
            return;
        }
        const { minX, maxX, minY, maxY } = computeBounds(targetNodes, !isoSet);
        const spanX = Math.max(120, maxX - minX);
        const spanY = Math.max(120, maxY - minY);
        const scale = Math.min(2.2, Math.max(0.015, Math.min((w * 0.82) / spanX, (h * 0.82) / spanY)));
        const cx = (minX + maxX) / 2;
        const cy = (minY + maxY) / 2;
        this.transform = { x: w / 2 - cx * scale, y: h / 2 - cy * scale, scale };
        if (redraw) this.draw();
    }

    resize() {
        const dpr = Math.min(2, window.devicePixelRatio || 1);
        const w = Math.max(200, this.container.clientWidth || 800);
        const h = Math.max(240, this.container.clientHeight || 480);
        this.glCanvas.width = Math.floor(w * dpr);
        this.glCanvas.height = Math.floor(h * dpr);
        this.labelCanvas.width = Math.floor(w * dpr);
        this.labelCanvas.height = Math.floor(h * dpr);
        this.labelCtx.setTransform(dpr, 0, 0, dpr, 0, 0);
        this.gl.viewport(0, 0, this.glCanvas.width, this.glCanvas.height);
        if (this.transform.x === 0 && this.transform.y === 0) {
            this.transform.x = w / 2;
            this.transform.y = h / 2;
        }
        this.draw();
    }

    _screenToWorld(sx, sy) {
        return {
            x: (sx - this.transform.x) / this.transform.scale,
            y: (sy - this.transform.y) / this.transform.scale
        };
    }

    _findNodeAt(sx, sy) {
        const { x, y } = this._screenToWorld(sx, sy);
        const hitPad = 6 / this.transform.scale;
        const isoSet = (this.focusMode === 'isolate' && this.selectedNode)
            ? computeFocusSet(this.selectedNode, this.neighbors, this.focusDepth)
            : null;
        for (let i = this.nodes.length - 1; i >= 0; i--) {
            const n = this.nodes[i];
            if (!isNodeVisibleWithAnchorExemption({
                node: n,
                selectedNodeId: this.selectedNode?.id || null,
                focusMode: this.focusMode,
                isoSet,
                hiddenTypes: this.hiddenTypes
            })) continue;
            const dx = x - n.x;
            const dy = y - n.y;
            const r = n.radius + hitPad;
            if (dx * dx + dy * dy <= r * r) return n;
        }
        return null;
    }

    draw() {
        const gl = this.gl;
        if (!gl || this.destroyed) return;
        const w = Math.max(1, this.container.clientWidth || 800);
        const h = Math.max(1, this.container.clientHeight || 480);
        const dpr = Math.min(2, window.devicePixelRatio || 1);

        if (this.dark) {
            gl.clearColor(0.067, 0.071, 0.086, 1.0);
        } else {
            gl.clearColor(0.973, 0.980, 0.988, 1.0);
        }
        gl.clear(gl.COLOR_BUFFER_BIT);

        const focusNode = this.hoveredNode || this.selectedNode;
        const isoSet = (this.focusMode === 'isolate' && this.selectedNode)
            ? computeFocusSet(this.selectedNode, this.neighbors, this.focusDepth)
            : null;
        const focusNeighbors = focusNode ? this.neighbors.get(focusNode.id) : null;

        // 1. GPU 批量绘制所有边 (6 floats/vertex: x, y, r, g, b, a)
        if (this.edges.length > 0) {
            const edgeData = new Float32Array(this.edges.length * 12);
            const baseR = this.dark ? 0.58 : 0.39;
            const baseG = this.dark ? 0.64 : 0.45;
            const baseB = this.dark ? 0.72 : 0.55;
            let edgeVerts = 0;
            for (let i = 0; i < this.edges.length; i++) {
                const e = this.edges[i];
                const visS = isNodeVisibleWithAnchorExemption({
                    node: e.source,
                    selectedNodeId: this.selectedNode?.id || null,
                    focusMode: this.focusMode,
                    isoSet,
                    hiddenTypes: this.hiddenTypes
                });
                const visT = visS && isNodeVisibleWithAnchorExemption({
                    node: e.target,
                    selectedNodeId: this.selectedNode?.id || null,
                    focusMode: this.focusMode,
                    isoSet,
                    hiddenTypes: this.hiddenTypes
                });
                if (!visS || !visT) continue;
                const isHi = focusNode && (e.source === focusNode || e.target === focusNode);
                const r = isHi ? 0.39 : baseR;
                const g = isHi ? 0.89 : baseG;
                const b = isHi ? 0.72 : baseB;
                const wAlpha = Math.min(0.42, 0.08 + Math.log10((e.weight || 1) + 1) * 0.14);
                const a = isHi ? 0.78 : (!isoSet && focusNode ? 0.04 : wAlpha);
                const off = edgeVerts * 6;
                edgeData[off] = e.source.x; edgeData[off + 1] = e.source.y;
                edgeData[off + 2] = r; edgeData[off + 3] = g; edgeData[off + 4] = b; edgeData[off + 5] = a;
                edgeData[off + 6] = e.target.x; edgeData[off + 7] = e.target.y;
                edgeData[off + 8] = r; edgeData[off + 9] = g; edgeData[off + 10] = b; edgeData[off + 11] = a;
                edgeVerts += 2;
            }
            if (edgeVerts > 0) {
                gl.useProgram(this.edgeProg);
                gl.uniform2f(gl.getUniformLocation(this.edgeProg, 'u_res'), w, h);
                gl.uniform3f(gl.getUniformLocation(this.edgeProg, 'u_trans'), this.transform.x, this.transform.y, this.transform.scale);
                gl.bindBuffer(gl.ARRAY_BUFFER, this.edgeBuffer);
                gl.bufferData(gl.ARRAY_BUFFER, edgeData.subarray(0, edgeVerts * 6), gl.DYNAMIC_DRAW);
                const aPos = gl.getAttribLocation(this.edgeProg, 'a_pos');
                const aCol = gl.getAttribLocation(this.edgeProg, 'a_color');
                gl.enableVertexAttribArray(aPos);
                gl.enableVertexAttribArray(aCol);
                gl.vertexAttribPointer(aPos, 2, gl.FLOAT, false, 24, 0);
                gl.vertexAttribPointer(aCol, 4, gl.FLOAT, false, 24, 8);
                gl.drawArrays(gl.LINES, 0, edgeVerts);
            }
        }

        // 2. GPU 批量绘制所有发光节点 (7 floats/vertex: x, y, size, r, g, b, a)
        if (this.nodes.length > 0) {
            const nodeData = new Float32Array(this.nodes.length * 7);
            const scaleFactor = Math.min(1.6, Math.max(0.32, Math.pow(this.transform.scale, 0.65)));
            let nodeCount = 0;
            for (let i = 0; i < this.nodes.length; i++) {
                const n = this.nodes[i];
                if (!isNodeVisibleWithAnchorExemption({
                    node: n,
                    selectedNodeId: this.selectedNode?.id || null,
                    focusMode: this.focusMode,
                    isoSet,
                    hiddenTypes: this.hiddenTypes
                })) continue;
                const isFocus = focusNode === n;
                const isNeighbor = focusNeighbors && focusNeighbors.has(n.id);
                const alpha = !isoSet && focusNode && !isFocus && !isNeighbor ? 0.14 : 1.0;
                const size = (n.radius * 2.1) * scaleFactor + (isFocus ? 6 : 0);
                const off = nodeCount * 7;
                nodeData[off] = n.x;
                nodeData[off + 1] = n.y;
                nodeData[off + 2] = size;
                nodeData[off + 3] = n._rgb[0];
                nodeData[off + 4] = n._rgb[1];
                nodeData[off + 5] = n._rgb[2];
                nodeData[off + 6] = alpha;
                nodeCount++;
            }
            if (nodeCount > 0) {
                gl.useProgram(this.nodeProg);
                gl.uniform2f(gl.getUniformLocation(this.nodeProg, 'u_res'), w, h);
                gl.uniform3f(gl.getUniformLocation(this.nodeProg, 'u_trans'), this.transform.x, this.transform.y, this.transform.scale);
                gl.uniform1f(gl.getUniformLocation(this.nodeProg, 'u_dpr'), dpr);
                gl.bindBuffer(gl.ARRAY_BUFFER, this.nodeBuffer);
                gl.bufferData(gl.ARRAY_BUFFER, nodeData.subarray(0, nodeCount * 7), gl.DYNAMIC_DRAW);
                const aPos = gl.getAttribLocation(this.nodeProg, 'a_pos');
                const aSize = gl.getAttribLocation(this.nodeProg, 'a_size');
                const aCol = gl.getAttribLocation(this.nodeProg, 'a_color');
                gl.enableVertexAttribArray(aPos);
                gl.enableVertexAttribArray(aSize);
                gl.enableVertexAttribArray(aCol);
                gl.vertexAttribPointer(aPos, 2, gl.FLOAT, false, 28, 0);
                gl.vertexAttribPointer(aSize, 1, gl.FLOAT, false, 28, 8);
                gl.vertexAttribPointer(aCol, 4, gl.FLOAT, false, 28, 12);
                gl.drawArrays(gl.POINTS, 0, nodeCount);
            }
        }

        // 3. 2D 透明叠加层仅绘制缩放/悬停/选中/高权重核心文字标签（屏幕空间防重叠剔除）
        const lctx = this.labelCtx;
        lctx.clearRect(0, 0, w, h);
        const scale = this.transform.scale;
        const fontSize = Math.max(10, Math.min(13, 11 / Math.sqrt(Math.max(0.35, scale))));
        lctx.font = `${fontSize}px -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif`;
        lctx.textAlign = 'center';
        lctx.textBaseline = 'top';
        lctx.fillStyle = this.dark ? '#e2e8f0' : '#1e293b';

        const labelCandidates = [];
        const nodeScreenRadiusScale = Math.min(1.4, Math.sqrt(scale));
        const charW = fontSize * 0.92;
        const boxH = fontSize + 6;
        for (let i = 0; i < this.nodes.length; i++) {
            const n = this.nodes[i];
            if (!isNodeVisibleWithAnchorExemption({
                node: n,
                selectedNodeId: this.selectedNode?.id || null,
                focusMode: this.focusMode,
                isoSet,
                hiddenTypes: this.hiddenTypes
            })) continue;
            const isFocus = focusNode === n;
            const isNeighbor = focusNeighbors && focusNeighbors.has(n.id);
            const showLabel = isFocus || (isoSet && n.radius >= 8) || (isNeighbor && (scale >= 0.45 || n.radius >= 10)) || n.radius >= 15 || (scale >= 0.65 && n.radius >= 9) || (scale >= 1.3);
            if (!showLabel) continue;
            const sx = n.x * scale + this.transform.x;
            const sy = n.y * scale + this.transform.y;
            if (sx < -60 || sx > w + 60 || sy < -40 || sy > h + 40) continue;
            const label = n.title.length > 16 ? n.title.slice(0, 15) + '…' : n.title;
            const topY = sy + n.radius * nodeScreenRadiusScale + 4;
            labelCandidates.push({
                label, isFocus, isNeighbor,
                x: sx, y: topY - 2,
                halfW: (label.length * charW) * 0.5 + 6,
                height: boxH,
                topY,
                forceKeep: isFocus,
                prio: (isFocus ? 10000 : 0) + (isNeighbor ? 1000 : 0) + n.radius
            });
        }
        const acceptedLabels = cullOverlappingLabels(labelCandidates, 140);
        for (let i = 0; i < acceptedLabels.length; i++) {
            const item = acceptedLabels[i];
            lctx.globalAlpha = (!isoSet && focusNode && !item.isFocus && !item.isNeighbor) ? 0.15 : (item.isFocus ? 1 : 0.9);
            lctx.fillText(item.label, item.x, item.topY);
        }
        lctx.globalAlpha = 1;
    }

    _bindEvents() {
        const c = this.glCanvas;
        this._onPointerDown = (e) => {
            if (e.button === 1) e.preventDefault();
            const rect = c.getBoundingClientRect();
            const sx = e.clientX - rect.left;
            const sy = e.clientY - rect.top;
            this.pointerDownPos = { x: sx, y: sy };
            this.lastPointerPos = { x: sx, y: sy };
            this.panButton = e.button;
            if (e.button === 1) {
                // 鼠标滚轮按下：无论是否命中节点均平移画布
                this.panning = true;
                c.style.cursor = 'grabbing';
            } else {
                const hit = this._findNodeAt(sx, sy);
                if (hit) {
                    this.draggingNode = hit;
                    this.dragStarted = false;
                } else {
                    this.panning = true;
                    c.style.cursor = 'grabbing';
                }
            }
            c.setPointerCapture?.(e.pointerId);
        };

        this._onPointerMove = (e) => {
            const rect = c.getBoundingClientRect();
            const sx = e.clientX - rect.left;
            const sy = e.clientY - rect.top;
            if (this.draggingNode) {
                if (!this.dragStarted && this.pointerDownPos && Math.hypot(sx - this.pointerDownPos.x, sy - this.pointerDownPos.y) >= 4) {
                    this.dragStarted = true;
                    this.draggingNode.pinned = true;
                    if (this.worker) {
                        this.worker.postMessage({ type: 'pin', index: this.draggingNode._idx, pinned: true, x: this.draggingNode.x, y: this.draggingNode.y });
                        this.worker.postMessage({ type: 'reheat', alpha: 0.22 });
                    }
                }
                if (this.dragStarted) {
                    const wPos = this._screenToWorld(sx, sy);
                    this.draggingNode.x = wPos.x;
                    this.draggingNode.y = wPos.y;
                    if (this.worker) {
                        this.worker.postMessage({ type: 'pin', index: this.draggingNode._idx, pinned: true, x: wPos.x, y: wPos.y });
                    }
                    this.draw();
                }
                return;
            }
            if (this.panning && this.lastPointerPos) {
                this.userInteracted = true;
                this.transform.x += sx - this.lastPointerPos.x;
                this.transform.y += sy - this.lastPointerPos.y;
                this.lastPointerPos = { x: sx, y: sy };
                this.draw();
                return;
            }
            const hit = this._findNodeAt(sx, sy);
            if (hit !== this.hoveredNode) {
                this.hoveredNode = hit;
                c.style.cursor = hit ? 'pointer' : 'grab';
                if (this.onHoverNode) this.onHoverNode(hit);
                this.draw();
            }
        };

        this._onPointerUp = (e) => {
            const rect = c.getBoundingClientRect();
            const sx = e.clientX - rect.left;
            const sy = e.clientY - rect.top;
            const moved = this.pointerDownPos ? Math.hypot(sx - this.pointerDownPos.x, sy - this.pointerDownPos.y) : 0;
            if (this.draggingNode) {
                if (this.dragStarted) {
                    this.draggingNode.pinned = false;
                    if (this.worker) {
                        this.worker.postMessage({ type: 'pin', index: this.draggingNode._idx, pinned: false });
                    }
                }
                if (moved < 5) {
                    this.selectedNode = this.draggingNode;
                    if (this.onSelectNode) this.onSelectNode(this.draggingNode);
                    this.draw();
                }
                this.draggingNode = null;
                this.dragStarted = false;
            } else if (this.panning && moved < 5 && this.panButton !== 1) {
                this.selectedNode = null;
                if (this.onSelectNode) this.onSelectNode(null);
                this.draw();
            }
            this.panning = false;
            this.panButton = 0;
            this.pointerDownPos = null;
            this.lastPointerPos = null;
            c.style.cursor = this.hoveredNode ? 'pointer' : 'grab';
        };

        this._onDblClick = (e) => {
            const rect = c.getBoundingClientRect();
            const hit = this._findNodeAt(e.clientX - rect.left, e.clientY - rect.top);
            if (hit && this.onActivateNode) this.onActivateNode(hit);
        };

        this._onWheel = (e) => {
            e.preventDefault();
            this.userInteracted = true;
            this.userInteracted = true;
            const rect = c.getBoundingClientRect();
            const sx = e.clientX - rect.left;
            const sy = e.clientY - rect.top;
            const factor = e.deltaY < 0 ? 1.12 : 0.89;
            const nextScale = Math.min(4.5, Math.max(0.015, this.transform.scale * factor));
            const ratio = nextScale / this.transform.scale;
            this.transform.x = sx - (sx - this.transform.x) * ratio;
            this.transform.y = sy - (sy - this.transform.y) * ratio;
            this.transform.scale = nextScale;
            this.draw();
        };

        this._onMouseDown = (e) => {
            if (e.button === 1) e.preventDefault();
        };
        this._onAuxClick = (e) => {
            if (e.button === 1) e.preventDefault();
        };

        c.addEventListener('pointerdown', this._onPointerDown);
        c.addEventListener('pointermove', this._onPointerMove);
        c.addEventListener('pointerup', this._onPointerUp);
        c.addEventListener('mousedown', this._onMouseDown);
        c.addEventListener('auxclick', this._onAuxClick);
        c.addEventListener('dblclick', this._onDblClick);
        c.addEventListener('wheel', this._onWheel, { passive: false });
    }

    destroy() {
        this.destroyed = true;
        if (this.rafId) cancelAnimationFrame(this.rafId);
        this.worker?.terminate();
        this._resizeObserver?.disconnect();
        const c = this.glCanvas;
        c.removeEventListener('pointerdown', this._onPointerDown);
        c.removeEventListener('pointermove', this._onPointerMove);
        c.removeEventListener('pointerup', this._onPointerUp);
        c.removeEventListener('mousedown', this._onMouseDown);
        c.removeEventListener('auxclick', this._onAuxClick);
        c.removeEventListener('dblclick', this._onDblClick);
        c.removeEventListener('wheel', this._onWheel);
        this.glCanvas.remove();
        this.labelCanvas.remove();
    }
}

export function createGraphRenderer(containerEl, options = {}) {
    const preferred = options.engine || 'auto';
    if (preferred !== 'canvas2d') {
        try {
            const renderer = new WebGLGraphRenderer(containerEl, options);
            return { renderer, engineName: 'webgl' };
        } catch {
            // Fallback to Canvas 2D when WebGL is unavailable
        }
    }
    const canvas2d = document.createElement('canvas');
    canvas2d.style.cssText = 'display:block;width:100%;height:100%;touch-action:none;';
    containerEl.appendChild(canvas2d);
    const renderer = new Canvas2DGraphRenderer(canvas2d, options);
    const origDestroy = renderer.destroy.bind(renderer);
    renderer.destroy = () => {
        origDestroy();
        canvas2d.remove();
    };
    return { renderer, engineName: 'canvas2d' };
}
