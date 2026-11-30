# 知识图谱语义化双配置架构方案（构图策略 × 自适应配额档位）

> **文档状态**: 定稿（待执行）  
> **关联模块**: `EntityNerExtractor.cs`、`GraphBuildPipeline.cs`、`GraphController.cs`、`Graph.js`、`api/index.js`  
> **核心理念**: 将**「怎么抽（构图策略）」**与**「留多少（配额档位）」**正交解耦为双配置模式，采用语义化命名取代单纯的速度命名，并默认提供按字数平滑扩展的 `auto` 自适应配额，消除大文件截断与人工调参负担。

---

## 一、双配置正交设计矩阵

### 1.1 维度一：构图策略（`strategy` — 决定抽取机制与召回特征）

| 策略键（兼容短键） | 前端语义展示名称 | 底层执行机制 | 适用场景 | 预期提速 / 召回 |
| :--- | :--- | :--- | :--- | :--- |
| `auto` *(默认推荐)* | **自适应 (按文档智能匹配)** | 按文档规模与特征自动路由：`<=300KB` 走 `exact`；`300KB~2.5MB` 走 `balanced_plus`；`>2.5MB` 超巨型文件走 `balanced`；含显式双链密集的短笔记瞬时全量 | 混合知识库一键免调参 | **动态最优** / **`93%~100%`** |
| `exact` / `full_ner` | **全量逐段精抽 (100% 召回)** | 100% 全文运行 `PosSegmenter` + 单遍章节归属 | 核心高精度库、基准对照组 | `1x` / **`100%`** |
| `balanced_plus` / `hybrid_rescan` | **密度分层 + 残差补抽 (高召回)** | `DensityStratifiedSampling` + **跨文档共享词典预热** + **零命中长段残差补抽**（`len>=180 && hit==0`，上限 15%） | 长篇小说集、高召回加速 | `~3x~4x` / **`95%~98%`** |
| `balanced` / `density_ac` *(默认)* | **密度分层 + 词典匹配 (推荐)** | `.NET SearchValues` 线索密度分层采样（~20%）+ AC 最长非重叠匹配 | 通用默认（小说/技术混合库） | `~4.5x~6x` / **`90%~94%`** |
| `fast` / `sparse_ac` | **稀疏采样 + 词典匹配 (极速)** | ~9% 均匀稀疏采样（每 11 段取 1 段）+ AC 最长匹配 | 超大语料快速出图 | `~10x~16x` / `~63%~75%` |
| `structure_only` | **仅结构与双链 (跳过 NER)** | 仅提取文档、章节树、`[[wikilink]]` 与 `#tag`，完全跳过中文 NER | 纯 Obsidian 双链笔记库 | **`>50x`**（仅目录+链接） |

### 1.2 维度二：实体配额档位（`tier` — 决定实体与边保留规模）

| 档位键 | 前端展示名称 | 配额计算规则（`ResolveMaxEntities(textLength, tier)`） | 共现边上限 |
| :--- | :--- | :--- | :--- |
| `auto` *(默认)* | **自适应 (按字数自动)** | 短文档（≤16万字）80；超 16 万字按 `min(len/2000, 80 + sqrt((len-160000)/1000)*22)` 平滑扩展，上限 `2400` | `min(maxEntities * 4, 6000)` |
| `compact` | **紧凑核心 (≤300 实体)** | `min(autoQuota, 300)`，最低 `60` | `maxEntities * 4` |
| `standard` | **标准均衡 (≤800 实体)** | `min(autoQuota, 800)` | `maxEntities * 4` |
| `deep` | **深度大文档 (≤2400 实体)** | 允许按字数放宽至 `2400`（`maxCandidates >= maxEntities * 2`） | `min(maxEntities * 4, 6000)` |

### 1.3 `auto` 策略下的文档类型画像路由（`GraphDocumentProfileDetector`）

当构图策略选择 **`自适应 (auto)`** 时，系统在 O(1) 时间内（依据扩展名、文件名与前 4KB 特征）识别文档画像并匹配专属子策略：

