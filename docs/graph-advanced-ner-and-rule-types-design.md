# 进阶实体抽取方案对比与完整实体优化规则体系设计

> 本文档进一步调研：**1) 除 Jieba + 规则清洗外，还有哪些更优的实体抽取优化方案；2) 除了停用词/别名/白名单外，还需要哪些实体优化规则类型（如防拆分、防合并等）**，并结合本系统既有基础设施给出可行性、性能与设计模式架构设计。

---

## 1. 还有哪些更好的实体优化方案？

| 方案 | 原理 | 单段延迟 | 内存开销 | 中文实体精度 | 对当前系统的改造成本 |
|---|---|---|---|---|---|
| **方案 1：Jieba + 规则/词典清洗（当前演进基线）** | `PosSegmenter` 分词 + `AhoCorasickMatcher` + 持久化规则链 | ~0.5–2 ms | ~20 MB | 中（依赖规则完善度） | 极低 |
| **方案 2：ONNX 轻量级中文 BERT NER（强烈推荐）** | 使用 INT8 量化的中文序列标注模型（如 `BERT-Base-Chinese-NER` / `RoBERTa-Tiny-NER`）做上下文 BIO 边界识别 | CPU ~10–30 ms<br/>GPU <5 ms | ~50–150 MB | **高**（从根源消除 `段誉笑` / `上山` / `中那` 等伪实体） | **低（基础设施已就绪）** |
| **方案 3：Jieba/ONNX 初筛 + 小模型边界精修（混合兜底）** | 仅将低置信度或高频疑难候选词（如出现 5~20 次的新 `nr`/`ns` 词）批量送本地 SLM/云端 LLM 做二分类判定 | ~200–800 ms/批 | 复用现有 LLM | **极高** | **低（复用现有 AI 通道）** |
| **方案 4：模式自举（Pattern Bootstrapping）+ AC 回扫** | 结合领域句式模板（如 `“XX说道”“XX心想”“前往XX”`）自动发现高置信度人名/地名，再 AC 自动机全文召回 | ~1–3 ms | 极低 | 中高 | 中等 |

### 本系统现有基础设施复用确认
经核查 [Directory.Packages.props](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Directory.Packages.props) 与 [EntityNerExtractor.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs)：
- **ONNX Runtime 与分词器已内置**：项目已引用 `Microsoft.ML.OnnxRuntime`（`1.24.4` 及 `Gpu` / `DirectML` / `OpenVino` 变体）以及 `BERTTokenizers`（`1.2.0`）和 `Tokenizers.HuggingFace`（`3.23.1`），且已有统一的显存与加速调度器，**无需引入新的深度学习框架**即可接入 `OnnxBertNerStrategy`。
- **策略接口已存在**：`IGraphEntityExtractionStrategy`（策略模式）已支持多策略切换与「构图策略对比测试（沙箱）」横向跑分，新增 ONNX NER 或 LLM 精修策略可直接挂载评测对比耗时与召回率。

---

## 2. 还需要哪些实体优化规则类型？

结合业界实体消解（Entity Resolution）中的 **Must-Link / Cannot-Link** 约束理论与中文分词边界控制，建议将规则体系扩展为 **8 大完整规则原语**：

| 序号 | 规则类型 | 代号 | 核心语义 | 典型业务场景与示例 |
|---|---|---|---|---|
| 1 | **停用词排除** | `stopword` | 屏蔽伪实体与领域噪声 | 屏蔽 `伯父`、`仁兄`、`令尊`、`上山`、`中那`、`之极`、`仰天` |
| 2 | **白名单注入** | `whitelist` | 强制识别漏抽实体 | 补充 `无崖子 (person)`、`珍珑棋局 (term)` |
| 3 | **别名合并（Must-Link）** | `alias` | 将多个表面变体归并到唯一标准实体 | `乔帮主` / `萧大王` → `萧峰`；`段誉笑` → `段誉` |
| 4 | **类型修正** | `type_fix` | 纠正实体类别而不改变名称 | `少林寺`: `term` → `org`；`大理`: `person` → `location` |
| 5 | **防止拆分（Do-Not-Split）** | `no_split` | **保护复合词/专有名词作为原子实体，禁止切碎或被短词子串截断** | 保护 `慕容复` 不被拆为 `慕容 + 复`；保护 `ReferenceRAG.ApiHost`、`太湖聚贤庄`、`大理无量山` 整体成词 |
| 6 | **防止合并（Do-Not-Merge / Cannot-Link）** | `no_merge` | **硬性否决边界（Veto），严禁指定实体对自动/模糊合并** | 禁止将 `段正淳` 与 `段正明`、`Java` 与 `JavaScript`、`张三(甲)` 与 `张三(乙)` 自动归并 |
| 7 | **强制拆分（Force-Split）** | `force_split` | **针对高频粘连复合词显式指定切分点** | 当分词器把 `段誉王语嫣`、`少林寺方丈` 连切时，强制拆分为 `段誉` + `王语嫣`、`少林寺` + `方丈` |
| 8 | **词缀剥离模板（Affix-Trim）** | `affix_trim` | **声明式前后缀清洗规则**（替代硬编码） | 定义 `person` 若以 `心/笑/叹/道/见/忙` 结尾且前缀在已知人名库中，自动剥离尾字并归并计数 |

