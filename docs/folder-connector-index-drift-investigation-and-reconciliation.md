# 文件夹连接器索引漂移调研与修复方案

调研日期为 2026-11-25。范围包括生产差异复盘、仓库与行业方案调研、修复设计和回归门禁。2026-11-26 的正式环境执行与验收记录见[文末](#notes---note-正式环境对账记录)。

## 结论

为文件夹连接器增加**连接器级全量对账**。用经过完整性校验的磁盘清单与知识库文档清单计算差异，沿用现有同步作业提交新增和修改，在同步成功并完成复核后按候选清单清理旧索引。首版默认预览，暂缓启用自动清理，不新增常驻服务、云存储或 NuGet 依赖。

根因在于当前文件夹扫描只能发现现存文件，无法从一次扫描推导已经消失的旧路径。生产页面的计数差异暴露了这个问题。产品验收应检查路径集合和检索结果是否收敛，数字相等只说明两个集合大小相同。

## 实现入口与执行边界

- 在知识库编辑面板打开已启用的文件夹连接器，选择 **对账预览**。预览展示旧索引、磁盘新增、更新、规则排除、歧义和已知解析失败。数据源的物理探查展示磁盘匹配数与列表的索引文档数。
- `GET /api/knowledge-bases/{id}/connectors/{connectorId}/reconciliation` 返回只读清单。可传 `includeExcluded=true` 重新生成包含规则排除项的计划。执行走既有 `POST /api/knowledge-bases/{id}/jobs`，请求带对应的 `connectorId`、`reconciliationToken`、`confirmReconciliation` 和 `includeExcluded`。普通同步只处理现有文件，清理需通过对账计划提交。
- 对账预览和执行均支持 `deferredPaths` 与 `retainedIndexPaths`。前者只接受本次预览中仅磁盘存在的完整相对路径，后者只接受仅索引存在的完整相对路径。两者均绑定到同一预览令牌，使用任一参数都需要显式确认。 [对账计划及校验](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/FolderReconciliation.cs#L131)
- 默认达到 100 条或占连接器索引 20% 即要求额外确认，配置项为 `Indexing.ReconciliationConfirmationCount` 和 `Indexing.ReconciliationConfirmationRatio`。空匹配集存在清理候选、以及显式纳入规则排除项时也需要确认。单批最多处理 50 条，清理索引不会删除源文件。
- 预览令牌绑定连接器配置、磁盘修订清单、挂载标识和索引快照。遇到过期或执行中断时重新预览剩余差异，已提交批次保留。Linux 将覆盖根路径及其内部挂载都纳入校验。若无法确认根路径所在的卷或挂载，清理不可用。
- 此功能没有引入数据库迁移或依赖。试点及备份恢复方案见下文，开发验证使用临时目录和临时知识库。

## 生产证据

| 核对项 | 结果 |
| --- | --- |
| 数据源 | `Notes - Note`，目录 `/lwt/r7/BackUp/D/D/Notes/Note` |
| 挂载范围 | 1 个知识库 `Notes`（`40745ffb28444648`），1 个连接器（`0b6059c58d6f4809`） |
| 磁盘探查 | 共 12,014 个文件，其中 6,770 个符合当前规则，含 6,732 个 Markdown、27 个文本、11 个 PDF |
| 索引 | 8,154 条文档记录、186,931 个切片。文档 ID 和 `Locator` 均无重复 |
| 按绝对路径逐项比对 | 共同 3,669，索引独有 4,485，磁盘独有 3,101。净差为 4,485 − 3,101 = 1,384 |
| 目录重组迹象 | 2,578 对差异路径只差新增的 `Note/` 前缀。抵消这些成对路径后，剩下 1,907 条索引独有和 523 条磁盘独有。路径配对未鉴定内容是否相同，剩余路径的历史变动原因未核实 |

通过生产 `GET /api/Sources` 核对挂载和汇总数，通过 `GET /api/Sources/{name}/scan` 核对探查数，分别用 `/files` 和限定 `connectorId` 的 `GET /api/knowledge-bases/{id}/documents` 分页取得两侧清单。验证了两侧分页总数、文档 ID 与磁盘路径去重、探查后缀统计和样本路径。比对使用区分大小写的 `Locator`，因为有两条 PDF 的 `SourceKey` 拼接路径与实际定位字段不同，且只有 `Locator` 能在本次磁盘清单中匹配。只有生产只读请求，无同步或数据变更。

### 代码层原因

1. 数据源列表按目录路径对各连接器的 `documents` 和切片计数求和。磁盘探查现场递归枚举，应用当下的匹配和排除规则。生产只有一个连接器，本例排除了跨库重复计数。 [列表聚合](../Host/ReferenceRAG.ApiHost/Controllers/SourcesController.cs#L87) · [磁盘探查](../Host/ReferenceRAG.ApiHost/Controllers/SourcesController.cs#L839) · [连接器计数](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L3126)
2. `LocalFolderConnector.ScanAsync` 为现存文件生成 `Upsert`，根目录不可达时结束迭代。同步工作者虽然请求 `FullScan` 并处理显式的 `ChangeKind.Delete`，但扫描结束后没有用索引旧集合做差集。目录内搬动会让新相对路径成为另一条文档键，旧键可以继续留在索引。 [连接器扫描](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Connectors/LocalConnectors.cs#L35) · [同步工作者](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/KnowledgeBaseSyncWorker.cs#L79)
3. 探查、连接器文件列表和同步分别枚举文件，现有代码在模式、排除、大小写或错误处理上存在差异。生产分页清单在本次与探查统计一致，后续设计不能假定这种一致性天然成立。尤其要区分权限导致的漏扫、规则变化及真实消失。 [连接器文件列表](../Host/ReferenceRAG.ApiHost/Controllers/SourcesController.cs#L405) · [探查过滤](../Host/ReferenceRAG.ApiHost/Controllers/SourcesController.cs#L854) · [同步过滤](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Connectors/LocalConnectors.cs#L47)

## 行业方案与可借鉴的库

| 方案 | 删除与收敛机制 | 本项目取舍 |
| --- | --- | --- |
| Azure AI Search Blob 索引器 | 原生软删除或自定义元数据作为删除信号，需在删除标记仍可观察时完成同步。目录重命名可能需要更新文件时间戳才能触发重索引 | 借鉴显式删除证据和稳定输入范围。本地挂载目前没有统一的软删除标记。 [Azure 文档](https://learn.microsoft.com/en-us/azure/search/search-how-to-index-azure-blob-changed-deleted) |
| Amazon Bedrock S3 连接器 | 数据源同步涵盖新增、修改和删除 | 借鉴让一次同步覆盖三类变更，以及按连接器限制作用域。接入 S3 会改变本地挂载和部署方式。 [Bedrock 文档](https://docs.aws.amazon.com/bedrock/latest/userguide/s3-data-source-connector.html) |
| LangChain Python Indexing API | 用 `RecordManager` 跟踪索引状态，支持 `incremental`、`full` 和 `scoped_full`。官方特别警告全量清理要求加载器交付完整数据集 | 借鉴按作用域记录键并在全量成功后清理。现有 SQLite 文档表已经提供身份与状态，直接引入 Python 库会增加运行时与存储适配。 [LangChain API](https://reference.langchain.com/python/langchain-core/indexing/api/index) |
| rclone | 对账式同步提供 dry-run，I/O 错误时默认保留目标文件，并支持将删除延后 | 借鉴先预览、成功后清理和错误时保留。目标为派生索引，应通过现有存储接口删除。 [rclone sync](https://rclone.org/commands/rclone_sync/) · [删除时机](https://rclone.org/docs/) |
| .NET `FileSystemWatcher`、Watchman | watcher 提供实时事件，但可能因缓冲溢出丢失事件。Watchman 有时钟游标，并在失去同步时重新扫描 | 已有 watcher 可用作排队提示。完整清单仍负责判断收敛。当前规模下不引入额外 Watchman 守护进程。 [.NET API](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemwatcher) · [Watchman 查询](https://facebook.github.io/watchman/docs/cmd/query.html) · [Watchman recrawl](https://facebook.github.io/watchman/docs/troubleshooting) |
| `Microsoft.Extensions.FileSystemGlobbing` | .NET 官方 NuGet，支持 include/exclude 和显式比较规则 | 可用于将来扩展相对路径 glob。目前仓库未显式引用，现有简单模式可用 BCL 匹配。迁移前需验证旧规则兼容，扫描完整性仍由应用判定。 [.NET glob 文档](https://learn.microsoft.com/en-us/dotnet/core/extensions/file-globbing) |

## 当前系统可复用的基础设施

| 基础设施 | 复用方式与边界 |
| --- | --- |
| 本地连接器、作业队列和状态机 | 在现有同步入口中增加预览和受管应用阶段，复用取消、进度与终态。队列当前由后台工作者顺序处理，应用阶段仍需校验排队期间的连接器配置和索引代次。 [作业队列](../Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseJobQueue.cs) · [作业工作者](../Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseJobWorker.cs#L36) |
| `Microsoft.Data.Sqlite`、每库 `kb.db`、存储租约 | `documents` 已按 `(connector_id, source_key)` 唯一约束。实现窄查询只读取 `id`、键、定位字段、版本和所需状态，复用存储与写入保护。公开文档列表按更新时间分页且计算切片数，适合人工核验，作业内部宜直接使用稳定快照。 [依赖声明](../Directory.Packages.props#L20) · [文档身份](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L120) · [现有列表查询](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L2905) |
| 单文档删除和图谱接口 | `DeleteDocumentAsync` 在事务中按连接器和键删除文档、切片、向量和全文索引，并使影子记录失效。复用此删除路径，增加待删版本和索引代次校验。现有图谱另行写入，文件节点直接用 `SourceKey`，图谱清理需补上同库跨连接器同键保护，以及失败后的重试或同事务提交。 [事务删除](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L2258) · [图谱键](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/KnowledgeBaseSyncWorker.cs#L250) · [图谱删除](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L2568) |
| 连接器挂载漂移与 watcher | `ReconciliationJob`、`ReconcileAsync` 可借鉴后台调度和报告形式，当前检查的是根目录及挂载关系。项目已有 `FileSystemWatcher` 事件与防抖，自动索引消费走既有 `FileIndexPipeline`。先验证事件能映射到指定知识库连接器后，再接入受管同步。 [挂载漂移检查](../Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseService.cs#L328) · [监听实现](../Infrastructure/ReferenceRAG.Infrastructure/Features/FileMonitor/Services/FileMonitorService.cs#L450) · [自动索引入口](../Business/ReferenceRAG.Business/Features/Indexing/Services/AutoIndexService.cs#L18) |
| 备份与测试基础 | 复用知识库在线备份和恢复接口，以及 xUnit 的临时目录、真实 SQLite 测试。连接器整库级联清理适用于显式清空连接器，文件级对账使用逐候选删除。 [备份和恢复](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/KnowledgeBaseStorageManager.cs#L161) · [连接器清理实现](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L3070) · [架构门禁测试](../tests/ReferenceRAG.Tests/KnowledgeBaseArchitectureGateTests.cs) |

## 推荐落地方案

### 1. 统一清单和身份规则

- 以 `(knowledgeBaseId, connectorId)` 限定作业范围。同一物理目录在其他库的索引独立对账。对文件夹连接器，将探查、文件列表和作业接到同一清单生成逻辑，统一模式、跳过条件、路径分隔符、大小写和符号链接边界。保留旧模式契约，先用兼容性用例覆盖 Windows、Linux 和真实挂载。
- 清单同时记录匹配路径、文件修订信息、是否完整和失败目录。扫描必须能够报告枚举中途异常。根目录或挂载不可验证、子目录权限失败、I/O 错误、取消，以及磁盘清单中同键冲突或意外越界，均阻断本次连接器清理。空目录单独复核挂载及范围，尤其防止挂载卸载后露出空目录。
- 磁盘侧以根目录内的规范相对路径生成键。索引侧保留原始 `SourceKey` 作为库内更新和删除身份，`Locator` 用于确认真实磁盘位置。两者不一致时先做唯一匹配。可唯一定位到现存文件的旧记录保留或按专门流程修复。单条历史索引记录有歧义或越界时，保留该记录及与其身份相关的候选，交人工核对。禁止将全局小写化或 Unicode 归一化直接用于删除授权。
- 基于同一份磁盘清单和一致的索引读取视图输出 `matched`、`diskOnly`、`indexOnly`、`excludedByRule`、`ambiguous`，将内容更新和解析失败单列。规则收紧导致移出范围的文档单独预览，其清理按显式选择执行。路径前缀配对仅供诊断，首版用普通新增与旧键清理表达重命名。

### 2. 预览和受管应用

1. **预览**生成连接器级差异和执行前提，记录根目录与匹配规则、配置修订、索引读取修订/代次及候选文档版本。复用探查入口展示两套统计与差值，独立注明扫描完整性。预览对知识库索引及磁盘无写入。
2. **执行同步**前重新读取连接器配置和索引状态。应用与同库同连接器的索引写入要协调。作业先提交新增和更新，保留已知在磁盘但暂时读失败的记录，并告知运维哪些新路径尚未入库。新增或更新遇到 I/O、解析或提交错误时，保留当前清理候选等待重试。
3. **执行清理**前重新验证清单及候选路径，确认连接器配置、根目录与挂载、索引代次及候选文档版本仍满足计划。自己的 upsert 会推进索引读取修订，应用阶段应识别该作业自身提交，候选版本校验仍在删除事务中执行。空目录、疑似换盘以及超过可配置绝对数量或比例的清理应要求显式确认本次清单。按有界批次调用连接器级删除，每批执行前复查该批路径是否仍缺失。发现路径重新出现、无法验证其缺失、快照过期或存在并发修改时，保留待处理记录，停止后续清理并重新预览。记录每批执行结果，重试时只处理仍符合条件的文档。图谱清理采用同事务方案，或持久记录后续清理并可重试，避免由进程退出留下孤立节点。
4. **收尾验证**重新计算路径差集和检索结果，记录仍存在的解析失败、规则排除和歧义。监控每个连接器的扫描失败原因、差异数、被抑制的清理数、实际清理数和重试状态。

### 3. 生产试点与回退

先上线只读预览，并用同一连接器复跑，确认仍能解释原快照的净差及两条 PDF 键差异。实际应用基于当次重新生成的清单，避免将历史的 4,485 条索引独有路径直接当作删除清单。排期执行时先使用现有接口备份对应知识库并验证恢复流程，再写入现存的新路径，最后清理确认失效的旧索引。生产操作只修改知识库索引。发现异常时停止新清理，按未执行候选继续复核；已执行部分可用当前磁盘重新索引，必要时恢复备份并根据操作窗口安排重放后续变更。

## 同类问题门禁与回归测试

**门禁应测两个不变量。** 在扫描完整、输入稳定且同步成功时，连接器的有效索引路径集合最终与当前应入库的磁盘集合一致，未入库项具有可观测原因。在清单不完整或身份有歧义时，原有索引不会因缺席推断被删除。同类原则适用于以后增加的远程分页连接器、同步游标丢失和批量导入替换。

| 优先级与测试场景 | 断言 |
| --- | --- |
| P0 · 等数不同集合、整目录搬迁 | 临时目录先写入并索引 `工作/A.md`，然后移到 `Note/工作/A.md`。预览显示一增一减且索引无变化。受管应用后旧路径在文档、切片、FTS、向量和图谱中不可检索，新路径可检索。再跑一次零差异，原文件仍在磁盘。 |
| P0 · 半途权限或 I/O 失败、丢失挂载、取消 | 用可注入枚举器模拟枚举了一部分才报错、根路径突然变空，以及取消。旧文档和检索结果保留，作业显示具体阻断原因。恢复后重跑可以收敛。另加真实空目录的显式确认分支。 |
| P0 · 新路径索引失败、旧路径重新出现、配置或版本变化 | 注入解析或提交失败、预览后旧路径重新出现、另一个作业更新文档、连接器改根或更改规则。候选保留或计划过期。重复应用同一计划不得误删新版本。 |
| P0 · 连接器隔离、键与定位分离 | 在同库两个连接器和不同库放入相同 `SourceKey`，再造两条同类 PDF 记录，旧 `SourceKey` 与可用 `Locator` 不同。只清理指定连接器的确定候选，其他域的文档和图谱保持可用，现存 PDF 不被误删。 |
| P0 · 清理部分成功后重启、下一批路径重新出现 | 在删完首批、图谱处理中或报告更新前注入故障。核对已完成与待执行记录，重试后文档、各索引和图谱均收敛。另测首批成功后下一批候选在磁盘重新出现，断言待执行批次停止、已恢复的路径保留。 |
| P1 · 匹配规则与平台约定 | 覆盖多后缀、排除目录、大小写差异、同名不同大小写、分隔符、符号链接与可访问性。探查与作业对同一清单一致，已被规则排除的文档单列，修改过滤范围后旧计划失效。 |
| P1 · API 和操作界面 | 在现有源统计测试旁加入预览完整性和权限测试，确保预览不提交作业写入、普通同步不会绕过清理门禁，列表分别反映索引记录与本次磁盘结果。验证数量或比例门槛拦截及复核后的开放路径。 |

优先在 `ReferenceRAG.Tests` 加一组真实临时目录与 SQLite 的同步工作者测试，在 `ReferenceRAG.Host.Tests` 覆盖预览与应用入口。以同库同键案例校验图谱归属，使用临时库覆盖纯词法和带向量模式。已有源计数、多库隔离、作业生命周期和连接器清理测试可随实现回归。以上为调研阶段的验收设计，试点实际执行的回归见下节。 [现有源计数门禁](../tests/ReferenceRAG.Host.Tests/SourceCountsFromKnowledgeBaseGateTests.cs) · [现有作业生命周期门禁](../tests/ReferenceRAG.Host.Tests/JobRecoveryAndLifecycleGateTests.cs) · [现有连接器清理门禁](../tests/ReferenceRAG.Host.Tests/SystemOneAndConnectorPurgeGateTests.cs)

## Notes - Note 正式环境对账记录

执行日期为 2026-11-26，范围为知识库 `Notes` 下的唯一文件夹连接器 `Notes - Note`。初始调研中，索引有 8,154 条，磁盘有 6,770 个规则匹配文件。净差 1,384 来自 4,485 条仅索引路径减去 3,101 条仅磁盘路径。旧同步只为现存路径生成更新，目录重组后的新路径会以新键入库，已经消失的旧键则继续计入索引。其中 2,578 对路径只差新增的 `Note/` 前缀。原始调研与执行使用不同时间点的清单，实际清理以执行时的重新预览为准。

### 两次热修复

| 修复与正式提交 | 失败原因与改动 |
| --- | --- |
| Markdown 准入与对账例外，`365dbf1e60f8620cc2bc58b7f543cf8088153a8d`，版本 `1.0.51.109` | 《Stream 和 byte[] 之间的转换》中的行末 C# 类型名 `Stream` 被不区分大小写的 PDF 语法正则误判。修复后仅匹配有 PDF 结构证据的 `stream` 和 `xref`，并允许在确认计划中按完整路径暂缓入库或保留旧索引。 [噪声检测](../Infrastructure/ReferenceRAG.Infrastructure/Helpers/NoiseChunkDetector.cs#L16) · [对账计划](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/FolderReconciliation.cs#L131) |
| PDF 文本提取，`77547c634d335a6027c9f1feabf11b9be443c159`，版本 `1.0.51.110` | 《新概念英语.自学导读2》是 507 页电子 PDF。嵌入字体解码产生 10,586 个不可打印 ASCII 控制字符，约占提取文本的 2.7%。用正式切片配置复现时只生成 1 个原始切片，超过 2% 乱码门槛后可用切片为 0。修复在 PDF 提取阶段去除异常控制字符，保留换行、制表符、Unicode 替换字符及原有质量门禁。正式文件修复后生成 438 个可用切片。 [PDF 提取器](../Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Extractors/PdfPigDocumentExtractor.cs#L96) · [乱码门禁](../Infrastructure/ReferenceRAG.Infrastructure/Helpers/NoiseChunkDetector.cs#L30) |

### 作业与备份

| 作业 | 正式环境结果 |
| --- | --- |
| 首轮对账 `b224146f386a4733` | `PartiallySucceeded`。新增 3,100 条、更新 6 条，索引增至 11,254 条。两个空 Markdown、一个误判的 Markdown 和一个 PDF 入库失败，作业保留了全部 4,474 条旧索引候选。 |
| 热修复后对账 `b837c91cc2e44ebd` | `Succeeded`。补录修复后的 Markdown，按新预览清理 4,473 条旧索引。暂缓两个空 Markdown 和新路径 PDF，保留旧 PDF 索引供检索。作业后有 6,782 条索引，其中 6,781 条与磁盘匹配。 |
| 新 PDF 补录 `feb536157e22403c` | `Succeeded`。仅补录 `Note/5 英语/新概念/第2册/新概念英语.自学导读2.pdf`，旧 PDF 索引仍可检索。补录后索引总数为 6,783 条，先验证新路径正文命中，再备份。 |
| 旧 PDF 清理 `5a47a0d413f8487f` | `Succeeded`。备份后重新预览，确认只清理 `5 英语/新概念/第2册/新概念英语.自学导读2.pdf` 的旧索引，无新增或更新。两个空 Markdown 继续暂缓，规则排除项始终未纳入清理。 |

| 备份时点 | 正式宿主位置与验证 |
| --- | --- |
| 首轮对账前 | `/mnt/disk1/domains/Docker/dc/referencerag/backups/notes-reconcile-20261126-145658-1lZA2a/kb.db` |
| 批量清理前 | `/mnt/disk1/domains/Docker/dc/referencerag/backups/notes-reconcile-20261126-184256-YqaqaU/kb.db`。SQLite `quick_check=ok`，备份含 11,254 条连接器文档。 |
| 旧 PDF 清理前 | `/mnt/disk1/domains/Docker/dc/referencerag/backups/notes-pdf-reconcile-20261126-211833-SKyK8w/kb.db`。SQLite `quick_check=ok`，备份含 6,783 条连接器文档，旧、新 PDF 分别有 6,967 和 438 个可用切片。 |

两个剩余 Markdown 在磁盘上均为 **0 字节**，解析器返回 `EmptyDocument`，没有正文可供切片。它们仍符合后缀匹配规则，本次通过 `deferredPaths` 暂缓入库，原文件保留。以下两个路径仍列在最终清单的仅磁盘项中。

- `Note/1 工作/笔记/技术发展历史/前端设计规范/分区排版/机场、街道指示系统设计.md`
- `Note/1 工作/笔记/技术发展历史/前端设计规范/界面框架/苹果Human Interface Guidelines设计系统.md`

### 回归测试与正式验收

- 第一次热修复的提交验收通过 17 项核心门禁和 3 项 Host 控制器测试。核心门禁覆盖目录迁移、差异例外及 PDF 噪声判定，验证行末 `Stream` 可以作为正常内容通过，真实 PDF 结构仍被拦截。 [对账门禁](../tests/ReferenceRAG.Tests/FolderReconciliationGateTests.cs) · [PDF 门禁](../tests/ReferenceRAG.Tests/PdfParsingAndScannedDocumentGateTests.cs) · [Host 控制器测试](../tests/ReferenceRAG.Host.Tests/KnowledgeBasesControllerTests.cs)
- 第一次热修复上线后，正式环境版本为 `1.0.51.109`，健康接口返回 HTTP 200。限定修复后的 Markdown 路径查询 `Stream` 命中 2 条。迁移后的语法笔记新路径可检索，已清理的旧路径无命中，保留的旧 PDF 路径仍可检索。
- 第二次热修复的回归用例用合成 PDF 的 `ToUnicode` 映射复现非法控制字符，并断言保留正文、页标记与 Unicode 替换字符。新增用例在修复前因仍含 `U+0001` 失败，修复后通过。提交前复跑 `PdfParsingAndScannedDocumentGateTests` 和 `FolderReconciliationGateTests`，共 18 项通过。 [字体映射回归用例](../tests/ReferenceRAG.Tests/PdfParsingAndScannedDocumentGateTests.cs#L144)
- 正式环境最终运行 `1.0.51.110`。镜像 `referencerag:deploy-77547c634d33`、运行程序集的版本元数据和远端 `master` 的完整提交哈希一致。容器状态为 `running / healthy`，重启计数为 0，`GET /api/system/health` 返回 HTTP 200。
- 最终有 6,782 条索引，全部与当前磁盘路径匹配。磁盘有 6,784 个规则匹配文件，两个仅磁盘路径为暂缓入库的空 Markdown，索引独有路径为 0。PDF 按文件名查询只返回新路径，按书名、`Lesson`、`练习` 和 `课文` 检索，新路径各命中 5 条，旧路径均无命中。PDF 的 SHA-256 与操作前一致。