| 文档画像 | 识别特征 | 专属处理策略 | 核心收益 |
| :--- | :--- | :--- | :--- |
| **结构化表格/数据 (`CsvTable`)** | `.csv` / `.tsv` / `.jsonl` | 跳过中文 `PosSegmenter` HMM，改用**表头/高频实体列提取**（或跳过正文共现） | 消除表格数据误识别噪声，耗时降至 **<5ms** |
| **技术文档 / README / 笔记 (`MarkdownReadme`)** | `README*`、`AGENT*` 或 `.md` 含代码块/`[[wikilink]]`/`#` 标题 | `<=300KB` 走 `exact`（保留 `PascalCase` 术语与人名）；含高密度双链时优先结构化边 | 技术术语与双向链接 100% 完整 |
| **长篇小说 / 书籍 (`Novel`)** | `.txt`/`.epub`/`.docx` 或含 `第X章` / `一　...` 章节的 `.md`（`>300KB`） | 自动匹配 **`balanced_plus`**（线索密度分层 + 跨文档词典预热 + 残差补抽） | **~3s** 内拿到 **95%+** 人物/地名/章节关联 |
| **超巨型文档 (`MegaCorpus`)** | 字符数 `> 2.5MB` | 自动匹配 **`balanced`**（密度分层 + AC 最长匹配） | 稳定秒级吞吐不卡死 |

---

## 二、核心技术细节与设计模式

### 2.1 增量构建指纹一致性（策略 × 档位双因子 Hash）
- `BuildPayload` 计算文档内容指纹时，统一混入策略名与档位键：
  `EffectiveHash = $"{SHA256_8(content)}:{_entityStrategy.StrategyName}:{tierKey}"`
- 切换任何一维（如从 `balanced + auto` 切换到 `balanced_plus + deep`）均自动触发增量重算，同配置下则秒级跳过未变更文档。

### 2.2 跨文档共享词典预热（`ConcurrentDictionary` Lexicon Bootstrap）
- 在 `GraphBuildPipeline.ExecuteAsync` 中维护库级线程安全共享词典 `ConcurrentDictionary<string, (string Type, int Score)>`（启动时可从 `IGraphStore` 预热已有实体，每篇完成抽取后将高频实体写入，容量封顶 Top 1,500）。
- `balanced_plus` 策略在阶段 B 构建 Aho-Corasick 自动机时，合并 `sampleCandidates ∪ sharedLexiconTop1500`，使同系列小说/技术文档越往后构建越准越快。

### 2.3 零命中长段残差补抽（Residual Re-Scan）
- 在 `balanced_plus` 的阶段 B AC 扫描过程中，记录「`slice.Length >= 180` 且 AC 命中数为 `0`」的异常段落索引；
- 扫描结束后，取其中最多占总段落数 `15%` 的零命中长段补跑一次 `PosSegmenter`，将新发现实体并入结果（若存在新实体则同步补入章节与共现统计），以极小额外耗时捕获孤立章节人物。

### 2.4 后端与前端接口联动
1. **`POST /api/graph/rebuild`**：新增 `[FromQuery] string? strategy = "balanced"` 与 `[FromQuery] string? tier = "auto"`；
2. **`POST /api/graph/benchmark`**：新增 `string? Tier = "auto"` 请求参数，支持在沙箱对比面板中同时对比 `exact` / `balanced_plus` / `balanced` / `fast`（及可选 `structure_only`）在指定配额档位下的耗时、召回率与实体数；
3. **前端 `/graph` 页面**：
   - 重建工具栏与沙箱测试面板均提供语义化「构图策略 + 配额档位」双选择器（`全部知识库` 视图下自动隐藏构图控件）。

---

## 三、验收标准
1. 在 `/graph` 选择具体知识库时，可分别选择「构图策略（含默认 `自适应` 共 6 档语义名称）」与「配额档位（默认 `自适应`）」执行重建；
2. 在沙箱对比测试中，`balanced_plus` 召回率明显高于 `balanced`（目标 `>= 94%`），且耗时显著低于 `exact`；
3. 123 万字《天龙八部》在 `auto` 档位下可顺利产出 `~650` 个实体不被 `500` 截断，前后端全部单测与 `check.mjs` 通过。
