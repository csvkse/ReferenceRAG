import { ragFetch as fetch } from '/core/transport/index.js';
import { API_URL } from '/app/config/env.js';

const activeControllers = new Map();

async function requestJson(slotKey, url, options = {}) {
    if (slotKey && activeControllers.has(slotKey)) {
        try { activeControllers.get(slotKey).abort(); } catch {}
    }
    const ctrl = new AbortController();
    if (slotKey) activeControllers.set(slotKey, ctrl);
    try {
        const res = await fetch(url, { ...options, signal: ctrl.signal });
        const data = await res.json();
        if (!res.ok) throw new Error(data?.error || `HTTP ${res.status}`);
        return data;
    } finally {
        if (slotKey && activeControllers.get(slotKey) === ctrl) {
            activeControllers.delete(slotKey);
        }
    }
}

export const workbenchApi = {
    getMetadataTree(kbId, pathPrefix = '', maxDepth = 3) {
        const p = new URLSearchParams({ kbId, maxDepth: String(maxDepth), maxNodes: '120' });
        if (pathPrefix) p.set('pathPrefix', pathPrefix);
        return requestJson('metadata-tree', `${API_URL}/knowledge-bases/metadata-tree?${p.toString()}`);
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
        return requestJson('census', `${API_URL}/knowledge-bases/${kbId}/documents/${docId}/census?${p.toString()}`);
    },
    analyzeDomain(kbId, docId, profile = 'auto', maxChunks = 300) {
        const p = new URLSearchParams({ profile, maxChunks: String(maxChunks) });
        return requestJson('domain', `${API_URL}/knowledge-bases/${kbId}/documents/${docId}/analyze?${p.toString()}`);
    },
    checkForeshadowing(kbId, docId, terms, binSize = 500, saveAsRule = false) {
        return requestJson('foreshadow', `${API_URL}/knowledge-bases/${kbId}/documents/${docId}/foreshadow-check`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ terms, binSize, saveAsRule })
        });
    },
    analyzeCallGraph(kbId, symbol, maxDepth = 2) {
        const p = new URLSearchParams({ symbol, maxDepth: String(maxDepth) });
        return requestJson('callgraph', `${API_URL}/knowledge-bases/${kbId}/code/callgraph?${p.toString()}`);
    }
};
