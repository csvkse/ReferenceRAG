# 专用模型中心与系统配置解耦架构方案（Feasibility & Design Plan）

> 本文档针对 **“模型管理（`/models`）统一管理 OCR/NER 及未来专用模型”、“外部 HTTP NLP 端点迁入系统设置（`/settings`）”、“词法与 NER 治理中心（`/ner-curation`）去重精简”** 三项架构演进进行可行性、逻辑、性能、设计模式与业界方案对比调研，并给出可落地的具体实施方案。

---

## 1. 现状盘点与痛点分析

### 1.1 当前系统已有基础设施与第三方库（可直接复用）
经代码与依赖清查，仓库已具备以下成熟基础设施：

| 类别 | 已有组件 / 库 | 当前用途 | 可复用能力 |
|---|---|---|---|
| **ONNX 推理运行时** | `Microsoft.ML.OnnxRuntime` (1.24.4) + `.Gpu` / `.DirectML` / `OpenVino` | 向量嵌入、重排、OCR | `InferenceSession`、GPU/DirectML/CPU 加速抽象 |
| **Tokenizer 分词** | `Microsoft.ML.Tokenizers` (2.0.0)、`BERTTokenizers` (1.2.0)、`Tokenizers.HuggingFace` (3.23.1) | BERT/BPE 文本编码 | **替换**当前 `OnnxNerProvider` 中简陋的逐字查表分词，支持 WordPiece / SentencePiece / FastTokenizer 偏移对齐 |
| **OCR 专用模型引擎** | `RapidOcrNet` (2.0.0) + `OcrController` (`ocrApi.getPackages()`) | OCR 识别包管理 | `/models` 页面已有 `ocr` Tab、包清单、下载进度条与启用状态 |
| **模型下载与生命周期** | `ModelManager`、`ModelDownloadCoordinator`、`DirectOnnxDownloadStrategy`、`HuggingFaceSourceAdapter`、`DownloadStateMachine`、`ModelLifecycleStateMachine`、`ResourceScheduler` | Embedding / Rerank / Chat 下载与显存调度 | 支持断点续传、HF 镜像源（`ModelHub.HfEndpoint` / `HfToken`）、滑动过期卸载 |
| **大模型抽象** | `Microsoft.Extensions.AI` (10.10.0) + `MafChatService` + `INerChatClientAccessor` | 对话与 `LlmNerProvider` | 已打通动态感知当前加载的 Chat 模型 |
| **配置持久化** | `ConfigManager` + `ObsidianRagConfig`（含 `NerConfig`、`ModelHubConfig`、`ProxyConfig`） | `appsettings.json` 热保存 | 支持免重启配置热生效 |

### 1.2 当前布局与逻辑存在的欠缺
1. **职责交叉（Cross-Cutting Pollution）**：
   - `/ner-curation` 中嵌入了“ONNX 模型下载/路径配置”和“外部 HTTP NLP 端点配置”，与 `/models`（模型下载与管理）和 `/settings`（外部服务端点与网络配置）职责重叠。
2. **ONNX Tokenizer 精度欠缺**：
   - 当前 `OnnxNerProvider` 使用逐字符 `vocab.txt` 查找（`chunk` 按字符遍历），遇到英文子词（WordPiece `##ing`）、数字或 GLiNER Span 模型时对齐不准确；而系统已引入 `Microsoft.ML.Tokenizers` 和 `Tokenizers.HuggingFace` 尚未被 `OnnxNerProvider` 复用。
3. **专用模型扩展性不足**：
   - `/models` 中已有 `embedding`、`rerank`、`chat`、`providers`、`ocr` 5 个 Tab，若未来再加 NER、ASR（语音转文字）、TTS、Layout 版面分析等专用模型，继续平铺顶层 Tab 会导致导航栏拥挤。
4. **跨页面状态联动**：
   - 用户在 `/models` 下载并启用 ONNX NER 模型，或在 `/settings` 保存外部 HTTP NLP URL 后，`/ner-curation` 需要即时反映最新的 `Ready`/`Unavailable` 状态，而不应要求手动刷新或重启。

