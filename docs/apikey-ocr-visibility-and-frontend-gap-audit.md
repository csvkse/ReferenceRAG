# API Key 管理缺失 OCR 的根因分析与全站前端功能缺口审计报告

> 撰写日期：2026-11-30  
> 审计范围：运行态实例与构建产物排查、26 个后端控制器文件（29 个控制器类 / 278 个 HTTP 端点）、27 个 MCP 工具、`ApiKeyMiddleware` / `ApiKeyPermissionMatrix` / `McpCatalogRegistry` 鉴权体系，以及 20 个前端视图 / 布局与 `app/api/index.js` 调用覆盖率。  
> 文档性质：只读调研、根因定位、业界对比、改造方案与自动化质量门禁设计（本文档不包含直接修改业务代码的改动）。

---

## 执行摘要（TL;DR）

1. **为什么「新建 API Key」截图中 `#files` 后面直接是 `#sources`，没有 `ocr`？**
   - **直接原因（运行态宿主/产物漂移）**：前端弹窗 `ApiKeys.js` 的「业务与 MCP 权限」树状目录并非前端写死，而是实时请求后端 `/api/apikeys/meta-catalog`（源自 `McpCatalogRegistry.cs`）。实测本地开发容器（端口 `5124`，镜像 `referencerag:dev-cpu`）的 `/api/apikeys/meta-catalog` 已返回 **8** 个模块（包含 `ocr` 及 `OcrRecognizeImage`、`OcrListProfiles`），但对比环境显示：
     - 容器 `:5123`（`referencerag` 约 2 周前构建的旧镜像）仅返回 **7** 个模块（无 `ocr`），且数据库 Key 数量为 `0`；
     - 本地 Windows `Release` 构建产物（`DesktopHost.exe`、`ApiHost.dll`、`WebHost.exe`）时间戳仍停留在 `2026-11-20`，而 `DesktopHost` 仅 `Debug` 产物为 `2026-11-29`（未启动）；
     - 且 `ReferenceRAG.Business.csproj` 将 `wwwroot/**/*` 编译为 `EmbeddedResource`，而 `deploy-linux.ps1 -FrontendOnly` 仅热同步前端文件。截图背景中存在 2 条 `rag_live_...` 记录（`:5123` 为 0 条、`:5124` 为 1 条），表明**截图打开的是尚未重编或未重启的旧版本运行实例/桌面端产物**。
   - **代码架构深因（即便升级到最新代码，API Key 权限治理仍存在严重断裂）**：
     - **`ApiKeyMiddleware.ResolveTargetModule` 遗漏 `111 / 278` (39.9%) 端点**：凡返回 `null` 的端点都会直接绕过 `ApiKeyPermissionMatrix.HasScope` 模块校验！其中包括 `/api/ai/*`（中间件误写成 `/api/aiquery`）、含文档级 OCR 在内的 60 个知识库与问答端点（如 `POST /api/knowledge-bases/{id}/documents/{docId}/ocr`）、`/api/graph/*`、`/api/gpu/*`、`/api/performance/*`、`/v1/rerank*` 等；
     - **REST 二级动作权限“有引擎无开关”且存在反向提权隐患**：`ApiKeyPermissionMatrix.HasScope` 已支持 `module:action`，但目录与前端只给到粗粒度 `ocr`；且 `HasScope` 第 44 行“含 `ocr:*` 即放行粗粒度 `ocr`”的兼容逻辑会导致只授 `"ocr:recognize"` 时反而越权访问 `DELETE /api/ocr/profiles/{id}`；
     - **`ApiKeys.js` 功能缺口**：`selectStandardOps()` 快捷预设未包含 `ocr`；完全未暴露后端已支持的 `ExpiresAt` 过期控制；桌面端生成错误的 `app://.../api/mcp` 接入配置且缺少传输类型字段；`GetMetaCatalog()` 缺少 `knowledgeBases` 且 `sources` 仍读取旧版 `config.Sources`。
2. **前端全量功能缺失现状**：
   - 全站 **278** 个后端 HTTP 端点中，有 **28** 个完全未进入前端 `app/api/index.js` 或任何视图（其中明确影响用户功能的包括：`GpuController` 全部 3 个显存管理端点、系统告警规则增删、`KnowledgeBasesController` 词法索引修复与 `/api/jobs/active|history`、`OpenAIModelsController`/`OpenAIRerankController` 兼容性调试等）；
   - 同时在 `app/api/index.js` 已封装的接口中，存在大量 **“只写封装未接 UI”的僵尸方法**：例如 `ocrApi` 共有 **6/16** 未使用（`recognizeBatch`、异步 `createJob`/`getJob`/`cancelJob`、`getStatus`）、`systemApi` **3/9** 未使用（`getIndexMetrics`、`getAlertRules`、`restart`）、`knowledgeBasesApi` **14/52** 未使用（`EmbeddingSpec`/`ChunkingSpec` 增删改、`getLinkEvents`、`pruneJobs` 等）、`knowledgeBaseSearchApi.answer`（有据问答 `POST /api/knowledge-answers`）未使用；以及 2 个路由孤岛文件（`ModelsSimple.js`、`lexical-search-template.js`）。

---

## 一、API Key 管理缺少 OCR 的多维度根因诊断

### 1.1 运行态对比与编译产物实证（直接诱因）

通过实测端口探测与本地构建产物时间戳比对，确认了 UI 渲染与代码现状之间的版本断层：

| 对比维度 | 旧版运行容器 (`:5123`) | 最新开发容器 (`:5124`) | 本地构建产物 (`bin/Release` vs `bin/Debug`) | 用户截图特征 |
| :--- | :--- | :--- | :--- | :--- |
| `/api/apikeys/meta-catalog` 返回模块数 | **7 个**（`chat, search, files, sources, index, models, system`） | **8 个**（含 **`ocr`**，旗下 `OcrRecognizeImage`、`OcrListProfiles`） | `Release` 停留在 `2026-11-20`（早于 OCR 目录合入）；`Debug` 为 `2026-11-29` | 树中 `#files` 后紧接 `#sources`，**无 `ocr`** |
| Key 记录特征 | `0` 条（未创建） | `1` 条（`qa-dev-scoped-key`） | 无运行中 `DesktopHost.exe` 进程 | 背景表格有 **2** 条 `rag_live_...` 记录 |
| 根因指向 | 使用了约 2 周前旧镜像 `referencerag` | 正确同步并重编了最新 `McpCatalogRegistry` | 若从桌面端启动旧 Release 包或未重编后端，会读取旧内嵌程序集 | 指向本地或历史环境中未重建/重启的旧后端服务 |

