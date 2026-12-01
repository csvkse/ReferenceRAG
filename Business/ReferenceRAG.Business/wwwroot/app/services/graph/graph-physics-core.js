/**
 * graph-physics-core.js: 纯数学/物理核心模块（无 DOM / Worker 依赖）
 * 提供：
 * 1. 2D Barnes-Hut 四叉树（O(N log N) 全域平滑斥力，消除网格边界跳变）
 * 2. Hub 度数自适应弹簧引力
 * 3. PBD（Position-Based Dynamics）纯位置碰撞松弛（不改速度 vx/vy，消除对抗震荡）
 * 4. 屏幕空间标签防重叠剔除（cullOverlappingLabels）
 */

export const PHYSICS_DEFAULTS = Object.freeze({
    theta: 0.85,
    repulsion: 3800,
    linkDistance: 130,
    linkStrength: 0.14,
    gravity: 0.015,
    velocityDecay: 0.80,
    alphaDecay: 0.982,
    alphaMin: 0.025,
    pbdIterations: 3,
    pbdStrength: 0.72
});

function createQuadNode(cx, cy, half) {
    return {
        cx,
        cy,
        half,
        mass: 0,
        comX: 0,
        comY: 0,
        body: null,
        nw: null,
        ne: null,
        sw: null,
        se: null
    };
}

function insertIntoQuad(qt, node, depth = 0) {
    const m = node.mass || 1;
    if (qt.mass === 0) {
        qt.body = node;
        qt.mass = m;
        qt.comX = node.x;
        qt.comY = node.y;
        return;
    }

    const totalMass = qt.mass + m;
    qt.comX = (qt.comX * qt.mass + node.x * m) / totalMass;
    qt.comY = (qt.comY * qt.mass + node.y * m) / totalMass;
    qt.mass = totalMass;

    if (depth >= 16) return;

    if (qt.body !== null) {
        const existing = qt.body;
        qt.body = null;
        if (Math.abs(existing.x - node.x) < 1e-4 && Math.abs(existing.y - node.y) < 1e-4) {
            node.x += (Math.random() - 0.5) * 0.5;
            node.y += (Math.random() - 0.5) * 0.5;
        }
        insertChild(qt, existing, depth + 1);
    }
    insertChild(qt, node, depth + 1);
}

function insertChild(qt, node, depth) {
    const h = qt.half * 0.5;
    const west = node.x < qt.cx;
    const north = node.y < qt.cy;
    if (north && west) {
        if (!qt.nw) qt.nw = createQuadNode(qt.cx - h, qt.cy - h, h);
        insertIntoQuad(qt.nw, node, depth);
    } else if (north && !west) {
        if (!qt.ne) qt.ne = createQuadNode(qt.cx + h, qt.cy - h, h);
        insertIntoQuad(qt.ne, node, depth);
    } else if (!north && west) {
        if (!qt.sw) qt.sw = createQuadNode(qt.cx - h, qt.cy + h, h);
        insertIntoQuad(qt.sw, node, depth);
    } else {
        if (!qt.se) qt.se = createQuadNode(qt.cx + h, qt.cy + h, h);
        insertIntoQuad(qt.se, node, depth);
    }
}

function applyBarnesHutRepulsion(qt, target, repAlpha, thetaSq) {
    if (!qt || qt.mass === 0 || qt.body === target) return;

    let dx = target.x - qt.comX;
    let dy = target.y - qt.comY;
    let distSq = dx * dx + dy * dy;

    const width = qt.half * 2;
    if (qt.body !== null || (width * width) < thetaSq * distSq) {
        if (distSq < 1) {
            dx = (Math.random() - 0.5) * 2;
            dy = (Math.random() - 0.5) * 2;
            distSq = 4;
        }
        const force = (repAlpha * qt.mass) / (distSq + 64);
        const invMass = 1 / (target.mass || 1);
        target.vx += dx * force * 0.05 * invMass;
        target.vy += dy * force * 0.05 * invMass;
        return;
    }

    if (qt.nw) applyBarnesHutRepulsion(qt.nw, target, repAlpha, thetaSq);
    if (qt.ne) applyBarnesHutRepulsion(qt.ne, target, repAlpha, thetaSq);
    if (qt.sw) applyBarnesHutRepulsion(qt.sw, target, repAlpha, thetaSq);
    if (qt.se) applyBarnesHutRepulsion(qt.se, target, repAlpha, thetaSq);
}

