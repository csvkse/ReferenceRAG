# 知识库连接器删除后重启复现调查

日期：2026-12-13  
范围：只读源码调查、已有测试基线与修复方案；本次不修改业务源码。

## 结论

诊断时的源码显示，知识库页删除连接器后，启动期兼容迁移器会重新读取持久化 `appsettings.json` 的 `ReferenceRAG:Sources`，并把尚未出现在目录中的旧源重新插入默认知识库。因此，只要 `Temp` 仍在该配置列表，旧实现重启后就会再次挂载。

这是源码确认的复活机制和高置信根因假设。截图未提供连接器 ID、目标路径与容器配置内容；当前工作区无法访问截图中的运行实例，因此“实例的 `Sources` 确实仍含 Temp”及其运行镜像版本未能实机确认。

## 实施更新（2026-12-13）

- 旧源迁移现由 `CatalogStore` 在 SQLite 事务中执行一次，并将完成状态与本批 connector 写入同事务持久化；空源列表也会持久化完成状态。
- WebHost 和 DesktopHost 都等待迁移完成后再继续启动。迁移失败会记录 Critical 并中止启动，避免在迁移未完成时开放删除操作。
- 来源管理的显式新增仍通过 `EnsureConnectorAsync` 写入 catalog；之后不再从来源投影反复导入，因此删除 connector 后重启不会因旧 `Sources` 项重新挂载。
- 服务层删除会核对路由知识库 ID 与 connector 所属知识库。未归属该 KB 的 connector 不会被删除。
- 知识库页删除仍请求 `cascade=true`，会清理关联索引数据；若级联清理失败，服务现在会保留 connector 记录并返回错误，允许安全重试。此操作并非“仅解除挂载”。
- 实施验证：新增跨重启、跨 KB 删除和级联失败保留记录负例；针对性测试 4/4 通过；`ReferenceRAG.Tests` 893 通过、48 跳过、0 失败；`ReferenceRAG.Host.Tests` 632 通过、0 跳过、0 失败；最终 WebHost、DesktopHost 构建均通过且 0 警告、0 错误。工作区全局 `git diff --check` 仅报告已有 `AGENT.md` 第 367 行文件末尾空行；本任务相关源码差异的 scoped `diff --check` 通过。

## 现场证据和因果链

```mermaid
sequenceDiagram
    participant UI as 知识库管理页
    participant API as KnowledgeBasesController
    participant Svc as KnowledgeBaseService
    participant DB as data/system/catalog.db
    participant Boot as WebHost 启动迁移器
    participant Cfg as data/appsettings.json: Sources

    UI->>API: DELETE /api/knowledge-bases/{kb}/connectors/{id}
    API->>Svc: DeleteConnectorAsync
    Svc->>DB: DELETE FROM connectors WHERE id = @id
    Note over Cfg: 这条删除路径不修改旧 Sources 清单
    Boot->>Cfg: Load() 并读取 config.Sources
    Boot->>DB: 查询默认知识库的现有连接器
    Boot->>DB: 对缺失路径 SaveConnectorAsync
    UI->>API: 刷新连接器列表
    API->>DB: 查询连接器
```

关键源码：

| 证据 | 代码行为 |
|---|---|
| `Host/ReferenceRAG.ApiHost/Extensions/RagWebHostExtensions.cs` 的启动段 | 诊断时 WebHost 启动通过 `Task.Run` 非等待调用 `LegacySourceMigrator.MigrateLegacySourcesAsync`；当前版本改为等待迁移完成。 |
| `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/LegacySourceMigrator.cs` | 每次进程启动读取 `configManager.Load().Sources`；对默认知识库中不存在的路径调用 `SaveConnectorAsync`。静态 `_migratedState` 只限制同一进程内重复执行，进程重启后会重置。 |
| `Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs` 的 `DeleteConnector` 与 `Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseService.cs` 的 `DeleteConnectorAsync` | 诊断时删除路径不会清理旧全局源配置；UI 默认 `cascade=true`，因此还会先尝试清理连接器索引数据。 |
| `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/CatalogStore.cs` | `DeleteConnectorAsync` 执行 `DELETE FROM connectors WHERE id = @id`；连接器元数据由 catalog 持久化。 |
| `Infrastructure/ReferenceRAG.Infrastructure/Features/Storage/Bootstrap/ConfigPathResolver.cs` 与 `support/deploy/docker/compose.yml` | 默认配置文件位于 DataPath 下；Compose 将 `/app/data` 持久化挂载，且 `DataPath=/app/data`。因此容器重建或重启后旧配置仍在。 |
| `Host/ReferenceRAG.ApiHost/Controllers/SourcesController.cs` 的源删除路径 | 删除全局源时会调用 `_configManager.RemoveSource(...)`；这与知识库页的“仅删连接器”不是同一种操作。 |

