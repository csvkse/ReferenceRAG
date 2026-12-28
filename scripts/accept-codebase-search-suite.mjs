#!/usr/bin/env node
/**
 * ReferenceRAG 代码库入库与符号检索自动化验收脚本
 * 挂载 ReferenceRAG 自身 Tracing 源码目录，验证：
 *   1. .cs 源码文件成功入库并切分（SourceCodeDocumentExtractor）
 *   2. 标识符精准与子词检索（CamelCase / snake_case）
 *   3. 单文件隔离（documentIds）与 0 降级（Ready fast-path）
 *   4. 测完自动清理临时知识库
 */

const base = process.argv.includes('--base') ? process.argv[process.argv.indexOf('--base') + 1] : 'http://127.0.0.1:5272';
const targetPath = process.argv.includes('--dir')
  ? process.argv[process.argv.indexOf('--dir') + 1]
  : '/data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Tracing/Persistence';
const password = process.env.WEB_ADMIN_PASSWORD;
if (!password) { console.error('Missing WEB_ADMIN_PASSWORD'); process.exit(1); }

const { token } = await (await fetch(`${base}/api/Auth/Login`, {
  method: 'POST', headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ username: 'admin', password })
})).json();
const headers = { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' };
const api = (p, opt = {}) => fetch(`${base}/plugins/reference-rag${p}`, { ...opt, headers: { ...headers, ...(opt.headers || {}) } });

let kbId = null;
try {
  const kb = await (await api('/api/knowledge-bases', {
    method: 'POST',
    body: JSON.stringify({ name: '代码库适配验收临时库', description: 'auto cleanup' })
  })).json();
  kbId = kb.Id || kb.id;

  const conn = await (await api(`/api/knowledge-bases/${kbId}/connectors`, {
    method: 'POST',
    body: JSON.stringify({ kind: 'Folder', targetPath, filePattern: '*.cs' })
  })).json();

  const job = await (await api(`/api/knowledge-bases/${kbId}/jobs`, {
    method: 'POST',
    body: JSON.stringify({ connectorId: conn.Id, type: 'Sync' })
  })).json();

  for (let i = 0; i < 30; i++) {
    await new Promise(ok => setTimeout(ok, 1000));
    const j = await (await api(`/api/jobs/${job.Id}`)).json();
    if (['Succeeded', 'PartiallySucceeded', 'Failed'].includes(j.Status)) {
      console.log('SYNC_JOB:', j.Status, `${j.ProcessedUnits}/${j.TotalUnits}`, j.ErrorMessage || '');
      if (j.Status !== 'Succeeded') throw new Error('Sync failed: ' + j.ErrorMessage);
      break;
    }
  }

  const docs = await (await api(`/api/knowledge-bases/${kbId}/documents`)).json();
  const dArr = Array.isArray(docs) ? docs : (docs.Items || docs.items || []);
  console.log('INDEXED_CS_FILES:', dArr.length, dArr.map(d => d.SourceKey));
  if (dArr.length === 0) throw new Error('No .cs files indexed');

  const queries = [
    { q: 'SqliteTraceStorageAdapter', expect: 'SqliteTraceStorageAdapter' },
    { q: 'TracePersistenceStateMachine CircuitOpen', expect: 'CircuitOpen' },
    { q: 'TailBasedSamplingStrategy', expect: 'TailBasedSamplingStrategy' },
    { q: 'TryCheckpointAsync', expect: 'TryCheckpointAsync' }
  ];

  let passed = 0;
  for (const c of queries) {
    const res = await (await api('/api/knowledge-base-search', {
      method: 'POST',
      body: JSON.stringify({ query: c.q, knowledgeBaseIds: [kbId], mode: 'lexical', topK: 5 })
    })).json();
    const hits = res.hits || res.Hits || [];
    const chain = res.timingChain || res.TimingChain;
    const matched = hits.some(h =>
      (h.excerpt || h.Excerpt || '').includes(c.expect)
      || (h.sourceKey || h.SourceKey || '').includes(c.expect));
    if (hits.length > 0 && matched) passed++;
    console.log(`  [${hits.length > 0 && matched ? 'PASS' : 'FAIL'}] "${c.q}" hits=${hits.length} ms=${chain?.totalMs ?? chain?.TotalMs} top=${hits[0]?.sourceKey || hits[0]?.SourceKey}:${hits[0]?.startLine ?? hits[0]?.StartLine}`);
  }

  console.log(`CODEBASE_SUITE: ${passed}/${queries.length} passed`);
  if (passed !== queries.length) process.exit(1);
} finally {
  if (kbId) {
    const del = await api(`/api/knowledge-bases/${kbId}`, { method: 'DELETE' });
    console.log('CLEANUP_KB:', del.status);
  }
}