function runPbdCollision(nodes, iterations, strength) {
    const cellSize = 96;
    const grid = new Map();
    for (let i = 0; i < nodes.length; i++) {
        const n = nodes[i];
        const gx = Math.floor(n.x / cellSize);
        const gy = Math.floor(n.y / cellSize);
        const key = `${gx},${gy}`;
        let bucket = grid.get(key);
        if (!bucket) {
            bucket = [];
            grid.set(key, bucket);
        }
        bucket.push(n);
    }

    for (let pass = 0; pass < iterations; pass++) {
        for (let i = 0; i < nodes.length; i++) {
            const a = nodes[i];
            const rA = a.radius || 5;
            const gx = Math.floor(a.x / cellSize);
            const gy = Math.floor(a.y / cellSize);
            for (let ox = -1; ox <= 1; ox++) {
                for (let oy = -1; oy <= 1; oy++) {
                    const bucket = grid.get(`${gx + ox},${gy + oy}`);
                    if (!bucket) continue;
                    for (let j = 0; j < bucket.length; j++) {
                        const b = bucket[j];
                        if (a === b) continue;
                        const dx = a.x - b.x;
                        const dy = a.y - b.y;
                        const minDist = (rA + (b.radius || 5)) * 1.35 + 8;
                        const distSq = dx * dx + dy * dy;
                        if (distSq >= minDist * minDist) continue;
                        const dist = Math.sqrt(distSq) || 0.1;
                        const overlap = (minDist - dist) * strength * 0.5;
                        const nx = dx / dist;
                        const ny = dy / dist;
                        if (!a.pinned) {
                            a.x += nx * overlap;
                            a.y += ny * overlap;
                        }
                        if (!b.pinned) {
                            b.x -= nx * overlap;
                            b.y -= ny * overlap;
                        }
                    }
                }
            }
        }
    }
}

/**
 * 单步物理求解器（支持 Int32Array edges 或对象数组 edges）
 * @returns {boolean} 是否仍处于活跃布局阶段
 */
