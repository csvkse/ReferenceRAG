/**
 * graph-layout.worker.js: 后台 Web Worker Barnes-Hut + PBD 物理引擎
 * 在独立线程完成收敛计算，避免阻塞主线程 60fps 渲染与加载跳动。
 */
import { stepGraphPhysics, PHYSICS_DEFAULTS } from './graph-physics-core.js';

let nodes = [];
let edges = [];
let edgeWeights = [];
const simState = { alpha: 1.0 };
let timer = 0;

function emitPositions(active) {
    const coords = new Float32Array(nodes.length * 2);
    for (let i = 0; i < nodes.length; i++) {
        coords[i * 2] = nodes[i].x;
        coords[i * 2 + 1] = nodes[i].y;
    }
    self.postMessage({ type: 'positions', coords, active }, [coords.buffer]);
}

function runLoop() {
    if (timer) return;
    const tick = () => {
        timer = 0;
        const active = stepGraphPhysics(nodes, edges, edgeWeights, simState);
        emitPositions(active);
        if (active) {
            timer = setTimeout(tick, 16);
        }
    };
    timer = setTimeout(tick, 0);
}

self.onmessage = (e) => {
    const msg = e.data;
    if (!msg) return;
    if (msg.type === 'init') {
        if (timer) {
            clearTimeout(timer);
            timer = 0;
        }
        const rawNodes = msg.nodes || [];
        nodes = rawNodes.map(n => {
            const deg = Math.max(0, Number(n.degree || 0));
            return {
                x: n.x,
                y: n.y,
                vx: 0,
                vy: 0,
                pinned: false,
                degree: deg,
                radius: Math.max(3.5, Number(n.radius || 5)),
                mass: 1 + Math.log2(deg + 1) * 0.55
            };
        });
        edges = msg.edges || new Int32Array(0);
        edgeWeights = msg.edgeWeights || new Float32Array(0);
        simState.alpha = 1.0;

        // 后台无感预热至完全收敛（Zero-Jump Initial Render），消除加载期跳动
        const maxWarmup = nodes.length > 3000 ? 110 : 240;
        let active = true;
        for (let w = 0; w < maxWarmup; w++) {
            active = stepGraphPhysics(nodes, edges, edgeWeights, simState);
            if (!active) break;
        }
        emitPositions(active);
        if (active) {
            runLoop();
        }
    } else if (msg.type === 'reheat') {
        simState.alpha = Math.max(simState.alpha, msg.alpha ?? PHYSICS_DEFAULTS.alphaMin * 8);
        runLoop();
    } else if (msg.type === 'pin') {
        const n = nodes[msg.index];
        if (n) {
            n.pinned = Boolean(msg.pinned);
            if (typeof msg.x === 'number') n.x = msg.x;
            if (typeof msg.y === 'number') n.y = msg.y;
        }
    } else if (msg.type === 'stop') {
        if (timer) {
            clearTimeout(timer);
            timer = 0;
        }
    }
};
