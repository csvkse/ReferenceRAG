# 乱码文件治理与文本编码探测统一优化方案（阅读 / 切片 / 向量 / 知识图谱）

> [!NOTE]
> 本文档基于只读源码核实编写，严格遵循仓库凭据安全规范（无任何真实密钥或线上敏感信息）。  
> 触发案例：`母子劫后缘-njxs8.com(宁静小说网).txt` 在文本阅读器中出现大面积 `锛?`、`锠犵瓑` 等乱码，且同样乱码会直接流入切片、向量、BM25 与知识图谱实体抽取链路。

---

## 1. 真实入口核实与乱码根因定位

### 1.1 真实调用链核实
1. **文本阅读（Reader）**：
   - `Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs:338, 367` → `FileReaderService.ReadLineRangeAsync` / `GetMetadataAsync` → `TextEncodingAdapter.DetectFileEncodingAsync`（`Infrastructure/ReferenceRAG.Infrastructure/Features/Storage/Services/TextEncodingAdapter.cs:115`）。
   - 单文件流式检索：`SingleFileLineSearchEngine.cs:46-110` 内部另写了一套编码探测；`ManagedFileSearchEngine.cs:255` 与 `FileMonitorService.cs:556` 仍硬编码 `Encoding.UTF8`。
2. **切片与向量构建（Ingestion）**：
   - `PlainTextDocumentExtractor.cs:60` / `FileIndexPipeline.cs:779` → `TextEncodingAdapter.DetectAndDecode` / `SafeReadFileAsync`。
3. **知识图谱（Graph / NER）**：
   - 构图正文字段直接来源于上述切片结果；`GraphController.cs:1225` 与 `GraphSearchTools.cs:323` 亦调用 `TextEncodingAdapter.ReadAllTextWithAutoEncodingAsync`。

### 1.2 根因诊断（为什么会出现截图中的 `锛?` 类乱码？）

1. **单字节容错缺失引发的“整篇误判 GB18030”（核心根因）**：
   - `TextEncodingAdapter.cs:93, 173` 使用 `new UTF8Encoding(false, throwOnInvalidBytes: true)`。
   - **只要一个几百 KB 的 UTF-8 小说文件中混入哪怕 1 个非法 UTF-8 字节**（网络爬虫截断、老旧编辑器混入单个 GBK 符号等），`strictUtf8` 就会直接抛出 `DecoderFallbackException`，导致整篇文本**强制回退为 `GB18030`** 解码。
   - 当 UTF-8 中文被按 2 字节 `GB18030` 解码时，例如中文问号 `？`（UTF-8 字节 `EF BC 9F`）会被拆成 `EF BC`（`锛`）+ `9F`（非法半字节 `?`）→ 正是截图里高频出现的 **`锛?`**！
2. **缺少容错评分与多东亚编码支持**：
   - 仅有 `BOM → 严格 UTF-8 → GB18030` 三级，不支持繁体小说常见的 **`Big5` (`CP950`)**、轻小说常见的 **`Shift_JIS` (`CP932`)**，也无“双重编码（Mojibake，如 UTF-8 误当 GBK/Latin1 再保存为 UTF-8）”检测能力。
3. **大文件按行 Seek 撕裂**：
   - `FileReaderService.cs:131-159` 按 `\n` 字节快进 `fs.Seek()`，若编码为 UTF-16LE/BE 或行首恰好跨越字符边界，存在解码错位风险。
4. **切片 / 向量 / 知识图谱缺少“文本健康度门禁（Garbled Gate）”**：
   - 即使原文件本身已不可逆损坏或被错解码，流水线仍会将其切块、算向量、写入 FTS5，并抽取大量乱码生僻字作为图谱 NER 实体节点，污染检索与图谱质量。
5. **Reader 无编码状态展示与手动覆盖通道**：
   - 前端 `Reader.js` 既无法看到当前文件的探测编码与乱码告警，也无法临时切换编码（`Auto / UTF-8 / GB18030 / Big5 / Shift-JIS`）重读验证。

---

## 2. 五维模型定界与非目标（Non-Goals）