---

## 2. 业界主流方案对比与借鉴

| 平台 | 模型管理 vs 系统设置划分 | ONNX / 专用 NLP 模型集成方式 | 对 ReferenceRAG 的借鉴 |
|---|---|---|---|
| **Dify** | **Workspace -> Model Providers** 统一管理 LLM/Embedding/Rerank/TTS/Speech2Text；环境变量与基础设施网关归 **System Settings** | 通过 Plugin/Runtime 统一抽象 `LargeLanguageModel` / `TextEmbeddingModel` 等基类，对外暴露统一 `_invoke()` | 模型资产（含 OCR、NER、未来语音/视觉）归 `/models`；外部 HTTP 微服务连接归 `/settings` |
| **RAGFlow** | **Model Providers** 管理三元组 `modelName@instanceName@providerName` 与权重路由；底层解析微服务（ES/Tika/DeepDoc）由系统配置管辖 | 深度集成 ONNX 版面分析、OCR 与轻量 NLP（如 DeepDoc ONNX 模型），本地零 PyTorch 依赖高速执行 | 采用 `ModelCapability` 枚举 + 统一 `ISpecializedModelPackageAdapter` 管控 OCR / NER / 未来专用模型 |
| **Ollama / LM Studio** | 本地模型仓库与运行状态面板独立；服务端口/代理/外部 API 归系统偏好设置 | 模型清单 Manifest（`model.onnx` + `tokenizer.json`/`vocab.txt` + `config.json`）声明式校验 | 为 NER/OCR 引入声明式 `SpecializedModelManifest`，下载前校验必需文件，避免把 OCR `.onnx` 误当成 NER 模型 |

---

## 3. 设计模式优化方案

为避免后续每增加一类专用模型（OCR、NER、Layout、ASR）就复制一套 Controller/UI 逻辑，采用以下组合设计模式：

### 3.1 适配器 + 策略模式（Adapter + Strategy Pattern）
- **`ISpecializedModelAdapter`**：统一各类专用模型（OCR、NER、未来 Layout/ASR）的清单枚举、文件完整性校验、激活切换与健康探针：
  - `Capability`：`SpecializedCapability.Ocr` / `SpecializedCapability.Ner` / `SpecializedCapability.Audio`
  - `ListRecommended()`：返回推荐模型 Manifest（含 repoId、必需文件清单 `model.onnx` + `vocab.txt`/`tokenizer.json`、预估大小、硬件要求）
  - `ScanLocalPackages(modelsRoot)`：仅扫描对应能力子目录（如 `models/ocr`、`models/ner`）并校验必需文件，杜绝跨品类误识别
  - `ActivateAsync(packageId)`：更新 `ConfigManager` 并通知运行态实例切换
- **`INerTokenizerStrategy`**：将 `OnnxNerProvider` 的分词与偏移映射解耦为可插拔策略：
  - `BertWordPieceTokenizerStrategy`（复用 `Microsoft.ML.Tokenizers` / `BERTTokenizers`，用于 `bert-base-chinese-ner` 等 BIO 序列标注模型）
  - `HuggingFaceFastTokenizerStrategy`（复用 `Tokenizers.HuggingFace`，支持 `tokenizer.json` 与精确字符 span offset mapping，适配 GLiNER / DeBERTa-v3）

### 3.2 状态机模式（State Machine）
- 复用系统已有的 `DownloadStateMachine` 与 `ModelLifecycleStateMachine`：
  - 下载状态：`Idle -> FetchingManifest -> Downloading -> VerifyingFiles -> Ready / Failed`
  - 推理会话状态：`Uninitialized -> Loading -> Ready -> Degraded (CircuitBreaker) / Unloaded (IdleTimeout)`
- 通过 `ResourceScheduler` 统一管控 ONNX `InferenceSession` 内存/显存配额，支持空闲滑动卸载，防止长期驻留挤占 Embedding/Rerank 显存。

