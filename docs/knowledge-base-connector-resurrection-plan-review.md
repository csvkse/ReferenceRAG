# 知识库连接器重启复活方案审核

日期：2026-12-13  
审核对象：[调查与修复建议](knowledge-base-connector-resurrection-after-restart-investigation.md)  
范围：只读核对源码、契约、数据状态和现有门禁；本次未修改原方案或业务源码。

## 审核结论

**结论：有条件通过根因方向；当前方案不宜直接按文中止损和迁移改造步骤实施。**

源码支持“删除后的连接器可被启动期旧源迁移器重新插入”这一机制，但现场配置尚未核实。原方案对删除的副作用、双端启动时序、回滚数据边界和跨知识库删除契约覆盖不足；另外，“双权威”描述与项目既有领域约定冲突。建议先修订决策和验收边界，再进入实现评审。

未发现必须引入第三方迁移库的理由。项目已有 SQLite `CatalogStore`、路径唯一索引、幂等 `EnsureConnectorAsync`、配置管理器与来源投影/对账逻辑；优先复用这些设施，并为目录迁移补充明确持久化状态和事务边界。

## 实施后的审核状态

本次已按上述优先级完成局部实现：迁移完成态与连接器导入在 SQLite 事务中提交；Web/Desktop 宿主等待迁移完成；服务层校验 connector 的 KB 归属；级联清理失败不再继续删除目录行。剩余限制是没有在截图对应实例验证实际配置和镜像，且级联清理仍是知识库页删除的显式默认行为。

审核发现的内部服务地址已从调查文档中移除。删除语义提示、迁移事务和启动顺序建议已反映到实现；测试/构建结果见调查文档的实施更新和任务交付。回滚/生产发布未执行。

## 事实与假设

### 已由源码确认

1. `RagWebHostExtensions.UseRagEndpoints` 在 Web 和桌面共用的启动路径上，以未等待的 `Task.Run` 调用 `LegacySourceMigrator.MigrateLegacySourcesAsync`；WebHost 与 DesktopHost 都调用 `UseRagEndpoints`。
2. 迁移器读取 `ConfigManager.Load().Sources`，选择第一个启用知识库（否则第一个库），对该库缺少的源路径调用 `CatalogStore.SaveConnectorAsync`。`_migratedState` 是进程内静态字段，不能跨进程重启保存完成状态。
3. 知识库页删除按钮显式传 `cascade=true`；`KnowledgeBaseService.DeleteConnectorAsync` 先尝试清理该连接器在该知识库的索引数据，再删除 catalog 连接器记录。因此“仅删 catalog 行”不是完整的 UI 行为描述。
4. `CatalogStore` 已有 `(knowledge_base_id, path_key)` 唯一索引；`EnsureConnectorAsync` 也有路径规范化与并发冲突回查逻辑。
5. 项目现有领域注释明确称 `connectors` 为事实、`config.Sources` 为投影。来源管理新增源的代码会写入配置并调用 `EnsureConnectorAsync`，不是所有新挂载都依赖启动期迁移器。
6. `catalog.db` 是跨知识库的共享目录，知识库索引/语料通过存储管理器按库管理。建议修复不得把全局迁移状态误建成单个知识库私有状态。

### 仍是现场假设

- 截图中的 `Temp` 对应一个仍留在持久化 `ReferenceRAG:Sources` 中的旧路径；截图本身不能证明这一点。
- 运行容器与当前工作区源码、当前本地 Linux 发布产物一致；已有产物的时间戳不能证明部署关系。
- 用户希望“仅解除某知识库挂载”还是“删除目录源及其索引内容”。UI 当前把知识库页删除定义成级联物理清理，这与口语中的“从知识库删除”可能不等价。

## 问题清单

### P1 — 删除路径包含索引数据级联清理，止损建议缺少数据保护边界

