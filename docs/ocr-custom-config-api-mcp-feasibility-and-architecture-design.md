# 通用自定义参数 OCR 识别接口（MCP 与 REST API）可行性调研与架构设计方案

> **编制日期**：2026-11-29  
> **文档类型**：可行性调研、逻辑/性能/安全瓶颈头脑风暴、业界主流方案对比、设计模式重构蓝图  
> **关联文档**：
> - [PDF 与 OCR 基础服务第一性原理重构与全新架构实施方案](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/pdf-ocr-first-principles-architecture-and-implementation-plan.md)
> - [OCR 服务解耦与配置下沉调研](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/pdf-ocr-decoupling-and-decentralized-config-architecture.md)
> - [重排适配器策略与双层状态机架构设计方案](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/rerank-adapter-strategy-and-state-machine-design.md)
> - [MCP 生产接口二次复验：工具语义缺陷、提示词剩余缺口与设计模式优化调研](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/mcp-production-tool-semantics-defects-and-pattern-optimization-study.md)

---

## 1. 核心结论与可行性总评

### 1.1 需求理解与当前代码基线核查

针对目标命题——**“新增一个支持自定义参数配置的通用 OCR 识别接口（同时支持 MCP 与 REST API 调用），用于外部图片文字识别”**，经对当前代码库逐文件核查后，得出以下客观现状：

系统**已经具备初级版本的通用 OCR API 与 MCP 入口**（并非从零搭建），包括：
- REST API：[OcrController.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/OcrController.cs)（提供 `POST /api/ocr/recognize`、`GET /api/ocr/status` 及模型包管理接口）
- MCP 工具：[OcrMcpTools.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/OcrMcpTools.cs)（注册了 `OcrRecognizeImage`）
- 业务门面与推理引擎：[IOcrService.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Domain/IOcrService.cs)、[OcrService.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Services/OcrService.cs)、[RapidOcrOnnxEngine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/RapidOcrOnnxEngine.cs)、[CloudVlmOcrEngine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/CloudVlmOcrEngine.cs)、[CompositeOcrEngine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/CompositeOcrEngine.cs)

然而，**现有实现距离“通用、支持自定义参数配置、高并发、可扩展、可用于各类外部图片场景”存在显著断层**：

| 维度 | 现有实现状态 | 核心欠缺 |
| :--- | :--- | :--- |
| **自定义参数配置** | API 仅开放 `minConfidence`、`minMeaningfulChars`；MCP 仅开放 `minConfidence` | 底层 `IOcrInferenceEngine` 无参数透传契约；`RapidOcrNet 2.0.0` 原生支持的十余项检测/方向/词框超参数全部被硬编码；无预处理参数、无 VLM Prompt/Schema、无“命名参数预设 (Profile)”机制 |
| **外部图片输入能力** | 仅支持 FormFile/RawBody/Base64，或位于已注册 `ISourceCatalog` 知识源内的本地路径 | 不支持受控外部 `imageUrl`、不支持 ROI 局部裁剪、不支持外部多图批量或外部多页 PDF 按页识别 |
| **多引擎路由与 VLM 复用** | `CompositeOcrEngine` 死板选取第一个可用引擎，忽略 `OcrExecutionOptions.Engine`；`CloudVlmOcrEngine` 仅读 `SILICONFLOW_*` 环境变量 | 未集成系统已有 `ModelProviders` 与本地多模态聊天引擎（`LocalLlamaChatClient` / `LocalOnnxChatClient`）；无法实现“端侧快筛 → 低置信度/复杂排版自动升级 VLM”的级联策略 |
| **性能与并发隔离** | 全局静态 `SemaphoreSlim(1, 1)` 串行阻塞所有引擎；CPU `numThread: 2` 硬编码；全图无降采样解码 | 网络 I/O 型 Cloud VLM 会卡死本地 CPU/GPU 推理；未接入已有的 `HardwareAcceleration` 策略；缺少队列背压、结果去重缓存与模型空闲卸载状态机 |
| **安全与协议契约** | `ApiKeyMiddleware.ResolveTargetModule` 遗漏 `/api/ocr`；`OcrMcpTools` 声明 `UseStructuredContent = true` 却缺 `OutputSchemaType` | 任意带 `AllowApi=true` 的低权限 Key 均可越权调用 OCR 与下载模型；MCP 返回全量坐标易击穿 `400,000` 字符上限；序列化命名在 MVC（PascalCase）与 MCP（camelCase）之间存在割裂 |

### 1.2 最终可行性结论

- **技术可行性：极高（★★★★★）**。当前仓库已沉淀 **80% 以上的可复用基础设施**（`RapidOcrNet 2.0.0`、`SkiaSharp 3.119.1`、`Docnet.Core 2.6.0`、`AutoExecutionStrategy`、`ComponentConfigHub`、`ModelLifecycleStateMachine<T>`、`JobStateMachine`、`BookBatchStateMachine`、`MultimodalMessageAdapter`、`McpHelper.Core 2.4.0`）。**无需引入重量级外部服务（如 Python Sidecar / PaddleServing Docker）**，即可在纯 .NET 10 进程内演进为工业级通用 OCR 网关。
- **架构优化必要性：极高**。通过 **适配器模式 + 策略/责任链模式 + 多层状态机 + 舱壁/缓存装饰器** 的组合重构，不仅能满足外部图片自定义参数识别，还能反向反哺知识库 PDF 扫描件与图片入库管道。

---

## 2. 当前系统基础设施与可复用资产盘点

> [!NOTE]
> 以下资产清单均经过当前工作区代码与 `Directory.Packages.props` 实证核对，可直接纳入新方案复用，避免重复造轮子。

### 2.1 已安装的第三方库与运行时底座