### 3.3 门面 + 观察者模式（Facade + Observer）
- **配置变更事件**：`ConfigManager.Save()` 触发轻量 `IConfigChangedNotifier`（或 `OnnxNerProvider` / `HttpRemoteNerProvider` 基于配置版本号懒加载重建 `InferenceSession`），确保 `/models` 切换模型或 `/settings` 修改 HTTP URL 后，`/ner-curation` 与图谱构图管道毫秒级感知生效。

---

## 4. 性能与可行性评估

| 维度 | 评估与优化措施 |
|---|---|
| **内存与显存占用** | `OnnxNerProvider` 采用懒加载 `InferenceSession`（首次抽取时初始化），并可接入 `ResourceScheduler` 的 `SlidingExpiration` 空闲自动释放。 |
| **分词与推理吞吐** | 复用 `Microsoft.ML.Tokenizers` 替代逐字字典查找，支持 batch/滑窗并发与 `ArrayPool` 缓冲复用，单篇长文档 CPU 吞吐预计提升 2~4x 且英文/数字子词不再错位。 |
| **HTTP 端点性能** | `HttpRemoteNerProvider` 复用 `IHttpClientFactory` 命名客户端池（`PooledConnectionLifetime`），避免 `new HttpClient()` 导致的 Socket 耗尽，并强制 10s 超时 + 熔断降级至 `jieba`。 |
| **磁盘与下载安全** | `SpecializedModelHub` 严格校验 `repoId` 与目标子目录边界（防路径穿越），先校验本地文件完整性再激活配置，避免半截损坏文件导致推理崩溃。 |

---

## 5. 具体页面与模块分工重构蓝图

1. **模型管理页面（`/models` — [Models.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Models.js)）**
   - 将现有 `ocr` Tab 升级或扩展为 **`专用模型 (OCR / NER)`**（内部通过子分类筛选 `全部 / OCR 识别 / NER 实体抽取`，未来平滑扩展 `版面分析 / ASR`）：
     - 保留现有 OCR 包（PaddleOCRv4）管理功能不变；
     - 接入 NER ONNX 模型推荐列表（如 `ckiplab/bert-base-chinese-ner`、GLiNER-zh ONNX）、本地扫描（仅限 `models/ner/`）、HuggingFace 镜像下载与一键启用/停用。
2. **系统设置页面（`/settings` — [Settings.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Settings.js)）**
   - 新增或并入 **“外部 NLP / NER 服务”** 配置区（位于“网络与代理”或“服务与安全”旁）：
     - 配置 `Ner.HttpEndpointUrl`（如 `http://127.0.0.1:8000/ner`）与可选 `Ner.HttpApiKey`（Bearer Token），并提供 **“测试连通性”** 按钮（复用代理探测的交互体验）。
3. **词法与 NER 治理中心（`/ner-curation` — [NerCuration.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/NerCuration.js)）**
   - **移除**“外部模型、LLM 与 HTTP 端点配置”大卡片，恢复页面纯粹性；
   - 在“已注册 NER 后端提供者”列表中，对 `onnx`、`http`、`llm` 的 `Unavailable` 状态卡片仅提供轻量的只读原因说明与**一键跳转链接**（`前往模型管理 →` / `前往系统设置 →`）。

---

## 6. 建议实施步骤

1. **后端**：在 `ModelManagement` 新增 `ISpecializedModelAdapter`（`OcrSpecializedAdapter`、`NerSpecializedAdapter`）与 `SpecializedModelsController`（或扩展 `ModelsController`）；为 `OnnxNerProvider` 接入 `Microsoft.ML.Tokenizers` 策略；在 `SettingsController` 支持读写 `Ner.HttpEndpointUrl` / `HttpApiKey` 及连通性探测。
2. **前端**：在 `Models.js` 将 `ocr` Tab 升级为 `专用模型 (OCR / NER)`；在 `Settings.js` 增加外部 HTTP NLP 端点配置与连通性测试；精简 `NerCuration.js` 配置表单，保留状态跳转。
3. **验证与部署**：运行 `dotnet test` 门禁与单测、`node check.mjs`，通过 `scripts/deploy-linux.ps1 -Mode Dev` 部署并由内置浏览器验收 `/models`、`/settings` 与 `/ner-curation` 三页联动。