**证据：** `KnowledgeBases.js` 删除确认文字明确包含“彻底清理”历史文件、切片和词法/向量索引，调用时传 `true`；服务随后调用 `PurgeConnectorDataAsync`。原方案把删除概括为只删除连接器记录，且建议改走“源管理”删除，但后者也会移除全局 `Sources` 项，并可能对多个库解绑或删除索引数据。

**影响：** 用户若照止损步骤操作，可能清除可重建成本较高的已索引数据，或影响其他知识库关联。级联清理异常还会被服务记录 Warning 后继续删除 catalog 记录，行为并非原子回滚。

**改进：** 区分“解绑单库连接器”“删除全局源投影”“清除索引数据”三个动作；现场止损前先核对目标 connector、所有 KB 引用和 `cascade` 语义。需要保留索引时禁止调用当前级联删除按钮；优先采取有备份的旧配置核实/修正和受控重启步骤。实现方案应定义数据保留策略、部分失败结果和可观察反馈。

### P1 — 启动期迁移与删除并发，单独增加 marker 仍有竞态

**证据：** 迁移器由 `Task.Run` 发起且调用方不等待；API 在 `UseRagEndpoints` 返回后继续启动。WebHost 和 DesktopHost 都经过该注册路径。用户可能在迁移读取配置或判重之后、写入 connector 之前删除连接器，迁移随后仍会补写。

**影响：** 即使持久化“一次迁移完成”标记，当前进程中的迁移与用户删除仍可能竞争；Web 和桌面并存时，进程内 `_migratedState` 也不能协调多个宿主进程。

**改进：** 把迁移作为显式启动阶段并等待完成后才开放可变更操作；或使用跨进程数据库锁/事务和明确的迁移状态机。若允许运行中删除，确保删除与迁移对同一 catalog 状态串行化。定义 `NotStarted → Running → Completed/Failed` 状态，只有完整成功时才提交完成态；失败可安全重试且不会留下“已完成但未导入”的状态。

### P1 — 删除 API 未在服务层验证 connector 与路由 knowledgeBaseId 的归属

**证据：** API 从路由接收 `id` 与 `connectorId`，但服务的 `DeleteConnectorAsync(knowledgeBaseId, connectorId, ...)` 最终用 connectorId 调用全局 `CatalogStore.DeleteConnectorAsync`；删除前仅按 connectorId 查询，没有校验 connector 的 `KnowledgeBaseId == id`。当请求方有路由 KB 的写权限且获得另一个库的 connectorId 时，可能删除另一库的 connector 元数据。`cascade=true` 时数据清理使用路由库的存储 lease，进一步可能造成错误清理范围。

**影响：** 跨知识库授权边界和数据完整性风险，与“重启复活”不同，但修复/验收这一删除契约时必须一并纳入。不能假设随机 ID 本身是授权机制。

**改进：** 在服务层按 `(knowledgeBaseId, connectorId)` 原子读取并验证归属，再在同一边界执行级联清理和目录删除；不匹配时返回一致的 NotFound/拒绝结果。补充“有 KB-A 权限、传 KB-B connectorId”的负例，验证 B 的 connector 与索引均保持不变。

### P2 — “双权威”根因表述不符合现有架构契约

**证据：** `KnowledgeBaseService.ReconcileAsync` 注释写明 `connectors（事实） vs config.Sources（投影）`；来源列表由配置项投影并叠加 catalog 连接器。启动迁移器确实会反向导入旧数据，但它是兼容迁移入口，不代表长期两边都应作为挂载权威。

**影响：** 将根因写成两套长期权威容易诱发双向同步、墓碑、配置删除和多库共享语义同时叠加，扩大状态面。

**改进：** 根因改述为“启动期兼容导入没有可持久化的迁移完成/删除语义，导致旧投影在每次新进程启动时重新转成事实”。目标架构保持 catalog 单一事实源；`Sources` 作为兼容投影时，明确哪些 API 仍负责更新它。

### P2 — marker 与 tombstone 方案尚未明确边界，存在过度设计和漏迁风险