| 维度 | 界定内容 |
| --- | --- |
| **操作 (Action)** | 多候选编码概率评分探测、UTF-8 容错率判定、文本健康度评分（`Clean / Suspect / Garbled`）、阅读器按编码重读覆盖、入库前乱码降级/阻断与诊断记录。 |
| **对象 (Object)** | `EncodingDetectionResult`（编码、置信度、是否容错 UTF-8、是否疑似双重乱码）、`TextQualityAssessment`（`\uFFFD` 占比、CJK 常用字命中率、生僻扩展字异常比）、`Document` 的 `ParseStatus / DiagnosticMessage`。 |
| **范围 (Scope)** | 覆盖 `TextEncodingAdapter`（统一编码探测内核）、`FileReaderService` + `SingleFileLineSearchEngine` + `ManagedFileSearchEngine`、`PlainTextDocumentExtractor` / `KnowledgeBaseSyncWorker`（入库与图谱门禁）、`FileSystemController` + `Reader.js`（编码展示与切换）。 |
| **表达 (Presentation)** | Reader 顶部工具栏展示当前编码徽标（如 `UTF-8` / `GB18030` / `Big5`）及编码切换下拉；检测到 `Suspect/Garbled` 时弹出温和提示条，提供“切换编码重读 / 尝试修复双重乱码”；入库乱码文件在文档状态标记 `GarbledWarning` 或 `SkippedGarbled`。 |
| **上下文 (Context)** | 与现有 `BinaryMagicGuard` 二进制魔数守卫、`KnowledgeBaseSyncWorker` 增量同步及 `Graph` NER 抽取解耦集成；不破坏既有 UTF-8/GB18030 正常文档吞吐。 |

### 非目标（Non-Goals）
- **不做无损不可逆损坏字节的 AI 猜字补全**：若原文件本身在磁盘上已被截断/覆盖成永久乱码，不调用大模型逐段改写原文。
- **不做自动覆写用户磁盘源文件**：所有修复与编码转换仅在内存读取与索引/展示层生效，绝不擅自修改 `/lwt` 等源盘原文件。

---

## 3. 逻辑边界、性能分析与设计模式

### 3.1 逻辑边界判定表

| 边界场景 | 判定条件 | 预期行为 |
| --- | --- | --- |
| **空文件 / 纯 ASCII** | `bytes.Length == 0` 或全 `< 0x80` | 直接判定 `UTF-8`（Confidence=1.0），零回退扫描开销。 |
| **含少量坏字节的 UTF-8** | UTF-8 非法字节比例 `< 1%` 且合法多字节序列占主导 | **保留 UTF-8 解码**（替换坏字节为 `\uFFFD`），绝不因 1 个坏字节把整篇切到 `GB18030`！ |
| **UTF-8 vs GB18030 vs Big5** | 无 BOM 多字节文本 | 基于样本（前 64KB）对候选编码解码后做「中文常用字/标点命中率 + `\uFFFD` 惩罚 + 控制字符惩罚」打分，取最高分编码。 |
| **双重编码（Mojibake）** | 文本中出现高频双编码特征（如 `锛?`、`銆`、`鍙`、高频生僻扩展字且合法常用字 < 25%） | 尝试逆向重编码路径（如 `GB18030 bytes -> UTF-8` / `Latin1 bytes -> UTF-8`），仅当修复后常用字比例显著提升且 `\uFFFD` 不增加时采用并标记 `RepairedMojibake`。 |
| **彻底损坏的乱码文件** | 修复后仍满足 `Garbled`（`\uFFFD` > 5% 或可读字符 < 20%） | Reader 提示“疑似乱码或损坏文件”；入库链路记录诊断告警，按知识库策略**跳过向量化与图谱 NER 抽取**（或标记 `ParseWarning`），避免垃圾实体污染图谱。 |
| **并发 / 取消 / 大文件** | 读大文件（>50MB）或请求取消 `CancellationToken` | 仅取前 64KB 样本探测编码（`O(1)` 内存）；`FileReaderService` 支持传入 `encoding` 参数覆盖；`ct` 取消立即中止流式读取并释放 `FileStream`。 |

### 3.2 性能瓶颈分析
- **探测阶段**：仅采样前 `64KB`（`65536` 字节）做多编码候选评分，单文件探测耗时 `< 0.5ms`，对百万切片建库总耗时影响 `< 0.5s`。
- **常用字评分表**：使用预编译 `FrozenSet<char>` / 位图查表（覆盖 GB2312 一级常用汉字 3,755 字 + 中文全角标点），`O(N)` 单遍扫描零正则、零堆分配。

