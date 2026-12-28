import assert from 'node:assert/strict';

const { RR_API, RR_TOKEN } = process.env;
assert(RR_API && RR_TOKEN, 'Set RR_API (ending in /api) and RR_TOKEN');
async function api(path, body, method = body ? 'POST' : 'GET') {
    const res = await fetch(RR_API + path, {
        method, headers: { Authorization: 'Bearer ' + RR_TOKEN, 'Content-Type': 'application/json' },
        body: JSON.stringify(body)
    });
    if (!res.ok && !(path === '/knowledge-base-search' && res.status === 503))
        throw Error(path + ' HTTP ' + res.status);
    return res.status === 204 ? null : res.json();
}
const { Id } = await api('/bookshelves', { name: 'qa-smoke-trace-' + Date.now() });
assert(Id);
const shelf = '/bookshelves/' + Id;
try {
    const { Book } = await api(shelf + '/books/import', {
        fileName: 'qa-smoke.txt', content: '青云探测器由星海研究所设计。林晓负责光学系统。\n'.repeat(80)
    });
    const chunks = await api(shelf + '/books/' + Book.Id + '/chunk', {});
    assert(chunks.ChunkCount > 0);
    const other = await api(shelf + '/books/import', {
        fileName: 'qa-smoke-second.txt', content: '星海研究所位于杭州，主要研究光学系统。'.repeat(20)
    });
    await api(shelf + '/books/' + other.Book.Id + '/chunk', {});
    await api('/BM25Index/index?kbId=' + Id, {});
    for (let i = 0; i < 30; i++) {
        const summary = await api('/BM25Index/summary?kbId=' + Id);
        if (summary.TotalFiles >= 2) break;
        if (i === 29) throw Error('BM25 index not ready');
        await new Promise(resolve => setTimeout(resolve, 200));
    }
    for (const mode of ['hybrid', 'semantic', 'lexical']) {
        const result = await api('/knowledge-base-search', {
            knowledgeBaseIds: [Id], query: '青云探测器', mode, allowDegrade: mode === 'hybrid'
        });
        const chain = result.timingChain;
        assert(result.traceId && chain);
        assert.equal(result.traceId, chain.traceId ?? chain.TraceId);
        const spans = chain.spans ?? chain.Spans;
        const names = spans.map(s => s.name ?? s.Name);
        console.log(mode, result.outcome ?? 'error', names);
        assert(names.includes('request.kb-search'));
        if (mode === 'semantic' && result.message) {
            assert(spans.some(s => (s.attributes ?? s.Attributes)?.status === 'error'));
            continue;
        }
        assert(result.hits.length);
        const score = result.hits[0].scoreTrace;
        assert((score.rrfRank ?? score.RrfRank) > 0);
        if (mode !== 'semantic') assert(names.includes('kb.lexical.early-exit'));
        if (mode === 'lexical') {
            const second = result.hits.find(hit => hit.documentId === other.Book.Id);
            assert(second, 'second hop should retrieve the document without the query words');
            assert.equal(second.scoreTrace.hop ?? second.scoreTrace.Hop, 2);
            assert(spans.some(s => (s.name ?? s.Name) === 'kb.lexical.hop' && (s.outputCount ?? s.OutputCount) > 0));
        }
        if (mode === 'hybrid' && result.completeness === 'partial') {
            assert(result.warnings?.length && result.executions[0].reasonCode);
        }
    }
} finally {
    await api(shelf, undefined, 'DELETE');
}
