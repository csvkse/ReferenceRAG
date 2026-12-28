/**
 * 服务端持久化搜索链路追踪 API 客户端。
 * 离线或服务端未开启时调用方可安全回退到浏览器 localStorage 历史。
 */

function buildQuery(params = {}) {
    const qs = new URLSearchParams();
    for (const [k, v] of Object.entries(params)) {
        if (v !== undefined && v !== null && v !== '') {
            qs.set(k, String(v));
        }
    }
    const text = qs.toString();
    return text ? `?${text}` : '';
}

export async function fetchServerTraces(filter = {}, { apiBase = '', headers = {} } = {}) {
    const url = `${apiBase}/api/performance/search-traces${buildQuery(filter)}`;
    const res = await fetch(url, { headers });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return await res.json();
}

export async function fetchServerTraceDetail(traceId, { apiBase = '', headers = {} } = {}) {
    const url = `${apiBase}/api/performance/search-traces/${encodeURIComponent(traceId)}`;
    const res = await fetch(url, { headers });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return await res.json();
}

export async function compareServerTraces(leftTraceId, rightTraceId, { apiBase = '', headers = {} } = {}) {
    const url = `${apiBase}/api/performance/search-traces/compare${buildQuery({ leftTraceId, rightTraceId })}`;
    const res = await fetch(url, { headers });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return await res.json();
}

export async function fetchTracePersistenceHealth({ apiBase = '', headers = {} } = {}) {
    const url = `${apiBase}/api/performance/search-traces/health`;
    const res = await fetch(url, { headers });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return await res.json();
}
