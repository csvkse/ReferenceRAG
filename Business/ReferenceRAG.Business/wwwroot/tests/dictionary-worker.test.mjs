import test from 'node:test';
import assert from 'node:assert/strict';

import { AcMatcher } from '../app/services/reader/matching/AcMatcher.js';
import { WorkerMatcherClient } from '../app/services/reader/matching/WorkerMatcherClient.js';

/** 进程内 Worker 替身：同步调用主逻辑，但通过事件循环投递消息，验证异步协议。 */
function makeFakeWorker(patterns) {
    let handlers = { message: null, error: null };
    const worker = {
        onmessage: null,
        onerror: null,
        postMessage(msg) {
            setTimeout(() => {
                if (msg.type !== 'build') return;
                const matcher = new AcMatcher(msg.patterns || [], { caseFold: msg.caseFold === true });
                const payload = matcher.toTransferable();
                worker.onmessage?.({ data: { type: 'built', requestId: msg.requestId, payload } });
            }, 0);
        },
        terminate() { worker.terminated = true; }
    };
    return worker;
}

test('G-DICT-WORKER-CLIENT: builds via worker and returns usable matcher', async () => {
    const created = [];
    const client = new WorkerMatcherClient({
        spawn: () => { const w = makeFakeWorker(); created.push(w); return w; }
    });
    const { matcher, viaWorker } = await client.build(['机器', '知识库', 'machine learning']);
    assert.equal(viaWorker, true);
    assert.equal(matcher.id, 'aho-corasick');
    assert.deepEqual(matcher.matchAll('知识库 machine learning').map(m => m.keyword), ['知识库', 'machine learning']);
    client.terminate();
    assert.equal(created[0].terminated, true);
});

test('G-DICT-WORKER-CLIENT: falls back to same-thread build when worker cannot spawn', async () => {
    const client = new WorkerMatcherClient({ spawn: () => null });
    const { matcher, viaWorker } = await client.build(['知识库']);
    assert.equal(viaWorker, false);
    assert.equal(matcher.matchAll('知识库').length, 1);
});

test('G-DICT-WORKER-CLIENT: worker failure degrades to local build', async () => {
    const client = new WorkerMatcherClient({
        spawn: () => ({
            postMessage: () => { setTimeout(() => { this?.onerror?.({ message: '' }) || (() => {})(); }, 0); },
            onmessage: null,
            onerror: null,
            terminate() {}
        }),
        timeoutMs: 50
    });
    // 直接让 request 超时/报错路径走到 fallback
    const worker = { onmessage: null, onerror: null, postMessage() { setTimeout(() => worker.onerror?.({ message: 'boom' }), 0); }, terminate() {} };
    const client2 = new WorkerMatcherClient({ spawn: () => worker, timeoutMs: 50 });
    const { matcher, viaWorker } = await client2.build(['知识库']);
    assert.equal(viaWorker, false);
    assert.equal(matcher.matchAll('知识库').length, 1);
    assert.match(client2.lastError || '', /boom|timeout|unavailable/);
});

test('G-DICT-WORKER-CLIENT: newer build supersedes stale worker result', async () => {
    let slow = true;
    const client = new WorkerMatcherClient({
        spawn: () => ({
            onmessage: null,
            onerror: null,
            postMessage(msg) {
                const delay = slow ? 40 : 0;
                slow = false;
                setTimeout(() => {
                    const matcher = new AcMatcher(msg.patterns || []);
                    this.onmessage?.({ data: { type: 'built', requestId: msg.requestId, payload: matcher.toTransferable() } });
                }, delay);
            },
            terminate() {}
        })
    });
    const first = client.build(['旧词']);
    const second = client.build(['新词']);
    const [a, b] = await Promise.all([first, second]);
    // 后发起的请求优先：第一份结果被判定为过期，回退本地构建
    assert.equal(b.viaWorker, true);
    assert.equal(a.viaWorker, false);
    assert.ok(b.matcher.matchAll('新词').length === 1);
});
