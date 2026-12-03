# 阅读器「语义定位」查不到内容：复现、根因与最小修复方案

> 状态：调研完成，未修改业务源码。所有结论均基于生产环境（5123）真实请求复现。
> 关联问题：阅读器侧栏「语义定位」输入问题后提示「当前文档未匹配到相关段落」，或命中结果来自其它文件。

---

## 1. 现象与用户报告

同一本小说文件《极品家丁》打开阅读器，在「语义定位」面板中检索：

| 查询 | 用户期望 | 实际 |
| --- | --- | --- |
| `安碧如说着又从袖子里掏出了两根银针` | 定位到该句附近段落 | 偶尔能命中（Tier1 命中其它切片），但语义相关性差 |
| `骚货` | 定位到第 16800 行附近"彻底降服这只小骚货" | 提示「当前文档未匹配到相关段落」，0 命中 |

第二张截图显示命中的高亮标签是 **「全文兜底」**，即责任链已退化到第 3 层（前端内存词法聚合），说明第 1、2 层（知识库语义/BM25）都没有返回该文件内结果。

---

## 2. 真实调用链（已核对源码）

```
Reader.js handleSemanticSearch()                            [wwwroot/app/views/Reader.js:897]
  └─ Tier 1: POST /api/knowledge-base-search
       body = { query, topK:6, mode:'hybrid', folders: [currentPath] }   ← 注意 folders 是"当前文件相对路径"
       └─ KnowledgeBaseSearchController.Search            [ApiHost/Controllers/KnowledgeBasesController.cs:1241]
            └─ KnowledgeBaseSearchService.SearchUnifiedCoreAsync  [.../KnowledgeBaseSearchService.cs:98]
                 └─ RecallAsync(request)                  [.../SqliteKnowledgeBaseStore.cs:2110]
                      ├─ BuildFolderFilter(effectiveFolders)          [:1622]
                      ├─ 两阶段召回：FTS5 MATCH 前取 @candidates 行   [BuildLexicalRecallSql :1912]
                      └─ 外层再做 folderClause 目录过滤             [:1932]
  └─ Tier 2: GET /api/bm25index/search?query&topK               [ApiHost/Controllers/BM25IndexController.cs:300]
       └─ 前端用 item.filePath 过滤当前文件                    [Reader.js:930-932]
  └─ Tier 3: ReaderSearchEngine.findKeywordMatches(fileLines)   [Reader.js:948-971]  ← 截图里的「全文兜底」
```

---

## 3. 复现证据（生产环境，均脱敏）

复现脚本与原始输出保存在 `scratch/semfix/`（临时取证目录，不入版本库）。

### 3.1 关键对照：作用域方式决定结果

生产知识库「小说」(`9fbc62e7a2b34442`) 为**纯词法库**（`spec_lexical_only`），只有 lexical 通道。

目标文档：
- `documentId = 2981ba82...`
- `sourceKey = 其他/《极品家丁》作者 禹岩（八改加料）.txt`
- `locator = /lwt/55/f/磁盘/Content/Hentai/书籍/TXT/其他/《极品家丁》作者 禹岩（八改加料）.txt`
- 切片数 15903，文件总行数 110898

| 查询 | 作用域方式 | 结果 |
| --- | --- | --- |
| `骚货` | `folders=[相对路径]`（前端 Tier1 实际用法） | **0 命中** |
| `骚货` | `folders=[绝对 locator]` | **0 命中** |
| `骚货` | `documentIds=[2981...]` | **6 命中**（全部来自目标文档） |
| `骚货` | 不限作用域 topK=100 | 100 命中，但目标文档 **0 条**，全是《我的地盘》《带着美艳医母闯末世》等 |
| `心惊不已` | `documentIds=[2981...]` | 命中 6（目标文档内确实存在该词） |
| `安碧如…银针` | `folders=[相对路径]` | 6 命中（长句词元稀有，恰好落在候选窗口内） |

### 3.2 目标词在切片库中真实存在

全量扫描该文档 15903 个切片：

```
骚货        : 44 个切片命中
心惊不已    : 2  个切片命中
玄阴媚香    : 10 个切片命中
```

