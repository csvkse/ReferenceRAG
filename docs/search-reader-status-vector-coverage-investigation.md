# 阅读器行号、搜索状态栏与默认库向量覆盖故障调查

2026-12-04（香港时间）。范围为截图中的两个页面和三项故障。对现有 Web 服务只执行读取与检索请求，未执行补索引、重分块、配置保存或部署。取证仅保留计数、行号、公开错误文案及契约字段。

## 结论

| 问题 | 证据与结论 |
| --- | --- |
| 阅读器为什么都显示第一行？ | 目标文档的六条召回全部实际返回 `startLine=1,endLine=1`。命中原句的块也存成 `1–1`，而原文在第 **1060** 行。超长段落分句失去原文偏移，本地分块器用合成多行文本复现了同样错误。界面同时把词法命中标成「语义向量」，并把非零 RRF 分四舍五入显示为 `0%`。 |
| 向量搜索为什么顶部都显示空状态？ | 两条状态接口的共同耗时点是对「小说」大库执行 `GetLexicalStatsAsync`。在生产宿主用完全相同的单库统计路径隔离测得 **47.79 秒**，同库走租约和词法就绪查询只需 **4 ms**。计数和明文长度 SQL 约 1 秒，主要开销落在读取约 202 万个压缩正文块并逐块解压统计长度。两条状态接口曾超过页面 60 秒等待，UI 把缺失状态渲染为「未配置／未启用／无索引／0 个文件」。 |
| 为什么提示 `dadd847d18b54162` 检索失败？ | 已用搜索页实际负载复现。两份历史备份均有 **24,776** 条活动向量。**12 月 1 日新建的库文件重新写入了相同的 165 篇文档，只留下词法切片**，沿用原目录的 `Hybrid` 和 `local_bge-m3` 绑定，当前向量表为 **0**，仍在初始向量代。严格 `auto` 因此拒绝该库，另外两库继续返回词法结果。现存记录可确定索引在重建或替换时失去向量，无法追溯当时跳过向量的具体操作或分支。 |

## 1. 语义定位返回第一行

### 线上数据与局部复现

- 用截图原句提交 `POST /api/knowledge-base-search`。复刻阅读器负载，以完整相对 `sourceKey` 放进 `folders` 时返回六个同文档块，行号全部 `1–1`。仅传文件名时零命中。单库加 `documentIds` 后仍有六个同文档块且全部 `1–1`，说明收窄检索作用域可以解决文件身份问题，行号缺陷仍存在。
- 文档版本为 1，有 5,305 块。分三段读取切片详情，在序号 `0–24`、`2625–2649`、`5275–5299` 共 75 个样本中，行号均为 `1–1`。这把问题定位到索引中的块元数据，排除了 API 字段序列化或界面默认值作为本次六条结果的原因。
- 按文档 ID 回读第 1000–1150 行，原句位于 **1060**。转义原句后的正则扫描返回同一行。内存核验原文件为合法 UTF-8，含 34,910 个 CRLF，原句前有 1059 个换行，去除 BOM 后 UTF-8 内容哈希与已索引文档一致。源文件缺行、阅读器折行、编码差异和索引后源文件已变更均无法解释此次 `1–1`。
- 使用本地 `1.0.51.155` 构建的 `MarkdownChunker` 分别运行 LF 和 CRLF 的 125 行无空行合成文本，唯一锚点在第 99 行。两组均生成 62 块，其中 61 块为 `1–1`，锚点所在强制拆分块也为 `1–1`。线上入库时未开分块逐句跟踪，因此结论依据现有实现、对应失效模式和持久化证据，未声称逐块重放了历史作业。
- 同一原句走 UTF-8 SIMD 字节扫描时却返回 **1059**，扫描行数也比正则少。循环只累计至 `scanLimit`，下一轮却从 `carryLen` 开始统计换行，上一块尚未统计的重叠前缀会被排除。精确定位止损应先验证回读正文，或用已验证的正则路径，禁止把快速扫描的行号直接当作真值。

### 数据流与显示

```mermaid
flowchart LR
    A["TXT 文本和原始换行"] --> B["超长自然段分句"]
    B --> C["拆分块继承段起始行"]
    C --> D["SQLite 保存切片行号"]
    D --> E["召回 API 返回 1–1"]
    E --> F["阅读器渲染和跳转"]
    A --> G["按文档 ID 回读"]
    G --> H["原句位于第 1060 行"]
```