---

## 3. 逻辑、性能与冲突处理的深度设计

### 3.1 「防拆分 / 防合并 / 强拆」如何高效执行（不拖慢性能）？
1. **`no_split`（防拆分）**：
   - 在分词前通过 `jieba.NET` 注入高词频原子词，防止 HMM 切碎；
   - 在 `AhoCorasickMatcher` / `EntityTrieMatcher` 扫描阶段开启 **最长匹配优先（LongestMatch）**：若某段文本已被 `no_split` 词覆盖（如 `慕容复`），则其内部子串（如 `慕容`）自动被屏蔽，**保持 $O(N)$ 单遍扫描复杂度**。
2. **`force_split`（强拆分）**：
   - 在编译期直接生成精确替换映射（`段誉王语嫣` → `["段誉", "王语嫣"]`），O(1) 哈希命中后拆为多个独立实体计数与建边，无需正则回溯。
3. **`no_merge`（防合并 / Cannot-Link）**：
   - **传递闭包防雪崩（Transitive Closure Guard）**：在执行 `alias` 合并或基于编辑距离/向量的模糊消歧前，校验目标簇内是否存在 `(A, B) ∈ CannotLink`；一旦命中硬性 `no_merge` 边界，立即熔断该合并边并标记 `ConflictBlocked`。

### 3.2 设计模式建模

```mermaid
flowchart LR
    Input["文本 / 候选实体流"] --> Strategy{"抽取策略 (Strategy)<br/>Jieba / Balanced / OnnxBertNer"}
    Strategy --> ForceSplit["1. Force-Split 强拆预处理"]
    ForceSplit --> NoSplit["2. No-Split 原子最长匹配锁定"]
    NoSplit --> Affix["3. Affix-Trim + Stopword 降噪"]
    Affix --> Guard["4. Cannot-Link 守卫装饰器 (Decorator)<br/>拦截 no_merge 冲突"]
    Guard --> Alias["5. Alias Must-Link 归并 + TypeFix"]
    Alias --> Output["规范化实体与强/弱关系图谱"]
```

- **策略模式（Strategy）**：`IGraphEntityExtractionStrategy` 统一封装 `Jieba`、`BalancedHybrid`、`OnnxBertNer` 与 `LlmRefine`，支持沙箱同场评测与热切换。
- **装饰器模式（Decorator）**：`CannotLinkGuardedResolver` 包装实体归并器，作为不可逾越的安全边界防止误合并扩散。
- **责任链模式（Chain of Responsibility）**：`ForceSplit → NoSplit → AffixTrim → Stopword → Alias → TypeFix` 按确定顺序流水线执行，彻底消除规则执行顺序混乱。
- **状态机模式（State Machine）**：
  - 抽取引擎降级状态机：`OnnxReady → Inferring → FallbackToJieba`（模型未下载或加载异常时自动平滑退回 Jieba，不阻断服务）；
  - 规则冲突状态机：`Active → Shadowed → ConflictBlocked → Disabled`。

---

## 4. 推荐演进路线

1. **短期（规则完备化）**：在规则引擎中补齐 `no_split`、`no_merge`、`force_split`、`affix_trim` 4 类边界规则，配合全局/库/文档三级作用域与冲突检测器，彻底解决粘连、误拆、误并问题。
2. **中期（精度跃升）**：基于系统已内置的 `Microsoft.ML.OnnxRuntime` + `BERTTokenizers`，新增 `OnnxBertNerStrategy` 策略，并在 `/graph` 构图策略对比测试中与现有 `balanced` 策略横向对比准确率与耗时。
3. **长期（Agent 主动巡检）**：Agent 定期抽查高连接度实体邻接噪声，生成 `Draft` 建议规则（含建议合并、建议防拆分、建议拉黑），由用户一键审阅固化为 `Active` 规则。