说明：**切片已正确入库，词法索引不含缺口**。问题出在检索时的作用域 + 候选窗口。

### 3.3 候选窗口截断机制（直接原因）

`BuildLexicalRecallSql`（`SqliteKnowledgeBaseStore.cs:1912`）的两阶段 SQL 结构是：

```sql
FROM (
    SELECT rowid, bm25(...) AS score
    FROM fts_chunks_lexical
    WHERE fts_chunks_lexical MATCH @match
    ORDER BY score ASC
    LIMIT @candidates          -- ← 先在【全库】截断候选
) f
CROSS JOIN chunks c ON c.rowid = f.fts_rowid
JOIN documents d ON d.id = c.document_id
WHERE c.enabled = 1 AND (@connector IS NULL OR ...) {scopeClause} {folderClause}   -- ← 然后才做目录过滤
ORDER BY f.score ASC
LIMIT @topK
```

`@candidates` 由 `candidateWindow` 决定（`ExecuteLexicalQueryInternalAsync:1788-1789`）：

```csharp
var candidateWindow = Math.Min(maxCandidates, Math.Clamp(topK * 8, 80, 2000));
// topK=6 → 48 → clamp 到 80
```

**失效机制**：`骚货` 是高频词，全库 bm25 排序后前 80 名候选全部落在《我的地盘》《带着美艳医母闯末世》等其它文件；外层 `folderClause` 在 80 行之后才被应用，目标文件的一条也没留下 → 0 命中。

`安碧如…银针` 这类长句包含稀有锚点词（`银针`/`安碧如`），候选集小且集中在目标文件，所以恰好命中。这解释了截图中同一个面板「有的能搜到、有的搜不到」。

重试放大逻辑存在（`candidateWindow * 4`，最多 `maxCandidates`），但由于**过滤后 `collected.Count < topK` 且 `candidateWindow` 很快撞到 `maxCandidates=2000`**，对 5.7 万片、目标文件占 1.6 万的库仍然不够。

### 3.4 Tier 2 契约错配（同时存在）

前端 Tier 2 逻辑（`Reader.js:929-932`）：

```js
const bmRes = await bm25IndexApi.search(q, 6);
const bmItems = (bmRes.data?.results || []).filter(item =>
    !fileName.value || (item.filePath || '').includes(fileName.value)   // ← item.filePath
);
```

但后端 `BM25SearchResultItem`（`BM25IndexController.cs:542`）只有：

```csharp
public class BM25SearchResultItem {
    public string ChunkId; public string Content; public double Score; public int Rank;
}   // 没有 FilePath
```

生产响应已实测确认无 `FilePath` 字段。因此 `item.filePath` 恒为 `undefined`，过滤条件恒为 `!(fileName) || ''.includes(fileName)`：
- `fileName` 非空时 → `''.includes(name)` 恒 `false` → **所有 BM25 结果被丢弃**；
- 即 Tier 2 在任何情况下都无法贡献结果，永远回落到 Tier 3。

### 3.5 Tier 3 的覆盖陷阱（截图「全文兜底」来源）

Tier 3（`Reader.js:948-955`）只在 `fileLines.value` 上匹配。而该文件 19.7MB，进入**流式窗口模式**（`isStreamingWindow=true`），`fileLines` 只包含当前窗口若干行（截图中 74573~75072）。因此：
- 搜索目标若不在当前窗口 → 内存里根本没有 → 0 命中；
- 命中结果也只可能来自当前可见窗口，与「当前文档检索」语义不符。

### 3.6 行号坐标不可信（次要但必须一并修复）

切片表的 `start_line/end_line` 与实际文件行不一致：

```
ord=2455  start=16657 end=16657  但正文 447 字、含 8 个换行
ord=2456..2461 全部 start=16657 end=16657
ord=2462  start=16657 end=16892  正文却只有 71 字
ord=2463  start=16896 end=16896  "# 第二百二十三章 诱拐"
```

对照 `read-range` 实际内容：
- 真实第 16655-16660 行是「第二百二十二章 林三要杀人」；
- 真实第 16886-16894 行已是另一段剧情。

