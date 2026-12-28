import { test } from 'node:test';
import assert from 'node:assert/strict';
import { registerHooks } from 'node:module';
import { compile, reactive, nextTick } from 'vue';
import { knowledgeBaseResponse } from '../app/views/lexical-search-template.js';

registerHooks({ resolve(id, ctx, next) {
    return next(id.startsWith('/app/') ? new URL('..' + id, import.meta.url).href : id, ctx);
} });
const { default: waterfall } = await import('../app/components/TimingWaterfall.js');

test('timing history compares slow searches without retaining query or attributes', async () => {
    let saved = '';
    globalThis.localStorage = {
        getItem: () => saved, setItem: (_, value) => { saved = value; }, removeItem: () => { saved = ''; }
    };
    assert.equal(typeof compile(waterfall.template, { decodeEntities: text => text }), 'function');
    const props = reactive({ chain: { TraceId: 'first', TotalMs: 1234,
        Spans: [{ Id: 's1', Name: 'kb.lexical.hop', SelfMs: 32, Detail: 'private text',
            Attributes: { hop: '2', kbId: 'private id' } }] } });
    const model = waterfall.setup(props);
    assert.match(model.rows.value[0].title, /hop=2/);
    assert(!saved.includes('private'));
    props.chain = { traceId: 'next', totalMs: 46, spans: [{ name: 'fusion.rrf', selfMs: 8 }] };
    await nextTick();
    model.baseline.value = 'first';
    assert.equal(model.previous.value.ms, 1234);
    model.slowOnly.value = true;
    assert.deepEqual(model.comparisons.value.map(x => x.id), ['first']);
    model.clearHistory();
    assert.equal(saved, '');
    assert.equal(model.previous.value, undefined);
});

test('hit score provenance survives response projection', () => {
    const hit = { chunkId: 'a', scoreTrace: { Hop: 2, RrfRank: 1 } };
    assert.deepEqual(knowledgeBaseResponse({ hits: [hit] }, 'Hybrid').chunks[0].scoreTrace, hit.scoreTrace);
});
