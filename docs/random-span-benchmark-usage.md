# 随机原文位置召回验收

从 ReferenceRAG 根目录运行，建议使用 Node 22.24 或更新版本。直连使用环境变量 RR_TOKEN，LWT 网关可使用指定节点的 WEB_ADMIN_PASSWORD 与可选 WEB_ADMIN_USERNAME。仅向可信服务传入凭据。评测不改索引，检索可能调用库已配置的外部模型并产生费用。

```bash
node --test scripts/lib/recall-benchmark/*.test.mjs
node scripts/benchmark-random-span.mjs --base http://127.0.0.1:5124 --api-prefix /api \
  --modes lexical --seed qa1 --samples-per-bucket 2 --dry-run-sample
```

网关使用站点根地址和 `--api-prefix /plugins/reference-rag/api`。移除 `--dry-run-sample` 执行检索。先用 `--kb id1,id2 --dimensions single_kb,cross_kb --modes auto --strategies exact_span` 建立原文基线。单文本加 `--document 文档ID --dimensions single_doc`。目录测试使用 `--dimensions same_dir,cross_dir`，按文档父目录生成范围。元数据使用 `--dimensions metadata_filter`，只对存在的字段构造正负例。完整参数见[设计方案](automated-random-span-recall-benchmark-plan.md)。

- 每个维度每桶抽取指定数量，轮换策略，多个模式复用同一查询。大库从首个百篇和随机一页中选文档，指定文档也须在候选页中。位置按启用切片序号划分。固定种子复现依赖库快照、分页顺序和运行环境一致。
- 默认目录 `support/artifacts/benchmarks/` 下的 cases.json 保存脱敏样本，report.json 保存逐项结果和分组，report.md 提供概览。报告保留内部 ID，请限制分享。用 `--baseline 上次report.json` 比较各组 Hit@5，需自行确认语料和参数一致。
- Hit@K 按正例请求加权。库和文档均匹配，且切片 ID 命中或与目标切片行区间相交（容差两行）才算成功。跨边界命中任一侧即可。docHit 仅要求同库同文档。nDCG 采用单目标二元相关性。dual 表示返回结果同时出现两种通道。P95 使用客户端请求耗时，不含额外探针。
- 失败计入分母，负例和跳过项不计入。检查 skipped 和各组样本数，尤其是需要强制覆盖某维度时应单独运行。退出码 2 表示参数、发现失败或没有样本，1 表示请求错误、部分失败、泄漏或综合门禁不通过，0 表示通过或抽样成功。默认 Hit@5 至少 75%，P95 至多 1500 ms。故障标签是排查假设，需结合 traceId 和单文档探针复核。