**证据：** 原方案同时提出全局迁移完成标记、路径级删除墓碑、移除旧配置项和长期停用导入，但未给出状态优先级、迁移版本升级策略、事务 API 或不同知识库共享同一路径时的规则。

**影响：** 仅加全局 marker 可能漏掉首次迁移失败或仍待迁移的旧源；只加 tombstone 会引入路径规范、清除时机、跨库引用与重挂载语义。两者都实现可能重复表达同一删除状态。

**改进：** 首选最小方案：单一持久化迁移版本/完成态，针对存量实例进行一次受控盘点；完成后不再自动导入旧清单。只有在必须支持持续读取旧清单的明确需求下，才增加 tombstone。新来源的正常新增路径已通过显式 API 调用 `EnsureConnectorAsync`，因此先审查其他旧配置写入者，确认无需增量导入后再决定是否需要墓碑。完成态与本批 connector 写入必须在 SQLite 可回滚事务中提交。

### P2 — 路径别名冲突描述轻描淡写，可能中断整批迁移

**证据：** 迁移器的 `existingPaths` 直接比较 `Path.GetFullPath` 结果和原始字符串；catalog 则使用 slash/尾斜杠/小写形成 `path_key` 唯一索引。路径别名可能绕过迁移器集合判重，随后触发 catalog 唯一约束；迁移器最外层 catch 会终止本次循环。

**影响：** 一个别名冲突就可能让后续旧源也未迁移。若此时 marker 提交错误，会造成部分迁移被永久跳过；若不提交则每次启动都会重复撞同一冲突。

**改进：** 迁移与 `EnsureConnectorAsync` 共用同一 canonical path key；逐项记录失败/冲突而非静默终止整批；仅在达到明确成功条件后更新迁移完成态。测试覆盖大小写、斜杠、尾斜杠、相对与绝对路径，以及单项失败后其他源的处理契约。

### P2 — 回退与数据备份方案没有覆盖 SQLite WAL 和级联数据

**证据：** 原方案建议备份 `appsettings.json` 与 `catalog.db`，但该应用用 SQLite `journal_mode=WAL`，并将每库索引数据存放在独立存储路径。UI 删除还会清理连接器对应的索引数据。恢复两个文件不足以恢复已级联清除的语料/索引，在线复制主 DB 也未必包含 WAL 中已提交内容。

**影响：** 回滚时可能出现配置、catalog 和各库数据版本不一致，或无法恢复被删除的数据；回滚旧版代码还可能再次运行旧迁移器。

**改进：** 部署前确认服务停止窗口或使用 SQLite 在线备份/一致性快照；根据级联策略纳入相关知识库存储数据；记录镜像 digest、配置 schema/migration 版本。演练恢复后验证 catalog 与每库数据一致。对旧版回滚要说明旧启动器会再次导入，不能只回滚镜像而不处理旧配置。

### P2 — 审核时调查文档曾带入截图中的私有服务地址（已修正）

**证据：** 被审核报告的第 10 行把截图 URL 中的内网地址写入了 Markdown；项目 `AGENT.md` 对文档网络地址要求使用 RFC 5737 示例或回环地址。

**影响：** 调查文档一旦外发，会暴露用户网络拓扑信息；这不影响根因判断。

**改进与状态：** 调查文档已将该地址替换为泛化的“运行实例”；继续保持其他文档引用脱敏。本次更新原调查文档是为落实新一轮实施指令中的文档同步要求。

## 交叉验证

### 状态与契约表