| 依赖包 / 组件 | 当前版本 / 来源 | 当前 OCR 利用率 | 新方案中的复用方式 |
| :--- | :--- | :--- | :--- |
| **`RapidOcrNet`** | `2.0.0` ([Directory.Packages.props](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Directory.Packages.props#L16)) | 低（仅调用 `PythonCompat` 预设 + `ImgResize`/`TextScore`） | 完整释放 `RapidOcrOptions`（`Padding`、`LimitSideLen`、`BoxThresh`、`BoxScoreThresh`、`UnClipRatio`、`DoAngle`、`MostAngle`、`ClsThresh`、`ClsPreserveAspectRatio`、`WidthHeightRatio`、`MinHeight`、`ReturnWordBox`、`ReturnSingleCharBox`）及 `InitModels(..., SessionOptions)` GPU 加速重载；同时包内自带 PP-OCRv5 模型结构兼容能力 |
| **`SkiaSharp`** | `3.119.1`（`RapidOcrNet 2.0.0` 传递依赖，已在 [RapidOcrOnnxEngine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/RapidOcrOnnxEngine.cs#L8) 使用） | 低（仅用于 `SKBitmap.Decode`） | **零新增依赖**实现整套图像预处理管线：`SKCodec` 降采样解码（防大图 OOM）、ROI 裁剪、Exif/角度旋转、ColorMatrix 灰度/对比度/亮度增强、卷积锐化、二值化与自适应 Padding |
| **`Microsoft.ML.OnnxRuntime` / `.DirectML` / `.Gpu`** | `1.24.4` ([Directory.Packages.props](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Directory.Packages.props#L32-L34)) | 未接入 OCR（仅用于 Embedding / Rerank） | 通过系统已有 `IExecutionStrategy` 为 `RapidOcr` 构建带 CUDA / DirectML / CPU 的 `SessionOptions` |
| **`Docnet.Core` & `PdfPig`** | `2.6.0` / `0.1.16` | 已用于知识库入库管道 | 通过已有 `PdfiumPageRasterizer` 复用，使外部 OCR 接口直接支持多页 PDF 切片按页光栅化识别 |
| **`LLamaSharp` & `Microsoft.Extensions.AI`** | `0.30.0` / `10.10.0` | 仅用于 Chat 对话 | 通过 `IChatClient` + `MultimodalMessageAdapter` 将本地 GGUF 视觉模型（`MtmdWeights`）与 ONNX OGA 视觉模型无缝适配为本地 VLM OCR 引擎 |
| **`ModelContextProtocol` & `McpHelper.Core`** | `2.2.0` / `2.4.0` | 已注册 `OcrMcpTools` | 复用 `McpToolRegistry`、`McpPermissionGuard`、`McpInputAdapters`、`McpResult` 及 `OutputSchemaType` 强类型契约 |

### 2.2 系统已有内部基础设施组件

| 基础设施组件 | 代码位置 | 现有能力 | 复用与改造策略 |
| :--- | :--- | :--- | :--- |
| **组件配置中心** | [ComponentConfigHub.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Configuration/ComponentConfigHub.cs) | 基于 `catalog.db` 的独立强类型配置持久化 | 除 `"ocr"` 全局默认配置外，新增 `"ocr.profiles"` 存储命名参数预设（Profiles）；并在内存增加缓存与变更版本号，消除每请求反复查询 SQLite |
| **硬件加速策略体系** | [AutoExecutionStrategy.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/HardwareAcceleration/Strategies/AutoExecutionStrategy.cs) | 自动探测 CUDA / DirectML / CPU 并配置 `SessionOptions` | 直接接入 `RapidOcrOnnxAdapter`，让 `OcrExecutionOptions.PreferredBackend` 从“占位字段”变为真实可用的 GPU/CPU 调度能力 |
| **模型生命周期状态机** | [ModelLifecycleStateMachine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/ModelManagement/StateMachine/ModelLifecycleStateMachine.cs) | `Unloaded -> Loading -> Ready -> Inferring -> Idle`，支持 `ModelLease` 租约与滑动过期卸载 | 直接托管 `RapidOcr` ONNX 会话生命周期，实现空闲自动释放内存/显存，以及下载新模型包热切换时的安全排空（Drain） |
| **双层异步作业与分卷状态机** | [JobStateMachine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/JobStateMachine.cs) / [BookBatchStateMachine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Domain/BookBatchStateMachine.cs) | 任务排队、进度推送、取消、断点检查点 | 用于批量图片或外部多页 PDF 的异步 OCR 作业通道（`POST /api/ocr/jobs`） |
| **多模态适配与视觉能力匹配** | [MultimodalMessageAdapter.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Chat/Services/MultimodalMessageAdapter.cs) / [IVisionCapabilityMatchingStrategy.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Chat/Services/IVisionCapabilityMatchingStrategy.cs) | Data URI/Base64/URL 解析、GGUF `mmproj` 与 OGA `vision.onnx` 探测 | 复用视觉能力判定逻辑，自动识别系统当前配置的云端/本地模型是否具备 VLM OCR 能力 |
| **二进制魔数嗅探与输入沙箱** | [BinaryMagicGuard.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Guards/BinaryMagicGuard.cs) / [OcrImageInput.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Services/OcrImageInput.cs) | PNG/JPEG/BMP/GIF/WebP/PDF 魔数检测、ReparsePoint 符号链接逃逸拦截 | 保留安全门禁并扩展为多源输入适配器（补充 TIFF 支持与 SSRF 安全外链下载器） |
| **权限矩阵与目录单一事实源** | [ApiKeyPermissionMatrix.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Security/ApiKeyPermissionMatrix.cs) / [McpCatalogRegistry.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Security/McpCatalogRegistry.cs) | API/MCP 双层模块+工具白名单校验、协议提示词统一管理 | 为 OCR 补齐独立模块或显式映射（消除 `ApiKeyMiddleware` 越权盲区） |

---

## 3. 深度头脑风暴：现状缺陷与可行性 / 逻辑 / 性能 / 安全全景排查

### 3.1 逻辑与设计缺陷（Logic & Architecture Gaps）

1. **引擎选择逻辑静默失效（P0）**  
   - **现状证据**：[DocumentExtractionExtensions.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/DocumentExtractionExtensions.cs#L20-L27) 将 `RapidOcrOnnxEngine` 与 `CloudVlmOcrEngine` 编入 `CompositeOcrEngine`；[CompositeOcrEngine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/CompositeOcrEngine.cs#L41) 仅执行 `_engines.FirstOrDefault(e => e.IsAvailable)`。
   - **后果**：无论用户在设置页将 `OcrExecutionOptions.Engine` 改为 `CloudVlm` 还是在单次请求中想切换引擎，只要本地安装过 RapidOCR 模型包，请求永远走 RapidOCR；`OcrExecutionOptions.Engine` 与 `PreferredBackend` 实际上处于“未接线”状态。
2. **跨层参数契约断裂（P0）**  
   - **现状证据**：`IOcrInferenceEngine.RecognizeImageAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken ct)` 不接收任何参数对象，[OcrService.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Services/OcrService.cs#L66-L82) 只能在推理**完成后**按 `ConfidenceThreshold` 做事后行过滤。
   - **后果**：无法把请求级的 `BoxThresh`、`UnClipRatio`、`DoAngle`、`ReturnWordBox`、`Prompt`、`OutputFormat`、`Roi` 等配置下沉到推理期，也无法让单次请求覆盖全局引擎或模型选择。
3. **Cloud VLM 与系统模型中心割裂，Local VLM 闲置（P1）**  
   - **现状证据**：[CloudVlmOcrEngine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/CloudVlmOcrEngine.cs#L45-L47) 仅读取 `SILICONFLOW_API_KEY`、`SILICONFLOW_BASE_URL`、`SILICONFLOW_VLM_MODEL` 环境变量，完全无视 [ObsidianRagConfig.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Models/ObsidianRagConfig.cs#L91) 中的 `ModelProviders` 与全局代理配置 `NetworkConfig.Proxy`；而 `LocalLlamaChatClient`（支持 `MtmdWeights`）与 `LocalOnnxChatClient` 尚未作为 OCR 引擎适配器接入。
4. **MCP 工具契约违规与上下文爆炸风险（P1）**  
   - **现状证据**：[OcrMcpTools.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/OcrMcpTools.cs#L32) 声明了 `UseStructuredContent = true`，却未指定 `OutputSchemaType`（对照同项目其他 7 个工具均显式声明了 `OutputSchemaType`，见 [McpResultContracts.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/McpResultContracts.cs)）；同时返回结果无条件序列化全部 `OcrLine` 的 4 点多边形 `BoundingPolygon`。
   - **后果**：高密度扫描页（数百行甚至开启词级框时数千框）序列化后的 JSON 极易超过 `McpResult.MaxPayloadChars = 400_000` 触发 `too_large` 失败，且浪费 Agent 上下文 Token。
5. **命名策略与错误语义不统一（P2）**  
   - **现状证据**：[Program.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.WebHost/Program.cs#L103) 为 MVC 全局配置了 `PropertyNamingPolicy = null`（PascalCase）。`OcrController` 的 `Recognize` 返回 `ActionResult<OcrResult>` 为 PascalCase，而 `GetStatus` 匿名对象为 camelCase，`OcrMcpTools` 又为 camelCase；并且 [OcrController.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/OcrController.cs#L148-L151) 将 `JsonException` 与图像校验错误混为一谈，统一报错“无效的图像输入或图像超过 10 MB”。
6. **高分辨率长图/小字条幅检测失效盲区（P2）**  
   - **现状证据**：`RapidOcrOnnxEngine` 硬编码 `RapidOcrOptions.PythonCompat`（`Padding = 0`）并强制覆盖 `ImgResize`。对于文字紧贴边缘的截图（缺白边 Padding）或极宽横幅/极窄长图（缺 `WidthHeightRatio`/`MinHeight` Letterbox 补齐），DBNet 极易漏检首尾字符或误判。

### 3.2 性能与资源瓶颈（Performance & Resource Bottlenecks）

1. **全局静态互斥锁引发跨引擎队头阻塞（Head-of-Line Blocking）**  
   - **现状证据**：`OcrService` 使用 `private static readonly SemaphoreSlim _inferenceGate = new(1, 1);` ([OcrService.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Services/OcrService.cs#L24))。
   - **性能剖析**：
     - 当 Cloud VLM 请求在等待远端 HTTP 响应（通常 3–30s）时，本地 RapidOCR 请求会被完全挂起；
     - 并发突发时，所有 HTTP 请求携带最高 `10 MB` 的 `byte[]` 缓冲区在 `WaitAsync(ct)` 上无界堆积，50 个并发请求即可瞬时锁死 `> 500 MB` 托管堆内存且无任何背压淘汰（`429`）。
2. **无硬件加速与粗粒度同步锁**  
   - **现状证据**：[RapidOcrOnnxEngine.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/RapidOcrOnnxEngine.cs#L38-L87) 使用 `lock (_gate)` 同步包裹模型 SHA-256 校验、图像解码和 CPU `numThread: 2` 推理。
   - **后果**：既阻塞 ASP.NET Core 线程池 Worker，又无法发挥本机 NVIDIA CUDA / DirectML GPU 算力（单页端侧耗时从 GPU 级 ~80–200ms 退化到 CPU 级 800–2500ms）。
3. **重复配置读取与 Sync-Over-Async 隐患**  
   - **现状证据**：`RapidOcrOnnxEngine.IsAvailable` 内使用 `configHub.GetOptionsAsync<OcrExecutionOptions>("ocr").GetAwaiter().GetResult()`，每次检测与推理反复触发 SQLite 读取与 JSON 反序列化。
4. **大图全量像素解码内存尖峰**  
   - **现状证据**：`RapidOcrOnnxEngine` 允许最高 4,000 万像素（`40_000_000`），`SKBitmap.Decode(codec)` 会先分配约 **160 MB** 原始 RGBA 位图，随后才在 `RapidOcr.Detect` 内缩放到 `MaxImageDimension`（如 1536px）。利用 `SKCodec.GetScaledDimensions` 进行解码期下采样可将单图内存峰值压缩 **70%–85%**。
5. **模型内存常驻不可回收 & 缺乏幂等结果缓存**  
   - 切换或长期闲置 `pp-ocrv4-server`（204.5 MB 权重 + ONNX Runtime 内存池）后无法像 Embedding/Rerank 那样按滑动过期自动卸载；重复传入同一张截图时无哈希缓存，反复消耗推理算力。

### 3.3 安全与权限治理缺口（Security & Authorization Gaps）

1. **`ApiKeyMiddleware` 路由作用域遗漏（P0 安全漏洞）**  
   - **现状证据**：[ApiKeyMiddleware.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Middleware/ApiKeyMiddleware.cs#L263-L296) 的 `ResolveTargetModule(pathStr)` 映射了 `chat`、`search`、`sources`、`files`、`index`、`models`、`system`，唯独**漏掉了 `/api/ocr`**！导致只要 API Key 启用了 `AllowApi = true`，哪怕作用域仅被管理员勾选为 `search`，依然可以越权调用 `POST /api/ocr/recognize` 甚至触发 `POST /api/ocr/packages/{id}/download`。
2. **外部图片 URL 的 SSRF 与流式 DoS 风险**  
   - 若直接支持外部 `imageUrl` 入参而未做地址与网络层防御，攻击者可通过 `http://127.0.0.1:...`、`http://169.254.0.0/16`（链路本地 / 云元数据地址） 或 302 重定向探测内网/云元数据，或通过慢速分块流耗尽连接。
3. **外部本地路径访问越界风险**  
   - 对“外部图片识别”而言，不能因为“方便外部图片”就放开任意本地绝对路径读取（否则等同于给 MCP/REST 客户端开启任意文件探测漏洞）。必须严格区分：
     - **受控输入通道**：上传文件 / Base64 / SSRF 校验后的 `http(s)` URL；
     - **本地路径通道**：默认继续限制在 `ISourceCatalog` 授权范围内，仅当管理员显式配置白名单外置临时目录（`AllowedExternalImageRoots`）且经过 `ReparsePoint` 校验时才允许访问。

---

## 4. 开源库选型调研与业界主流方案对比

### 4.1 .NET / C# OCR 与图像预处理库选型对比

| 候选库 | 技术底座 | 模型兼容性 | 硬件加速 | 优劣势分析 | 推荐定位 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`RapidOcrNet 2.0.0`** *(仓库已安装)* | `SkiaSharp` + `Clipper2` + `Microsoft.ML.OnnxRuntime` | PP-OCRv3 / v4 / **v5** | 支持传入定制 `SessionOptions` (CUDA / DirectML / OpenVINO / CPU) | **零新增包即可立刻释放全部参数与 GPU 加速**；原生支持行框 + 词框 (`ReturnWordBox`) + 单字框 (`ReturnSingleCharBox`)；支持 Net10 & AOT | **当前主力端侧引擎（必保留并深度挖掘）** |
| **`Sdcb.SimdPaddleOCR 2.0+`** | 纯托管 C# ONNX 解释器 (`SimdOnnx`) + 手写 SIMD / Vulkan / Metal | PP-OCRv4 / v5 / **v6** | CPU AVX-512/AVX2/NEON + **Vulkan / Metal** | 彻底脱离 `OnnxRuntime` 与 `SkiaSharp` 原生二进制，容器极轻量且性能极优；但需重新引入包并重构权重分发包（`ChineseV6Tiny/Small/Medium`） | **可作为可选新增适配器或下一阶段纯托管/Vulkan 替代候选** |
| **`Sdcb.PaddleOCR` (PaddleSharp)** | Paddle Inference / OpenVINO C++ 原生库 | Paddle 原生推理格式 | OpenVINO / CUDA | 精度高但原生 DLL 体积数百 MB，与现有 ONNX Runtime 生态并存会显著膨胀发布包 | ❌ 不推荐引入 |
| **`Tesseract 5`** | C++ `libtesseract` | `.traineddata` | CPU | 英文打印体轻量可用，但对中文混排、倾斜截图、表格版面识别精度远逊于 PP-OCRv4/v5 | ❌ 不推荐主力使用 |
| **`Windows.Media.Ocr`** | Windows 10/11 WinRT 系统组件 | 系统语言包 | OS 内置 | 仅限 Windows DesktopHost 生效，Linux/Docker 不可用，适合作为桌面端免下载兜底适配器 | 🟡 仅作桌面端可选补充 |
| **`SkiaSharp 3.119.1`** *(已传递集成)* | Skia 跨平台图形引擎 | — | CPU SIMD | 随 `RapidOcrNet` 已存在，支持子采样解码、ColorFilter（对比度/灰度/反相）、旋转、裁剪、卷积锐化 | **首选图像预处理底座（零新增依赖）** |

> **选型结论**：短期与中期**坚持基于已有的 `RapidOcrNet 2.0.0` + `SkiaSharp 3.119.1` + `OnnxExecutionProviderHelper`** 做深度挖掘，同时在架构层面通过 `IOcrEngineAdapter` 为 `Sdcb.SimdPaddleOCR` 或 `Windows.Media.Ocr` 预留无缝插槽。

### 4.2 业界主流 OCR / Document AI / MCP 方案横向对比

| 方案 | 参数配置与调用方式 | 输出格式与粒度 | 值得借鉴的核心特性 |
| :--- | :--- | :--- | :--- |
| **Mistral OCR (`POST /v1/ocr`)** | `model`, `document` (URL/Base64), `table_format` (`markdown`/`html`/`null`), `extract_header`, `extract_footer`, `include_blocks`, `confidence_scores_granularity` | 原生结构化 JSON + 每页 `markdown` + 嵌入图坐标 | **按块粒度控制输出载荷**；清晰分离表格式样与页眉页脚，极适合喂给 LLM |
| **Azure AI Document Intelligence (Layout)** | `urlSource` / `base64Source`, `outputContentFormat` (`text`/`markdown`), `features` (`ocr.highResolution`, `formulas`), `pages` 页码范围 | `content` + `pages` + `paragraphs` + `tables` + `boundingRegions` 多边形 | **按需开启昂贵特性（`features` Opt-in）**；支持页码切片 `pages="1-3,5"` |
| **PaddleOCR / PP-StructureV3 & Umi-OCR** | `options` 配置字典：`maxSideLen` / `limit_side_len`, `box_thresh`, `unclip_ratio`, `use_angle_cls`, `tbpu.parser`（排版后处理） | 文本 + 4 点坐标 + 置信度 + 排版还原（多栏/段落合并） | **参数命名直觉化** + **后处理排版器（TBPU）** 将零散行框聚类合并为逻辑段落 |
| **MinerU / Surya / VLM 级联流水线** | 常规页走高速专用 OCR；复杂表格/公式/手写体/指定 Schema 提取走 VLM (`Qwen2.5-VL` / `Qwen3-VL`) + 自定义 `prompt` | Markdown / LaTeX / 严格 JSON Schema | **双轨级联（Cascading Pipeline）** 在成本、延迟与复杂语义准确率之间取得最佳帕累托最优 |
| **主流 MCP OCR Server 实践** | 统一输入（`filePath` / `imageUrl` / `base64Data`）+ `language` + `prompt` + `outputFormat` + `jsonSchema`，配 `anyOf` 与强错误码 | 精简 `TextContent` + 受控 `structuredContent` | **对 Agent 友好的扁平参数 + 预设模板（Preset）**，避免将 20 个深度学习超参直接暴露给模型引发填参错误 |

---

## 5. 设计模式深度优化架构（Adapter + Strategy + StateMachine）

为彻底消除现有 `OcrService` / `CompositeOcrEngine` / `RapidOcrOnnxEngine` 的硬编码耦合与性能瓶颈，本方案采用 **“四模式协同架构”**：

1. **适配器模式（Adapter）**：统一三层异构边界——**多源输入适配**、**多引擎推理适配**、**多格式输出适配**；
2. **策略模式与责任链（Strategy & Chain of Responsibility）**：解耦**四级参数合并链**、**图像预处理管线**、**引擎智能路由/置信度级联**、**版面重建**及**硬件加速协商**；
3. **三层状态机（Three-Tier State Machine）**：复刻并升级本项目在 `Rerank` 与 `KnowledgeBase` 中验证成熟的范式——外层管理**模型生命周期与熔断健康**，中层管理**单次推理阶段流转与遥测**，任务层管理**异步批量分页检查点**；
4. **装饰器模式（Decorator / Proxy）**：提供**双通道舱壁限流（Bulkhead）**与**幂等结果缓存（Caching）**，零侵入主引擎逻辑。

### 5.1 总体架构拓扑

```mermaid
flowchart TD
    subgraph Entry["统一入口层 (API & MCP Adapters)"]
        API["REST API: OcrController<br/>POST /api/ocr/recognize | /jobs | /profiles"]
        MCP["MCP Tools: OcrMcpTools<br/>ocr_recognize_image | ocr_list_profiles"]
        Auth["安全门禁: ApiKeyMiddleware ('ocr' Scope)<br/>+ McpPermissionGuard + OcrInputSanitizer"]
        API --> Auth
        MCP --> Auth
    end

    subgraph Facade["门面与参数决议层"]
        ParamChain["四级参数合并责任链 (IOcrParameterResolver)<br/>SystemDefault → ComponentHub → Profile → RequestOverride"]
        InputAdapter["多源输入适配器 (IOcrInputResolver)<br/>Multipart / Base64 / AuthorizedPath / SSRF-Safe URL / PDF"]
    end

    subgraph Decorators["横切装饰层 (Decorators)"]
        CacheProxy["幂等指纹缓存代理 (ImageSHA256 + ParamSHA256)"]
        LaneBulkhead["双通道舱壁限流装饰器<br/>LocalComputeLane vs RemoteNetworkLane + 有界队列"]
    end

    subgraph StateMachines["三层状态机与管线驱动"]
        ExecSM["单次执行状态机 (OcrExecutionStateMachine)<br/>Validating → Preprocessing → Acquiring → Inferring → Escalating → Formatting"]
        PrePipe["SkiaSharp 预处理责任链<br/>SubsampleDecode → ROI → Rotate → Enhance → Resize/Pad"]
        LayoutPipe["排版后处理策略<br/>Raw / ReadingOrder / ParagraphMerge / Markdown"]
        Router["引擎路由策略 (IOcrRoutingStrategy)<br/>Explicit | ConfidenceCascade | CapabilityFallback"]
        CircuitSM["引擎熔断健康状态机<br/>Closed ↔ Open ↔ HalfOpen"]
    end

    subgraph Adapters["统一推理引擎适配器 (IOcrEngineAdapter)"]
        E1["RapidOcrOnnxAdapter<br/>+ ModelLifecycleStateMachine<br/>+ AutoExecutionStrategy (CUDA/DML/CPU)"]
        E2["CloudVlmOcrAdapter<br/>接入 ModelProviders / OpenAI 兼容视觉 API"]
        E3["LocalVlmOcrAdapter<br/>桥接 IChatClient (MtmdWeights / OGA Vision)"]
        E4["可选扩展: SimdPaddleOcrAdapter / WindowsMediaOcrAdapter"]
    end

    Auth --> ParamChain
    Auth --> InputAdapter
    ParamChain --> CacheProxy
    InputAdapter --> CacheProxy
    CacheProxy --> LaneBulkhead
    LaneBulkhead --> ExecSM
    ExecSM --> PrePipe
    PrePipe --> Router
    Router --> CircuitSM
    CircuitSM --> E1
    CircuitSM --> E2
    CircuitSM --> E3
    CircuitSM --> E4
    E1 --> LayoutPipe
    E2 --> LayoutPipe
    E3 --> LayoutPipe
```

### 5.2 适配器模式设计（解决依赖倒置与异构统一）

#### (1) 解决工程层依赖倒置
当前项目分层为 `Infrastructure -> Business -> ApiHost`：
- `CloudVlmOcrEngine` 与 `RapidOcrOnnxEngine` 位于 `Infrastructure`；
- `MafChatService`、`LocalLlamaChatClient`、`LocalOnnxChatClient`、`MultimodalMessageAdapter` 位于 `Business`。

**架构解法**：
- 在 `Infrastructure/Features/Ocr/Domain` 定义精简纯抽象：
  - `IOcrEngineAdapter`：接收 `(OcrImageFrame frame, OcrEffectiveOptions options, CancellationToken ct)`；
  - `IOcrVlmProviderResolver`（或由 `Business` 实现 `IOcrEngineAdapter` 注册 `LocalVlmOcrAdapter` 与 `ConfiguredProviderVlmOcrAdapter`）：通过 ASP.NET Core DI 的 `IEnumerable<IOcrEngineAdapter>` 自动聚合来自 `Infrastructure` 与 `Business` 的全部引擎适配器，**彻底避免跨层反向引用**。

#### (2) 核心适配器契约定义

```csharp
namespace ReferenceRAG.Core.Features.Ocr.Domain;

/// <summary>
/// 标准化图像帧（避免各引擎重复编解码与内存拷贝）
/// </summary>
public sealed record OcrImageFrame(
    ReadOnlyMemory<byte> EncodedBytes,
    string MimeType,
    int Width,
    int Height,
    string ContentSha256);

/// <summary>
/// 统一 OCR 推理引擎适配器契约（Adapter Pattern）
/// </summary>
public interface IOcrEngineAdapter
{
    string EngineId { get; }          // e.g. "rapid_ocr", "cloud_vlm", "local_vlm"
    string DisplayName { get; }
    OcrEngineKind Kind { get; }       // LocalCompute | RemoteIo
    OcrEngineCapabilities Capabilities { get; } // SupportsBoxes, SupportsWordBox, SupportsPrompt, SupportsJsonSchema
    bool IsAvailable { get; }

    Task<OcrEngineOutput> RecognizeAsync(
        OcrImageFrame frame,
        OcrEffectiveOptions options,
        CancellationToken ct = default);
}
```

#### (3) 输入源适配器与输出格式适配器
- **`IOcrInputResolver`（输入源适配责任链）**：
  - `MultipartFileInputAdapter` / `RawStreamInputAdapter`
  - `Base64DataUriInputAdapter`（兼容纯 Base64 与 `data:image/...;base64,...`）
  - `ScopedLocalPathInputAdapter`（校验 `ISourceCatalog` 与可选白名单 `AllowedExternalImageRoots`，保留 `ReparsePoint` 符号链接阻断）
  - `SafeHttpUrlInputAdapter`（带 SSRF DNS/IP/Redirect 校验的外部图像抓取）
- **`IOcrOutputFormatter`（输出格式适配器）**：
  - `PlainTextFormatter`、`MarkdownLayoutFormatter`、`StructuredJsonFormatter`、`McpBoundedFormatter`（自动根据 `includeBoxes` 与 `MaxPayloadChars` 安全裁剪坐标）。

### 5.3 策略模式与责任链设计

#### (1) 四级自定义参数合并责任链 (`IOcrParameterResolver`)
遵循本项目在 [pdf-ocr-decoupling-and-decentralized-config-architecture.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/pdf-ocr-decoupling-and-decentralized-config-architecture.md#L172-L237) 确立的合并律，升级为显式参数校验与回显链：

$$\text{EffectiveOptions} = \text{SystemBuiltin} \oplus \text{ComponentConfigHub("ocr")} \oplus \text{NamedProfile(profileId)} \oplus \text{RequestOverrides}$$

- **关键防呆原则**（吸取 `mcp-production-tool-semantics-defects-and-pattern-optimization-study.md` 教训）：
  - 对非法数值（如 `minConfidence = -0.2`、`maxSideLen = 0`）**直接拒绝并返回 `400 / invalid_argument`**，绝不静默吞错；
  - 对未知/错拼字段采用拒绝或显式 `ignoredWarnings` 回显；
  - 响应体中按需返回 `effectiveOptions`（或 `appliedProfile`），让调用方和 AI Agent 明确感知实际生效参数。

#### (2) `SkiaSharp` 图像预处理管道策略 (`IOcrImagePreprocessor`)
采用 **Pipes and Filters（管道-过滤器）责任链**，且当所有预处理参数处于默认态时实现**零分配快速旁路（Fast-Path Bypass）**：

```mermaid
flowchart LR
    Raw["原始字节流"] --> Check{"有预处理/缩放<br/>或 ROI 需求?"}
    Check -- "否且已合规" --> Bypass["Fast-Path 直接透传"]
    Check -- "是" --> Decode["1. SKCodec 子采样解码<br/>(限制解码像素防 OOM)"]
    Decode --> Roi["2. ROI 区域裁剪<br/>(归一化/像素坐标)"]
    Roi --> Orient["3. EXIF/显式角度旋转<br/>(0/90/180/270)"]
    Orient --> Filter["4. 视觉增强滤镜<br/>(灰度/对比度/亮度/二值化/锐化)"]
    Filter --> Encode["5. 自适应尺寸约束与编码<br/>输出 OcrImageFrame"]
```

- **性能收益**：高分辨率手机拍照发票（如 `4000x3000`，12MP）经由 `SKCodec` 降采样解码为长边 `<= 2048`，单张解码耗时与内存占用降低 **75%** 以上；ROI 裁剪后再送入 VLM 可直接减少 **50%–80%** 视觉 Token 消耗与计费。

#### (3) 智能引擎路由与置信度级联策略 (`IOcrRoutingStrategy`)
支持四种路由策略按请求动态切换：

| 路由策略 (`engineStrategy`) | 执行逻辑 | 典型适用场景 |
| :--- | :--- | :--- |
| **`auto`（默认智能选择）** | 若请求含 `jsonSchema` / 强表格 Markdown 需求且 VLM 可用则选 VLM；否则优先本地 `rapid_ocr`（0 费用低延迟） | 通用外部调用与 MCP 工具默认行为 |
| **`explicit`（强制指定）** | 严格路由至 `preferredEngine`（`rapid_ocr` / `cloud_vlm` / `local_vlm`）；不可用直接按标准错误码失败，不静默偷换 | 确定性压测、隐私离线合规（严禁出网） |
| **`cascade`（置信度级联升级）** | 第 1 阶段由 `rapid_ocr` 毫秒级粗识；若 `avgConfidence < cascadeThreshold`（如 `0.72`）或 `lines.Count == 0` 或检测到密集表格特征，自动升级至 `cloud_vlm` / `local_vlm` 精识 | 发票、模糊拍照、手写批注、复杂学术公式图表 |
| **`fallback`（容错降级链）** | 按优先级链表依次尝试可用且未熔断的引擎；发生降级时**必须在响应头/体标注 `degraded=true` 与 `degradationReason`** | 高可用生产服务 |

### 5.4 三层状态机体系（复用并扩展现有状态机）

对齐 [rerank-adapter-strategy-and-state-machine-design.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/rerank-adapter-strategy-and-state-machine-design.md#L138-L160) 的工程风格，构建三层状态机：

```mermaid
stateDiagram-v2
    state "Tier 1A: 本地模型生命周期 (复用 ModelLifecycleStateMachine)" as T1A {
        Unloaded --> Loading : 首个请求触发 EnsureLoaded
        Loading --> Ready : SHA256校验 + SessionOptions挂载完成
        Ready --> Inferring : 获取 ModelLease 租约
        Inferring --> Ready : 释放租约并重置滑动定时器
        Ready --> Unloading : 空闲超时 / 热切换模型包排空
        Unloading --> Unloaded : 释放 ONNX Session 内存
    }

    state "Tier 1B: 引擎健康熔断器 (OcrCircuitBreakerStateMachine)" as T1B {
        Closed --> Open : 连续失败/超时 >= N 次 (默认 3 次)
        Open --> HalfOpen : 冷却时间到达 (默认 30s)
        HalfOpen --> Closed : 探测请求成功
        HalfOpen --> Open : 探测失败，重置冷却
    }

    state "Tier 2: 单次请求执行状态机 (OcrExecutionStateMachine)" as T2 {
        [*] --> ValidatingInput
        ValidatingInput --> ResolvingOptions
        ResolvingOptions --> CheckingCache
        CheckingCache --> Completed : 缓存命中 (<1ms)
        CheckingCache --> Preprocessing : 缓存未命中
        Preprocessing --> AcquiringLane : 申请 LocalCompute / RemoteIo 舱壁配额
        AcquiringLane --> TimedOut : 队列已满/等待超时 (429 / 503)
        AcquiringLane --> InferringPrimary
        InferringPrimary --> EscalatingVlm : 触发 Cascade 升级条件
        InferringPrimary --> Formatting : 主引擎命中达标
        EscalatingVlm --> Formatting
        Formatting --> Completed
        InferringPrimary --> Failed : 不可恢复异常
    }
```

- **Tier 1A 解决的核心痛点**：解决 `RapidOcrOnnxEngine` 当前模型常驻不释放以及 `OcrPackageInstaller` 下载覆盖模型时可能与正在推理的线程发生文件占用/句柄冲突的问题（通过 `ModelLease` 计数排空后安全卸载再切换）。
- **Tier 1B 解决的核心痛点**：避免外部 Cloud VLM API 宕机或限流（429）时，所有请求持续等待 90s 超时造成雪崩，熔断期间瞬时切换本地引擎并标记 `degraded`。
- **Tier 3（异步批量作业状态机）**：直接复用现有 `JobStateMachine` + `BookBatchStateMachine` 驱动多图或外置 PDF 的分段异步识别。

### 5.5 舱壁隔离与幂等缓存装饰器

1. **双通道舱壁限流（`LaneBulkheadOcrDecorator`）**：
   - **本地计算通道 (`LocalComputeLane`)**：`SemaphoreSlim(maxLocalConcurrency)`（默认 CPU 模式 `1–2`，GPU 模式可配置为 `2`）+ **有界等待队列**（`maxQueuedRequests`，例如 `16`）；队满时直接快速返回 `429 Too Many Requests` / MCP `rate_limited`，严禁堆叠上百 MB 图片缓存。
   - **远程网络通道 (`RemoteIoLane`)**：独立 `SemaphoreSlim(maxRemoteConcurrency)`（默认 `4–8`），与本地计算**彻底解耦互不阻塞**。
2. **内容指纹结果缓存（`CachingOcrDecorator`）**：
   - Cache Key = `SHA256(RawImageBytes) : SHA256(CanonicalEffectiveOptionsJson)`；
   - 有界 LRU + 短 TTL（如默认 5 分钟、最大 128 条且限制总文本字节上限 `<= 32 MB`），支持请求参数 `useCache: false` 跳过；对 Agent 多轮重复读取同一截图的场景可实现 **< 1ms** 响应。

---

## 6. 统一自定义参数契约、REST API 与 MCP 工具设计

### 6.1 统一自定义参数体系 (`OcrCustomParameters`)

所有参数分为 **6 大正交维度**，既可保存为**命名预设（Profile）**，也可在单次 API/MCP 调用时**局部覆写**：

```json
{
  "profile": "document_hd",
  "engine": {
    "strategy": "cascade",
    "preferredEngine": "rapid_ocr",
    "modelPackage": "pp-ocrv4-server",
    "hardwareBackend": "Auto",
    "vlmProviderId": "prov_sf",
    "vlmModel": "Qwen/Qwen3-VL-8B-Instruct",
    "cascadeConfidenceThreshold": 0.72
  },
  "preprocessing": {
    "roi": { "x": 0.0, "y": 0.0, "width": 1.0, "height": 1.0, "unit": "normalized" },
    "maxSideLen": 2048,
    "limitSideLen": 736,
    "padding": 50,
    "rotateAngle": null,
    "grayscale": false,
    "contrast": 1.0,
    "brightness": 0.0,
    "binarizeThreshold": null,
    "sharpen": false
  },
  "detection": {
    "doAngle": true,
    "mostAngle": true,
    "clsThresh": 0.9,
    "clsPreserveAspectRatio": true,
    "boxThresh": 0.3,
    "boxScoreThresh": 0.5,
    "unClipRatio": 1.6,
    "widthHeightRatio": 8.0,
    "minHeight": 30
  },
  "recognition": {
    "language": "auto",
    "minConfidence": 0.5,
    "minMeaningfulChars": 1,
    "granularity": "line"
  },
  "vlm": {
    "prompt": "精确识别图片中的全部文字与表格，保留 Markdown 排版，不要输出额外解释。",
    "outputFormat": "markdown",
    "jsonSchema": null,
    "temperature": 0.01,
    "maxTokens": 2048
  },
  "output": {
    "format": "markdown",
    "layoutMode": "reading_order",
    "includeBoxes": true,
    "includeEffectiveOptions": true,
    "includeTimings": true,
    "useCache": true,
    "timeoutSeconds": 60
  }
}
```

#### 参数向底层引擎的精确映射说明
- **`RapidOcrNet 2.0.0` 映射**：
  - `padding` $\rightarrow$ `RapidOcrOptions.Padding`（解决文字紧贴截图边缘漏检）
  - `maxSideLen` / `limitSideLen` $\rightarrow$ 若显式开启 `limitSideLen > 0` 且 `imgResize == 0` 则走短边自适应；否则 `ImgResize = maxSideLen`
  - `doAngle`, `mostAngle`, `clsThresh`, `clsPreserveAspectRatio` $\rightarrow$ 1:1 映射 `RapidOcrOptions` 同名字段
  - `boxThresh`, `boxScoreThresh`, `unClipRatio`, `widthHeightRatio`, `minHeight` $\rightarrow$ 1:1 映射 `RapidOcrOptions` 同名字段
  - `granularity`: `"word"` $\rightarrow$ `ReturnWordBox = true`；`"char"` $\rightarrow$ `ReturnWordBox = true, ReturnSingleCharBox = true`；`"line"` / `"text_only"` $\rightarrow$ 默认行级
  - `minConfidence` $\rightarrow$ **注意设计权衡**：底层 `RapidOcrOptions.TextScore` 建议保持 `0`（或由外层统一按 `minConfidence` 过滤），以便同时统计原始检测行与过滤率，并在置信度过低时供 `Cascade` 策略判断是否升级 VLM！
- **通用默认值细节优化**：现有 `OcrExecutionOptions.MinMeaningfulCharThreshold` 为 `10`（这是为知识库索引过滤图标噪声设计的），但**面向外部通用图片识别 API/MCP 时，默认 `minMeaningfulChars` 应为 `0` 或 `1`**，避免外部用户识别“验证码 / 短标签 / 按钮文字（如 4 个字）”时被知识库噪声门禁误清空！

### 6.2 内置参数预设中心（Named OCR Profiles）

将常用超参组合固化为开箱即用预设（存储于 `ComponentConfigHub` 键 `"ocr.profiles"`，支持增删改查）：

| 预设 ID (`profile`) | 核心参数特征 | 适用场景 |
| :--- | :--- | :--- |
| **`balanced`** *(默认)* | `RapidOcr`, `maxSideLen=1536`, `padding=32`, `doAngle=true`, `granularity=line`, `minMeaningfulChars=0` | 日常截图、文档图片通用识别 |
| **`document_hd`** | `pp-ocrv4-server` (若已装), `maxSideLen=2048`, `limitSideLen=736`, `layoutMode=reading_order`, `format=markdown` | 高清扫描文档、多栏论文/电子书页 |
| **`receipt_enhance`** | `grayscale=true`, `contrast=1.35`, `sharpen=true`, `boxThresh=0.25`, `unClipRatio=1.8`, `strategy=cascade` | 低对比度票据、发票、热敏小票、拍照模糊文档 |
| **`table_markdown`** | `strategy=explicit(vlm)`, `outputFormat=markdown`, 专有表格/公式还原 Prompt | 复杂跨行合并表格、财报、化学/数学公式 |
| **`fast_screenshot`** | `doAngle=false`, `maxSideLen=1280`, `includeBoxes=false`, `layoutMode=raw` | 极速屏幕取词（已知正向，跳过分类器耗时降 ~20%） |

### 6.3 REST API 接口规范设计

为兼容已有客户端并对齐项目内 `OpenAIRerankController` 的标准化输出规范，建议采用如下端点布局：

| HTTP 方法与路由 | 用途 | 关键输入与输出契约 |
| :--- | :--- | :--- |
| **`POST /api/ocr/recognize`** *(升级现有)* | 单图同步通用识别 | 支持三种传参：`multipart/form-data`（`file` + 可选 JSON 字段 `options` / 扁平 query 参数）、`application/json`（`imageBase64` / `imageUrl` / `filePath` + `profile` + `options`）、原始二进制流。<br/>建议新增 query/header 协商 `naming=camel` 或统一遵循驼峰响应契约（同时保留旧版字段兼容或显式版本号 `/api/v2/ocr/recognize`）。 |
| **`POST /api/ocr/recognize/batch`** | 小批量多图同步识别（上限如 `<= 10` 张） | 传入 `images[]`（支持混合 Base64 / URL / 路径）+ 共享 `profile`/`options`，并发经双通道限流后聚合返回。 |
| **`POST /api/ocr/jobs`** & **`GET /api/ocr/jobs/{jobId}`** | 大批量图片 / 外部多页 PDF 异步作业 | 复用 `JobStateMachine` + `BookBatchStateMachine` + `PdfiumPageRasterizer`，支持 `pageRange`（如 `"1-5,8"`）、`dpi`/`maxSideLen`、SignalR 进度推送与断点取消。 |
| **`GET /api/ocr/capabilities`** | 能力与健康探测 | 返回可用引擎列表（`rapid_ocr`, `cloud_vlm`, `local_vlm`）、各引擎熔断状态（`Closed`/`Open`）、已安装模型包、支持的预处理滤镜、内置/自定义 Profile 列表与当前大小限制。 |
| **`GET/PUT/DELETE /api/ocr/profiles/{id?}`** | 自定义参数配置预设管理 | 增删改查并校验用户自定义参数预设，持久化至 `catalog.db` (`ComponentConfigHub`)。 |

**标准化响应体示例（包含遥测与状态机阶段追踪）**：

```json
{
  "success": true,
  "requestId": "ocr_9f8e7d6c5b4a",
  "engineUsed": "rapid_ocr",
  "appliedProfile": "receipt_enhance",
  "degraded": false,
  "degradationReason": null,
  "cacheHit": false,
  "format": "markdown",
  "fullText": "...",
  "averageConfidence": 0.942,
  "lineCount": 18,
  "lines": [
    {
      "text": "合计金额：￥128.00",
      "confidence": 0.97,
      "box": { "topLeft": {"x": 42, "y": 310}, "topRight": {"x": 320, "y": 310}, "bottomRight": {"x": 320, "y": 338}, "bottomLeft": {"x": 42, "y": 338} }
    }
  ],
  "timingsMs": {
    "decode": 14.2,
    "preprocess": 9.8,
    "queueWait": 0.4,
    "inference": 162.5,
    "postprocess": 3.1,
    "total": 190.0
  },
  "effectiveOptions": {
    "engine": "rapid_ocr",
    "maxSideLen": 2048,
    "doAngle": true,
    "boxThresh": 0.25
  }
}
```

### 6.4 MCP 工具集设计与语义对齐（对齐 `McpCatalogRegistry` 规范）

吸取 [mcp-production-tool-semantics-defects-and-pattern-optimization-study.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/mcp-production-tool-semantics-defects-and-pattern-optimization-study.md) 的经验——**MCP 工具数量宜精简、参数宜扁平直觉、必须具备 `OutputSchemaType` 且严格防上下文爆仓**：

#### 1. 升级主力工具：`ocr_recognize_image` (`OcrRecognizeImage`)
- **输入设计（高频扁平参数 + 低频 JSON 高级扩展 + 预设引用）**：
  - 数据源（三选一互斥，经 `McpInputAdapters` 严格校验）：
    - `filePath`: 授权知识源或管理员显式配置的外部图片沙箱目录路径
    - `base64Data`: Base64 或 Data URI 图像（上限 `10 MB`）
    - `imageUrl`: 公网 HTTP/HTTPS 图片链接（强制经过 SSRF 防护网关）
  - 常用自定义控制参数（LLM 最容易准确填写的字段）：
    - `preset`: 参数预设名（如 `"balanced"` / `"document_hd"` / `"receipt_enhance"` / `"table_markdown"` / `"fast_screenshot"`，或用户自定义预设）
    - `engine`: `"auto"` | `"rapid_ocr"` | `"cloud_vlm"` | `"local_vlm"` | `"cascade"`
    - `outputFormat`: `"plain_text"` | `"markdown"` | `"json"`
    - `prompt`: VLM 模式自定义识别指令（如“仅提取表格并输出 JSON”）
    - `language`: 语言提示（`"auto"` / `"ch"` / `"en"` / `"ch+en"`）
    - `minConfidence`: `0.0 ~ 1.0`
    - `includeBoxes`: `bool`（**MCP 默认建议 `false`**，仅在需要定位坐标时显式传 `true`，避免几百个多边形坐标吃光 Agent 上下文与击穿 `400,000` 字符限制！）
    - `granularity`: `"line"` | `"word"` | `"char"`（仅当 `includeBoxes=true` 或需逐词置信度时有效）
  - 高级参数透传通道：
    - `customOptionsJson`: 可选 JSON 字符串，透传 `preprocessing`（`roi`, `contrast`, `rotateAngle`, `maxSideLen`, `padding`）和 `detection`（`boxThresh`, `unClipRatio`, `doAngle`）等精细算法超参；格式非法时由 `McpInputAdapters` 捕获并返回标准 `invalid_argument`（绝不泄露内部序列化异常文本）。
- **强类型输出契约**：
  - 在 [McpResultContracts.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/McpResultContracts.cs) 新增 `OcrRecognizeResult` 类，在 `OcrMcpTools` 上标注 `[McpServerTool(Title = "通用图像 OCR 识别", UseStructuredContent = true, OutputSchemaType = typeof(OcrRecognizeResult))]`；
  - 错误处理复用 `McpResult.Fail(error, errorCode)`，扩充 `McpErrorCodes`：`rate_limited`、`timeout`、`external_fetch_denied`、`ocr_failed`。

#### 2. 新增辅助发现工具：`ocr_list_profiles` (`OcrListProfiles`)
- **用途**：无参（或可选 `includeEngines=true`），返回当前可用 OCR 引擎健康状态及所有内置/用户自定义 `preset` 列表及其参数摘要，使外部 Agent 在不确定该选哪个预设或引擎时先探测再精准调用，完全符合项目既有的 `knowledge_base_list` / `list_sources` 发现-调用范式。

#### 3. 权限目录归属调整
- 目前 `OcrRecognizeImage` 在 `McpCatalogRegistry` 中归属 `ModuleCode: "files"`。随着通用 OCR 服务独立承载外部图片、API 与 VLM 能力，建议在 [McpCatalogRegistry.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Security/McpCatalogRegistry.cs) 与 [ApiKeyMiddleware.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Middleware/ApiKeyMiddleware.cs#L263) 中：
  - 新增独立业务模块 **`"ocr"`**（`SupportsApi: true, SupportsMcp: true`），在 `ResolveTargetModule` 显式将 `/api/ocr` 映射至 `"ocr"`（其中 `/api/ocr/packages/*` 模型下载写操作应要求 `"models"` 或 `"ocr:admin"` 细粒度 scope，不可放给纯识别 Key）；
  - 为保持存量 API Key 向下兼容，也可在迁移期内支持拥有 `"files"` 或 `"ocr"` 任一模块权限的 Key 调用只读识别能力（或文档明确发版迁移指引）。

---

## 7. 安全红线、性能预算与风险评估

### 7.1 外部图片 URL 获取的 SSRF 纵深防御清单

当新增 `imageUrl` 参数用于外部网络图片识别时，必须强制使用独立的 `OcrExternalImageFetcher`（不可共用默认允许自动重定向的普通 `HttpClient`）：

1. **协议白名单**：仅允许 `Uri.UriSchemeHttp` 与 `Uri.UriSchemeHttps`；拒绝 `file://`、`ftp://`、`gopher://`、`data:`（`data:` 应走 Base64 适配器）。
2. **DNS 解析与私有网段封锁（防 DNS Rebinding）**：在发起 TCP 连接前使用 `SocketsHttpHandler.ConnectCallback` 解析目标主机 IP，**显式阻断**以下网段：
   - IPv4：`127.0.0.0/8`（回环）、`10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`（私网）、`169.254.0.0/16`（链路本地 / 云厂商 Metadata 网段）、`0.0.0.0/8`、`100.64.0.0/10`（CGNAT）、多播/广播地址；
   - IPv6：`::1`、`fc00::/7`（ULA）、`fe80::/10`（Link-Local）、IPv4-mapped IPv6（`::ffff:127.0.0.1`）。
   - 将校验通过的 `IPAddress` 直接用于实际 socket connect，杜绝两次 DNS 解析间的 TOCTOU 重绑定攻击。
   - 若内网私有部署确实需要抓取内网图像，必须通过配置显式白名单（如 `AllowedInternalHosts`）放行，默认严格关闭。
3. **重定向与体积预算控制**：
   - `AllowAutoRedirect = false`（或最多 2 跳且每跳重新执行上述 URL+IP 校验）；
   - 连接超时 `<= 5s`，整体下载超时 `<= 15s`；
   - 流式边读边计数，达到 `MaxBytes`（如 `10 MB`）立即截断抛出 `TooLarge`，并在读取前几字节即用 `BinaryMagicGuard.IsImage` 校验魔数（非图像 HTML/JSON 立即中止连接）。

### 7.2 性能预算与并发评估

| 场景 | 硬件/引擎配置 | 预期单次耗时 (P50 / P95) | 峰值内存增量 | 保护机制 |
| :--- | :--- | :--- | :--- | :--- |
| **端侧标准截图 (`balanced`, 1536px)** | RapidOCR v4 Mobile (CPU 4 线程) | 250ms / 600ms | ~60 MB | `SKCodec` 降采样 + `LocalComputeLane` |
| **端侧 GPU 加速 (`document_hd`, 2048px)** | RapidOCR v4 Server (DirectML / CUDA) | 80ms / 220ms | ~150 MB (模型+显存) | `AutoExecutionStrategy` + 滑动过期卸载 |
| **重复图像命中缓存** | `CachingOcrDecorator` | < 1ms | <= 32 MB 全局预算 | `SHA256(bytes)+SHA256(opts)` LRU |
| **端侧快筛 + Cloud VLM 级联** | RapidOCR (~0.3s) + Qwen-VL (~3s) | 3.5s / 8s | 极低（网络 I/O 隔离） | `RemoteIoLane` 独立限流 + 熔断状态机 |
| **突发 30 路并发 10MB 大图** | 双通道舱壁 + 有界队列 (Queue=16) | 排队者正常返回，超限 <5ms 快速拒绝 | 严格封顶（防止 OOM） | 返回 `429` / MCP `rate_limited` |

---

## 8. 分阶段实施路线图与验收门禁

### Phase 1：安全基线、并发隔离与契约修复（低风险快赢）
1. 修复 [ApiKeyMiddleware.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Middleware/ApiKeyMiddleware.cs) `ResolveTargetModule`，补充 `/api/ocr` 模块权限控制与模型下载权限隔离；
2. 拆分 `OcrService` 单一静态 `SemaphoreSlim(1, 1)` 为 **本地计算通道 + 远程网络通道** 双舱壁限流与有界排队；
3. 修复 `RapidOcrOnnxEngine.IsAvailable` 的 sync-over-async SQLite 阻塞，为 `ComponentConfigHub` 注入短期内存缓存与变更失效通知；
4. 为 `OcrMcpTools.OcrRecognizeImage` 补齐 `OutputSchemaType = typeof(OcrRecognizeResult)`，对齐 `McpResultContracts.cs`。

### Phase 2：核心模式重构与全参数透传
1. 抽象 `IOcrEngineAdapter`、`OcrImageFrame`、`OcrEffectiveOptions` 与 `OcrCustomParameters`（覆盖预处理、检测超参、识别粒度、VLM 指令、输出格式）；
2. 实现四级参数合并责任链 `IOcrParameterResolver` 与 `"ocr.profiles"` 预设存储；
3. 基于 `SkiaSharp 3.119.1` 实现可旁路预处理管道 `IOcrImagePreprocessor`（含 `SKCodec` 子采样解码、ROI、角度、对比度/二值化/锐化、Padding）；
4. 升级 `RapidOcrOnnxAdapter`：完整映射 `RapidOcrOptions` 参数、接入 `AutoExecutionStrategy`（CUDA / DirectML / CPU）与 `ModelLifecycleStateMachine<RapidOcrSessionHolder>` 生命周期租约及空闲回收；
5. 新增 `OcrExecutionStateMachine` 与排版后处理策略 `ILayoutReconstructionStrategy`（阅读序与 Markdown 输出）。

### Phase 3：VLM 融合、智能路由与健康熔断
1. 升级 `CloudVlmOcrAdapter`：接入 `ModelProviders`（支持 SiliconFlow / OpenAI / DashScope 等配置）与全局 `NetworkConfig.Proxy`，支持自定义 `prompt` 与结构化 `jsonSchema`；
2. 在 `Business` 层新增 `LocalVlmOcrAdapter`：复用 `IChatClient` / `LocalLlamaChatClient`（`MtmdWeights`）与 `LocalOnnxChatClient`（OGA Vision）作为离线多模态 OCR 引擎；
3. 实现 `ConfidenceCascadeStrategy`（RapidOCR 低置信度自动升级 VLM）与 `OcrCircuitBreakerStateMachine`（连续异常/超时自动熔断与半开恢复）。

### Phase 4：外部输入扩展、异步批处理与可观测性
1. 实现 `OcrExternalImageFetcher`（严格 SSRF `ConnectCallback` IP 校验 + 重定向隔离 + 流式字节熔断）与外置白名单目录沙箱策略；
2. 扩展 `OcrController`（`POST /api/ocr/recognize` 全参数 + `/recognize/batch` + `/jobs` + `/profiles` + `/capabilities`）与 `OcrMcpTools`（升级 `ocr_recognize_image` + 新增 `ocr_list_profiles`，同步更新 `McpCatalogRegistry`）；
3. 前端 [ApiHelp.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/ApiHelp.js) 与 [Settings.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Settings.js) 补充 OCR 参数调试台与预设管理界面。

### Phase 5：质量门禁与端到端验证
1. **后端单元测试 & 集成测试**（`tests/ReferenceRAG.Host.Tests` 与 `tests/ReferenceRAG.Tests`）：
   - 四级参数合并与边界拒绝测试；
   - `SkiaSharp` 预处理滤镜、ROI、Padding 效果与零修改快速旁路验证；
   - `RapidOcrOptions` 词框/字框/超参映射及 `ConfidenceCascadeStrategy` 降级与熔断状态机流转测试；
   - SSRF 测试矩阵（`127.0.0.1`、`169.254.0.0/16` 链路本地、IPv6 `::1`、302 跳转内网拦截）、`ApiKeyMiddleware` `ocr` 越权阻断测试；
   - MCP `tools/list` schema 校验与 `400,000` 字符载荷边界验证。
2. **前端与安全门禁**：
   - `node Business/ReferenceRAG.Business/wwwroot/check.mjs` 与 `npm test`；
   - `pwsh scripts/security-scan.ps1` 零真实凭据泄露验证。

---

> **建议优先落地策略**：若希望在最短周期内交付“外部图片自定义参数 OCR 识别”的可用闭环，推荐按 **Phase 1 → Phase 2（RapidOCR 全参数 + SkiaSharp 预处理 + 预设）→ Phase 4（安全 URL + MCP/API 升级）→ Phase 3（VLM 级联与本地 VLM 复用）** 顺序平滑推进，每阶段均可独立构建、单测与回归。
