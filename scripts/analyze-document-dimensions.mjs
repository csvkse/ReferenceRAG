#!/usr/bin/env node
/**
 * ReferenceRAG 通用多维度文档分析自动化脚本（零 Token L0 全维画像 + 可选 L1 AI 分层汇总）
 *
 * 用法示例：
 *   node --env-file=env/.env.prodfordev.71 /data/lwt/works/csharp/web/ReferenceRAG/scripts/analyze-document-dimensions.mjs \
 *     --url http://127.0.0.1:5272/plugins/reference-rag \
 *     --kb 4ae3fed7db644430 \
 *     --doc 3f6a65e9222e4c798428af12cf0b45f9 \
 *     --profile novel \
 *     --bin-size 500 \
 *     --top-n 8 \
 *     --terms "玫瑰,凌,小纯,真红,结婚,魔龙套装,动力装甲"
 *
 * 可选参数：
 *   --presets "character,item,faction"   逗号分隔内置/热注册预设列表（默认 character,item,faction）
 *   --terms "词1,词2,..."                自定义词表时间轴与共现普查（0 Token）
 *   --ai-range "20780:21950"             可选：对指定行区间触发 ai_scoped_analysis 工作流
 *   --ai-goal "按章总结核心剧情"          可选：AI 汇总目标
 *   --dry-run                            仅做 AI 预算预估（不消耗 LLM Token）
 *   --save-notes                         AI 汇总结果自动写入 L2 文档笔记
 *   --json                               输出原始 JSON 报告
 */

function parseArgs(argv) {
  const args = {
    baseUrl: process.env.LWT_BASE_URL || 'http://127.0.0.1:5272',
    ragPrefix: '/plugins/reference-rag',
    kbId: '',
    docId: '',
    profile: 'auto',
    presets: 'character,item,faction',
    terms: '',
    binSize: 500,
    topN: 8,
    maxChunks: 300,
    aiRange: '',
    aiGoal: '按顺序总结核心脉络与关键事件',
    dryRun: false,
    saveNotes: false,
    json: false
  };
  for (let i = 2; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--url' && argv[i + 1]) {
      const u = argv[++i].replace(/\/+$/, '');
      if (u.includes('/plugins/')) {
        const idx = u.indexOf('/plugins/');
        args.baseUrl = u.slice(0, idx);
        args.ragPrefix = u.slice(idx);
      } else {
        args.baseUrl = u;
      }
    } else if (a === '--kb' && argv[i + 1]) args.kbId = argv[++i];
    else if (a === '--doc' && argv[i + 1]) args.docId = argv[++i];
    else if (a === '--profile' && argv[i + 1]) args.profile = argv[++i];
    else if (a === '--presets' && argv[i + 1]) args.presets = argv[++i];
    else if (a === '--terms' && argv[i + 1]) args.terms = argv[++i];
    else if (a === '--bin-size' && argv[i + 1]) args.binSize = Number(argv[++i]) || 500;
    else if (a === '--top-n' && argv[i + 1]) args.topN = Number(argv[++i]) || 8;
    else if (a === '--max-chunks' && argv[i + 1]) args.maxChunks = Number(argv[++i]) || 300;
    else if (a === '--ai-range' && argv[i + 1]) args.aiRange = argv[++i];
    else if (a === '--ai-goal' && argv[i + 1]) args.aiGoal = argv[++i];
    else if (a === '--dry-run') args.dryRun = true;
    else if (a === '--save-notes') args.saveNotes = true;
    else if (a === '--json') args.json = true;
  }
  return args;
}

async function getAuthHeaders(baseUrl) {
  if (process.env.LWT_API_KEY) {
    return { 'X-API-Key': process.env.LWT_API_KEY, 'Content-Type': 'application/json' };
  }
  const password = process.env.WEB_ADMIN_PASSWORD;
  if (!password) throw new Error('缺少 WEB_ADMIN_PASSWORD 或 LWT_API_KEY 环境变量');
  const r = await fetch(`${baseUrl}/api/Auth/Login`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: process.env.WEB_ADMIN_USER || 'admin', password })
  });
  if (!r.ok) throw new Error(`登录失败: HTTP ${r.status}`);
  const { token } = await r.json();
  return { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' };
}

function summarizeEntities(report) {
  const ents = report?.TopEntities ?? report?.topEntities ?? [];
  return ents.map(e => ({
    name: e.Name ?? e.name,
    chapters: e.ChapterCount ?? e.chapterCount,
    mentions: e.MentionCount ?? e.mentionCount,
    firstToLast: `第${e.FirstChapterSeq ?? e.firstChapterSeq}~${e.LastChapterSeq ?? e.lastChapterSeq}章`,
    peakRange: e.PeakRange ?? e.peakRange,
    coOccurs: (e.CoOccursWith ?? e.coOccursWith ?? []).map(c => `${c.Name ?? c.name}(${c.SharedChapters ?? c.sharedChapters})`),
    curve: (e.TimelineBins ?? e.timelineBins ?? []).map(b => b.ActiveChapters ?? b.activeChapters).join('→')
  }));
}