| 场景 | 当前代码可观察行为 | 目标契约 |
|---|---|---|
| 首次升级且 catalog 缺失旧源 | 启动迁移器为默认库新增 connector | 仅执行一次兼容导入；迁移结果可重试、可审计 |
| 删除 connector 后重启 | 旧 `Sources` 项仍存在时可能再次导入 | 用户删除意图跨进程保留 |
| 来源管理新增源 | 写 `config.Sources`，并调用 `EnsureConnectorAsync` | 新源即时写入 catalog，不依赖启动期扫描 |
| 同一路径重复导入 | catalog 唯一索引拒绝重复；迁移器外层捕获异常 | 规范化后幂等，单项异常不静默跳过整批 |
| 跨 KB 提交 connectorId | 服务删除按 ID 全局执行，未验证归属 | 必须按 KB 与 connector 的组合授权 |
| cascade 删除失败 | 级联清理异常可被捕获，之后仍删目录行 | 返回明确部分失败状态并保留可恢复策略 |

### 最小状态机建议

```text
NotStarted --事务开始--> Running
Running --全部旧项成功/明确跳过--> Completed(version)
Running --任一不可恢复失败--> Failed(可重试；不写 Completed)
Completed --重启--> 跳过旧版自动导入
Completed --用户显式新增--> 通过正常 API 写入 connector
```

在当前架构下，如果“旧 Sources 仅是投影、所有新增操作都写 catalog”成立，不需要额外 tombstone；若存在绕过正常 API 的旧写入者，需将它作为单独兼容需求和数据契约提出后再加墓碑。

## 建议的实施与质量门禁

1. **先做行为确认：** 在临时配置和临时 SQLite 库上执行删除、销毁 store/新建 store、再运行迁移器的负例；不使用真实配置或容器数据。记录迁移器在同一进程、跨实例和并发调用时的行为。
2. **确定单一事实与删除语义：** 保持 catalog 为 connector 事实源；定义知识库页删除是否清索引、是否保留全局 source 投影、同一路径多 KB 的处理规则。将 API 的 KB 归属校验作为必需门禁。
3. **实现持久状态和启动顺序：** 复用 `CatalogStore` 与 SQLite，不新增第三方库；定义事务接口/表结构、schema 迁移、跨进程锁和失败恢复。`UseRagEndpoints` 的迁移须由各宿主统一等待或经 readiness gate 控制。
4. **必需测试：** 首次迁移正例；删除后跨实例重启负例；多个旧源部分冲突；同路径别名；并发双宿主迁移；迁移中删除；新来源显式新增；路径跨 KB；外 KB connectorId 越权；cascade=true/false 的数据存留契约；marker 仅在事务全部完成后持久化。
5. **部署验收：** 使用隔离副本做升级和回退演练；核对镜像 digest 与源码 SHA、实际 DataPath、配置路径、catalog 路径和 WAL/KB 数据快照；重启至少两次并确认删除不复活、未迁移旧源不丢、正常新增可用。运行版本证据来自容器 API/程序集信息与镜像 digest 的对应关系，不以本地 `bin` 时间戳代替。
6. **回退演练：** 明确旧版会不会重新运行兼容导入；恢复完整一致快照后检查 connector 与语料。若不具备完整数据快照，回退只恢复代码不应承诺恢复被级联清理的数据。

## 证据索引

- 启动迁移：`Host/ReferenceRAG.ApiHost/Extensions/RagWebHostExtensions.cs`（约 188–204 行）；`Host/ReferenceRAG.WebHost/Program.cs`、`Host/ReferenceRAG.DesktopHost/Program.cs`。
- 导入逻辑：`Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/LegacySourceMigrator.cs`（全文件）。
- 删除链路：`Business/ReferenceRAG.Business/wwwroot/app/views/KnowledgeBases.js`（约 842–861 行）；`Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs`（约 229–241 行）；`Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseService.cs`（约 599–614 行）。
- 单一事实约定、路径与来源新增：`Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseService.cs`（约 252–305、439 行）；`Host/ReferenceRAG.ApiHost/Controllers/SourcesController.cs`（约 599–620 行）。
- 目录约束：`Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/CatalogStore.cs`（约 98、213–239、363–415、460–480 行）。
- 持久化部署路径：`Infrastructure/ReferenceRAG.Infrastructure/Features/Storage/Bootstrap/ConfigPathResolver.cs`；`support/deploy/docker/compose.yml`。
