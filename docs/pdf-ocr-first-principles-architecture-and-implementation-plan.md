# PDF 与 OCR 基础服务第一性原理重构与全新架构实施方案

> **编制日期**：2026-11-21  
> **报告类型**：架构第一性原理重构、非兼容性优化、设计模式深度融合与端到端实施方案  
> **指导原则**：**处于全新开发演进阶段，坚决摆脱历史数据与历史设计包袱，以高内聚、低耦合、高性能、高可观测性为第一标准**  
> **关联架构**：
> - [统一开发流程与实施规划](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/pdf-ocr-unified-development-flow-and-implementation-plan.md)
> - [OCR 服务解耦与配置下沉调研](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/pdf-ocr-decoupling-and-decentralized-config-architecture.md)

---

## 1. 摆脱历史包袱后的第一性原理重构思考

在脱离“历史设计兼容”与“历史数据兼容”的束缚后，我们从系统本质出发重新审视：
1. **文档提取的本质**：输入是原始字节流（`Stream`）与定位标识（`SourceKey`），输出是结构化切片与元数据（`DocumentExtractResult`）。提取器应当是**自包含、自声明、插件化**的微内核插件；
2. **OCR 的本质**：输入是光栅像素图（`ReadOnlyMemory<byte>`），输出是文字、置信度与排版边界框（`OcrResult`）。它属于**系统级多模态计算基础设施**，与具体文件格式彻底正交；
3. **配置的本质**：不同领域组件的参数（PDF 抽取阈值、OCR 模型置信度、Markdown 标题提权等）属于**组件私有领域状态**，强行聚合成全局神类只会在团队协作与维护中带来连锁失效。配置必须**完全下沉、独立持久化并支持按知识库覆盖**。

```mermaid
flowchart TD
    subgraph 历史包袱架构 (破除)
        A["中心神类 appsettings.json (垄断一切字段)"] --> B["全局重载风暴"]
        C["PdfPigDocumentExtractor (私吞 OCR 逻辑)"] --> D["图片无法识图 / Chat 无法识图"]
        E["各种硬编码 switch-case 路由器"]
    end

    subgraph 第一性原理全新架构 (立新)
        F["微内核插件化提取器注册表 (DocumentExtractorRegistry)"]
        G["一等公民多模态底座 (IOcrService)"]
        H["元数据总线组件配置中心 (ComponentConfigHub in catalog.db)"]
        I["四级策略决议责任链 (Manual > KB Policy > Component Default > Fallback)"]

        F --> G
        F --> H
        F --> I
    end
```

---

## 2. 深度头脑风暴：可行性、逻辑与性能全景排查

### 2.1 逻辑完备性排查与边界设计

| 潜在逻辑盲区 | 缺陷场景与危害 | 第一性原理彻底治理方案 |
| :--- | :--- | :--- |
| **小图噪声污染切片** | 图片包含几文字的图标/LOGO/水印被录入生成无效切片 | 增加 `MinMeaningfulCharThreshold = 10` 与 `ConfidenceThreshold = 0.5` 过滤门禁，低信噪比图片安全标记为 `LowConfidenceOcr`，不生成垃圾向量 |
| **单张图片原图无法溯源** | 检索命中切片后，用户希望看到原始图片而非一串纯文本 | `ImageDocumentExtractor` 产出的分块元数据自动携带 `ImageLocator` 与边界框 `BoundingBox`，为前端视觉原图高亮打下契约底座 |
| **双层 PDF 隐式文本层干扰** | 扫描件已被历史 Acrobat 跑过 OCR，但识别质量极差或存在错位 | 引入双层质量探针：不仅检测字符数 $\ge 30$，更检测乱码率（如替换符数量）；若隐式文本层质量高则 0ms 复用，若为乱码则强制端侧重新识别 |
| **并发任务雪崩** | 用户批量导入 100 张扫描图片导致 100 个推理线程打满机器 | 建立 `System.Threading.Channels` 异步处理队列 + `SemaphoreSlim(1)` 互斥租约，严格控制计算密度，保护在线服务 P99 |

### 2.2 性能与资源控制模型（极致轻量化）

