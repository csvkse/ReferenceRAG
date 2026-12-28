#!/usr/bin/env node
/**
 * ReferenceRAG 长篇小说全场景搜索自动化验收脚本
 * 覆盖：精准关键词 / 长句自然语言(>20字触发PRF) / 模糊与口语化 / 单书隔离 / 链路追踪持久化健康度
 *
 * 用法：
 *   node --env-file=env/.env.prodfordev.71 ../ReferenceRAG/scripts/accept-novel-search-suite.mjs \
 *     --base http://127.0.0.1:5272 --kb 4ae3fed7db644430 --doc 3f6a65e9222e4c798428af12cf0b45f9
 */

const args = process.argv.slice(2);
const getArg = (name, def) => {
  const idx = args.indexOf(name);
  return idx >= 0 && args[idx + 1] ? args[idx + 1] : def;
};

const base = getArg('--base', 'http://127.0.0.1:5272');
const kbId = getArg('--kb', '4ae3fed7db644430');
const docId = getArg('--doc', '3f6a65e9222e4c798428af12cf0b45f9');
const password = process.env.WEB_ADMIN_PASSWORD;

if (!password) {
  console.error('Missing WEB_ADMIN_PASSWORD env var.');
  process.exit(1);
}

const loginRes = await fetch(`${base}/api/Auth/Login`, {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ username: 'admin', password })
});
if (!loginRes.ok) {
  console.error('Login failed:', loginRes.status);
  process.exit(1);
}
const { token } = await loginRes.json();
const headers = { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' };
const api = (p, opt = {}) => fetch(`${base}/plugins/reference-rag${p}`, { ...opt, headers: { ...headers, ...(opt.headers || {}) } });

const cases = [
  {
    id: 'EXACT-01',
    category: '精准关键词',
    query: '紫日 幸运',
    expectAny: ['紫日', '幸运'],
    maxMs: 500
  },
  {
    id: 'EXACT-02',
    category: '精准关键词',
    query: '艾辛格 建城令',
    expectAny: ['艾辛格'],
    maxMs: 500
  },
  {
    id: 'LONG-01',
    category: '长句搜索(>20字/PRF)',
    query: '主角紫日刚进游戏用新手剑割破手指把血滴在宠物蛋上收服魔宠起名幸运的情节',
    expectAny: ['宠物蛋', '幸运', '紫日'],
    maxMs: 1500
  },
  {
    id: 'LONG-02',
    category: '长句搜索(>20字/PRF)',
    query: '艾辛格移动要塞为什么不是独立城市而是归属于艾辛格双子城的卫星城',
    expectAny: ['艾辛格', '卫星城', '移动要塞'],
    maxMs: 1500
  },
  {
    id: 'FUZZY-01',
    category: '模糊/口语搜索',
    query: '宠物蛋 滴血 幸运星',
    expectAny: ['宠物蛋', '幸运'],
    maxMs: 800
  },
  {
    id: 'FUZZY-02',
    category: '模糊/口语搜索',
    query: '主角刚开始收服的魔宠叫什么名字',
    expectAny: ['魔宠', '幸运', '名字'],
    maxMs: 1200
  }
];

let passed = 0;
let failed = 0;
const report = [];

for (const c of cases) {
  const res = await api('/api/knowledge-base-search', {
    method: 'POST',
    body: JSON.stringify({
      query: c.query,
      knowledgeBaseIds: [kbId],
      documentIds: [docId],
      mode: 'lexical',
      topK: 5
    })
  });
  const data = await res.json();
  const hits = data.hits || data.Hits || [];
  const chain = data.timingChain || data.TimingChain;
  const spans = chain?.spans || chain?.Spans || [];
  const totalMs = chain?.totalMs ?? chain?.TotalMs ?? -1;
  const unattrMs = chain?.unattributedMs ?? chain?.UnattributedMs ?? -1;
  const hasPrf = spans.some(s => (s.name || s.Name) === 'kb.lexical.prf');
  const hasFallback = spans.some(s => (s.name || s.Name) === 'kb.lexical.like-fallback');
  const isolated = hits.every(h => (h.documentId || h.DocumentId) === docId);
  const combinedExcerpt = hits.map(h => h.excerpt || h.Excerpt || '').join('\n');
  const keywordMatched = c.expectAny.some(k => combinedExcerpt.includes(k));

  const ok = res.ok && hits.length > 0 && isolated && keywordMatched && !hasFallback && totalMs <= c.maxMs;
  if (ok) passed++; else failed++;

  report.push({
    id: c.id,
    category: c.category,
    ok,
    hits: hits.length,
    totalMs,
    unattrMs,
    hasPrf,
    isolated,
    keywordMatched,
    topLine: hits[0]?.startLine ?? hits[0]?.StartLine ?? null
  });
}

// Wait for trace persistence micro-batch flush
await new Promise(ok => setTimeout(ok, 1000));
const health = await (await api('/api/performance/search-traces/health')).json();
const healthOk = health.State === 'Healthy' && health.TotalDroppedQueueFull === 0 && health.TotalFlushFailures === 0;
if (!healthOk) failed++;

console.log(JSON.stringify({
  summary: { passed, failed, total: cases.length, healthOk },
  traceHealth: {
    state: health.State,
    persisted: health.TotalPersisted,
    dropped: health.TotalDroppedQueueFull,
    flushMs: health.LastFlushDurationMs,
    dbMb: health.DatabaseSizeMb
  },
  cases: report
}, null, 2));

process.exit(failed === 0 ? 0 : 1);