### 3.3 设计模式与“删除实验”

- **边界适配器（Boundary Adapter）**：`TextEncodingAdapter` 作为唯一基础设施边界，统一承接 `FileReaderService`、`SingleFileLineSearchEngine`、`ManagedFileSearchEngine` 与 `PlainTextDocumentExtractor`，彻底消灭各处散落的 `new StreamReader(fs, Encoding.UTF8)`。
- **评分策略（Scoring Strategy）**：`ICharsetCandidateScorer`（UTF-8 容错率 + CJK 常用字/Big5/Shift-JIS 频度评分）+ 可选双重乱码逆向修复器。
- **状态机（State Machine）**：文档文本健康度状态 `Clean -> Suspect -> Repaired / Garbled`，决定下游是否允许进入向量化与图谱 NER。
- **删除实验（防过度设计）**：
  - *是否需要为每种编码单独建工厂类/注册中心？* → **删除**。候选编码固定为 `UTF-8 / GB18030 / Big5 / Shift-JIS / UTF-16`，一个轻量静态候选列表 + 统一评分函数即可。
  - *是否需要引入重量级第三方库？* → 先评估现有基础设施。

---

## 4. 现有库调研、业界对比与 ADR 取舍

### 4.1 调研与业界方案对比

| 方案 | 原理 | 优点 | 缺点 |
| --- | --- | --- | --- |
| **`Ude.NetStandard` / `UTF.Unknown`** | Mozilla Universal Charset Detector 字节统计模型 | 覆盖欧洲/东亚多种编码 | 仅看原始字节；对“UTF-8 含 1 坏字节”或“双重编码 Mojibake”无修复能力，且 Big5/GB18030 短文本易混淆 |
| **Python `ftfy` 思路** | 字符串级逆向重编码 + 启发式洁净度打分 | 专治 UTF-8 被误读为 Latin1/GBK 的双重乱码 | 原库为 Python；对纯 CJK 互转需结合中文常用字频表约束 |
| **VS Code / 现代编辑器方案** | BOM → 容错 UTF-8 统计 → 编码猜测 + **底部状态栏手动重开编码** | 99% 自动准确 + 1% 极端文件人工兜底 | 需前端交互配合 |
| **本系统目标方案** | `System.Text.Encoding.CodePages`（已有）+ **容错 UTF-8 评分 + 常用字频度决策 + 有限 Mojibake 逆向修复 + 图谱门禁 + Reader 切换** | **零新增第三方依赖**、直击 `锛?` 根因、兼顾阅读与图谱净化 | 需维护一份 3.7k 常用字位图/集合 |

### 4.2 架构决策记录（ADR）

- **ADR-01：用“容错率 + 常用字频度评分”替代“一刀切严格 UTF-8 异常回退”**
  - **决策**：UTF-8 出现 `< 1%` 偶发坏字节时，不再整篇回退为 `GB18030`，而是与 `GB18030` / `Big5` / `Shift-JIS` 同台评分择优。
  - **理由**：直接根治类似 `母子劫后缘` 因少量异常字节整篇变成 `锛?` 的问题。
- **ADR-02：零新增 NuGet 依赖，直接复用 `CodePagesEncodingProvider`（可按需再评估 `UTF.Unknown`）**
  - **决策**：Phase 1~2 先基于 .NET 内置 `CodePagesEncodingProvider` 实现容错打分与安全逆向修复；若后续遇到大量冷门单字节欧洲编码再考虑引入 `UTF.Unknown`。
- **ADR-03：在知识图谱 NER 与向量阶段增加 `TextQualityAssessment` 门禁**
  - **决策**：仅 `Clean` 或 `Repaired` 文本进入图谱 NER；`Garbled` 文件保留诊断记录并默认跳过图谱实体抽取（避免生成成百上千乱码实体节点）。

---

## 5. 架构与流程建模（Mermaid）

### 5.1 统一编码边界与下游门禁（C4 Component）

