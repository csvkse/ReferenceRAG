import assert from 'node:assert/strict';
import { test } from 'node:test';
import { useExplorerPage } from '../app/services/graph/useExplorerPage.js';

test('a superseded page cannot overwrite results or report a stale error', async () => {
    const requests = [];
    const view = useExplorerPage((params, signal) => new Promise((resolve, reject) => {
        requests.push({ params, signal, resolve, reject });
    }));
    const first = view.load({ kbId: 'a' });
    const second = view.load({ kbId: 'b' });
    assert.equal(requests[0].signal.aborted, true);
    requests[1].resolve({ data: { items: [{ nodeId: 'new' }], nextCursor: 'next' } });
    await second;
    requests[0].reject(new Error('stale'));
    await first;
    assert.deepEqual(view.items.value, [{ nodeId: 'new' }]);
    assert.equal(view.error.value, '');

    const next = view.next();
    assert.deepEqual(requests[2].params, { kbId: 'b', cursor: 'next' });
    view.reset();
    requests[2].resolve({ data: { items: [{ nodeId: 'stale' }] } });
    await next;
    assert.deepEqual(view.items.value, []);
});