设输入图像长宽为 $(W, H)$，系统执行自适应等比缩放至长边不超过 $S_{\max} = 1536$：
$$W' = \min(W, S_{\max}), \quad H' = H \times \frac{W'}{W}$$

```mermaid
flowchart LR
    A["原始大图 (如 4K 扫描件 3840x2160)"] -->|"等比下采样 (长边 <= 1536)"| B["规范张量输入 (内存占用减少 75%)"]
    B --> C["DBNet 文本检测 (ONNX DirectML/CPU)"]
    C --> D["轻量方向角校正 (Cls)"]
    D --> E["CRNN 文本识别与 CTC 解码"]
    E --> F["输出结构化文本与边界框 (耗时: GPU ~0.2s / CPU ~0.8s)"]
```

- **零外部大型图像依赖**：
  直接在 C# 原生 `Span<byte>` 与内存缓冲上实现无分配的双线性插值缩放与均值归一化，**完全不引入庞大的 System.Drawing.Common（Linux 兼容性差）或外置 C++ 图像库**，整机内存常驻开销稳定在百兆级别。

---

## 3. 设计模式全新重构方案

### 3.1 模式 1：微内核与自声明插件模式 (Microkernel & Plugin Registry)

每个提取器实现 `IDocumentExtractorPlugin`，自声明元数据、支持的扩展名、Magic Bytes 校验与对应的配置类型：

```csharp
public interface IDocumentExtractorPlugin
{
    string ExtractorId { get; }
    IReadOnlySet<string> SupportedExtensions { get; }
    bool CanHandle(Stream stream, string sourceKey);
    Task<DocumentExtractResult> ExtractAsync(Stream stream, string sourceKey, ExtractionContext context, CancellationToken ct);
}
```

- **收益**：`DocumentExtractorRouter` 演进为纯净的注册中心，新增 `.docx`、`.epub`、`.mp3`（Whisper）提取器仅需增加独立类，**主干代码 0 修改**！

### 3.2 模式 2：适配器与门面模式 (Adapter & Facade Pattern)

通用 OCR 服务对外暴露为极其简洁的高层语义门面 `IOcrService`：

```csharp
public interface IOcrService
{
    string EngineName { get; }
    bool IsAvailable { get; }

    Task<OcrResult> RecognizeImageAsync(
        ReadOnlyMemory<byte> imageBytes,
        OcrExecutionOptions? options = null,
        CancellationToken ct = default);

    Task<OcrBatchResult> RecognizePagesAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> pageStream,
        OcrExecutionOptions? options = null,
        IProgress<OcrProgressInfo>? progress = null,
        CancellationToken ct = default);
}
```

- **底层适配器解耦**：
  - `OnnxOcrEngine`：基于 `Microsoft.ML.OnnxRuntime` 的 Det+Cls+Rec 串联推理；
  - `CloudVlmOcrEngine`：基于云端视觉 API（OpenAI 兼容 / Qwen2-VL / GLM-4V）；
  - `SystemMediaOcrEngine`：Windows/macOS 原生平台 OCR 适配器；
  - `MockOcrEngine`：纯内存自动化门禁适配器。

### 3.3 模式 3：有限状态机模式 (Finite State Machine, FSM)

针对长耗时扫描件与多图批量 OCR，在 `catalog.db` 中建立持久化任务状态机：

```mermaid
stateDiagram-v2
    [*] --> Pending : 提交 OCR 任务
    Pending --> Running : 调度器分配计算配额 (Semaphore)
    
    state Running {
        [*] --> DecodingPage
        DecodingPage --> InferringText
        InferringText --> CheckpointSaving : 记录 last_page_index
        CheckpointSaving --> NextPage : 存在下一页
        NextPage --> DecodingPage
        CheckpointSaving --> Aggregating : 最后一页完成
    }

    Running --> Completed : 成功生成规范切片
    Running --> Failed : 异常熔断 (好数据保留)
    Running --> Cancelled : 用户取消响应
```

- **断点续做保障**：进程中断重启后，状态机自动检测 `last_page_index` 并从断点续跑，绝不重复浪费算力。

### 3.4 模式 4：组件配置中心与两级下沉模式 (Decentralized Config Hub)

彻底重构配置管理：
1. **全局主配置 (`SystemSettings`)**：只保留基础环境属性（端口、代理、数据目录）；
2. **组件配置中心 (`IComponentConfigHub`)**：
   - 存储在 `catalog.db` 的 `component_configs` 表中；
   - 强类型读写：`hub.GetOptionsAsync<PdfExtractorOptions>("extractor.pdf")`；
   - 变更时仅通知该组件自身，**绝不触发全局配置重载事件**；
3. **知识库局部策略 (`IngestionPolicy`)**：
   - 知识库可在自身元数据中定义特定规则（如覆盖 `enableOcr: true`）；
   - 运行时通过责任链自动合并生效。

---

## 4. 全新工程落地架构清单与接口契约

### 4.1 目录组织结构（清晰分层）

```
Infrastructure/ReferenceRAG.Infrastructure/
├── Features/
│   ├── DocumentExtraction/
│   │   ├── Domain/
│   │   │   ├── IDocumentExtractorPlugin.cs      # 提取器微内核插件契约
│   │   │   ├── ExtractionContext.cs             # 包含知识库策略与取消令牌的上下文
│   │   │   └── DocumentExtractResult.cs         # 抽取结果与分段元数据
│   │   ├── Extractors/
│   │   │   ├── PdfPigDocumentExtractor.cs       # 纯净的 PDF 提取器 (只依赖 IOcrService)
│   │   │   ├── ImageDocumentExtractor.cs        # 新增图片提取器 (png/jpg/webp)
│   │   │   └── PlainTextDocumentExtractor.cs    # 纯文本/Markdown 提取器
│   │   ├── Services/
│   │   │   └── DocumentExtractorRouter.cs       # 纯净的插件注册与分发路由器
│   │   └── Options/
│   │       └── PdfExtractorOptions.cs           # PDF 专属下沉配置实体
│   ├── Ocr/
│   │   ├── Domain/
│   │   │   ├── IOcrService.cs                   # 通用 OCR 高层业务门面
│   │   │   ├── IOcrInferenceEngine.cs           # 底层推理引擎适配器抽象
│   │   │   ├── OcrResult.cs                     # 结构化结果 (含多边形/置信度)
│   │   │   └── OcrExecutionOptions.cs           # OCR 专属下沉配置实体
│   │   ├── Engines/
│   │   │   ├── RapidOcrOnnxEngine.cs            # ONNX Det+Cls+Rec 引擎实现
│   │   │   ├── CloudVlmOcrEngine.cs             # 云端多模态视觉 API 适配器
│   │   │   ├── CompositeOcrEngine.cs            # 责任链与健康选举组合适配器
│   │   │   └── MockOcrEngine.cs                 # 自动化门禁测试适配器
│   │   └── Services/
│   │       └── OcrService.cs                    # 包含信号量限流与任务状态机的通用服务
│   └── Configuration/
│       ├── IComponentConfigHub.cs               # 组件配置下沉中心接口
│       └── ComponentConfigHub.cs                # 基于 catalog.db 的独立 KV 存储实现
```

### 4.2 结构化 OCR 结果契约定义

```csharp
namespace ReferenceRAG.Core.Features.Ocr.Domain;

public record OcrResult(
    string FullText,
    IReadOnlyList<OcrLine> Lines,
    float AverageConfidence,
    string EngineName,
    TimeSpan ElapsedTime);

public record OcrLine(
    string Text,
    float Confidence,
    BoundingPolygon Box);

public record BoundingPolygon(
    Point TopLeft,
    Point TopRight,
    Point BottomRight,
    Point BottomLeft);
```

---

## 5. 实施演进路线图 (Phase-by-Phase Roadmap)

### 阶段 1：数据底座与组件配置下沉 (Component Config Hub)
1. 在 `catalog.db` 建立 `component_configs (component_key PK, config_json, updated_at)`；
2. 实现 `ComponentConfigHub`，将 `PdfExtractorOptions` 与 `OcrExecutionOptions` 独立持久化；
3. `SettingsController` 开辟 `/api/settings/components/{key}` 读写通道。

### 阶段 2：通用 OCR 基础设施底座与单图提取器落地
1. 建立 `IOcrService` 与 `OcrService`，装配 `SemaphoreSlim(1)` 互斥排队限流；
2. 移植并完善 `RapidOcrOnnxEngine` 的图像等比缩放预处理与 CTC 解码；
3. 实现 `ImageDocumentExtractor.cs`，注册到提取路由，打通 `.png/.jpg/.webp` 直接录入知识库通道；
4. 改造 `PdfPigDocumentExtractor`，将扫描页流直接交由 `IOcrService` 转录。

### 阶段 3：对外能力打通与模型在线下载
1. 创建 `OcrController`（`POST /api/ocr/recognize`）与 `OcrMcpTools`（`mcp_ocr_recognize_image`）；
2. 在 `ModelsController` 注入预置 `PP-OCRv4` 模型包元数据，打通 ModelScope 国内高速下载并自动解压至 `{modelsRootPath}/ocr/`。

### 阶段 4：前端 UI 体验升级
1. `Settings.js`：挂载独立的 `OCR 模型与策略` 标签页，直接读写下沉组件配置；
2. `Models.js`：挂载 `OCR 模型` 资产卡片与下载进度环；
3. `KnowledgeBases.js`：收录文档列表支持显示图片文档类型，与 `[OCR识别]` 弹窗无缝联动。

### 阶段 5：质量门禁、安全审计与双环境交付
1. 扩充自动化测试：涵盖图片提取、下沉配置独立存取、断点续做与 Failsafe 熔断测试；
2. 前端 AST 语法静态门禁（`check.mjs`）与全量单元测试（`npm test`）；
3. 凭据安全扫描门禁（`security-scan.ps1` 0 违规）；
4. 本地 Linux Dev（端口 `5124`）与生产容器（端口 `5123`）构建部署与内置浏览器验收。

---

> 方案全景报告已归档在项目文档 [docs/pdf-ocr-first-principles-architecture-and-implementation-plan.md](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/pdf-ocr-first-principles-architecture-and-implementation-plan.md)。建议以此全新蓝图展开工程实现。