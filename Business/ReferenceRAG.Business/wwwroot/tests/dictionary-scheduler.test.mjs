import test from 'node:test';
import assert from 'node:assert/strict';

import { HighlightScheduler, DomMutationWatcher } from '../app/services/reader/matching/HighlightScheduler.js';

function fakeEnv() {
    const queue = [];
    return {
        queue,
        innerHeight: 800,
        setTimeout: (fn) => { queue.push(fn); return queue.length; },
        clearTimeout: () => {},
        performance: { now: () => 0 }
    };
}

function drain(env, rounds = 200) {
    for (let i = 0; i < rounds && env.queue.length > 0; i++) {
        const fn = env.queue.shift();
        fn();
    }
}

test('G-DICT-SCHED: viewport-near blocks are processed before far blocks', () => {
    const blocks = [
        { text: 'far-1', anchor: { getBoundingClientRect: () => ({ top: 3000, bottom: 3040 }) } },
        { text: 'near-1', anchor: { getBoundingClientRect: () => ({ top: 100, bottom: 140 }) } },
        { text: 'far-2', anchor: { getBoundingClientRect: () => ({ top: 5000, bottom: 5040 }) } },
        { text: 'near-2', anchor: { getBoundingClientRect: () => ({ top: 500, bottom: 540 }) } }
    ];
    const order = HighlightScheduler.prioritize(blocks, { innerHeight: 800 });
    assert.deepEqual(order.map(b => b.text), ['near-1', 'near-2', 'far-1', 'far-2']);
});

test('G-DICT-SCHED: blocks without measurable anchors keep document order', () => {
    const blocks = [{ text: 'a' }, { text: 'b' }, { text: 'c' }];
    assert.deepEqual(HighlightScheduler.prioritize(blocks, { innerHeight: 800 }).map(b => b.text), ['a', 'b', 'c']);
});

test('G-DICT-SCHED: run() slices work and completes', async () => {
    const env = fakeEnv();
    const scheduler = new HighlightScheduler({ env, maxBlocksPerSlice: 2, sliceMs: 1000 });
    const blocks = Array.from({ length: 7 }, (_, i) => ({ text: `b${i}` }));
    const seen = [];
    const p = scheduler.run(blocks, b => seen.push(b.text));
    drain(env);
    await p;
    assert.deepEqual(seen, ['b0', 'b1', 'b2', 'b3', 'b4', 'b5', 'b6']);
});

test('G-DICT-SCHED: cancel() stops remaining slices', async () => {
    const env = fakeEnv();
    const scheduler = new HighlightScheduler({ env, maxBlocksPerSlice: 1, sliceMs: 1000 });
    const blocks = Array.from({ length: 10 }, (_, i) => ({ text: `b${i}` }));
    const seen = [];
    scheduler.run(blocks, b => seen.push(b.text));
    env.queue.shift()(); // 处理第一片
    scheduler.cancel();
    drain(env);
    assert.ok(seen.length <= 2, `expected early stop, got ${seen.length}`);
});

test('G-DICT-SCHED: requestIdleCallback is preferred when available', () => {
    const calls = [];
    const env = {
        requestIdleCallback: (fn) => { calls.push('idle'); return 1; },
        cancelIdleCallback: () => calls.push('cancel-idle'),
        setTimeout: () => { calls.push('timeout'); return 2; },
        innerHeight: 800
    };
    const scheduler = new HighlightScheduler({ env });
    scheduler.scheduleNext(() => {});
    assert.deepEqual(calls, ['idle']);
    scheduler.cancel();
    assert.deepEqual(calls, ['idle', 'cancel-idle']);
});

test('G-DICT-MUTATION: observer batches records with debounce and detaches cleanly', () => {
    let observerInstance = null;
    class FakeObserver {
        constructor(cb) { this.cb = cb; observerInstance = this; }
        observe() { this.observed = true; }
        disconnect() { this.disconnected = true; }
        emit(records) { this.cb(records); }
    }
    const timers = [];
    const env = { setTimeout: (fn) => { timers.push(fn); return timers.length; }, clearTimeout: () => {} };
    const batches = [];
    const watcher = new DomMutationWatcher({ MutationObserverCtor: FakeObserver, onChange: r => batches.push(r), env });
    assert.equal(watcher.attach({}), true);
    observerInstance.emit([1]);
    observerInstance.emit([2, 3]);
    assert.equal(batches.length, 0, 'debounce must hold until timer fires');
    timers[0]();
    assert.equal(batches.length, 1);
    assert.deepEqual(batches[0], [1, 2, 3]);

    watcher.detach();
    assert.equal(observerInstance.disconnected, true);
});

test('G-DICT-MUTATION: unsupported observer degrades to no-op', () => {
    const watcher = new DomMutationWatcher({ MutationObserverCtor: null, onChange: () => { throw new Error('should not run'); } });
    assert.equal(watcher.isSupported(), false);
    assert.equal(watcher.attach({}), false);
    watcher.detach();
});
