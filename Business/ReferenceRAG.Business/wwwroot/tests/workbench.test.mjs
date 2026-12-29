import test from 'node:test';
import assert from 'node:assert/strict';
import { createReader, createPoller, invalidateSession } from '../app/services/workbenchRequests.js';
import { tools, resolveTool } from '../app/navigation/registry.js';

test('named route accepts only registered tools', () => {
    assert.equal(tools.length, 4);
    for (const tool of tools) assert.equal(resolveTool(tool.id), tool);
    assert.equal(resolveTool('__proto__'), undefined);
});

test('shared read survives other consumer switching scope, stale IPC result dropped', async () => {
    const a = createReader(), b = createReader();
    const old = Promise.withResolvers();
    let calls = 0;
    const load = () => { calls++; return old.promise; };
    const first = a.read('tree', 'A', load);
    const other = b.read('tree', 'A', load);
    assert.equal(await b.read('tree', 'B', async () => 'B'), 'B');
    old.resolve('A');
    assert.equal(await first, 'A');
    await assert.rejects(other, { name: 'AbortError' });
    assert.equal(calls, 1);
    const late = a.read('tree', 'A', load);
    invalidateSession();
    await assert.rejects(late, { name: 'AbortError' });
});

test('slow polling never overlaps and terminal state stops timers', async () => {
    const slow = Promise.withResolvers();
    let calls = 0;
    const jobs = new Map();
    const poll = createPoller(() => { calls++; return slow.promise; },
        (fn, ms) => { jobs.set(fn, ms); return fn; }, fn => jobs.delete(fn));
    const seen = [];
    const off = poll.subscribe('1', v => seen.push(v.status));
    poll.refresh('1');
    assert.equal(calls, 1);
    assert.equal(jobs.size, 0);
    slow.resolve({ status: 'Completed' });
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(seen, ['Completed']);
    assert.equal(jobs.size, 0);
    off();
});

test('filter bursts are bounded and closing cancels pending reads', async t => {
    const { debounceFilter } = await import('../app/services/workbenchRequests.js');
    t.mock.timers.enable({ apis: ['setTimeout'] });
    let count = 0;
    const filter = debounceFilter(() => count++);
    for (let i = 0; i < 5; i++) {
        filter.queue();
        t.mock.timers.tick(200);
    }
    assert.equal(count, 1);
    filter.queue();
    filter.flush();
    filter.queue();
    filter.cancel();
    t.mock.timers.tick(1200);
    assert.equal(count, 2);
});

test('100 late replies cannot overwrite last scope or clear its busy slot', async () => {
    const reader = createReader();
    const deferred = Array.from({length: 101}, () => Promise.withResolvers());
    const updates = [];
    const tasks = [];
    for (const [i, req] of deferred.entries()) {
        tasks.push(reader.read('tree', String(i), () => req.promise)
            .then(x => updates.push(x), e => assert.equal(e.name, 'AbortError')));
        await Promise.resolve();
    }
    for (let i = 100; i >= 0; i--) deferred[i].resolve(i);
    await Promise.all(tasks);
    assert.deepEqual(updates, [100]);
});

test('poll failures pause, refresh recovers and last owner releases the timer', async () => {
    let next, count = 0;
    const poll = createPoller(async () => {
        if (++count <= 3) throw Error('offline');
        return { run: { status: 'Running' } };
    }, fn => { next = fn; return fn; }, () => { next = undefined; });
    const updates = [];
    const off = poll.subscribe('slow', (row, error) => updates.push(error?.message ?? row.status));
    const other = poll.subscribe('slow', () => {});
    await new Promise(resolve => setImmediate(resolve));
    await next();
    await next();
    assert.equal(next, undefined);
    await poll.refresh('slow');
    assert.deepEqual(updates, ['offline', 'Running']);
    off();
    assert.equal(typeof next, 'function');
    other();
    assert.equal(next, undefined);
});

test('analysis concurrency stays bounded, cancelled queued work never starts', async () => {
    const { createLimiter } = await import('../app/services/workbenchRequests.js');
    const enqueue = createLimiter(2);
    const gate = Promise.withResolvers();
    const pending = new AbortController();
    let started = 0;
    const load = () => { started++; return gate.promise; };
    const jobs = [enqueue(new AbortController().signal, load), enqueue(new AbortController().signal, load)];
    const cancelled = enqueue(pending.signal, load);
    pending.abort();
    await Promise.resolve();
    assert.equal(started, 2);
    gate.resolve();
    await Promise.all(jobs);
    await assert.rejects(cancelled, {name: 'AbortError'});
    assert.equal(started, 2);
});

test('100 late replies cannot replace the current view', async () => {
    const reader = createReader();
    const pending = [];
    const results = [];
    for (let n=0; n<101; n++) {
        const deferred = Promise.withResolvers();
        pending.push(deferred);
        results.push(reader.read('results', String(n), () => deferred.promise)
            .catch(e => e.name));
        await Promise.resolve();
    }
    for (let n=100; n>=0; n--) pending[n].resolve(n);
    assert.deepEqual(await Promise.all(results), [...Array(100).fill('AbortError'),100]);
});
test('50 short subscriptions release pending transports', async () => {
    let aborted = 0;
    const poll = createPoller(async (id, signal) => new Promise(resolve => {
        signal.addEventListener('abort', () => { aborted++; resolve({status:'Running'}); });
    }));
    for (let n=0; n<50; n++) poll.subscribe('same', () => assert.fail('late result'))();
    await Promise.resolve();
    assert.equal(aborted, 50);
});
