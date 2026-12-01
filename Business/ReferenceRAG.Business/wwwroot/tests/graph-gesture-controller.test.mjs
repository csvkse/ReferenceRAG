import test from 'node:test';
import assert from 'node:assert/strict';
import { GraphGestureController } from '../app/services/graph/GraphGestureController.js';

function createMockCanvas() {
    const listeners = new Map();
    return {
        style: { cursor: 'grab' },
        getBoundingClientRect: () => ({ left: 0, top: 0, width: 800, height: 600 }),
        setPointerCapture: () => {},
        addEventListener: (type, fn) => {
            if (!listeners.has(type)) listeners.set(type, new Set());
            listeners.get(type).add(fn);
        },
        removeEventListener: (type, fn) => {
            listeners.get(type)?.delete(fn);
        },
        emit: (type, event) => {
            for (const fn of listeners.get(type) || []) fn(event);
        },
        listenerCount: (type) => listeners.get(type)?.size || 0
    };
}

test('GraphGestureController: two-finger pinch zooms around midpoint and suppresses accidental tap', () => {
    const canvas = createMockCanvas();
    const transform = { x: 0, y: 0, scale: 1 };
    let selectedCalls = 0;
    let drawCalls = 0;

    const ctrl = new GraphGestureController(canvas, {
        getTransform: () => transform,
        draw: () => { drawCalls++; },
        findNodeAt: () => null,
        onSelectNode: () => { selectedCalls++; }
    });

    canvas.emit('pointerdown', { pointerId: 1, pointerType: 'touch', clientX: 100, clientY: 100, button: 0 });
    canvas.emit('pointerdown', { pointerId: 2, pointerType: 'touch', clientX: 200, clientY: 100, button: 0 });
    assert.equal(ctrl.pinching, true);

    // 双指间距从 100 扩大到 200（中心点保持在 150, 100）
    canvas.emit('pointermove', { pointerId: 1, pointerType: 'touch', clientX: 50, clientY: 100 });
    canvas.emit('pointermove', { pointerId: 2, pointerType: 'touch', clientX: 250, clientY: 100 });

    assert.ok(transform.scale > 1.8, `Expected scale ~2.0, got ${transform.scale}`);
    assert.ok(drawCalls >= 1);

    // 抬起双指后不应误触发空白点击取消选中
    canvas.emit('pointerup', { pointerId: 2, pointerType: 'touch', clientX: 250, clientY: 100 });
    canvas.emit('pointerup', { pointerId: 1, pointerType: 'touch', clientX: 50, clientY: 100 });
    assert.equal(selectedCalls, 0);
    assert.equal(ctrl.pinching, false);
    ctrl.destroy();
});

test('GraphGestureController: touch tap tolerance, extra hit padding, and double-tap activation', () => {
    const canvas = createMockCanvas();
    const transform = { x: 0, y: 0, scale: 1 };
    const node = { id: 'n1', x: 100, y: 100, pinned: false };
    let lastHitExtraPad = -1;
    let selected = null;
    let activated = null;

    const ctrl = new GraphGestureController(canvas, {
        getTransform: () => transform,
        draw: () => {},
        findNodeAt: (_x, _y, extraPad) => {
            lastHitExtraPad = extraPad;
            return node;
        },
        onSelectNode: (n) => { selected = n; },
        onActivateNode: (n) => { activated = n; }
    });

    // 第 1 次轻触（带 8px 抖动，在 touch 12px 容差内）
    canvas.emit('pointerdown', { pointerId: 1, pointerType: 'touch', clientX: 100, clientY: 100, button: 0 });
    assert.equal(lastHitExtraPad, 12);
    canvas.emit('pointerup', { pointerId: 1, pointerType: 'touch', clientX: 108, clientY: 100 });
    assert.equal(selected?.id, 'n1');
    assert.equal(activated, null);

    // 第 2 次快速轻触触发双击激活
    canvas.emit('pointerdown', { pointerId: 2, pointerType: 'touch', clientX: 104, clientY: 102, button: 0 });
    canvas.emit('pointerup', { pointerId: 2, pointerType: 'touch', clientX: 104, clientY: 102 });
    assert.equal(activated?.id, 'n1');
    ctrl.destroy();
});

test('GraphGestureController: pointercancel resets state and destroy removes all listeners', () => {
    const canvas = createMockCanvas();
    const transform = { x: 0, y: 0, scale: 1 };
    const node = { id: 'n1', pinned: true };
    let ended = false;

    const ctrl = new GraphGestureController(canvas, {
        getTransform: () => transform,
        draw: () => {},
        findNodeAt: () => node,
        onEndNodeDrag: (n) => {
            n.pinned = false;
            ended = true;
        }
    });

    canvas.emit('pointerdown', { pointerId: 7, pointerType: 'touch', clientX: 50, clientY: 50, button: 0 });
    canvas.emit('pointercancel', { pointerId: 7, pointerType: 'touch' });

    assert.equal(ended, true);
    assert.equal(node.pinned, false);
    assert.equal(ctrl.activePointers.size, 0);
    assert.equal(ctrl.panning, false);

    ctrl.destroy();
    assert.equal(canvas.listenerCount('pointerdown'), 0);
    assert.equal(canvas.listenerCount('pointercancel'), 0);
    assert.equal(canvas.listenerCount('wheel'), 0);
});