**机制性放大因子**：
- **桌面端内嵌资源冻结**：[ReferenceRAG.Business.csproj](../Business/ReferenceRAG.Business/ReferenceRAG.Business.csproj#L16) 将 `wwwroot/**/*` 作为 `EmbeddedResource` 编入 DLL，[DesktopHost/Program.cs](../Host/ReferenceRAG.DesktopHost/Program.cs#L125-L133) 通过 `app://localhost/...` 从资源流加载页面；Release 构建如未重新编译，界面与后端均停留在历史版本。
- **热同步模式错觉**：[deploy-linux.ps1](../scripts/deploy-linux.ps1#L350-L352) 提供 `-FrontendOnly` 快速热更静态文件（仅同步 `wwwroot`），但 `ApiKeys.js` 的模块列表强依赖后端 `McpCatalogRegistry` 编译产物。若只热更前端、或在后端未重启的容器上刷新 `/apikeys`，新建弹窗依然没有 `ocr`。
- **前后端无版本指纹校验**：`ApiKeys.js` 调用 `apiKeysApi.getMetaCatalog()` 后直接渲染返回列表，既无服务端版本摘要，也没有“前端认知的功能模块 vs 服务端实际目录”不一致时的告警横幅。

---

### 1.2 后端 RBAC 鉴权与路由映射断裂（核心安全/架构根因）

即使运行最新 `:5124` 后端，API Key 对 OCR 及其他核心模块的权限管控仍然存在 3 个设计/实现缺口：

#### (1) `ApiKeyMiddleware.ResolveTargetModule` 遗漏 `111 / 278` 个 HTTP 端点

在 [ApiKeyMiddleware.cs](../Host/ReferenceRAG.ApiHost/Middleware/ApiKeyMiddleware.cs#L232-L303) 中，鉴权中间件依赖手工编写的 `if (path.StartsWith(...))` 映射目标模块，一旦返回 `null`，第 `234` 行 `!string.IsNullOrEmpty(targetModule)` 即为假，**直接放行、跳过 `HasScope` 检验**：

```csharp
// Host/ReferenceRAG.ApiHost/Middleware/ApiKeyMiddleware.cs (L233-239)
var targetModule = ResolveTargetModule(pathStr, context.Request.Method);
if (!string.IsNullOrEmpty(targetModule) && !ApiKeyPermissionMatrix.HasScope(matchedKey, targetModule))
{
    context.Response.StatusCode = StatusCodes.Status403Forbidden;
    ...
}
```

经脚本对 `Host/ReferenceRAG.ApiHost/Controllers/` 全量 26 个文件（29 个控制器类、**278** 个 `[Http*]` 端点）精确解析，`ResolveTargetModule` 返回 `null` 的缺口共 **111 个端点（39.9%）**：

| 遗漏控制器 | 路由前缀 | 遗漏端点数 | 安全与业务影响 |
| :--- | :--- | :---: | :--- |
| `AIQueryController` | `/api/ai/*` | 3 | **致命拼写漂移**：中间件第 `270` 行写死 `"/api/aiquery"`，而控制器 `[Route("api/ai")]`（`L135`）已改名，导致 AI 检索主链路完全脱离 `search` 权限管控 |
| `KnowledgeBasesController` | `/api/knowledge-bases/*` | 49 | **含 OCR 越权旁路**：如 `POST /api/knowledge-bases/{id}/documents/{docId}/ocr`（`L682`）与 `rechunk?enableOcr=true`（`L658`），未授 `ocr` 或 `index` 权限的 Key 可直接触发文档级 OCR 识别（仅受数据源/KB ID 范围过滤） |
| `JobsController` | `/api/jobs/*` | 7 | 跨库异步任务查询、取消、删除、清理均未受 `index` / `sources` 模块权限控制 |
| `KnowledgeBaseSearchController` & `KnowledgeEvidenceController` & `KnowledgeAnswersController` | `/api/knowledge-base-search/*`<br>`/api/knowledge-evidence/*`<br>`/api/knowledge-answers` | 4 | 跨库单轨检索、证据回读与 RAG 有据问答未校验 `search` / `chat` Scope（仅校验 Key 的允许库范围） |
| `GraphController` | `/api/graph/*` | 12 | 知识图谱重建与节点/边 CRUD 均未校验 `search` / `index` 权限 |
| `SemanticTestController` & `RerankTestController` & `PerformanceController` | `/api/semantictest/*`<br>`/api/reranktest/*`<br>`/api/performance/*` | 26 | 压测、Trace 清除与语义基准接口脱离 `system` / `search` 管控 |
| `GpuController` | `/api/gpu/*` | 3 | 任何带 `AllowApi=true` 的普通检索 Key 都可调用 `POST /api/gpu/shrink`（`GpuController.cs:45`）强制卸载显存 Session |
| `OpenAIModelsController` & `OpenAIRerankController` | `/v1/models*`, `/v1/rerank*` | 4 | `/v1/chat` 与 `/v1/embeddings` 已纳管，唯独 `/v1/models` 与 `/v1/rerank` 遗漏 |
| `PlatformController` & `SourcesController.GetPaths` | `/api/platform/*`, `GET /api/paths` | 3 | `SourcesController.cs:229` 使用 `[HttpGet("~/api/paths")]` 覆盖了类路由前缀，导致脱离 `/api/sources` 拦截；桌面端文件夹弹窗 `/api/platform/select-folder` 未纳管 `system` |

> 注：以上统计已精确识别同一个 `.cs` 文件中包含多个独立控制器路由的情况（例如 `KnowledgeBasesController.cs` 文件内同时定义了 `KnowledgeBasesController`、`JobsController`、`KnowledgeBaseSearchController` 与 `KnowledgeEvidenceController` 四个独立控制器）。

#### (2) `ApiKeyPermissionMatrix.HasScope` 二级动作反向提权隐患与目录断层

- **基础设施已有支持，但目录与 UI 缺失二级节点**：[ApiKeyPermissionMatrix.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/Security/ApiKeyPermissionMatrix.cs#L28-L48) 的 `HasScope` 原生支持 `"ocr:recognize"` / `"ocr/profiles"`；但 [McpCatalogRegistry.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/Security/McpCatalogRegistry.cs#L39-L47) 的模型 `McpCategoryCatalog` 仅包含 `Tools`（MCP 叶子工具），**没有定义 REST 二级权限动作（Actions/Permissions）清单**。除了 [ApiKeyMiddleware.cs](../Host/ReferenceRAG.ApiHost/Middleware/ApiKeyMiddleware.cs#L282-L284) 特判“非 GET 的 `/api/ocr/packages` 归 `models`”之外，勾选 `ocr` 即同时赋予：
  - `POST /api/ocr/recognize` / `/batch` / `/jobs`（执行 OCR）
  - `GET /api/ocr/capabilities` / `/profiles` / `/status`（只读状态）
  - `PUT / DELETE /api/ocr/profiles/{id}`（写入与删除系统自定义参数预设！）
- **正向/反向匹配兼容引发的提权问题**：[ApiKeyPermissionMatrix.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/Security/ApiKeyPermissionMatrix.cs#L43-L45) 存在一段反向兼容逻辑：
  ```csharp
  // 反向：如果入参是模块（如 "chat"），且权限集包含该模块下的任意细粒度动作（以 "chat:" 或 "chat/" 开头），放行
  if (scopes.Any(s => s.StartsWith(scope + ":", StringComparison.OrdinalIgnoreCase) || s.StartsWith(scope + "/", StringComparison.OrdinalIgnoreCase)))
      return true;
  ```
  只要 `ResolveTargetModule` 仍只返回粗粒度 `"ocr"`，哪怕运维通过数据库精确授予某 Key 仅限 `["ocr:recognize"]`，当该 Key 请求 `DELETE /api/ocr/profiles/my-preset` 时，中间件仍会以 `targetModule = "ocr"` 询问 `HasScope`，第 `44` 行就会把 `"ocr:recognize"` 当成“包含任意子权限即代表拥有模块权”而放行，造成**越权删改预设**。

---

### 1.3 `ApiKeys.js` 与 `ApiKeysController.cs` 自身缺陷

对 [ApiKeys.js](../Business/ReferenceRAG.Business/wwwroot/app/views/ApiKeys.js) 与 [ApiKeysController.cs](../Host/ReferenceRAG.ApiHost/Controllers/ApiKeysController.cs) 全文核对后发现以下 5 处明确缺陷：

1. **快捷预设遗漏 `ocr`（`ApiKeys.js:222-224`）**：`selectStandardOps()` 硬编码 `const standardModules = ['chat', 'search', 'files', 'sources'];`，未提供一键含 OCR 能力预设，也未将只读检索与高危写/OCR 解耦。
2. **`ExpiresAt` 前后端能力断裂**：[ApiKeysController.cs](../Host/ReferenceRAG.ApiHost/Controllers/ApiKeysController.cs#L205-L234) 的 `CreateApiKeyRequest` / `UpdateApiKeyRequest` 与 [ApiKeyMiddleware.cs](../Host/ReferenceRAG.ApiHost/Middleware/ApiKeyMiddleware.cs#L206-L211) 的过期拦截逻辑均已实现 `ExpiresAt`，但 [ApiKeys.js](../Business/ReferenceRAG.Business/wwwroot/app/views/ApiKeys.js) 全文零处引用 `expiresAt`（新建/编辑表单无过期时间选择器，列表无有效期/已过期徽标）。
3. **桌面端 MCP 接入指南 URL 失效与传输字段缺失（`ApiKeys.js:397-409`）**：`openGuide()` 计算 `mcpConfigJson` 时直接使用 `const host = window.location.origin;`。在桌面端运行时浏览器上下文 origin 为 `app://localhost`，生成的配置是无效的 `url: "app://localhost/api/mcp"`，且未按新版 MCP 客户端规范附带传输模式字段（如 `"type": "streamableHttp"` / SSE 兼容性注明）。
4. **`allowedScopes` 列表仅渲染原始代号（`ApiKeys.js:441-449`）**：表格直接输出原始 `ocr` / `sources` 字符串 Tag，未反查 `catalog` 显示中文标签（如“视觉 OCR”），也未区分是否已包含 REST 子权限或仅限只读。
5. **`GetMetaCatalog()` 数据聚合不完整（`ApiKeysController.cs:189-195`）**：后端只返回 `{ categories, modules, mcpTools, sources }`，其中 `sources` 仍读旧配置 `config.Sources`（未复用 `ISourceCatalog`），且缺少 `knowledgeBases` 字段，迫使前端 `loadCatalog()`（`ApiKeys.js:58-66`）额外多发 `knowledgeBasesApi.getAll()` 与 `loadKbSpecMap()` 请求。

---

## 二、全站前端功能缺失全景审计（含 OCR UI 与其余 7 大模块）

对照后端 **278** 个控制器端点与 [app/api/index.js](../Business/ReferenceRAG.Business/wwwroot/app/api/index.js) 及全部 **20** 个视图文件，我们将缺失归为三类形态：
- **【形态 A】后端已有 + `app/api/index.js` 已封装，但视图层零调用（无 UI 入口）**
- **【形态 B】后端已有端点，前端连 `app/api/index.js` 都未封装**
- **【形态 C】后端 DTO 属性/字段或数据结构已存在，前端表单或渲染结果未暴露**

### 2.1 OCR 模块专题缺口（对比 `OcrExecutionOptions`、`OcrCustomContracts`、`OcrController` 与 `Settings.js`）

虽然 [Settings.js](../Business/ReferenceRAG.Business/wwwroot/app/views/Settings.js#L1065-L1464) 已落地了 OCR 设置、参数预设 CRUD、单图测试与样图生成，但仍有以下重要后端能力完全无界面支持：

| 类别 | 缺失项（精确符号/端点） | 后端定义位置 | 前端现状与用户影响 |
| :--- | :--- | :--- | :--- |
| **形态 C：策略配置缺项** | `CustomModelDirectory`（自定义模型权重目录） | [OcrExecutionOptions.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/Configuration/Options/OcrExecutionOptions.cs#L42) | `Settings.js:1065-1088` `ocrConfig` 仅含 `modelPackage`，无法在界面指定离线模型盘路径 |
| **形态 C：策略配置缺项** | `VlmTimeoutSeconds`（L82）、`BookBatchSize`（L87）、`ExternalFetchTimeoutSeconds`（L142）、`AllowedExternalImageRoots`（L147） | [OcrExecutionOptions.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/Configuration/Options/OcrExecutionOptions.cs#L82-L147) | 仅能手动改 JSON 配置文件；无法在 UI 中调整大模型识别超时、PDF 书籍批大小，或配置本地受控图片根目录白名单 |
| **形态 C：识别/预设表单缺项** | `Roi` 区域裁剪、`Brightness` 亮度、`BinarizeThreshold` 二值化阈值、`Padding` 留白、`DoAngle`/`MostAngle` 文本方向分类、`JsonSchema` 结构化抽取约束 | [OcrCustomContracts.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Domain/OcrCustomContracts.cs#L73-L220) | `ocrProfileForm`（`Settings.js:1132-1151`）与 `ocrTestForm`（`1159-1181`）均未提供上述高级预处理、版面方向与 VLM JsonSchema 输入框 |
| **形态 C：几何定位可视化缺失** | 返回结果 `lines[].box` / `words[].box` 多边形坐标预览 | [OcrCustomContracts.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Domain/OcrCustomContracts.cs#L60-L63) | 验证确认 `Settings.js` 模板无 `<canvas` 与 `box` 坐标绘制逻辑；开启 `includeBoxes: true` 后只能看纯 JSON，无法直观核对文字检测框选偏移 |
| **形态 A：批处理与异步任务 UI 缺失** | `ocrApi.recognizeBatch` (`POST /api/ocr/recognize/batch`)<br>`ocrApi.createJob` / `createJobMultipart` / `getJob` / `cancelJob` (`POST/GET/cancel /api/ocr/jobs`) | [OcrController.cs](../Host/ReferenceRAG.ApiHost/Controllers/OcrController.cs#L293-L433)<br>[api/index.js](../Business/ReferenceRAG.Business/wwwroot/app/api/index.js#L127-L131) | 批量图片/多页 PDF 异步 OCR 队列、页码范围 `startPage`/`maxPages`/`pageRange` 调度与进度取消在前端完全无交互界面 |
| **形态 A：健康与配置重置 UI 缺失** | `ocrApi.getStatus` (`GET /api/ocr/status`)<br>`settingsApi.resetComponentConfig('ocr')` (`DELETE /api/settings/components/ocr`) | [OcrController.cs:L548](../Host/ReferenceRAG.ApiHost/Controllers/OcrController.cs#L548)<br>[SettingsController.cs:L922](../Host/ReferenceRAG.ApiHost/Controllers/SettingsController.cs#L922) | 熔断器状态（`Closed/Open/HalfOpen`）、并发池队列水位独立监控缺失，也没有一键恢复 OCR 默认配置的按钮 |

---

### 2.2 全站其他模块前端功能缺口盘点表

经脚本交叉比对，全站 **28 个后端端点** 在前端 `api/index.js` 与各视图完全无对应（排除 `/api/filesystem` 与 `/content`、`/lines` 这类同名 REST 别名后，实质功能缺口如下），另有 **多组 `api/index.js` 已定义却零调用的功能**：

| 优先级 | 所属模块 / 视图 | 缺口形态 | 涉及后端控制器 / 端点 / `api/index.js` 方法 | 具体表现与缺失功能 |
| :---: | :--- | :---: | :--- | :--- |
| **P0** | **系统显存与硬件资源**<br>([System.js](../Business/ReferenceRAG.Business/wwwroot/app/views/System.js)) | **形态 B** | `GpuController.cs` (`L25, L35, L45`)：<br>`GET /api/gpu/memory`<br>`GET /api/gpu/sessions`<br>`POST /api/gpu/shrink` | **整控制器前后端断联**：`api/index.js` 无 `gpuApi`，页面上看不到模型显存 Session 驻留明细，也无法在显存紧张时手动释放（`shrink`）模型 |
| **P0** | **系统监控与告警规则**<br>([System.js](../Business/ReferenceRAG.Business/wwwroot/app/views/System.js)) | **形态 A + B** | `systemApi.getAlertRules`, `getIndexMetrics`, `restart`（零调用）；<br>`SystemController.cs` (`L114, L154, L164`)：`POST/DELETE /api/system/alerts/rules`, `GET /api/system/metrics/raw` | 页面只能看告警列表与手动 check，**不能查看/新建/删除告警规则**，也**没有服务重启按钮**和索引专项指标 / 原始指标面板 |
| **P0** | **API Key 授权管理**<br>([ApiKeys.js](../Business/ReferenceRAG.Business/wwwroot/app/views/ApiKeys.js)) | **形态 C** | `ApiKeysController.cs` (`ExpiresAt`, `MetaCatalog`) | 无 Key 过期时间选择器与到期状态展示；`selectStandardOps` 缺 `ocr`；桌面端 MCP 配置 URL 错误 (`app://...`)；无二级动作权限树 |
| **P1** | **知识库高阶治理**<br>([KnowledgeBases.js](../Business/ReferenceRAG.Business/wwwroot/app/views/KnowledgeBases.js)) | **形态 A + B** | `knowledgeBasesApi` (`14/52` 零调用)：`create/update/deleteEmbeddingSpec`, `create/update/deleteChunkingSpec`, `getPaths`, `getFolderReconciliation`, `applyFolderReconciliation`, `listJobs/deleteJob/pruneJobs`, `getLinkEvents`；<br>`KnowledgeBasesController.cs` (`L392, L412, L443`)：`/lexical-index`, `/backfill`, `/repair` | 界面只能读取现有规格（Spec）并触发重建，**无法新建/编辑/删除嵌入规格和切片规格**；无法查看数据源关联事件审计（`link-events`）、清理历史任务（`prune`），也无词法倒排自检与修复入口 |
| **P1** | **统一异步任务视图 & 有据问答**<br>(`Search.js` / `System.js` / `KnowledgeBases.js`) | **形态 A + B** | `knowledgeBaseSearchApi.answer` (`POST /api/knowledge-answers`) & `getStatus`（零调用）；<br>`JobsController.cs` (`L1072, L1082`)：`GET /api/jobs/active`, `GET /api/jobs/history` | 跨知识库单轨检索“有据问答（无命中 0 Token 熔断）”能力有 API 封装无界面入口；前端任务状态停留在旧 `/api/index/jobs`，未接 `/api/jobs/active|history` |
| **P1** | **文件管理器 & 数据源辅助**<br>(`Reader.js` / `FileSearch.js` / `Sources.js`) | **形态 A + B** | `fileSystemApi` (`6/12` 零调用)：`mkdir`, `writeText`, `executeAction`, `upload`, `findFiles`, `getDownloadZipUrl`；<br>`FileSystemController.cs:345` `outline`；<br>`SourcesController.cs` (`L1040, L1132`)：`file/lines`, `files/info` | **只读不写、缺高阶浏览**：无法在界面上传文件、在线编辑保存笔记、新建目录/重命名/移动文件、按通配符定位路径或批量 Zip 打包下载；数据源页未使用 `getByName`/`startIndex`/`getFiles`/`unlink` 完整闭环 |
| **P2** | **OpenAI 兼容接口 & 模型推荐**<br>(`Models.js` / `ApiHelp.js` / `Guide.js`) | **形态 B + 孤岛** | `OpenAIModelsController` (`/v1/models*`), `OpenAIRerankController` (`/v1/rerank*`), `OpenAIEmbeddingsController` (`/v1/embeddings`)；<br>`ModelsController` (`downloaded`, `recommended`)；<br>`modelsApi.getDownloadedRerankModels` | 缺少兼容接口（`/v1/models`、`/v1/rerank`、`/v1/embeddings`）在线探测与接入配置示例；存在 2 个未挂入路由器的孤岛视图 `ModelsSimple.js` 与 `lexical-search-template.js` |
| **P2** | **性能基线 & 聊天配置收口**<br>(`Performance.js` / `Chat.js` / `Settings.js`) | **形态 A** | `performanceApi.quickTest`；`semanticTestApi` (`5/11` 零调用：预设与历史记录/统计)；`rerankTestApi` (`2/7`：历史记录读取/清理)；`chatApi` (`5/5` 看似零调用——`Chat.js` 实为裸 `fetch` 绕过) | 语义/重排历史跑批记录（`records`）无法在界面翻看和清空；`Chat.js` 绕开 `app/api/index.js` 的 `chatApi` 直接 `ragFetch` 调用，且未暴露 `chatApi.getConfig/saveConfig` 快捷调优入口 |

---

## 三、现有开源库与可借鉴工具调研

针对当前技术栈（**.NET 10 WebAPI + Pure ES Module Vue 3 + Naive UI，零前端打包步骤**），调研现有生态库与适配度如下：

| 领域 | 库 / 工具名称 | 核心能力与优势 | 对本仓库的适用性与引入建议 |
| :--- | :--- | :--- | :--- |
| **OpenAPI 元数据投影（后端已有）** | `Microsoft.AspNetCore.OpenApi` (`10.0.12`) + `Swashbuckle.AspNetCore` (`10.2.3`) + `Microsoft.OpenApi` (`2.12.2`) | 原生通过 `IOperationFilter` / `OperationTransformer` 读取端点特性并向 `swagger.json` 注入自定义扩展字段（如 `x-required-scope`、`x-module`） | **直接复用（零新增依赖）**：已在 [Directory.Packages.props](../Directory.Packages.props#L49-L55) 引入并启用，无需再添加 NSwag 或 Kiota 等重型生成器 |
| **路由反射校验（框架内置）** | `Microsoft.AspNetCore.Routing.EndpointDataSource` + `IAuthorizeData` / `IAuthorizationRequirementData` | 直接在运行期或 xUnit 集成测试中枚举全部真实映射的 MVC Controller 与 Minimal API 端点及元数据，实施 **Endpoint Authorization Parity Testing** | **强烈推荐直接使用**：.NET 框架原生能力，可复刻本仓 `McpInputSchemaGateTests` 与 `SpaRouteContractGateTests` 写法 |
| **策略引擎参考** | `Casbin.NET`（后端 PERM 模型）/ `@casl/ability`（前端 `can(action, subject)` JSON 水合） | 前后端通过下发统一 JSON Rules，驱动端侧界面元素显隐与后端策略决策同源 | **思想借鉴、按需裁剪**：本仓已有 `ApiKeyPermissionMatrix`（含 Flyweight 缓存）且重点是 API Key 模块/动作/KB 三维矩阵，无需引入 `Casbin.NET` 额外复杂度；UI 权限树可直接借鉴 CASL 结构化 `{ module, action, resource }` 投影模型 |
| **契约同步工具** | `openapi-typescript` / `Orval` | 从后端 `openapi.json` 生成强类型前端 Client，任何路由变更或 DTO 删改直接触发构建报错 | **架构借鉴，用 Node AST 脚本平替**：由于本仓前端刻意保持“无 Node 构建 / 原生 ESM 直出”，不宜强制改为 TS 编译工程；可用 `node` 脚本把 `swagger.json`（或控制器静态解析结果）与 `app/api/index.js` + `views/*.js` 双向核验，集成进现有 [wwwroot/check.mjs](../Business/ReferenceRAG.Business/wwwroot/check.mjs) |

---

## 四、业界主流方案对比与选型

### 4.1 业界 API Key Scope 与前后端一致性架构对比

| 维度 | Stripe Restricted Keys / GitHub Fine-Grained PAT | OpenAPI Single Source of Truth + `EndpointDataSource` Parity | Dify / Open WebUI 动态目录架构 |
| :--- | :--- | :--- | :--- |
| **权限粒度模型** | `Resource → Action (read/write/execute) → Scope Boundary`（先选范围：全库 vs 指定库，再选资源×动作矩阵） | 控制器/Endpoint 特性 `[RequiredPermissions("ocr:recognize")]` 驱动运行时鉴权与文档 `x-permissions` | 模块化功能树 + 前端能力集声明（Feature Capabilities Registry） |
| **前端体验要点** | **渐进式披露**（全库 vs 自定义限制）、选中写动作隐含/提示读动作、**爆炸半径摘要警示**（如“已授 2 个写入权限”）、支持关键字实时搜索与过滤 | 通过文档聚合生成交互式权限说明，确保 API 帮助页、鉴权策略、客户端 SDK 100% 同源 | 创建/编辑时提供场景快捷预设 + 必填命名 + 明确**过期时间策略** + 使用审计（`Last Used`） |
| **防遗漏机制** | 网关路由强制绑定资源策略；新增未声明策略路由在 CI 阻断合并 | xUnit `EndpointAuthorizationParityTests` 遍历 `EndpointDataSource`，零容忍“既无匿名声明也无权限元数据”的端点 | 引导端点下发版本号/能力摘要，前后端版本漂移时主动提示重新部署 |

### 4.2 本项目最优架构选型

结合本项目单机/Docker/桌面三宿主特性，选择 **“Declarative Metadata + EndpointDataSource Gate + Unified MetaCatalog” 组合方案**：
1. **以代码注解为单一事实源**：废除 `ApiKeyMiddleware.ResolveTargetModule` 的 `path.StartsWith` 手工表，改用强类型属性 `[RequireScope("ocr:recognize")]` + 默认模块兜底策略（`[ModuleScope("kb")]`）直接挂在 Controller / Action 上。
2. **用现有 Swagger + `McpCatalogRegistry` 自动生成 `MetaCatalog`**：将 `McpCatalogRegistry` 升级为 **统一能力目录中心**，同时管理：模块基础信息、旗下 MCP 工具清单、旗下 REST 二级 Action 节点（读/写/管理分级）。
3. **测试期双门禁锁死**：利用 `EndpointDataSource` + `check.mjs` 建立前后端双向覆盖门禁，从工程源头杜绝新增功能“后端写了忘记加权限、前端页面忘记接入口”的系统性退化。

---

## 五、当前系统可复用基础设施盘点

实施上述升级无需推倒重来，本仓库以下资产均可直接复用：

1. **权限与目录核心骨架**：
   - [McpCatalogRegistry.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/Security/McpCatalogRegistry.cs)：已具备模块节点（`chat`/`search`/`files`/`ocr`/`sources`/`index`/`models`/`system`）、`SupportsApi`/`SupportsMcp` 双协议标识、`ComposePrompt()` 与 `ToolToModuleMap`。只需扩展增加 `RestActions` 列表与 `Kb/Graph/Gpu` 等细化分类或归属映射即可。
   - [ApiKeyPermissionMatrix.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/Security/ApiKeyPermissionMatrix.cs)：已实现 `ConcurrentDictionary` 缓存化的 `ParseJsonOrTokens`、`HasScope`（支持 `:` 与 `/` 分层）、`GetEffectiveAllowedKnowledgeBases`、`IsMcpToolPermitted`。
   - [ApiKeysController.cs](../Host/ReferenceRAG.ApiHost/Controllers/ApiKeysController.cs)：已完整实现 `ExpiresAt` 参数接收与存储，`ISourceCatalog` 与 `IKnowledgeBaseService` 可直接注入用于完善 `/api/apikeys/meta-catalog`。
2. **OCR 能力自描述接口**：
   - [OcrController.cs](../Host/ReferenceRAG.ApiHost/Controllers/OcrController.cs#L448)：`/api/ocr/capabilities` 已动态汇报可用引擎与熔断状态，`/api/ocr/profiles` 已支持预设管理，可零成本接入新建 API Key 指引和 `Settings.js` 状态卡片。
3. **OpenAPI 文档与静态门禁基座**：
   - [WebHost/Program.cs](../Host/ReferenceRAG.WebHost/Program.cs#L106-L115) 与 [DesktopHost/Program.cs](../Host/ReferenceRAG.DesktopHost/Program.cs#L98) 均已注册 `AddEndpointsApiExplorer()` + `AddSwaggerGen()`，天然提供全量 Route + HttpMethod + ActionDescriptor 元数据。
   - 现有门禁样板（直接复用其 `RepoRoot()` 查找与 `WebApplication` 测试模式）：
     - [McpInputSchemaGateTests.cs](../tests/ReferenceRAG.Host.Tests/McpInputSchemaGateTests.cs)（`G-MCP-1/G-MCP-3`）
     - [SpaRouteContractGateTests.cs](../tests/ReferenceRAG.Host.Tests/SpaRouteContractGateTests.cs)（`G-SPA-1`）
     - [FrontendViewIntegrityTests.cs](../tests/ReferenceRAG.Host.Tests/FrontendViewIntegrityTests.cs) & [wwwroot/check.mjs](../Business/ReferenceRAG.Business/wwwroot/check.mjs)
     - [scripts/verify-gate.ps1](../scripts/verify-gate.ps1)

---

## 六、具体可落地解决方案

### 6.1 方案阶段 1（P0 紧急修复）：消除权限旁路与运行态版本盲区

1. **修复 `ApiKeyMiddleware.ResolveTargetModule` 全量路由覆盖（立即堵住 111 个孤儿端点）**：
   - 立即修正 `/api/aiquery` -> `/api/ai`（对应 `AIQueryController`）；
   - 将所有未纳管控制器补全至精确模块（建议拆分为明确归属或增加 `knowledge` / `graph` / `ocr` 分支）：
     - `POST /api/knowledge-bases/{id}/documents/{docId}/ocr` 及 `rechunk?enableOcr=true` 需校验 **OCR 与知识库/索引双重作用域**（或要求 `ocr:recognize`）；
     - `/api/knowledge-bases/*`、`/api/jobs/*` 归属 `sources` / `index`（或在目录中扩展或细分写操作如 `index:write` / `sources:write`）；
     - `/api/knowledge-base-search*`、`/api/knowledge-evidence*`、`/api/knowledge-answers`、`/api/graph/node|neighbors|search|subgraph|stats`、`/api/semantictest/*`、`/api/reranktest/*`、`/v1/rerank*` 归属 `search`；
     - `/api/graph/rebuild|nodes|edges` 归属 `index`；
     - `/api/gpu/*`、`/api/performance/*`、`/api/platform/*` 归属 `system`（其中 `POST /api/gpu/shrink`、`POST /api/system/restart` 标记为高危管理动作）；
     - `/v1/models*` 归属 `models`；
     - `GET /api/paths` 归属 `sources`。
2. **修复 `ApiKeyPermissionMatrix.HasScope` 反向提权漏洞**：
   - 将 `ApiKeyMiddleware` 对敏感端点的判定下沉到动作级（如 `DELETE /api/ocr/profiles/{id}` 校验 `"ocr:profiles:write"` 或 `"ocr:manage"`，而非粗粒度 `"ocr"`）；
   - 移除或严格收窄 [ApiKeyPermissionMatrix.cs:L44-45](../Infrastructure/ReferenceRAG.Infrastructure/Features/Security/ApiKeyPermissionMatrix.cs#L44-L45) 的反向宽放逻辑，避免持有 `"ocr:recognize"` 的受限 Key 意外获得 `"ocr"` 模块级管理权限。
3. **重构 `ApiKeysController.GetMetaCatalog()` 契约**：
   - 返回体补充 `knowledgeBases`（避免前端并发拆拼请求）、用 `ISourceCatalog` 替代陈旧的 `config.Sources`、下发各模块 REST 二级动作描述节点（如 `ocr:read`、`ocr:recognize`、`ocr:profiles:write`）；
   - 注入服务端构建指纹字段 `catalogVersion` / `moduleSignature` / `buildTimestampUtc`（由程序集版本号 + `McpCatalogRegistry` 哈希算出）。
4. **增强 `ApiKeys.js` UX 与正确性**：
   - 增加**服务端目录一致性告警**：当客户端预期核心模块（如 `ocr`）未出现在返回的 `categories` 中时，弹出醒目提示：“当前连接的服务端目录版本不含预期模块（可能正运行旧版镜像/未重建 Release 二进制），请检查宿主构建与重启状态”；
   - 在表单与列表全面接入 `ExpiresAt`（提供“永久 / 7 天 / 30 天 / 90 天 / 自定义日期”快捷项，表格区分正常、即将过期与已过期状态）；
   - 修复 `openGuide()`：若在桌面端（`app://`），主动使用实际本机 API 地址（如从 `API_URL` 解析或 `http://127.0.0.1:7897`），并在 JSON 模板补充传输说明（`"type": "streamableHttp"` / SSE 兼容性说明）；
   - 更新快捷授权预设：`selectStandardOps` 保留基础问答检索，同时新增 **「AI 多模态全能（含 OCR 识别）」** 与 **「只读检索 + 只读 OCR 识图」** 按钮，不再遗漏视觉识图模块。
   - **修复桌面端/生产发布流水线认知**：任何涉及 `Controllers/` 或 `McpCatalogRegistry` 的改动严禁仅用 `-FrontendOnly`，须重编 `ReferenceRAG.Business.dll` 与宿主并重启容器/重出 Release 包。

---

### 6.2 方案阶段 2（架构治本）：Declarative `[RequireScope]` 单一事实源

参考业界 OpenAPI + `EndpointDataSource` 模式，彻底淘汰手工前缀字符串判断：

```csharp
// 目标形态示意：自定义属性直接实现 ASP.NET Core 元数据契约
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class RequireScopeAttribute : Attribute
{
    public string Scope { get; }          // 如 "ocr:recognize", "ocr:profiles:write", "system:gpu:write"
    public string RiskLevel { get; }      // "Read" | "Execute" | "Dangerous"
    public RequireScopeAttribute(string scope, string riskLevel = "Read") { ... }
}
```

- **中间件直接读端点元数据**：`var requiredScopes = context.GetEndpoint()?.Metadata.GetOrderedMetadata<RequireScopeAttribute>();`（优先读取路由匹配后的终点元数据，未匹配则返回 404，不再用 `Path.StartsWith` 猜测控制器）。
- **OpenAPI `IOperationFilter` 自动透出**：利用已引入的 `Swashbuckle.AspNetCore` 读取 `RequireScopeAttribute`，自动向 `/swagger/v1/swagger.json` 的每个 Operation 注入 `x-required-scope` 与 `x-risk-level`，供内置帮助页 `ApiHelp.js`、API Key 权限说明与自动化测试共同消费。

---

### 6.3 方案阶段 3（P0~P2 分期）：全站前端功能缺口补全路线图

1. **P0（运维控制面 & OCR 完整体验）**：
   - `System.js`：新增 **「GPU 显存与 Session 驻留」** 卡片（接 `GET /api/gpu/memory`、`GET /api/gpu/sessions`、`POST /api/gpu/shrink`）；补充告警规则管理弹窗（接 `GET/POST/DELETE /api/system/alerts/rules`）、索引指标摘要与受二次确认保护的服务重启按钮；
   - `Settings.js`（OCR 页签）：补充 `CustomModelDirectory`、`VlmTimeoutSeconds`、`BookBatchSize`、`ExternalFetchTimeoutSeconds`、`AllowedExternalImageRoots` 配置字段及「重置默认」按钮（`DELETE /api/settings/components/ocr`）；在在线测试面板与预设表单增加 `Roi`、`DoAngle`/`MostAngle`、`Brightness`/`BinarizeThreshold`、`JsonSchema`，并用 `<canvas>` 叠加渲染返回的 `lines[].box` / `words[].box` 检测框；新增 **「OCR 批量与异步任务」** 抽屉/子面板（接入 `recognizeBatch` 与 `createJob`/`getJob`/`cancelJob`）。
2. **P1（知识库高阶治理 & 有据问答闭环）**：
   - `KnowledgeBases.js`：补充 `EmbeddingSpec` 与 `ChunkingSpec` 的新建/编辑/删除弹窗；增加知识源联调审计抽屉（`getLinkEvents`）、词法索引异常检测与自愈按钮（`lexical-index` / `backfill` / `repair`）；将后台任务列表接通 `/api/jobs/active`、`history` 与 `pruneJobs`；
   - `Search.js` 或 `KnowledgeBases.js`：增加 **「有据问答体验面板（0 Token 熔断演示）」**，接入 `knowledgeBaseSearchApi.answer`（`/api/knowledge-answers`）；
   - `Reader.js` / `FileSearch.js`：补充 `fileSystemApi.findFiles`（按文件名通配快速过滤）、Markdown `/api/filesystem/outline` 章节跳转增强，并评估按权限开关开放文件上传/新建目录与 Zip 打包下载。
3. **P2（接口清理、代码收敛与兼容性调试）**：
   - **清理冗余孤岛**：删除或归档未挂载路由的 `app/views/ModelsSimple.js` 与 `app/views/lexical-search-template.js`；
   - **收口 `Chat.js` API 调用**：将 `Chat.js` 内的裸 `ragFetch(\`\${API_URL}/chat/...\`)` 统一收敛至 `chatApi`（补齐 `stream`、`capabilities`、`getSessionContext`），消除统计误报与鉴权头不一致风险；
   - `Performance.js`：为 `semanticTestApi` / `rerankTestApi` 补全历史跑批记录（`records`）表格与清空操作；
   - `ApiHelp.js` / `Guide.js`：增加 `/v1/models`、`/v1/rerank`、`/v1/embeddings` 的 curl / Python / LangChain / Cherry Studio 兼容接入片段与快捷自检按钮。

---

## 七、问题本质的同类质量门禁与防回归测试设计

本次排查揭示出的共性工程漏洞是：**后端已交付能力、RBAC 权限路由矩阵、MCP/API 元数据目录、前端视图/部署产物四者之间缺乏自动化对齐约束（Parity Gate）**。建议在现有 [verify-gate.ps1](../scripts/verify-gate.ps1) 与 `tests/ReferenceRAG.Host.Tests/` 中新增以下 **5 道自动化门禁**，从 CI 层面彻底封死此类回归：

| 门禁编号 | 拟建测试文件 / 脚本 | 检验对象与机制 | 拦截的同类故障 |
| :---: | :--- | :--- | :--- |
| **G-RBAC-1**<br>（核心安全门禁） | `tests/ReferenceRAG.Host.Tests/EndpointScopeParityGateTests.cs` | 仿照 `McpInputSchemaGateTests` 启动测试 `WebApplication`，注入 **`EndpointDataSource`** 枚举全部 HTTP 端点（排除静态资源、SPA fallback 与 `/__diag`），断言每个业务 Action：<br>1. 要么具备 `[AllowAnonymous]` / 命中显式公开探针白名单；<br>2. 要么 `ResolveScope` / `RequireScopeAttribute` 返回非空 Scope，且该 Scope 的模块前缀存在于 `McpCatalogRegistry.GetCatalog()` 中。 | **100% 拦截“新增控制器或重命名路由（如 `/api/ai`）后忘记配置鉴权前缀”导致 `111/278` 接口静默裸奔事故**。 |
| **G-RBAC-2**<br>（提权与旁路回归） | 扩展 `ApiKeyAuthorizationTests.cs` | 针对 OCR 与高危操作建立集成断言矩阵：<br>1. 仅授 `search` / `files` 的 Key 调用 `POST /api/knowledge-bases/{id}/documents/{docId}/ocr`、`POST /api/ai/query`、`POST /api/gpu/shrink` **必须返回 HTTP 403**；<br>2. 仅授 `"ocr:recognize"` 的 Key 调用 `PUT/DELETE /api/ocr/profiles/{id}` **必须返回 HTTP 403**（直接锁死 `HasScope` 反向提权 Bug）。 | 防止通过知识库旁路、拼写错误或细粒度反向通配绕过模块授权。 |
| **G-CAT-1**<br>（目录与运行态契约） | `tests/ReferenceRAG.Host.Tests/MetaCatalogContractTests.cs` | 端到端测试请求 `GET /api/apikeys/meta-catalog`：<br>1. 断言返回的 `categories` 必须包含当前注册所有非空模块（含 `ocr`）及期望工具集；<br>2. 断言 `sources` 与 `knowledgeBases` 字段与真实测试存储同步（不再退化为空或旧配置）；<br>3. 断言返回结构体含版本号/摘要字段。 | 防止 `MetaCatalog` 接口漏字段或与 `McpCatalogRegistry` / `ISourceCatalog` 脱节。 |
| **G-FE-1**<br>（前后端路由覆盖率门禁） | `scripts/check-frontend-api-parity.mjs`（融入 `check.mjs` & `verify-gate.ps1`） | 通过静态 AST + 控制器路由解析，执行两项门禁：<br>1. **后端新增接口防遗忘门禁**：汇总所有控制器路由，减去一份严格受审的 `allowlist.json`（仅允许纯兼容性 `/v1/*` 协议端点、REST 别名如 `/api/filesystem/lines` 及内部调试探针），**任何未在 `allowlist` 中的控制器 Endpoint 若在 `app/api/index.js` 或 `views/*.js` 无调用即报错阻断**；<br>2. **`api/index.js` 僵尸方法门禁**：校验 `api/index.js` 导出的方法必须在至少一个 View/Store/Layout 中被引用（已有待补界面者登记入带过期日期或 Issue 追踪的 `pending-ui-baseline.json`，新增封装严禁零引用）。 | **杜绝“后端做了功能（如 `GpuController`、`Ocr batch/jobs`、`ExpiresAt`），前端开发半途断联却无人察觉”的历史重演**。 |
| **G-REL-1**<br>（构建部署一致门禁） | 扩展 `scripts/deploy-linux.ps1` & `scripts/release.ps1` | 1. 在 `deploy-linux.ps1 -FrontendOnly` 模式注入保护：对比上次镜像构建以来的 `git diff --name-only`，若包含 `Controllers/`、`Middleware/`、`Security/`、`Ocr/` 等后端变更，**默认拒绝 `-FrontendOnly` 并警告需全量镜像部署**（需显式 `-Force` 才能跳过）；<br>2. 发布验收或部署脚本健康检查阶段，额外比对远端 `/api/apikeys/meta-catalog` 模块列表与仓库 `McpCatalogRegistry` 期望模块列表是否一致。 | **根除“代码明明已提交 OCR，但部署或验收时看了旧二进制/热更错觉导致的误判”**。 |

---

## 八、验证与变更清单一览

- 本文档为纯调研、分析与门禁设计产出，未改写任何应用或测试源代码。
- 所有控制器路径、端点数（`278`）、未映射端点数（`111`）、前端未覆盖端点数（`28`）、各 `Api` 对象未使用方法计数，均于 2026-11-30 在当前工作区代码实测核验。
