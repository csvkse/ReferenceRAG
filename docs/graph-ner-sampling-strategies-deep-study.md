# 图谱 NER 采样策略深度调研：兼顾构建速度与召回率的架构优化方案

> **文档状态**: 调研与方案设计完成  
> **关联模块**: `EntityNerExtractor.cs`、`AhoCorasickMatcher.cs`、`GraphBuildPipeline.cs`  
> **调研背景**: 实测显示，当前 `balanced`（按章节分层 ~21.6% 采样，`3,076 ms`，`90.4%` 召回）与 `fast`（首尾+间隔 ~19.9% 采样，`3,564 ms`，`70.7%` 召回）采样量过于接近，导致 `fast` 未能显著快于 `balanced`，且 `balanced` 仍有进一步提升召回率的空间。本文基于业界中文 NLP 采样实践与 .NET 10 原生能力，提出更优的分层与信息密度采样方案。

---

## 一、现状差距与核心洞察

1. **性能大头在阶段 A**：`PosSegmenter` HMM 词性标注占整个抽取耗时的 **90% 以上**，阶段 B 的 `AhoCorasickMatcher` 全文扫描仅占几十毫秒。因此：**采样比例直接决定速度，采样质量直接决定召回率**。
2. **当前 `fast` 与 `balanced` 策略梯度未拉开**：
   - `fast` 采了 `~19.9%`（首 6% + 中 1/10 + 尾 5%），`balanced` 采了 `~21.6%`（每章前 4 段 + 1/5），两者耗时都在 `3s` 左右量级；
   - 且 `fast` 集中采首尾，漏掉了中段章节人物，导致召回率降到 `70.7%`。

---

## 二、业界前沿采样方案与可借鉴思路

在中文信息抽取（IE）与弱监督 NER 领域，盲目随机/等距采样容易把算力浪费在纯对话、感叹句等低信息密度段落上。业界主流提速+提召回手段包括：

| 业界方案 | 核心机制 | 对速度与召回的影响 | 在 .NET 10 / 本项目中的可行性 |
| :--- | :--- | :--- | :--- |
| **1. 实体线索密度引导采样** *(Information-Density Sampling)* | 用超快启发式规则（如 `SearchValues<char>` SIMD 扫地名/机构后缀字 `山/谷/派/教/寺/宫/帮/市/公司`、大写字母等）在 <1ms 内给段落打线索分，优先采样高密度段落 | 同等 20% 采样量下，召回率可从 ~90% 提升至 **94%~96%+** | **极高**：.NET 10 原生 `SearchValues<char>` 硬件向量化，零堆分配 |
| **2. 章节分层水塘采样** *(Stratified Reservoir)* | 按章节划层，每章保底采高分段落，确保全书无盲区 | 保证中后段新出场人物不丢失 | **极高**：已有 `chapterStarts` 偏移数组 |
| **3. 跨文档词典预热** *(Lexicon Bootstrapping)* | 同库前序文档高频实体缓存为共享词典，直接喂给后续文档的阶段 B AC 自动机 | 越往后构图越快，且同系列小说/文档召回率趋近 **98%+** | **高**：可作为库级可选扩展 |
| **4. 零命中长段残差补抽** *(Residual Re-Scan)* | 阶段 B AC 扫描后，仅对「字数 >200 且 0 命中任何实体」的异常长段补跑一次 `PosSegmenter` | 仅增加 ~5% 耗时，捕获阶段 A 漏采的孤立章节主角 | **高**：适合作为 `balanced` 增强选项 |
| **5. 极速稀疏均匀采样** | 取消首尾连续全采，全篇仅按 `~9%`（每 11 段取 1 段）+ 候选词 `Take(500)` | 耗时再降一半（**~1,400ms / 10x 提速**），彻底拉开与 `balanced` 差距 | **极高**：改动 ~10 行 |

---

## 三、设计模式优化：`ITextSamplingStrategy` 采样策略解耦

将目前耦合在 `EntityNerExtractor.ExtractTwoPhaseFast` 中的 `if (stratifiedByChapter) ... else ...` 重构为独立的 **采样策略模式（`ITextSamplingStrategy`）**，并与 `IGraphEntityExtractionStrategy` 组合：

```csharp
public interface ITextSamplingStrategy
{
    string Name { get; }
    List<(string Slice, int StartOffset)> Sample(
        IReadOnlyList<(string Slice, int StartOffset)> slices,
        int[]? chapterStarts);
}
```

### 3.1 三档策略清晰梯度定位

| 策略档位 | 组合机制 | 采样率 | 预计耗时（123万字《天龙八部》） | 预计召回率（vs `exact`） | 定位 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`exact`** | `JiebaEntityExtractionStrategy`（无采样） | `100%` | `~14,000 ms` (`1x`) | **`100%`** | **绝对零丢失基线** |
| **`balanced`** | `DensityStratifiedSamplingStrategy`（章节分层 + `SearchValues` 线索密度优先）+ `ScanLongest` + 1200 候选 | `~20%` | **`~2,800 ms` (`~5x`)** | **`93% ~ 96%`** | **日常默认推荐**（高召回+高提速） |
| **`fast`** | `UniformSparseSamplingStrategy`（全篇每 11 段取 1 段，取消首尾全采）+ `ScanLongest` + 500 候选 | `~9%` | **`~1,400 ms` (`~10x`)** | `~75% ~ 82%` | **超大语料极速出图** |

### 3.2 `DensityStratifiedSamplingStrategy` 具体算法（零外部依赖）
1. 静态构建 SIMD 线索字符集（`SearchValues.Create("山谷派教寺宫帮门堂楼阁府院庄城省市县区村镇国司社局部")`，以及 ASCII 大写字母检测）。
2. 对每个段落 $i$ 计算轻量线索分（复杂度 $O(N)$，120万字 < 2ms）：
   - 含线索后缀字符数量（封顶 3 分）+ 长度适中加分（`40 <= len <= 600` 加 1 分）+ 含 ASCII 大写字母加 2 分。
3. **章节分层配额**：
   - 将段落按 `chapterStarts` 分章，每章保底取 **前 2 段** + 该章内按线索分排序的 **Top 18%** 段落（每章至少采 4 段）。
   - 这样既保留了每章开篇的人物介绍，又把有限的 HMM 算力精准投放到**信息密度最高、实体最集中**的段落上。

---

## 四、实施与验收标准
1. **代码结构清晰**：新增 `ITextSamplingStrategy`、`UniformSparseSamplingStrategy`、`DensityStratifiedSamplingStrategy`，消除 `ExtractTwoPhaseFast` 内的条件分支耦合；
2. **三档梯度明确**：在 `POST /api/graph/benchmark` 对《天龙八部》（123 万字）实测时：
   - 耗时严格满足：`fast` < `balanced` << `exact`（`fast` 提速 **8x+**，`balanced` 提速 **4.5x+**）；
   - 召回严格满足：`exact (100%)` > `balanced (>= 92%)` > `fast`；
3. **原有单元测试与线上功能全绿**：`GraphStoreTests` 12 项与前端门禁测试全部通过。