### 症状、直接原因和根因（诊断时）

- **症状：** 从知识库卡片移除 `Temp` 连接器，容器重启后该目录重新显示为连接器。
- **直接原因：** 启动兼容迁移器从仍持久化的旧 `Sources` 项重建已删除的连接器。
- **根因：** 旧配置源列表与新 catalog 同时充当挂载权威，但系统没有持久化“迁移已完成”状态，也没有记录用户对已迁移连接器的删除意图（tombstone）。删除只更新新目录，未阻止旧目录再次导入。
- **与文档数为 0 的关系：** 迁移器只重建连接器定义；它本身不执行目录同步。截图中 `Temp` 的 0 文档/0 切片与该行为一致，但单凭截图不能判断是否还有异步同步或目录内容等因素。

## 安全复现方案与基线

本次实际执行了下方既有迁移测试，但没有执行隔离的“删除后重建 store 再迁移”复现程序；因此该轮结论是由删除/启动源码调用链和迁移正例共同支持，容器现场及删除负例仍待复核。下面给出不触碰用户数据的复现步骤，供实现修复前建立可观察负例。

### 不触碰用户数据的隔离复现步骤

使用临时目录作为配置文件和 catalog 数据根目录，不连接生产容器、不指向真实笔记目录：

1. 在临时目录的测试配置中放入一个虚构旧源路径，例如 `C:\fixture\Temp`，并创建默认知识库及对应连接器。
2. 调用 `CatalogStore.DeleteConnectorAsync` 删除该连接器，断言 catalog 查询结果为空。
3. 重新创建 `CatalogStore` 实例（模拟新进程），再调用 `LegacySourceMigrator.MigrateLegacySourcesAsync`。
4. 重新查询 catalog：当前实现会因配置中的旧路径重新插入连接器。将 `Sources` 清空后重复步骤 2–4，连接器应保持缺失。

该流程只应使用临时 fixture。没有对截图所示容器执行删除、同步或重启，避免改变用户数据。

### 已运行的基线测试

命令：

```powershell
dotnet test tests/ReferenceRAG.Tests/ReferenceRAG.Tests.csproj --no-restore --filter FullyQualifiedName~Gate3_LegacySourceMigrator_ShouldAutoMigrateSources_ToConnectors --verbosity quiet
```

结果：1 个测试通过，0 失败。该测试确认两条旧 `Sources` 项会迁移为连接器，并确认同一迁移器实例重复调用不会重复插入。它没有重启/删除负例，因此测试通过不代表删除后能保持删除。编译输出包含既有过时 API、nullable 和 analyzer 警告；本次没有改动源码。

### 构建产物与实机版本边界（诊断时）

工作区存在 `Host/ReferenceRAG.WebHost/bin/Release/net10.0/linux-x64/` 发布输出，目录中文件时间为 2026-11-29；它只能证明本地曾有 Linux 发布产物，不能证明它与截图中的容器镜像、源代码提交或运行服务一致。没有读取本机 `appsettings.json` 的配置值，也没有容器访问凭据，因此不对实机 `Sources` 内容、catalog 文件或运行版本作断言。

## 同类风险检查

