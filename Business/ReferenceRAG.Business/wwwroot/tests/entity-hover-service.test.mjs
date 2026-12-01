import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { EntityHoverService, HoverState } from '../app/services/reader/EntityHoverService.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));

const resolveMeta = (type) => ({ label: type.toUpperCase(), tagType: 'success' });

test('EntityHoverService: pre-seeded graph entities and local NER entities skip network fetch', async () => {
    const svc = new EntityHoverService({ maxEntries: 10 });
    const seeded = svc.seedFromDocumentEntities([
        {
            name: '大山',
            type: 'LOCATION',
            nodeId: 'location:大山',
            kbId: 'kb1',
            docCount: 5,
            chapterCount: 12,
            relatedEntities: [{ name: '大理', type: 'location' }]
        },
        {
            name: '无名客栈',
            type: 'TERM',
            nodeId: null,
            kbId: null,
            docCount: 0,
            chapterCount: 0
        }
    ], 'kb1', resolveMeta);

    assert.equal(seeded['大山'].docCount, 5);
    assert.equal(seeded['大山'].chapterCount, 12);
    assert.equal(seeded['大山'].relatedEntities[0].name, '大理');
    assert.equal(seeded['无名客栈'].hasGraphNode, false);

    let fetchCount = 0;
    const states = [];
    await svc.requestHoverSummary({ name: '大山', nodeId: 'location:大山', kbId: 'kb1', hasGraphNode: true }, {
        computeWindowStats: () => ({ windowHits: 3, firstWindowLine: 10 }),
        resolveMeta,
        fetchSummary: async () => { fetchCount++; return {}; },
        onStateChange: (n, entry) => states.push({ n, entry })
    });

    await svc.requestHoverSummary({ name: '无名客栈', nodeId: null, hasGraphNode: false }, {
        computeWindowStats: () => ({ windowHits: 2, firstWindowLine: 20 }),
        resolveMeta,
        fetchSummary: async () => { fetchCount++; return {}; },
        onStateChange: (n, entry) => states.push({ n, entry })
    });

    assert.equal(fetchCount, 0);
    assert.equal(states[0].entry.windowHits, 3);
    assert.equal(states[0].entry.docCount, 5);
    assert.equal(states[1].entry.hasGraphNode, false);
});

test('EntityHoverService: rapid hover switch aborts stale request and guards out-of-order response', async () => {
    const svc = new EntityHoverService({ maxEntries: 10 });
    const calls = [];
    let resolveA;
    let resolveB;

    const pA = svc.requestHoverSummary({ name: '实体A', nodeId: 'nA', kbId: 'kb1', hasGraphNode: true }, {
        computeWindowStats: () => ({ windowHits: 1, firstWindowLine: 1 }),
        resolveMeta,
        fetchSummary: ({ name, signal }) => new Promise((resolve) => {
            calls.push({ name, signal });
            resolveA = resolve;
        }),
        onStateChange: () => {}
    });

    const pB = svc.requestHoverSummary({ name: '实体B', nodeId: 'nB', kbId: 'kb1', hasGraphNode: true }, {
        computeWindowStats: () => ({ windowHits: 2, firstWindowLine: 2 }),
        resolveMeta,
        fetchSummary: ({ name, signal }) => new Promise((resolve) => {
            calls.push({ name, signal });
            resolveB = resolve;
        }),
        onStateChange: () => {}
    });

    assert.equal(calls.length, 2);
    assert.equal(calls[0].signal.aborted, true, 'Switching to B must abort A');
    assert.equal(calls[1].signal.aborted, false);

    // 模拟 B 先返回，A 晚到（乱序）
    resolveB({ data: { found: true, nodeId: 'nB', kbId: 'kb1', docCount: 4, chapterCount: 8, relatedEntities: [] } });
    resolveA({ data: { found: true, nodeId: 'nA', kbId: 'kb1', docCount: 99, chapterCount: 99, relatedEntities: [] } });

    const [resA, resB] = await Promise.all([pA, pB]);
    assert.equal(resA, null, 'Aborted/stale A must be discarded');
    assert.equal(resB.docCount, 4);
    assert.equal(svc.getCached('实体A'), null, 'Aborted request must not pollute LRU cache');
    assert.equal(svc.getCached('实体B')?.docCount, 4);
    assert.equal(svc.state, HoverState.READY);
});

test('EntityHoverService: LRU cache evicts oldest entry beyond maxEntries', () => {
    const svc = new EntityHoverService({ maxEntries: 2 });
    svc.setCached('A', { loaded: true, docCount: 1 });
    svc.setCached('B', { loaded: true, docCount: 2 });
    // 访问 A 刷新其热度
    svc.getCached('A');
    svc.setCached('C', { loaded: true, docCount: 3 });

    assert.equal(svc.getCached('B'), null, 'Least recently used B should be evicted');
    assert.equal(svc.getCached('A')?.docCount, 1);
    assert.equal(svc.getCached('C')?.docCount, 3);
});

test('Reader.js: ensureEntityHoverDetails binds computeEntityWindowStats without undefined shorthand', () => {
    const readerSrc = fs.readFileSync(path.resolve(__dirname, '../app/views/Reader.js'), 'utf8');
    assert.match(readerSrc, /computeWindowStats:\s*computeEntityWindowStats/);
    assert.doesNotMatch(readerSrc, /requestHoverSummary\([^)]*\{\s*computeWindowStats\s*,/);
});