即：**即使 Tier 1 命中了，`handleSemanticHitClick` 用 `hit.startLine` 跳转也会跳到错误位置**。这是第二个独立缺陷。

---

## 4. 根因归纳（区分症状 / 直接原因 / 根因）

| 层级 | 结论 |
| --- | --- |
| 症状 | 语义定位对短查询/高频词 0 命中；对长句偶发命中但相关性差 |
| 直接原因 A | 两阶段召回「先全库截断候选、后做目录过滤」，高频词候选窗口 80 行内无目标文件 |
| 直接原因 B | Tier 2 BM25 返回无 `FilePath`，前端按 `filePath` 过滤恒为空，责任链实际只剩 1→3 |
| 直接原因 C | Tier 3 基于当前流式窗口 `fileLines`，覆盖不到目标行 |
| 根因 | 阅读器把「文档内检索」错误地实现为「跨库全局检索 + 客户端弱过滤」，作用域语义（`folders`=目录前缀）与调用意图（单文档）不匹配 |

**关键判定**：`folders` 的正确语义是**目录前缀**（见 `KnowledgeBasePathsAndFilterTests.cs:174-206`），不是「单个文件」。前端把 `currentPath`（文件相对路径）当 `folders` 传入，属于**契约误用**；即便传绝对 locator，也会被 3.3 的候选截断吞掉。

---

## 5. 最小必要修复方案（分三期）

> 原则：不破坏既有跨库检索语义；优先复用现有设施（`documentIds` 作用域、`single-file search-lines`）；Clean-Break，不留双轨。

### 第一期：修正作用域契约（止损，前端 + 契约）

**目标**：让阅读器语义定位真正限定「当前文档」。

**方案**：Tier 1 改用已支持的 `documentIds` 作用域，而不是 `folders`。

- 前置：阅读器需要知道当前文件的 `documentId`。
  - 路径型文件：需新增「按 sourceKey/locator 反查 documentId」能力，或复用 `GET /api/knowledge-bases/{kbId}/documents?name=&nameMatch=exact` 精确匹配。
  - kb 型文档：路由已带 `kbId + documentId`（`Reader.js:2264`），可直接使用。
- 请求体改为：
  ```json
  { "query": "...", "topK": 6, "mode": "hybrid",
    "knowledgeBaseIds": ["<kbId>"], "documentIds": ["<docId>"] }
  ```
- 后端 `SearchUnifiedCoreAsync` 已对 `documentIds` 做了严格约束（单库、≤32、校验授权），并走 `VectorOnly`/documentScoped 分支，**无需改检索内核**。
- 验证点：`documentIds` 复现结果为 6 命中（已实测），与预期一致。

**验收（正例/反例）**：
- 正例：`骚货` + `documentIds=[目标]` → ≥1 命中，且全部 `sourceKey` 为目标文件。
- 反例：`documentIds` 指向无权文档 → 403/`UnauthorizedAccessException`（已有契约，需回归）。

### 第二期：修复 Tier 2 契约 + 行号坐标

**Tier 2**（二选一，推荐 a）：
- (a) 给 `BM25SearchResultItem` 增加 `FilePath`/`SourceKey` 并由 `RecallItem.SourceKey` 回填；前端改用 `sourceKey` 精确匹配。
- (b) 让 BM25 端支持 `kbId + documentId` 作用域，前端不再客户端过滤。

**行号坐标**：修复切片入库时 `start_line/end_line` 的赋值（当前多切片共享同一 `start=16657`，明显是累计/换算错误）。这是**必须在点击跳转前修好**的前提，否则命中也会跳错页。

**验收**：
- `handleSemanticHitClick` 的 `startLine` 跳转后用 `read-range` 校验首行文本等于命中片段首行。
- 新增门禁测试：对已知切片，`chunk.startLine` 对应文件行内容必须包含切片首行文本。

### 第三期：Tier 3 改为整文件检索（去伪兜底）

- 把 Tier 3 从「当前 `fileLines` 窗口」改为调用已有的单文件全量检索：
  - `POST /api/FileSystem/search-lines`（`FilePath + Pattern`，返回 `lineNumbers`），或
  - `fileSystemApi.searchLines`（前端已封装，`index.js:379`）。