1. **路径规范化：** `LegacySourceMigrator` 以完整路径与原路径构造 `existingPaths` 集合，使用 `OrdinalIgnoreCase`；`CatalogStore` 另存规范化 `path_key`。迁移器判重与存储层判重规则不完全一致，可能造成旧配置路径格式不同（相对/绝对、尾斜杠）时再次导入或重复尝试。后续应统一使用存储层路径键。
2. **多知识库：** 迁移器只检查默认知识库连接器；它不查询其他知识库是否已挂载同一路径。当前风险是旧源会被归入默认库，而非恢复原连接器 ID 或知识库归属。
3. **删除失败和级联：** 级联清理物理索引失败会记录 Warning 后继续删除 catalog 记录；这不会造成连接器复活，但可能留下孤儿文档数据。此问题与本次重挂载根因不同，应独立处理。
4. **启动时序：** 迁移通过后台 `Task.Run` 执行，可能使启动后的短时间连接器列表与迁移完成后的列表不同。修复应有显式完成状态/日志，避免把临时列表变化误判为稳定状态。
5. **多个入口：** 源管理的全局删除会移除旧 `Sources` 配置；知识库连接器删除只解除单个库挂载。不能把“删除源”和“从一个知识库解绑”当成同义操作。

## 最小修复建议

### 止损

- 在截图对应实例核实 `/app/data/appsettings.json` 中 `ReferenceRAG:Sources` 是否有目标 `Temp` 路径；仅备份后移除该条旧兼容源，再重启观察。不要删除整个 `/app/data`、`catalog.db` 或知识库目录。
- 若该目录仍要作为其他知识库/源保留，优先通过现有“源管理”删除旧全局源投影，再按需在目标知识库重新挂载；确认这会影响依赖旧全局源列表的兼容流程后再操作。
- 在未完成修复前，避免只用知识库页删除一个仍存在于旧配置中的连接器，否则下次进程启动会再次导入。

### 分期修复

1. **近期兼容修复：** 迁移器把“旧源迁移已完成”状态持久化到 `catalog.db`，并在单个事务/幂等流程中提交迁移状态和新增连接器；已完成迁移的实例不再于每次启动扫描全量旧清单。上线时提供显式迁移版本及日志。升级已有实例前，对 `Sources` 中未迁移项做一次受控盘点，避免仅加全局 marker 导致尚未导入的旧源丢失。
2. **删除语义收敛：** 对已迁移旧源建立路径级删除墓碑，或在安全确认后将对应旧 `Sources` 项一并移除。墓碑应避免误伤同一路径在其他知识库仍有效的连接器；重绑/重新添加时应显式清除墓碑。
3. **长期收敛：** 完成旧版配置迁移后，停止把 `Sources` 作为启动时自动导入源，明确 catalog 是挂载关系的唯一权威；保留只读诊断或显式恢复迁移工具，支持需要回滚的旧版实例。

## 防回归测试与验收

在隔离临时目录下为迁移器/目录服务新增聚焦门禁（不要使用真实 appsettings、真实挂载目录或生产 DB）：

| 用例 | 输入/动作 | 期望 |
|---|---|---|
| 正例：首次旧版迁移 | 旧 `Sources` 有路径 P，catalog 无 P，执行迁移 | 默认库中创建一个 P；迁移完成标记持久化。 |
| 正例：尚未迁移的旧源 | 已有迁移历史，但新增兼容版本允许受控增量时，加入全新旧源 Q | 仅在设计明确允许后迁入一次；不得因迁移标记误丢 Q。 |
| 负例：删除后重启 | 删除迁入的 P，重建 store/模拟进程重启，再启动初始化 | P 不复活；即便旧配置残留，也由持久化 tombstone/迁移状态阻断。 |
| 负例：重复启动 | 连续创建新迁移器/存储实例启动 | 连接器数量与 ID 稳定，不重复导入。 |
| 负例：保留其他目录 | 配置含 P、R，只删除 P | P 不复活，R 保持/按迁移规则被导入。 |
| 正例：重新挂载 | 删除 P 后显式重新挂载 P | 新挂载成功，并按定义清除或覆盖 P 的删除墓碑。 |
| 负例：规范化路径 | 同一路径的相对/绝对、斜杠、大小写和尾斜杠变体 | 不创建重复连接器；判重规则与 CatalogStore 一致。 |

