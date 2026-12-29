import { request } from './workbenchSession.js';
import { API_URL } from '/app/config/env.js';

import { createLimiter } from './workbenchRequests.js';

const analyze = createLimiter(2);

export function createWorkbenchApi(reader) {
    function requestJson(slot, url, options = {}) {
        const key = options.method ? Symbol(slot) : url;
        return reader.read(slot, key, signal => {
            const load = async () => (await request(url, { ...options, signal })).json();
            return ['census', 'domain', 'callgraph', 'foreshadow'].includes(slot) ? analyze(signal, load) : load();
        });
    }
    return {
        getMetadataTree(kbId, pathPrefix = '', maxDepth = 3) {
            const p = new URLSearchParams({ kbId, maxDepth: String(maxDepth), maxNodes: '120' });
            if (pathPrefix) p.set('pathPrefix', pathPrefix);
            return requestJson('metadata-tree', `${API_URL}/knowledge-bases/metadata-tree?${p.toString()}`);
        },
        records(kbId, kind) {
            const path = kind === 'notes' ? '/annotations' : '/feedback';
            const query = new URLSearchParams({ kbId, pageSize: '20' });
            return requestJson('records', API_URL + path + '?' + query);
        },
        getPresetTree() {
            return requestJson('preset-tree', `${API_URL}/census-presets/tree`);
        },
        listPresets() {
            return requestJson('presets', `${API_URL}/census-presets`);
        },
        runCensus(kbId, docId, { preset = 'character', terms = '', granularity = 'chapter', binSize = 500, topN = 10 } = {}) {
            const p = new URLSearchParams({ preset, granularity, binSize: String(binSize), topN: String(topN) });
            if (terms) p.set('terms', terms);
            return requestJson('census', `${API_URL}/knowledge-bases/${encodeURIComponent(kbId)}/documents/${encodeURIComponent(docId)}/census?${p.toString()}`);
        },
        analyzeDomain(kbId, docId, profile = 'auto', maxChunks = 300) {
            const p = new URLSearchParams({ profile, maxChunks: String(maxChunks) });
            return requestJson('domain', `${API_URL}/knowledge-bases/${encodeURIComponent(kbId)}/documents/${encodeURIComponent(docId)}/analyze?${p.toString()}`);
        },
        checkForeshadowing(kbId, docId, terms, binSize = 500, saveAsRule = false) {
            return requestJson('foreshadow', `${API_URL}/knowledge-bases/${encodeURIComponent(kbId)}/documents/${encodeURIComponent(docId)}/foreshadow-check`, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ terms, binSize, saveAsRule })
            });
        },
        analyzeCallGraph(kbId, symbol, maxDepth = 2) {
            const p = new URLSearchParams({ symbol, maxDepth: String(maxDepth) });
            return requestJson('callgraph', `${API_URL}/knowledge-bases/${encodeURIComponent(kbId)}/code/callgraph?${p.toString()}`);
        }
    };
}