async function main() {
  const args = parseArgs(process.argv);
  if (!args.kbId || !args.docId) {
    console.error('用法错误: 必须提供 --kb <kbId> 与 --doc <docId>');
    process.exit(2);
  }

  const headers = await getAuthHeaders(args.baseUrl);
  const rag = `${args.baseUrl}${args.ragPrefix}`;
  const t0 = Date.now();

  // 1. L0 领域文体/结构画像
  const domainPromise = fetch(
    `${rag}/api/knowledge-bases/${args.kbId}/documents/${args.docId}/analyze?profile=${encodeURIComponent(args.profile)}&maxChunks=${args.maxChunks}`,
    { headers }
  ).then(r => r.json());

  // 2. L0 动态预设普查
  const presetList = args.presets.split(',').map(s => s.trim()).filter(Boolean);
  const presetPromises = presetList.map(p =>
    fetch(
      `${rag}/api/knowledge-bases/${args.kbId}/documents/${args.docId}/census?preset=${encodeURIComponent(p)}&topN=${args.topN}&binSize=${args.binSize}`,
      { headers }
    ).then(r => r.json()).then(data => [p, summarizeEntities(data)])
  );

  // 3. L0 自定义词表普查（可选）
  const termsPromise = args.terms
    ? fetch(
        `${rag}/api/knowledge-bases/${args.kbId}/documents/${args.docId}/census?terms=${encodeURIComponent(args.terms)}&binSize=${args.binSize}`,
        { headers }
      ).then(r => r.json()).then(summarizeEntities)
    : Promise.resolve(null);

  const [domainReport, presetEntries, customTerms] = await Promise.all([
    domainPromise,
    Promise.all(presetPromises),
    termsPromise
  ]);

  // 4. 可选 L1 范围限定 AI 分析工作流
  let aiWorkflow = null;
  if (args.aiRange) {
    const [startLine, endLine] = args.aiRange.split(':').map(Number);
    const wfRes = await fetch(`${rag}/api/workflows`, {
      method: 'POST',
      headers,
      body: JSON.stringify({
        workflowType: 'ai_scoped_analysis',
        maxTotalTokens: 60000,
        dryRun: args.dryRun,
        payload: {
          goal: args.aiGoal,
          knowledgeBaseId: args.kbId,
          documentIds: [args.docId],
          startLine: Number.isFinite(startLine) ? startLine : null,
          endLine: Number.isFinite(endLine) ? endLine : null,
          maxUnits: 15,
          useLlm: !args.dryRun,
          saveToAnnotations: args.saveNotes
        }
      })
    }).then(r => r.json());
    aiWorkflow = wfRes;
  }

  const report = {
    kbId: args.kbId,
    docId: args.docId,
    elapsedMs: Date.now() - t0,
    domainProfile: domainReport.DetectedProfile ?? domainReport.detectedProfile,
    highlights: domainReport.Highlights ?? domainReport.highlights ?? [],
    metrics: domainReport.Metrics ?? domainReport.metrics ?? {},
    presets: Object.fromEntries(presetEntries),
    customTerms,
    aiWorkflow
  };

  if (args.json) {
    console.log(JSON.stringify(report, null, 2));
    return;
  }

  console.log(`# 文档多维分析报告 (${report.domainProfile}, ${report.elapsedMs}ms)`);
  for (const h of report.highlights) console.log(`- ${h}`);
  for (const [p, items] of Object.entries(report.presets)) {
    console.log(`\n## 预设维度: ${p} (Top ${items.length})`);
    for (const it of items) {
      console.log(`- ${it.name}: ${it.chapters}章 / ${it.mentions}次 | ${it.firstToLast} | 高光:${it.peakRange} | 曲线:${it.curve}`);
    }
  }
  if (customTerms) {
    console.log(`\n## 自定义词表维度 (${customTerms.length})`);
    for (const it of customTerms) {
      console.log(`- ${it.name}: ${it.chapters}章 / ${it.mentions}次 | ${it.firstToLast} | 高光:${it.peakRange} | 共现:${it.coOccurs.join(',')}`);
    }
  }
  if (aiWorkflow) {
    console.log(`\n## AI 工作流 (${args.dryRun ? 'DryRun' : 'Submitted'})`);
    console.log(JSON.stringify(aiWorkflow));
  }
}

main().catch(err => {
  console.error('[analyze-document-dimensions] ERROR:', err.message);
  process.exit(1);
});