```mermaid
flowchart LR
    Disk["磁盘文本文件 (.txt/.md)"] --> Adapter["TextEncodingAdapter\n(BOM + 容错UTF8 + 多编码评分 + Mojibake试修)"]
    Adapter --> Quality["TextQualityAssessor\n(Clean / Suspect / Garbled)"]
    Quality --> Reader["FileReaderService + Reader.js\n(显示编码 + 手动切换重读)"]
    Quality --> Pipeline["PlainTextExtractor / SyncWorker"]
    Pipeline -->|Clean / Repaired| ChunkVec["切片 + BM25 + 向量 + 图谱 NER"]
    Pipeline -->|Garbled| Diag["记录 ParseWarning / 跳过图谱 NER 污染"]
```

### 5.2 编码探测与文本健康状态机（State）

```mermaid
stateDiagram-v2
    [*] --> Probing: 读取前 64KB 样本
    Probing --> Clean: BOM / 零替换符且常用字达标
    Probing --> Suspect: 存在异常字节或常用字偏低
    Suspect --> Repaired: 逆向重编码后常用字大幅提升
    Suspect --> Garbled: 替换符 > 5% 或有效字极低
    Repaired --> [*]
    Clean --> [*]
    Garbled --> [*]: 跳过图谱 NER / Reader 提示切换编码
```

---

## 6. 接口契约、分期方案与验收矩阵

### 6.1 核心领域契约（PDL）

```csharp
public enum TextHealthStatus { Clean, Suspect, Repaired, Garbled }

public sealed record EncodingDetectionResult(
    Encoding Encoding,
    string EncodingName,
    double Confidence,
    TextHealthStatus HealthStatus,
    bool IsMojibakeRepaired = false,
    string? DiagnosticReason = null);
```

- **Reader 接口扩展**（向后兼容可选参数）：
  - `GET /api/filesystem/lines?path=...&startLine=1&endLine=200&encoding=auto|utf-8|gb18030|big5|shift_jis`
  - 返回结构补充 `detectedEncoding`、`healthStatus`、`diagnosticReason`。

### 6.2 分期实施方案

- **Phase 1（统一编码探测与容错修复内核）**：升级 `TextEncodingAdapter`（移除“一坏全退”的严格 UTF-8 逻辑，加入 `UTF-8 / GB18030 / Big5 / Shift-JIS` 常用字评分与受控 Mojibake 逆向试修）；统一 `ManagedFileSearchEngine`、`FileMonitorService`、`SingleFileLineSearchEngine` 走 `TextEncodingAdapter`。
- **Phase 2（切片 / 向量 / 图谱乱码门禁）**：在 `PlainTextDocumentExtractor` / `KnowledgeBaseSyncWorker` 与图谱 NER 入口接入 `TextQualityAssessor`，对 `Garbled` 文档打标警告并跳过图谱实体抽取。
- **Phase 3（Reader 编码可见性与手动切换）**：`FileSystemController` 支持 `?encoding=` 覆盖与返回 `detectedEncoding/healthStatus`；`Reader.js` 工具栏新增编码标签与切换下拉（含“尝试修复双重乱码”）。

### 6.3 可测验收矩阵

| 用例 ID | 测试语料 / 场景 | 预期结果 |
| --- | --- | --- |
| **ENC-1** | 100KB UTF-8 中文小说混入 2 个非法字节 | 仍判定为 `UTF-8` 并正常可读，不再整篇回退成 `GB18030`（无 `锛?`）。 |
| **ENC-2** | 无 BOM `GB18030` / `Big5` / `Shift-JIS` 小说文件 | 自动识别正确编码并无 `\uFFFD` 乱码。 |
| **ENC-3** | 双重编码样本（UTF-8 误作 GBK 再存为 UTF-8，含 `锛?`/`锠犵瓑` 特征） | 触发 `Repaired` 还原出可读中文，或在 Reader 一键修复。 |
| **ENC-4** | 不可逆随机损坏乱码文件入库 | 判定为 `Garbled`，图谱 NER 跳过抽取（0 乱码实体），文档记录诊断警告。 |
| **ENC-5** | Reader 前端切换编码下拉 | 切换 `GB18030` / `UTF-8` / `Big5` 即时重拉对应行，0 控制台报错。 |

### 6.4 回退点（Rollback Points）
- `TextEncodingAdapter` 保留 `DetectAndDecode(ReadOnlySpan<byte>)` 原签名，内部评分/修复开关可通过配置快速降级回基础探测，且不改动任何源磁盘文件。
