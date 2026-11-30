# 知识图谱自适应实体配额与多档位策略配置（含词典预热与残差补抽）调研方案

> **文档状态**: 调研与架构设计完成  
> **关联模块**: `EntityNerExtractor.cs`、`GraphBuildPipeline.cs`、`GraphController.cs`、`Graph.js`  
> **调研目标**:  
> 1. 解决超大型文档（200万~1000万字）在 `800` 硬上限下的实体截断问题，建立按字数与密度自适应的配额模型；  
> 2. 基于「策略模式 + 装饰器模式 + 适配器模式 + 状态机」，将 **线索密度引导采样、章节分层水塘采样、跨文档词典预热、零命中长段残差补抽、极速稀疏采样** 统一纳入可配置的多档位构图体系。

---

## 一、问题 1：实体数限制如何按字数自适应，避免大文件截断？

### 1.1 现状评估
当前 [EntityNerExtractor.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs#L206-L207) 中：
```csharp
public static int ResolveAdaptiveMaxEntities(int textLength)
    => Math.Clamp(textLength / 2000, 80, 800);
```
- **存在问题**：
  1. 对于 `123 万字` 的《天龙八部》（`617` 实体）已足够，但遇到 **`300万~800万字` 的超长网文（如 2000 章）** 时，`3,000,000 / 2,000 = 1,500` 会被 `800` 强行截断；
  2. 阶段 A 的 `maxCandidates` 目前写死 `1200`（`balanced`）与 `550`（`fast`），若 `effectiveMaxEntities` 自适应涨到 `1500`，固定的 `maxCandidates = 1200` 会反向卡住阶段 B 的产出上限！

### 1.2 自适应非线性配额模型（兼顾超长文档不截断与防噪声爆炸）
采用 **线性 + 平方根平滑过渡曲线**，并联动调整 `maxCandidates` 与共现边上限：

```csharp
// 短文档(<=16万字): 80；百万字(120万): ~650；五百万字(500万): ~1,650；千万字上限保护: 2,400
public static int ResolveAdaptiveMaxEntities(int textLength, int maxCap = 2400)
{
    if (textLength <= 160_000) return 80;
    double linear = textLength / 2000.0;
    double sublinear = 80.0 + Math.Sqrt((textLength - 160_000) / 1000.0) * 22.0;
    int quota = (int)Math.Round(Math.Min(linear, sublinear));
    return Math.Clamp(quota, 80, Math.Max(80, maxCap));
}
```
- **联动配额**：
  - `maxCandidates = Math.Max(baseCandidates, effectiveMaxEntities * 2)`（确保阶段 A 候选池永远不会成为阶段 B 的瓶颈）；
  - 共现边上限 `Math.Min(effectiveMaxEntities * 4, 6000)`（防止 2,400 实体产生 9,600 条低权重边拖慢写库）。
- **可配置配额模式**：支持用户在构建配置中选择 `自适应 (推荐)` / `宽松 (上限2400)` / `紧凑 (上限500)`。

---

## 二、问题 2：五大采样/增强技术头脑风暴与设计模式整合

### 2.1 五项技术的可行性与潜在陷阱审视

| 编号 | 技术项 | 当前状态 | 逻辑/性能陷阱与对策 |
| :--- | :--- | :--- | :--- |
| **1** | **实体线索密度引导采样** | 已落地基础版 (`DensityStratifiedSamplingStrategy`) | **陷阱**：纯技术文档（含大量 `PascalCase`）和古风小说特征词不同。<br>**对策**：`ClueChars` 兼顾古籍/地名/机构字与中文常见姓氏高频字；无命中时保底每章头尾均匀采样。 |
| **2** | **章节分层水塘采样** | 已落地 (`headKeep=2 + Top 20%`) | **陷阱**：单章极长（如单章 10 万字）时，只取前 2 段 + Top20% 若分值相近可能偏向前半段。<br>**对策**：引入 **时间/偏移分桶水塘采样**，将长章节再均分为 3 段桶，每桶按密度各取配额，保证章内首中尾全覆盖。 |
| **3** | **跨文档词典预热** *(Lexicon Bootstrapping)* | **待新增** | **陷阱**：① 全库几万个实体全塞进 AC 会降低局部匹配信噪比；② 多线程并发写词典有锁竞争。<br>**对策**：`GraphBuildPipeline` 维护 `ConcurrentDictionary<string, (string Type, int Score)>` 共享词典，仅保留全库最高频 **Top 1,500** 实体并按批次快照同步给 AC，无锁读取、零并发冲突。 |
| **4** | **零命中长段残差补抽** *(Residual Re-Scan)* | **待新增** | **陷阱**：若某个文档大量段落都未命中，全送回 `PosSegmenter` 会退化成 `exact`。<br>**对策**：严格限定条件：`slice.Length >= 180 && acHitCount == 0`，且单文档补抽上限不超过总段落数的 **15%**，确保最坏情况耗时也远低于 `exact`。 |
| **5** | **极速稀疏均匀采样** | 已落地 (`UniformSparseSamplingStrategy`, ~9%) | 已实现 `11x~16x` 提速；可进一步支持步长可配。 |

### 2.2 四档可配置策略矩阵（策略模式 + 装饰器模式 + 适配器模式）

将现有 3 档扩展为清晰的 **4 档构图策略**：

| 策略键 (`strategy`) | 内部组合（策略 + 装饰器） | 适用场景 | 预计提速（vs `exact`） | 预计召回率 |
| :--- | :--- | :--- | :--- | :--- |
| **`exact`** | `JiebaEntityExtractionStrategy`（100% 全量） | 精细科研/重要核心库 | `1x` | **`100%`** |
| **`balanced_plus`** *(新增)* | `DensityStratifiedSamplingStrategy` + **跨文档词典预热** + **零命中长段残差补抽** | 长篇小说集、希望兼顾极高召回与高速度 | **`~3.5x ~ 4.5x`** | **`~95% ~ 98%`** |
| **`balanced`** *(默认)* | `DensityStratifiedSamplingStrategy` + `ScanLongest` | 日常通用默认 | **`~4.5x ~ 6x`** | **`~90% ~ 94%`** |
| **`fast`** | `UniformSparseSamplingStrategy` (~9%) + `ScanLongest` | 海量语料快速预览 | **`~10x ~ 16x`** | `~63% ~ 75%` |

### 2.3 设计模式落地
1. **策略模式（`ITextSamplingStrategy` + `IGraphEntityExtractionStrategy`）**：采样算法与抽取算法完全正交解耦。
2. **装饰器模式 / 可选管线钩子（`ResidualRescan` & `SharedLexicon`）**：通过 `GraphExtractionOptions(EnableResidualRescan, SharedLexiconSnapshot, MaxEntitiesCap)` 控制增强能力，无需写 4 份重复的 `ExtractTwoPhaseFast` 代码！
3. **适配器模式（`GraphStrategyConfigAdapter`）**：统一适配前端传入的 `strategy` + `entityCapMode`（`adaptive` / `high` / `compact`），并同样混入 `contentHash` 保证增量构建一致性。
4. **状态机（`GraphBuildStateMachine`）**：遥测状态同步记录 `Strategy`、`LexiconSize`、`ResidualRescanCount`，在页面与 Benchmark 表格中透明可见。

---

## 三、业界方案对比与当前系统基础设施复用
- **业界对比**：结合了 **Weak Supervision Lexicon Bootstrapping**（跨文档词典自举）与 **Active Residual Mining**（残差未命中片段补抽），无需引入 Python 或重型 BERT-NER ONNX 模型，纯 .NET 10 CPU 即可达到接近全量的召回率。
- **可复用基础设施**：直接复用现有 `AhoCorasickMatcher.ScanLongest`、`SearchValues<char>`、`GraphEntityStrategyFactory`、`GraphBuildPipeline` 以及刚上线的 **`POST /api/graph/benchmark` 沙箱对比面板**（可直接一键对比 `exact` / `balanced_plus` / `balanced` / `fast` 四档真实效果！）。

---

## 四、验收标准
1. `ResolveAdaptiveMaxEntities` 在 300万~500万字超长文档下能平滑扩展至 `1,200~2,400` 实体而不被 `800` 硬截断；
2. `balanced_plus` 在《天龙八部》Benchmark 中召回率显著高于 `balanced`（目标 `>= 94%`），且耗时仍远低于 `exact`；
3. 前端 `/graph` 构图策略下拉框与沙箱 Benchmark 面板均支持 `exact` / `balanced_plus` / `balanced` / `fast` 四档切换与对比，且原有单测与前端门禁全绿。
