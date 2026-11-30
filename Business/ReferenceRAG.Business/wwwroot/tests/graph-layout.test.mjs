import test from 'node:test';
import assert from 'node:assert/strict';
import { stepGraphPhysics, cullOverlappingLabels } from '../app/services/graph/graph-physics-core.js';

function createStarAndClusterGraph(count = 200, hubDegree = 80) {
    const nodes = [];
    const goldenAngle = Math.PI * (3 - Math.sqrt(5));
    for (let i = 0; i < count; i++) {
        const deg = i === 0 ? hubDegree : (i <= hubDegree ? 2 : 3);
        const radius = i === 0 ? 22 : (3.5 + (i % 6) * 1.4);
        const angle = i * goldenAngle;
        const spread = 16 * Math.sqrt(i + 1);
        nodes.push({
            id: `n-${i}`,
            x: Math.cos(angle) * spread,
            y: Math.sin(angle) * spread,
            vx: 0,
            vy: 0,
            pinned: false,
            degree: deg,
            radius,
            mass: 1 + Math.log2(deg + 1) * 0.55
        });
    }

    const edges = [];
    for (let i = 1; i <= hubDegree && i < count; i++) {
        edges.push(0, i);
    }
    for (let i = hubDegree + 1; i < count; i++) {
        edges.push(i, ((i * 7) % (i - 1)) + 1);
        if (i + 1 < count) edges.push(i, i + 1);
    }
    return { nodes, edges: new Int32Array(edges) };
}

test('G-GRAPH-1: spring force pulls distant connected nodes closer (prevents hollow-ring sign inversion)', () => {
    const nodes = [
        { x: -300, y: 0, vx: 0, vy: 0, pinned: false, degree: 1, radius: 6, mass: 1 },
        { x: 300, y: 0, vx: 0, vy: 0, pinned: false, degree: 1, radius: 6, mass: 1 }
    ];
    const edges = new Int32Array([0, 1]);
    const simState = { alpha: 1.0 };

    const distBefore = Math.hypot(nodes[1].x - nodes[0].x, nodes[1].y - nodes[0].y);
    stepGraphPhysics(nodes, edges, null, simState);
    const distAfter = Math.hypot(nodes[1].x - nodes[0].x, nodes[1].y - nodes[0].y);

    assert.ok(distAfter < distBefore, `Expected distAfter (${distAfter}) < distBefore (${distBefore})`);
});

test('G-GRAPH-2: 200-node hub graph converges without oscillation within 220 steps', () => {
    const { nodes, edges } = createStarAndClusterGraph(200, 80);
    const simState = { alpha: 1.0 };

    let active = true;
    for (let step = 0; step < 210; step++) {
        active = stepGraphPhysics(nodes, edges, null, simState);
        if (!active) break;
    }

    let maxStepDisp = 0;
    for (let step = 0; step < 10; step++) {
        const prev = nodes.map(n => ({ x: n.x, y: n.y }));
        active = stepGraphPhysics(nodes, edges, null, simState);
        let totalDisp = 0;
        for (let i = 0; i < nodes.length; i++) {
            totalDisp += Math.hypot(nodes[i].x - prev[i].x, nodes[i].y - prev[i].y);
        }
        maxStepDisp = Math.max(maxStepDisp, totalDisp / nodes.length);
        if (!active) break;
    }

    assert.ok(maxStepDisp < 0.5, `Expected avg displacement < 0.5px near settle, got ${maxStepDisp.toFixed(4)}`);
});

test('G-GRAPH-3: PBD collision keeps node overlap ratio below 3% after convergence', () => {
    const { nodes, edges } = createStarAndClusterGraph(200, 80);
    const simState = { alpha: 1.0 };

    for (let step = 0; step < 220; step++) {
        if (!stepGraphPhysics(nodes, edges, null, simState)) break;
    }

    let pairs = 0;
    let overlaps = 0;
    for (let i = 0; i < nodes.length; i++) {
        for (let j = i + 1; j < nodes.length; j++) {
            pairs++;
            const d = Math.hypot(nodes[i].x - nodes[j].x, nodes[i].y - nodes[j].y);
            if (d < nodes[i].radius + nodes[j].radius) {
                overlaps++;
            }
        }
    }
    const overlapRatio = overlaps / Math.max(1, pairs);
    assert.ok(overlapRatio < 0.03, `Expected overlap ratio < 3%, got ${(overlapRatio * 100).toFixed(2)}% (${overlaps}/${pairs})`);
});

test('G-GRAPH-4: screen-space label culling produces zero intersecting bounding boxes', () => {
    const candidates = [];
    for (let i = 0; i < 100; i++) {
        candidates.push({
            id: i,
            x: 200 + (i % 10) * 18,
            y: 200 + Math.floor(i / 10) * 10,
            halfW: 36,
            height: 16,
            prio: 100 - i
        });
    }

    const accepted = cullOverlappingLabels(candidates, 140);
    assert.ok(accepted.length > 0 && accepted.length < 100);

    for (let i = 0; i < accepted.length; i++) {
        for (let j = i + 1; j < accepted.length; j++) {
            const a = accepted[i];
            const b = accepted[j];
            const xOverlap = (a.x - a.halfW) < (b.x + b.halfW) && (a.x + a.halfW) > (b.x - b.halfW);
            const yOverlap = a.y < (b.y + b.height) && (a.y + a.height) > b.y;
            assert.ok(!(xOverlap && yOverlap), `Labels ${a.id} and ${b.id} overlap!`);
        }
    }
});