验收标准：删除意图跨进程重启仍有效；首次迁移和升级兼容不丢旧源；启动日志可区分首次迁移、已完成跳过、迁移失败；知识库页连接器数量在迁移完成后稳定；部署镜像版本、提交 SHA、运行时配置路径和持久化挂载点可核对。

## 实施交付记录

本次实现涉及：

- `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/IKnowledgeBaseStorage.cs`
- `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/CatalogStore.cs`
- `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/LegacySourceMigrator.cs`
- `Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseService.cs`
- `Host/ReferenceRAG.ApiHost/Extensions/RagWebHostExtensions.cs`
- `Host/ReferenceRAG.WebHost/Program.cs`
- `Host/ReferenceRAG.DesktopHost/Program.cs`（该文件还包含工作区原有的其他改动）
- `tests/ReferenceRAG.Tests/KnowledgeBaseConvergenceGateTests.cs`
- `tests/ReferenceRAG.Host.Tests/E2ECoreSmokeTests.cs`
- 本调查文档与 [审核报告](knowledge-base-connector-resurrection-plan-review.md)

最终验证命令与结果：

| 命令 | 退出码 | 结果 |
|---|---:|---|
| `dotnet test tests/ReferenceRAG.Tests/ReferenceRAG.Tests.csproj --no-restore --filter 'FullyQualifiedName~Gate3_LegacySourceMigrator_ShouldAutoMigrateSources_ToConnectors|FullyQualifiedName~LegacySourceMigrator_DoesNotRecreateDeletedConnectorAfterRestart|FullyQualifiedName~DeleteConnectorAsync_DoesNotDeleteConnectorOwnedByAnotherKnowledgeBase|FullyQualifiedName~DeleteConnectorAsync_PreservesConnectorWhenCascadeCleanupFails' --verbosity quiet` | 0 | 4 通过、0 失败 |
| `dotnet test tests/ReferenceRAG.Tests/ReferenceRAG.Tests.csproj --no-restore --verbosity quiet` | 0 | 893 通过、48 跳过、0 失败 |
| `dotnet test tests/ReferenceRAG.Host.Tests/ReferenceRAG.Host.Tests.csproj --no-restore --verbosity quiet` | 0 | 632 通过、0 跳过、0 失败 |
| `dotnet build Host/ReferenceRAG.WebHost/ReferenceRAG.WebHost.csproj --no-restore --verbosity quiet` | 0 | 0 警告、0 错误（最终增量构建） |
| `dotnet build Host/ReferenceRAG.DesktopHost/ReferenceRAG.DesktopHost.csproj --no-restore --verbosity quiet` | 0 | 0 警告、0 错误 |
| 对本任务源码文件执行 `git diff --check` | 0 | 通过；仅报告新迁移器文件的 LF/CRLF 提示，随后已按邻近源码统一为 CRLF 再检查 |
| 全仓 `git diff --check` | 1 | 仅报已有 `AGENT.md` 第 367 行末尾多余空行；该文件未改动 |

TDD 阶段新增的删除后重启、跨 KB 删除和级联失败用例先按预期失败，随后实现后通过。期间 Host 测试首次编译暴露一个未更新的旧扩展方法调用，已将测试调用改为等待异步启动扩展，最终 Host 测试全量通过。没有发现最终新增测试失败。未执行容器内配置核对、部署、重启或生产验收；原因是当前环境不能访问截图中的运行实例。

## 回退方式

本次未部署，因此没有需要回退的运行时数据。未来上线前记录镜像 digest，并通过 SQLite 在线备份/一致性快照备份 `/app/data/appsettings.json`、`/app/data/system/catalog.db` 与涉及的知识库存储数据；避免在 WAL 活跃时只复制主 DB 文件。若要回退到仍运行旧版 `LegacySourceMigrator` 的镜像，须知旧代码可能重新导入 `Sources` 中已删除的连接器。先恢复一致快照并验证 connector/语料，再按需显式重挂载单个连接器；不要直接恢复整目录来处理单条挂载问题。