export function stepGraphPhysics(nodes, edges, edgeWeights, simState, cfg = PHYSICS_DEFAULTS) {
    if (!nodes || nodes.length === 0 || simState.alpha < cfg.alphaMin) return false;

    const alpha = simState.alpha;

    // 1. 构建 Barnes-Hut 四叉树
    let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
    for (let i = 0; i < nodes.length; i++) {
        const n = nodes[i];
        if (n.x < minX) minX = n.x;
        if (n.x > maxX) maxX = n.x;
        if (n.y < minY) minY = n.y;
        if (n.y > maxY) maxY = n.y;
    }
    const cx = (minX + maxX) * 0.5;
    const cy = (minY + maxY) * 0.5;
    const half = Math.max(64, (maxX - minX) * 0.55, (maxY - minY) * 0.55);
    const root = createQuadNode(cx, cy, half);
    for (let i = 0; i < nodes.length; i++) {
        insertIntoQuad(root, nodes[i]);
    }

    const repAlpha = cfg.repulsion * alpha;
    const thetaSq = cfg.theta * cfg.theta;
    for (let i = 0; i < nodes.length; i++) {
        const n = nodes[i];
        if (!n.pinned) {
            const deg = n.degree || 0;
            // ForceAtlas2 度数加权斥力：Hub 节点推开周围集群，度<=1 的叶节点减弱外部斥力以消除外围散点圆环
            const degScale = deg <= 1 ? 0.45 : (1 + Math.min(3.0, Math.sqrt(deg) * 0.35));
            applyBarnesHutRepulsion(root, n, repAlpha * degScale, thetaSq);
        }
    }

    // 2. ForceAtlas2-LinLog 对数弹簧引力 + 叶节点强吸附（消除中心毛线球与外围孤立环）
    const kLink = cfg.linkStrength * alpha;
    const isFlatEdges = ArrayBuffer.isView(edges) || (edges.length > 0 && typeof edges[0] === 'number');
    const edgeCount = isFlatEdges ? (edges.length >> 1) : edges.length;

    for (let i = 0; i < edgeCount; i++) {
        const src = isFlatEdges ? nodes[edges[i * 2]] : edges[i].source;
        const dst = isFlatEdges ? nodes[edges[i * 2 + 1]] : edges[i].target;
        if (!src || !dst) continue;
        const dx = dst.x - src.x;
        const dy = dst.y - src.y;
        const dist = Math.sqrt(dx * dx + dy * dy) || 1;
        const w = edgeWeights ? (edgeWeights[i] || 1) : (edges[i]?.weight || 1);
        const wFactor = 1 + Math.min(1.4, Math.log10(w + 1) * 0.55);
        const srcDeg = src.degree || 0;
        const dstDeg = dst.degree || 0;
        const maxDeg = Math.max(srcDeg, dstDeg);
        const minDeg = Math.min(srcDeg, dstDeg);
        const targetDist = cfg.linkDistance + Math.sqrt(maxDeg) * 16 + ((src.radius || 5) + (dst.radius || 5)) * 0.8;
        // LinLog 平滑引力：远距时按对数增长而非线性暴涨，允许不同社区自然分离成岛屿
        const rawDiff = dist - targetDist;
        const diff = rawDiff > 0
            ? (Math.log(1 + rawDiff) / Math.log(1 + targetDist + 24)) * (targetDist / dist)
            : (rawDiff / dist);
        const leafTether = minDeg <= 1 ? 1.75 : 1.0;
        const fx = dx * diff * kLink * wFactor * leafTether;
        const fy = dy * diff * kLink * wFactor * leafTether;
        if (!src.pinned) {
            const invM = 1 / (src.mass || 1);
            src.vx += fx * invM;
            src.vy += fy * invM;
        }
        if (!dst.pinned) {
            const invM = 1 / (dst.mass || 1);
            dst.vx -= fx * invM;
            dst.vy -= fy * invM;
        }
    }

    // 3. 弱中心引力 + 速度阻尼积分
    const grav = cfg.gravity * alpha;
    let energy = 0;
    for (let i = 0; i < nodes.length; i++) {
        const n = nodes[i];
        if (n.pinned) {
            n.vx = 0;
            n.vy = 0;
            continue;
        }
        n.vx = (n.vx - n.x * grav) * cfg.velocityDecay;
        n.vy = (n.vy - n.y * grav) * cfg.velocityDecay;
        const vMag = Math.sqrt(n.vx * n.vx + n.vy * n.vy);
        if (vMag > 24) {
            n.vx = (n.vx / vMag) * 24;
            n.vy = (n.vy / vMag) * 24;
        }
        n.x += n.vx;
        n.y += n.vy;
        energy += vMag;
    }

    // 4. 纯 PBD 位置碰撞松弛（不累加速度，彻底杜绝反弹震荡）
    runPbdCollision(nodes, cfg.pbdIterations, cfg.pbdStrength);

    simState.alpha *= cfg.alphaDecay;
    return (energy / nodes.length) > 0.05 || simState.alpha >= cfg.alphaMin;
}

/**
 * 屏幕空间标签防重叠剔除：按优先级降序保留互不重叠的标签包围盒。
 * @param {Array<{x: number, y: number, halfW: number, height: number, prio: number, forceKeep?: boolean}>} candidates
 * @param {number} maxLabels
 */
export function cullOverlappingLabels(candidates, maxLabels = 140) {
    if (!candidates || candidates.length === 0) return [];
    const sorted = [...candidates].sort((a, b) => b.prio - a.prio);
    const placed = [];
    const accepted = [];

    for (let i = 0; i < sorted.length && accepted.length < maxLabels; i++) {
        const c = sorted[i];
        const x1 = c.x - c.halfW;
        const x2 = c.x + c.halfW;
        const y1 = c.y;
        const y2 = c.y + c.height;
        let overlaps = false;
        if (!c.forceKeep) {
            for (let b = 0; b < placed.length; b++) {
                const box = placed[b];
                if (x1 < box[2] && x2 > box[0] && y1 < box[3] && y2 > box[1]) {
                    overlaps = true;
                    break;
                }
            }
        }
        if (overlaps) continue;
        placed.push([x1, y1, x2, y2]);
        accepted.push(c);
    }
    return accepted;
}
