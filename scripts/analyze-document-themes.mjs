#!/usr/bin/env node
/**
 * ReferenceRAG 单文档多维度主题调研分析自动化脚本
 * 基于 metadata-tree + 单书定向检索(documentIds) + hit-history 自动生成结构化内容脉络报告。
 *
 * 用法：
 *   node --env-file=env/.env.prodfordev.71 /data/lwt/works/csharp/web/ReferenceRAG/scripts/analyze-document-themes.mjs \
 *     --base http://127.0.0.1:5272 --kb 4ae3fed7db644430 --doc 3f6a65e9222e4c798428af12cf0b45f9
 */

const args = process.argv.slice(2);
const getArg = (name, def) => {
  const i = args.indexOf(name);
  return i >= 0 && args[i + 1] ? args[i + 1] : def;
};

const base = getArg('--base', 'http://127.0.0.1:5272');
const kbId = getArg('--kb', '4ae3fed7db644430');
const docId = getArg('--doc', '3f6a65e9222e4c798428af12cf0b45f9');
const topK = Number(getArg('--topk', '3'));
const password = process.env.WEB_ADMIN_PASSWORD;
if (!password) { console.error('Missing WEB_ADMIN_PASSWORD'); process.exit(1); }

const { token } = await (await fetch(`${base}/api/Auth/Login`, {
  method: 'POST', headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ username: 'admin', password })
})).json();
const headers = { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' };
const api = (p, opt = {}) => fetch(`${base}/plugins/reference-rag${p}`, { ...opt, headers: { ...headers, ...(opt.headers || {}) } }).then(r => r.json());

const defaultProbes = [
  { dim: '主角与开局设定', q: '紫日 新手村 游戏 零' },
  { dim: '核心魔宠与战力', q: '幸运 魔宠 神兽 进化 龙族' },
  { dim: '行会与领地建设', q: '冰霜玫瑰盟 艾辛格 移动要塞 双子城 建城令' },
  { dim: '国家战争与主线冲突', q: '国战 日本区 欧洲区 俄罗斯 行会战' },
  { dim: '结局与终章线索', q: '最终 大结局 现实 世界 统一' }
];

const probesArg = getArg('--probes', null);
const probes = probesArg ? JSON.parse(probesArg) : defaultProbes;

const [tree, hitHist] = await Promise.all([
  api(`/api/knowledge-bases/metadata-tree?kbId=${encodeURIComponent(kbId)}&maxDepth=2`),
  api(`/api/feedback/hit-history?kbId=${encodeURIComponent(kbId)}&documentId=${encodeURIComponent(docId)}&page=1&pageSize=10`)
]);

const findings = [];
for (const p of probes) {
  const res = await api('/api/knowledge-base-search', {
    method: 'POST',
    body: JSON.stringify({ query: p.q, knowledgeBaseIds: [kbId], documentIds: [docId], mode: 'lexical', topK })
  });
  const hits = res.hits || res.Hits || [];
  const chain = res.timingChain || res.TimingChain;
  findings.push({
    dim: p.dim,
    query: p.q,
    ms: chain?.totalMs ?? chain?.TotalMs ?? null,
    hits: hits.length,
    lines: hits.map(x => x.startLine ?? x.StartLine),
    topSnippet: (hits[0]?.excerpt || hits[0]?.Excerpt || '').replace(/\s+/g, ' ').slice(0, 140)
  });
}

console.log(JSON.stringify({
  kbId,
  documentId: docId,
  profiles: tree.Roots?.[0]?.Profiles ?? {},
  hitHistoryTotal: hitHist.TotalCount ?? 0,
  thematicAnalysis: findings
}, null, 2));