`SplitOversizedParagraph` 把 `currentLine` 初始化为段首，分句循环没有推进它。普通缓存输出使用 `currentLine/currentLine`，尾块与超长句又会沿用段范围。修复应把句子和强制截断位置映射回原始文本的行范围。单纯在输出时累加一个行号会被同一行多句、跨行一句、裁剪和重叠打破。入库 worker 直接把分块器的行号写入 `ChunkData`，SQLite 持久化并原样回给召回 API。 [MarkdownChunker.cs](../Business/ReferenceRAG.Business/Features/Chunking/Services/MarkdownChunker.cs#L631) · [KnowledgeBaseSyncWorker.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/KnowledgeBaseSyncWorker.cs#L526) · [SqliteKnowledgeBaseStore.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L1461)

六条命中的实际通道均为 `lexical`，分数为 `0.00379–0.00410`（`RRF`）。阅读器固定写入「语义向量」，桌面模板将 `score × 100` 取整，显示出 `0%`。同一映射把缺失或零行号默认成 1，会把另一类不可信坐标伪装成真实首行。跨库搜索也有直接用融合分生成百分比和缺失坐标回退的路径，需要按相同规则核查。 [Reader.js](../Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L897) · [Search.js](../Business/ReferenceRAG.Business/wwwroot/app/views/Search.js#L190)

## 2. 向量搜索状态栏为空

`Search.js` 的检索分支在知识库已加载时调用 `POST /api/knowledge-base-search`，取得结果后直接返回。状态栏只绑定 `GET /api/ai/status` 的 `searchStatus`。挂载与激活分别触发两种状态请求，知识库状态被写入 `kbSearchStatus`，模板未读取它。旧状态请求报错时保留原值。初次进入时这个值为 `null`，加载中、超时、接口失败、真实未配置等情况会得到同一组文字。截图中的「connected」只能说明连接状态。 [Search.js](../Business/ReferenceRAG.Business/wwwroot/app/views/Search.js#L279) · [Search.js](../Business/ReferenceRAG.Business/wwwroot/app/views/Search.js#L418) · [Search.js](../Business/ReferenceRAG.Business/wwwroot/app/views/Search.js#L460)

两个状态端点在本轮 12 秒、40 秒和 62 秒探测均未得到 HTTP 响应。最后一轮分别在约 62.09 秒和 62.09 秒被客户端取消，已跨过页面 60 秒的默认超时。健康、检索和分库词法状态接口正常响应。截图没有对应的浏览器网络时序，无法确定当时正处于加载中还是等待已结束。即使旧端点最终返回，跨库状态仍可能失真：

- 全局关闭嵌入时，控制器从旧词法协调器读取并提前返回，跳过多库聚合。开启时先读取旧 BM25、向量统计与模型，再逐库补词法和文件数，向量数仍来自旧存储。单库读取异常会中断整段聚合。旧范围空与跨库结果非空可以同时成立。
- 两个状态端点的聚合调用 `GetLexicalStatsAsync`。该函数为统计字符数扫描切片并逐块解压 Brotli blob。状态栏只需可访问文档、词法就绪与向量覆盖等轻量计数。
- `/knowledge-base-search/status` 当前只给每库词法摘要、分块数、绑定规格和近期作业，缺少可直接呈现的向量覆盖。单库状态读取失败则填零，且 `LexicalReady` 把 `Ready` 和 `Empty` 合并。直接切换接口仍会混淆状态，需要保留每库成功、空库和未知结果。

[AIQueryController.cs](../Host/ReferenceRAG.ApiHost/Controllers/AIQueryController.cs#L336) · [KnowledgeBaseSearchService.cs](../Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs#L700) · [SqliteKnowledgeBaseStore.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L366)

### 生产宿主分段归因

通过既有可信 SSH 在宿主回环地址测首字节，绕过外部网络和浏览器。健康接口首字节约 **122 ms**。两个状态接口分别在 **13.002 秒**与 **13.001 秒**到达探测上限，期间均未返回首字节。窗口内服务进程累计读取约 **2.44 GB** 和 **2.57 GB**（`/proc/PID/io` 的 `rchar` 增量，包含进程并发读取和页缓存命中），同期 `read_bytes` 没有增加。该计数用来说明进程大量取数，不能换算为单请求磁盘吞吐。

为隔离耗时，使用现有 `GET /api/BM25Index/summary?kbId=…`。它只获取指定库的只读租约并调用两条状态接口共用的 `GetLexicalStatsAsync`，省去了跨库扇出和全局模型状态。用同库 `GET /api/knowledge-bases/{id}/lexical-index` 作租约与就绪状态对照。

| 知识库 | 单库词法就绪查询耗时 | 宿主回环单库完整统计首字节 | 完整统计规模 |
| --- | ---: | ---: | ---: |
| 默认库 `dadd847d18b54162` | 102 ms | 0.393 s | 24,763 块 |
| `40745ffb28444648` | 9 ms | 2.039 s | 108,785 块 |
| 小说库 `9fbc62e7a2b34442` | 4 ms | **47.787 s** | **2,135,130 块** |

小说库有 **2,017,108** 个压缩块。用宿主的 `sqlite3 -readonly` 执行第一段计数及明文长度 SQL 约 **1 秒**，文档计数不足该采样的 1 秒分辨率，查询计划显示正文扫描从 `idx_chunks_enabled` 访问启用块。结合单库统计隔离对照，瓶颈定位到 **第二段压缩正文读取、Brotli 解压及字符累加**。现有遥测不能把该段拆成 SQLite BLOB 读取、解压、分配和累加的独立耗时，也没有两条原请求的逐阶段计时。存档请求日志只找到 11 月 6–12 日旧版 `/api/ai/status` 的 8 条服务端完成记录（约 92–510 ms），没有当前版本的对应完成日志。不同索引规模与实现版本的旧记录仅用于反映旧基线。 [BM25IndexController.cs](../Host/ReferenceRAG.ApiHost/Controllers/BM25IndexController.cs#L406) · [SqliteKnowledgeBaseStore.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L366)

## 3. 默认知识库部分失败

同一句、同环境、同授权。除对照项中的显式开关外，复用页面负载 `{query, topK, useLexicalTokenizer:false}`。

| 请求 | 实际结果 |
| --- | --- |
| 全部库，页面默认「平衡」，`topK=10` | 返回 10 条，`partialSuccess=true`，唯一失败库为 `dadd847d18b54162`。该库 `reasonCode` 为「知识库存在未向量化分块，禁止向量检索。」 |
| 仅默认库，默认 `auto` 或显式严格 `hybrid` | HTTP 503，唯一请求库失败。 |
| 仅默认库，显式 `lexical` | 该库执行成功，返回词法候选。对小说原句的词法候选可判为 `no_match`，执行成功与匹配质量各有独立含义。 |
| 仅默认库，`auto` + `allowDegrade:true` | 召回成功并报告 `indexDegraded=true`。执行摘要把没有命中通道时的计划通道填为完成通道，实验中出现 `lexical,vector`，不能用作真实向量召回的证明。 |

控制对照表明失败来自该库的向量覆盖门禁，与查询文本长度、BM25 为空、全局模型无法推理或整个库不可访问应分开判断。生产 `/knowledge-bases/{id}/reindex/status` 返回 `ActiveVectorCount=0`（代码对 `chunk_vectors` 做 `COUNT(1)`），无活动任务、无影子表、无可回退向量代。该库 `lexical-index` 返回 `Ready`，配置漂移接口显示 `Customized`。绑定信息与实际索引状态分别核验。 [lexical-search-template.js](../Business/ReferenceRAG.Business/wwwroot/app/views/lexical-search-template.js#L48) · [SqliteKnowledgeBaseStore.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L2263) · [SqliteKnowledgeBaseStore.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L4885)

### 默认库的历史向量与当前索引对照

从生产正在挂载的目录和同一部署的两份 11 月 30 日发布前备份读取 SQLite。使用 `sqlite3 -readonly`，关联比较时用 `mode=ro` 打开备份库。以下时间为香港时间。

| 证据 | 读到的值 |
| --- | --- |
| 两份备份的默认库 | 每份均有 165 篇文档、**24,776 条实际向量**，活动向量代 **3**，活动规格 `local_bge-m3`，清单更新时间 **11 月 15 日 12:26:50**。与 11 月 16 日生产验收记录一致。 |
| 当前目录记录与备份目录记录 | 绑定均为 `local_bge-m3`，期望及生效修订均为 **4**，目录行的更新时间均为 **11 月 15 日 00:06:41**。当前 `catalog.db` 文件创建时间为 **11 月 12 日 08:52:54**。 |
| 当前默认库 | `kb.db` 创建时间为 **12 月 1 日 18:32:29**。165 个文档均以版本 1 创建于 **18:32:29–18:32:59**。活动向量代为 **1**，活动、目标和上一规格字段皆空，向量表实际为 **0**，无影子及旧代表。共有 **24,763** 个启用切片。 |
| 新旧文档关联 | 按来源键比较，当前库与两份备份各匹配 **165/165**，内容哈希均相同，文档 ID 相同数为 **0**。 |

数据链条指向 **12 月 1 日的库文件重建或替换重新建立了文档和词法切片，没有恢复或发布该批文档的向量，旧目录绑定仍保留**。这也解释了为何仅依据目录配置会把它视为混合库。证据支持的是索引换代造成覆盖缺口。把历史向量行直接拷入新表会遇到文档与切片身份变化，不能当作回退或修复。

- **作业和审计边界。** 本次默认库作业 API 返回空，现存数据库的 `jobs` 表仅有 4 条，全部属于小说库，`job_attempts` 为空。按默认库 ID 和 `reindex` 搜索操作审计均为空。两份备份的目录也没有该库的留存作业条目。因此无法确认 12 月 1 日由哪条命令或作业创建库文件，也无法区分当时主动纯词法入库、运行开关关闭或模型失败后文本提交。缺记录本身不能证明从未执行过作业。
- **模型日志和服务端对照。** 当前配置中索引嵌入开关为启用。12 月 4 日容器运行日志中发现 BGE GGUF 模型已加载事件。当前一次严格检索的服务端 `embed.infer` span 耗时 **4,711 ms**，产出 **1024** 维查询向量，随后默认库仍命中覆盖拒绝。已留存应用文件日志止于 11 月 12 日，当前容器启动于 12 月 4 日，均未覆盖 12 月 1 日重建。因此当前查询模型能工作，且历史向量确实存在，但重建当时的文档编码器状态无法追证。

普通同步可在没有文档向量时提交纯文本分块，应允许词法继续可用并单独记录覆盖缺口及原因。其他同类隐患包括：失败分支把计划通道写死为词法，部分成功由有命中推导，降级无命中时将计划通道伪报完成，请求级异常详情可能直接随 `ex.Message` 出现在执行摘要。 [11 月 16 日生产验收](v2-external-contract-sync-investigation-and-solution.md#L324) · [KnowledgeBaseSyncWorker.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/KnowledgeBaseSyncWorker.cs#L353) · [KnowledgeBaseSearchService.cs](../Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs#L416)

## 4. 源码、配置、构建与缓存基线

| 层 | 核验 |
| --- | --- |
| 工作区 | 初始 Git 工作区干净，`HEAD=2077615`，`git describe=v1.0.51-158-g2077615`。与线上对应的 `f1ce82d` 相比仅新增发布验收文档。先读了 `AGENT.md`、`README.md`、`support/README.md` 和既有语义定位与发布验收记录。 |
| Web 服务 | 健康接口为 `healthy`，程序集版本 `1.0.51.157`，与 `f1ce82d` 的版本规则和发布记录一致。首次调查只取了 API 证据。补充调查核对了正在运行的容器、挂载数据、只读 SQLite 状态、日志留存范围和实际模型推理。未更改日志级别、配置、作业或索引。 |
| 前端产物和缓存 | 线上 `Reader.js`、`lexical-search-template.js` 与工作区字节一致。线上 `Search.js` 多一个 UTF-8 BOM，忽略 BOM 后一致。三模块返回 `Cache-Control: no-cache` 和 ETag，用相同 ETag 做条件请求得到 HTTP 304。未读取用户浏览器的私有缓存，本轮 API 和产物可在脱离其缓存的独立请求中复现。 |
| 本地构建 | WebHost 目录存在多个历史 DLL，版本含 `1.0.51.155`、`1.0.51.110` 和 `1.0.51.64`。分块合成复现使用本地 `1.0.51.155`，线上持久化证据另行取得。未重建或启动本地服务。 |
| 已运行验证 | 现有 `reader-and-file-search.test.mjs` 用仓库的 importmap loader 运行，35 项通过。现有阅读器用例和仅断言行号大于 0 的后端用例无法捕获上述错误。下节是待实现的门禁。 |

[旧语义定位调查](reader-semantic-locator-empty-result-investigation-and-fix.md) · [生产发布记录](production-rebuild-and-vv-acceptance-2026-12-04.md) · [Web 静态文件配置](../Host/ReferenceRAG.WebHost/Program.cs#L183)

## 5. 止损、分期与回退

1. **止损。** 需要定位原句时优先使用回读验证过的单文件搜索。此例可直接跳第 1060 行。跨库检索先选「词法」，或显式限定健康库。维持严格向量覆盖门禁，保留全部库的授权与可见性。界面遇到状态未返回时显示「加载中／状态不可用」，遇到未经验证的坐标时不给跳转入口，按实际通道标注结果及排名分。
2. **修复坐标与状态。** 优先复用当前文件解析、`documentIds`、文件行段回读和授权 API。分句保留原文起止偏移，统一映射到流式读取的物理行坐标。修正 SIMD 重叠区计数后才把其结果用作跳转。先对单文档灰度重分块，核验内容哈希、召回、引用版本、跳转，再评估受影响 TXT 的重分块范围。把搜索栏绑定到同授权和同知识库范围的轻量状态，复用 SQLite 计数、词法状态和活动向量代。对模型保留绑定、可用、已加载三个独立维度。将昂贵统计留给诊断请求，在状态请求中对每库保留超时和失败，避免同步重复发起。具体展示由 loading、ready、empty、partial、error 等实际状态决定。
3. **修复覆盖缺口。** 先查近期向量作业及模型路由日志，再确认目标规格、可用磁盘及当前写入负载。经授权和单库快照后，优先用现有异步影子重构给默认库补齐向量，显式指定验证过的 `local_bge-m3`，重构应通过覆盖、维度、数值和代切换门禁。已有 `GetChunksMissingVectorsAsync` 读取 `c.text`，忽略 `text_blob` 和启用状态，不能直接作为压缩数据补齐器。产品若允许「平衡」降级，应显式传递策略并展示真实完成通道和原因，严格语义模式继续保留拒绝行为。默认库当前没有可回退的上一向量代，首次恢复前应备份并确认恢复步骤。

复用现有按文档检索、SQLite FTS5、模型路由、影子重构和 .NET/Vue 测试基础设施即可。替换向量数据库和引入另一套全文索引都需要重接权限、文件坐标和作业生命周期，对当前三项故障的最小修复无必要。界面与 API 修复可回退到经核验的上一镜像，数据修复须使用单库备份或重构后确认可用的上一向量代。回退后验证其他库、文档版本、源挂载和搜索结果，避免对整卷做恢复。

[文档授权读取](../Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.Documents.cs#L34) · [向量影子重构](../Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseService.cs#L1752)

## 6. 验收和防回归门禁

| 门禁 | 正例 | 反例与必须观测的结果 |
| --- | --- | --- |
| 分块坐标 | 合成 125 行无空行 TXT，第 99 行放唯一锚点。LF 与 CRLF 都经同步、持久化、召回，断言命中块范围覆盖 99，回读包含锚点，流式点击定位到块的正确范围。 | 真实首行仍允许 `1–1`。后续块不得继承段首单点。覆盖同一行多句、跨行一句、单句强拆、重叠、中文与代理对。缺失或越界坐标不可跳。无权文档返回 403，同名文档不得串库。 |
| 单文件扫描 | 字节扫描与逐行／正则扫描应返回相同行号和次数。 | 在 64 KiB 读取边界前后放换行和跨块查询字符串，覆盖短读、最后一块与 LF／CRLF。漏计换行、重复计数或跳到不含锚点的行均失败。 |
| 命中展示 | 词法、向量和混合结果分别按实际通道呈现。RRF 分按排名分处理。 | `RRF=0.0041` 不渲染成相似度 `0%`。宽松候选和明确未命中保留区别。桌面与窄屏共测。 |
| 状态与检索同范围 | 两个不同库、一个纯词法库、一个有完整向量的混合库。切换全部／单库范围后显示对应计数，切换返回曾激活页面时不被迟到的旧响应覆盖。 | 首次加载、超时、401、单库失败、真实空库、全局嵌入禁用、旧索引空但知识库非空分别有明确状态。禁止越权库进入聚合。状态接口测试应断言从轻量路径取得数据并在 client timeout 内给出可用结果或有界失败。 |
| 向量覆盖与扇出 | 完整覆盖的混合库可参与严格检索；复用查询快照做范围内启用切片覆盖核验。 | 零向量、缺一条、错误维度、模型异常、同步在重构中途新增块、取消、多库部分失败及单库全失败分别断言 HTTP 与执行摘要。显式降级只能报告实际词法操作，即使结果为空。停用或无权数据不得影响已授权范围。作业失败不得切换活动代。 |
| 发布核验 | 对照程序集版本、镜像摘要、前端模块字节和 ETag，HTTP／IPC 使用同一检索与状态契约。拿本次原句复验回读、检索状态和单库严格检索。 | 模块或版本漂移、状态请求超过已定 SLO、缺乏源回读验证、向量覆盖门禁未通过均不得据健康接口宣告验收。 |

## 7. 实现与契约

| 切片 | 当前工作区行为 |
| --- | --- |
| 阅读器 | 强制分句和截断按实际消费的字符推进原文行游标。UTF-8 字节扫描统计上轮暂留的重叠前缀，处理恰好整块 EOF、CRLF 边界及跨块非重叠匹配。已绑定的阅读器只在当前库和文档 ID 下召回，显示真实通道，并回读核验坐标后才启用跳转。路径入口使用授权单文件全文搜索，当索引坐标不可用时同样使用全文精确匹配。移除了全局 BM25 加文件名子串匹配及当前窗口伪全文兜底。 |
| 状态 | `GET /api/knowledge-base-search/status` 返回可访问的启用库。每库有 `status`（`available`、`unavailable`、`restricted`）、可空的 `documentCount`、`chunkCount`、`vectorizedChunkCount` 和 `lexicalStatus`。受源权限限制的身份不取得全库计数。向量覆盖按启用切片与向量表的匹配计数，同一个 SQL 快照读取三个计数。旧 `/api/ai/status` 保留既有调用契约，其跨库聚合也改用轻量计数。搜索页只请求知识库状态，按所选库汇总，显示加载、不可用和真实零值。 |
| 降级 | 搜索页的「平衡」发出 `mode=auto, allowDegrade=true`，「词法」发出 `mode=lexical, allowDegrade=false`。严格 API 请求保持覆盖拒绝。存储快照记录实际执行通道以及向量覆盖门禁，空命中时也能区分运行过索引和跳过该通道。对外原因码使用 `vector_coverage_incomplete`、`index_degraded` 或 `recall_failed`，异常细节进入服务端日志。 |

Reader 的旧索引切片仍可参与检索。坐标无法回读验证时显示「行号未验证」，不会用第一行兜底。只携带文件路径的入口缺少受权文档 ID，使用单文件原文搜索。状态栏的模型规格代表绑定，索引覆盖和全局配置分别显示。这次更新未部署，也未运行生产重分块、重索引或数据回退。

数据表结构未变。回退代码可恢复本次涉及的前端与后端版本，配套回退知识库状态响应的消费者。若后来执行重分块或重构，则须按前面的单库备份与索引代方案另行回退。工作区已有的调查证据不依赖新状态字段。

[分块与行坐标](../Business/ReferenceRAG.Business/Features/Chunking/Services/MarkdownChunker.cs#L631) · [阅读器位置校验](../Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderSearchEngine.js#L30) · [状态响应](../Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchContracts.cs#L302) · [轻量存储计数](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L366)

### 本地验收

| 实际命令 | 退出码 | 结果 |
| --- | ---: | --- |
| `dotnet build ReferenceRAG.slnx -c Release --no-restore --verbosity quiet` | 0 | 解决方案构建成功，0 错误、165 条编译器及分析器警告。 |
| `dotnet test tests/ReferenceRAG.Tests -c Release --no-build --no-restore --verbosity quiet` | 0 | 886 通过，48 跳过，0 失败。额外的相关用例过滤执行为 84 通过。 |
| `dotnet test tests/ReferenceRAG.Host.Tests -c Release --no-build --no-restore --verbosity quiet` | 0 | 632 通过，0 跳过，0 失败。 |
| 在前端目录运行 `node check.mjs` | 0 | 87 个 JS 模块与 25 个 Vue 模板通过检查。 |
| 在前端目录运行 `node --import ./tests/importmap-loader.mjs --test tests/*.test.mjs` | 0 | 基线 237 通过，变更后 240 通过，0 失败。 |
| 在前端目录运行 `node tests/e2e-graph-explorer.mjs` | 0 | Edge 无头浏览器 1440px 和 390px 均通过。覆盖状态显示、仅一次知识库状态请求、平衡模式降级、融合分显示和阅读器陈旧坐标禁止跳转。 |
| 对每个已跟踪变更文件运行 `pwsh -NoProfile -File scripts/security-scan.ps1 -TargetPath <文件>` | 0 | 检查 19 个文件、15,654 行，0 违规。原调查文档仍未跟踪，另行直接检查文档和所有变更文件的凭据字面量模式，0 匹配。 |
| `git diff --check` | 0 | 无空白错误。 |

实现前，新增的行号和扫描用例复现 4 个失败，新增的平衡模式用例复现 1 个失败。迭代中修正了流 API 命名参数、测试对覆盖异常的精确类型断言、前端旧状态客户端残留和浏览器测试的 PascalCase 请求契约。一次并行 Debug 构建因测试占用 DLL 返回 1，待测试退出后使用 Release 输出重新验证。最终本地门禁没有失败项。

性能对照使用同一条计数 SQL 和隔离内存 SQLite，构造约 213 万个切片及孤儿、停用向量。只统计 1 个合法覆盖，执行计划使用启用切片覆盖索引和向量到切片的主键关联，整个夹具没有正文列，证明状态计数不需要读取或解压正文。生产状态耗时与真实文档跳转需在发布后重新验收。

变更文件按职责分组。

- 分块与文件读取，`MarkdownChunker.cs`、`SingleFileLineSearchEngine.cs`。
- 跨库契约及状态，`KnowledgeBaseSearchContracts.cs`、`KnowledgeBaseSearchService.cs`、`KnowledgeBaseModels.cs`、`IKnowledgeBaseStorage.cs`、`SqliteKnowledgeBaseStore.cs`、`AIQueryController.cs`。
- 前端客户端与页面，`app/api/index.js`、`ReaderSearchEngine.js`、`Reader.js`、`Search.js`、`lexical-search-template.js`。
- 验证，`MarkdownChunkerTests.cs`、`SingleFileLineSearchEngineTests.cs`、`KnowledgeBaseArchitectureGateTests.cs`、`reader-and-file-search.test.mjs`、`frontend-logic.test.mjs`、`e2e-graph-explorer.mjs`。

## 8. 本地 Dev 部署与 V&V

### 构建与部署基线

WebHost 部署在本机回环 `127.0.0.1:5228`，测试嵌入桩监听 `127.0.0.1:5198`。使用工作区独立产物目录 `support/artifacts/test-runs/search-vv-20261204-1796365100069/` 下的配置、日志、语料与 SQLite 数据。初次部署为 `publish`，复验部署为 `publish-v2`。两个版本都执行了解决方案 Release 全量重建，并从该次构建发布 WebHost。桌面宿主随解决方案构建，未单独启动 WebView2 或发布桌面安装包。本地 Dev 使用合成语料和测试向量，无生产连接或写入。

复验进程从 `publish-v2` 读取程序集和静态文件。健康接口为 `healthy`，运行版本和程序集文件版本均为 `1.0.51.158`，产品版本对应 `2077615`。两次发布基于同一个 Git 提交和不同的未提交工作区状态，故版本号相同。以启动命令的产物目录以及 `Reader.js`、`Search.js`、`lexical-search-template.js`、`ReaderSearchEngine.js`、`SearchHitAdapter.js` 的源码、发布文件、HTTP 响应 SHA-256 三方一致来确认复验版本。未覆盖运行目录的静态文件。

| 命令 | 退出码 | 结果 |
| --- | ---: | --- |
| `dotnet build ReferenceRAG.slnx -c Release -t:Rebuild --no-restore --verbosity quiet` | 0 | 两轮成功，最终 165 条警告、0 个错误。 |
| `dotnet publish Host/ReferenceRAG.WebHost -c Release --no-build --no-restore -o <本轮产物目录> --verbosity minimal` | 0 | 独立发布两份 WebHost 产物。 |
| `dotnet test tests/ReferenceRAG.Tests -c Release --no-build --no-restore --verbosity quiet` | 0 | 初轮重建后 886 通过、48 跳过。复验修复仅涉及前端和前端测试。 |
| `dotnet test tests/ReferenceRAG.Host.Tests -c Release --no-build --no-restore --verbosity quiet` | 0 | 两轮均 632 通过、0 失败。 |
| 前端目录 `node check.mjs` 与 `node --import ./tests/importmap-loader.mjs --test tests/*.test.mjs` | 0 | 87 个模块、25 个模板通过静态门禁。测试从初轮 240 通过增至复验 241 通过。 |
| 前端目录 `node tests/e2e-graph-explorer.mjs` | 0 | 两轮 1440px 和 390px 的本机模拟接口浏览器用例均通过。 |
| 对本轮五个已跟踪修改文件执行 `pwsh -NoProfile -File scripts/security-scan.ps1 -TargetPath <文件>` | 0 | 五个文件实际被扫描，另直接扫描未跟踪的调查文档，均无发现。 |
| `git diff --check` | 0 | 无空白错误。 |

### Verification 与 Validation 追踪矩阵

| 编号 | 类型 | 判定与实测证据 | 结论 |
| --- | --- | --- | --- |
| V01 | Verification | `GET /api/system/health` 返回 `healthy` 与正确版本。五个相关模块 HTTP 200，哈希与源码、产物一致。初版验收数据在复验进程里仍可查询。 | 通过 |
| V02 | Verification | 缺向量测试库严格混合检索返回 503。相同范围允许降级时为 200，`indexDegraded=true`，原因码 `vector_coverage_incomplete`，完成通道仅 `lexical`。 | 通过 |
| V03 | Verification | 按文档检索只能携带一个库。跨两库带文档 ID 返回 400，单库不存在的文档范围返回 403。 | 通过 |
| V04 | Verification | 内置浏览器复验的桌面刷新、搜索、定位、阅读器刷新、窄屏刷新及窄屏搜索共记录 315 个 CDP 响应或失败事件，事件未截断，无非预期 HTTP 4xx/5xx 或非取消的请求失败。新开页 SignalR 到达 `connected`，Console error/warn 为 0。 | 通过 |
| V05 | Verification | 内置浏览器实际布局，1440px 搜索及阅读器根宽度均为 1440px，390px 搜索及阅读器根宽度均为 390px。 | 通过 |
| A01 | Validation | 文件连接器实际同步一篇 5,500 行 CRLF 文档。UTF-8 SIMD 与正则扫描均唯一命中第 **1060** 行，范围回读包含原句。跨库搜索中的同一原句命中 **1051–1063** 行。 | 通过 |
| A02 | Validation | 两个不同知识库存在同名文件。浏览器选择航海库后，状态从全部三库变为单库一个文件，点击目标结果按该库的文档 ID 打开，行号为 1051。语义定位显示验证过的 **1051–1063** 行和「词法召回」。 | 通过 |
| A03 | Validation | 阅读器刷新后保留身份参数与请求行号。独立验证 SPA 历史返回，搜索页保留查询原文。浏览器整页刷新会重建搜索页的内存状态。 | 通过 |
| A04 | Validation | 平衡模式真实调用 API，向量覆盖缺失时仍返回词法命中并显示降级。新查询的 API 证据同时出现 `earlyPruned=true` 和已完成的 `embed.infer`，复验 UI 只显示「词法召回早停」。 | 通过 |
| A05 | Validation | 独立测试库由现有异步重构作业通过回环嵌入桩写入 1 条 16 维向量。严格语义请求实际只执行 `vector` 并命中同一文档。随后回退到原纯词法代，活动向量数恢复为 0，文档 ID 保持一致。 | 通过 |

### 发现、修复和回退

- Windows 首次把 `--urls` 交给已发布应用时进入了现有 Windows 服务命令分发，进程退出却未监听。用隔离配置文件指定回环地址，再以无服务命令的普通进程启动。未触发 UAC 或安装服务。
- 首轮浏览器点击知识库检索结果走了文件名路由。该路径能打开单一候选，但丢失了库与文档身份。新增适配器测试先复现失败，随后让带引用的结果使用 `kbId/documentId`，阅读器的 ID 路由同时传递行号、高亮和正则参数。完成第二轮完整重建后，用同名文件对照复验。
- 级联早停发生在单库召回阶段，可能晚于全局查询向量生成。原界面对整个请求宣称跳过向量推理，现改为标明词法召回早停。复验模型隔离使用确定性嵌入桩并显式提供可核对的 16 维查询向量，不代表生产 BGE 或 GPU 性能通过验收。
- 切换监听进程时旧打开页记录过 SignalR 协商失败。复验在新页确认连接恢复，并且实际操作期间无新增 Console error/warn。发布后的生产状态耗时、原文件、真实模型与桌面 IPC 尚未验收。

如需回退本地 Dev，先以 `pids.json` 和监听端口核对并停止本轮 Web 进程，再用同一隔离数据配置将内容根切回 `publish` 并无服务参数启动。无需移动生产数据或覆盖任何静态资源。A05 的向量回退只发生于独立验收库。