- 删除基于 `fileLines` 的内存聚合兜底（当前实现是「看起来兜底、实际看不到全文档」的伪功能）。
- 验收：在流式大文件非当前窗口处检索，Tier 3 能返回正确行号；命中数上限与截断标记正确透传。

---

## 6. 防回归测试 / 门禁设计（写入 tests，不弱化断言）

1. **契约测试：documentIds 作用域必须召回**  
   构造高位高频词（大量其它文档包含）+ 目标文档少量命中，断言 `documentIds` 作用域下 `hits>0` 且全为目标 sourceKey。

2. **契约测试：folders 是目录前缀而非文件**  
   断言 `folders=["a/b.txt"]` 与 `folders=["a"]` 的语义差异（前者仅当存在同名目录时才匹配），防止前端再次误用。

3. **契约测试：BM25 结果字段完整**  
   断言 `/api/bm25index/search` 响应项包含 `sourceKey`（或 `filePath`），前端过滤逻辑有非空字段可用。

4. **坐标一致性门禁**  
   随机抽取 N 个切片，断言 `read-range(chunk.startLine, chunk.endLine)` 文本包含 `chunk.text` 首行；不通过即失败（防止行号漂移复发）。

5. **前端责任链测试**  
   用 mock 的 axios 验证：Tier1 返回 0 时，Tier2 必须使用新字段；Tier3 必须调用 `search-lines` 而非 `fileLines`。

**负例**：无权 `documentIds` 必须 403；不存在 `documentIds` 必须 400；避免"放宽阈值换绿灯"。

---

## 7. 回退方式

- 第一期仅改前端请求体 → 回退即恢复旧 `folders` 调用，无数据变更。
- 第二期 BM25 加字段为**向前兼容**的新增属性，回退只需前端改回；行号修复若涉及重切片，需保留旧库快照并支持 rollback（复用 `reindex/rollback`）。
- 第三期删除 Tier3 旧实现，回退通过 git revert 单一提交。

---

## 8. 证据缺口与未确认项

1. `folders=[绝对 locator]` 下 0 命中，与 3.3 的候选截断一致；但**未单独验证**「绝对 locator 作为目录前缀是否本应匹配」——需在修复后补一条正例。
2. 行号坐标错乱的**生成源头**（分块器 vs 入库累计逻辑）尚未定位到具体代码行，第二期需先做一次切片入库链路追踪（`ChunkData(startLine)` 的赋值点）。
3. Tier 1 生产使用 `mode:'hybrid'`，但「小说」库是纯词法库，实际只跑了 lexical；语义通道未参与，故本次结论不覆盖向量通道。

---

## 9. 质量基线（本次实际执行）

| 门禁 | 命令 | 退出码 | 结果 |
| --- | --- | --- | --- |
| 阅读器前端测试 | `node --test Business/ReferenceRAG.Business/wwwroot/tests/reader-and-file-search.test.mjs` | 0 | 35 通过 / 0 失败 |
| KB 作用域过滤测试 | `dotnet test tests/ReferenceRAG.Host.Tests --filter FullyQualifiedName~KnowledgeBasePathsAndFilter` | 0 | 3 通过 / 0 失败 |

结论：上述测试**全部通过**，但都未覆盖「语义定位」责任链，所以该缺陷可以长期潜伏（`reader-and-file-search.test.mjs:751-755` 仅做了 `semanticHits` 等字段的占位 mock，没有任何检索行为断言）。

---

## 10. 验收标准（整体）

- [ ] 在生产同一文件上，`骚货` 能返回 ≥1 条命中，标签不再是「全文兜底」。
- [ ] 命中条目的 `startLine` 点击后跳转到正确行（首行文本匹配）。
- [ ] Tier 2 不再恒空；任一 Tier 命中时不再误落到内存兜底。
- [ ] 流式大文件下，非当前窗口的检索仍可用（Tier 3 走 `search-lines`）。
- [ ] 全部相关测试通过，且新增门禁正负例均生效；不修改任何断言阈值换绿灯。
