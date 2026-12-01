# 字典匹配高亮（Reader）：实施记录

> 方案来源：知识库 `软件工程知识与自动化执行体系/docs/字典匹配高亮-可行性与方案调研.md`（含规则与门禁、性能实测）。
> 本文只记录**代码落地状态与实测验收**，不重复方案推导。

## 1. 交付物

新增（`Business/ReferenceRAG.Business/wwwroot/`）：

| 文件 | 职责 | 模式 |
|---|---|---|
| `app/services/reader/matching/AcMatcher.js` | 扁平 TypedArray Aho-Corasick；根节点 65536 稠密表；OutputLink 不合并输出；`toTransferable/restore` 支持 Worker 零拷贝 | Strategy |
| `app/services/reader/matching/TrieMatcher`（在 `DictionaryMatcher.js`） | 小字典最长优先 Trie | Strategy |
| `app/services/reader/matching/DictionaryMatcher.js` | 门面：按规模选实现 + 指纹缓存；`buildSegments` 输出片段 | Facade + Strategy |
| `app/services/reader/matching/DictionaryStore.js` | 字典契约归一化（id/key/type/weight/matchMode）+ LRU 自动机缓存 | Repository |
| `app/services/reader/matching/Normalizer.js` | NFKC + 大小写折叠 + 「归一化偏移 → 原始偏移」映射 | — |
| `app/services/reader/matching/MatchPolicy.js` | 重叠策略（全部/同起点最长/左到右最长/合并/先到先得）+ 整词边界 | Strategy |
| `app/services/reader/matching/TextBlockExtractor.js` | DOM 逻辑块聚合（跨节点）+ 块内区间 → 节点区间映射 + 块锚点 | Adapter |
| `app/services/reader/matching/HighlightRenderer.js` | Highlight API 渲染器 + `<mark>` 分段渲染器 | Adapter |
| `app/services/reader/matching/HighlightController.js` | 生命周期状态机（Idle→Building→Scanning→Rendering→Watching/Error）+ generation 防过期；扫描/渲染两阶段拆分 | State Machine |
| `app/services/reader/matching/HighlightScheduler.js` | 视口优先分片调度 + MutationObserver 防抖 | Adapter |
| `app/services/reader/matching/WorkerMatcherClient.js` | Worker 构建自动机（零拷贝转移），失败自动回退同线程；generation 覆盖旧请求 | Adapter |
| `workers/dict-match.worker.js` | Worker 端协议：build / scan / dispose | — |

修改：

- `app/views/Reader.js`：删除内联 TreeWalker 匹配；实体标注改走 `HighlightController`（span 渲染，保留 hover 卡片）；关键词高亮在 Markdown 模式走 `CSS Custom Highlight API`（`::highlight(dictionary-keyword)`）；行模式仍走 `<mark>` 分段；`MutationObserver` 在 v-html 重绘后重建关键词高亮。
- `app/services/reader/ReaderSearchEngine.js`：移除旧 `EntityTrieMatcher` 与 `splitSegmentsWithEntities`（功能由 `matching/` 承接，避免两套实现漂移）。
- `app/services/reader/TextLayoutStrategy.js`：新增 `compileHighlightPattern` / `splitHighlightSegmentsWith`，逐行渲染复用同一正则；`splitHighlightSegments` 保留为兼容入口。
- `styles/pages.css`：新增 `.reader-mark`、`::highlight(dictionary)`、`::highlight(dictionary-entity)`。
- `check.mjs`：`workers/` 不参与 DOM/模板门禁（Worker 无 window）。
- `package.json`：新增 `npm run e2e:dict`。

## 2. 规则覆盖（对应 DICT-001~012）

| 规则 | 落地位置 | 验证 |
|---|---|---|
| DICT-001 内核不依赖 DOM/宿主 | `matching/**` 全部注入式 | `check-dictionary-bench.mjs` G-DICT-3.11 |
| DICT-002 禁止构建期合并输出 | `AcMatcher` OutputLink | G-DICT-3.2 病态后缀链不抛异常 |
| DICT-003 热路径用索引 + 数值表 | `AcMatcher.scan` | G-DICT-3.3/3.4/3.5 |
| DICT-004 禁止 innerHTML 拼接命中 | `MarkRenderer` 仅 createTextNode/textContent | `dictionary-matching.test.mjs` G-DICT-RENDER |
| DICT-005 generation 丢弃旧结果 | `HighlightController.begin/isCurrent` | G-DICT-CTRL + G-DICT-WORKER-CLIENT 覆盖场景 |
| DICT-006 命中上限 | 页级 `limit`（Reader 设 1000 / 关键词 500） | G-DICT-CTRL「命中上限生效」 |
| DICT-007 跨节点可关闭 | `params.crossNode === false` → 逐节点块 | `TextBlockExtractor` perTextNode 分支 |
| DICT-008 归一化偏移映射 | `Normalizer.mapNormalizedRange` | G-DICT-NORM ×3 + G-DICT-3.8 |
| DICT-009 字典契约与冲突规则 | `DictionaryStore.normalizeDictionaryEntries` | G-DICT-STORE ×2 |
| DICT-010 指纹缓存 | `MatcherCache` | G-DICT-STORE「reuses automaton」 |
| DICT-011 生命周期释放 | `clear()` / `detach()` / `terminate()` | E2E-9（100 次启停无残留） |
| DICT-012 大字典离开主线程 | `WorkerMatcherClient` 已接入 Reader（≥5000 实体） | G-DICT-WORKER ×4 + E2E-12/13（真实模块 Worker，26.5 ms） |

## 3. 实测结果

### 3.1 单元与集成（node --test）

```
node --import ./tests/importmap-loader.mjs --test tests/*.test.mjs
→ tests 211 / pass 208 / fail 3
```

3 个失败**在改动前即存在**（`git stash` 基线复现，与字典匹配无关）：

- `G-FE-1`：`api/index.js` 中 4 个 NER 接口（getBindings/getProviderConfig/updateProviderConfig/downloadOnnxNerModel）无调用方。
- `Sources.js treats knowledge-base connector rows as read-only`。
- `G-R4`：Reader 模板快照渲染，TEXT 模式断言失败（快照语境未提供 `displayLines`，属既有用例问题）。

新增测试文件（全部通过）：

| 文件 | 用例数 | 覆盖 |
|---|---|---|
| `tests/dictionary-matching.test.mjs` | 26 | 差分、前缀/后缀/fail、代理对、病态、策略、归一化、门面、片段、DOM 块、渲染器、契约、缓存、Worker 转移、预编译正则 |
| `tests/dictionary-highlight-controller.test.mjs` | 8 | 跨节点标注、clear、generation、上限、整词、空输入、无后端降级 |
| `tests/dictionary-scheduler.test.mjs` | 7 | 视口优先、分片、取消、idle 优先、Mutation 防抖、不支持降级 |
| `tests/dictionary-worker.test.mjs` | 4 | Worker 构建、不可用回退、失败回退、旧结果覆盖 |

### 3.2 门禁脚本

```
node scripts/check-dictionary-bench.mjs      → ALL PASS（15 项，< 2 s，可进 pre-commit）
node Business/.../wwwroot/check.mjs           → 80 模块 / 24 模板，无错误
node scripts/check-perf.mjs --static-only     → PASS
node scripts/check-mobile.mjs                 → 1 项失败：app/views/Reader.js 存在裸 100vh（改动前即存在）
```

`check-dictionary-bench.mjs` 关键数字（本机 Ryzen 7 7435H / Node 26）：

- 5k 字典 / 300k 字符：AC 7.5 ms，朴素 8000+ ms → **>1000×**
- 病态后缀链 800 条 / 5000 字符：不抛异常，367 万次命中
- 状态表 8 个 TypedArray，根节点 65536 稠密表
- 小字典 → Trie、大字典 → AC（阈值 2048）

### 3.3 浏览器 E2E（Edge + playwright-core）

```
node tests/e2e-dictionary-highlight.mjs   → ALL PASS（12 项）
```

- 跨 `<strong>` 的 `machine learning` 被识别为 1 处命中、渲染为 2 段 span，文本零丢失
- `code/pre` 不参与标注
- Highlight API 模式：注册 2 个 Range、`clear()` 后注册表为空
- 无 Highlight API 的环境自动降级为 `<mark>`
- 100 次启停无注册残留
- 浏览器内 5k 字典主线程构建 10–17 ms、扫描 13–14 ms（300k 字符）
- 真实模块 Worker 构建 5k 词条自动机 26.5 ms，TypedArray 零拷贝转移，模式命中正确

## 4. 已知限制与后续

| 项 | 现状 | 后续 |
|---|---|---|
| Worker 接线 | `WorkerMatcherClient` 已接入 Reader：实体数 ≥ 5000 时在 Worker 构建自动机，期间返回空匹配器，完成后按指纹替换（E2E-12 验证 5k 词条 27 ms） | 阈值可调（`WORKER_DICT_THRESHOLD`）；真实 10 万级词库仍需实测 |
| 词形还原（lemmatization） | 未实现（方案明确"需词性/上下文，不做规则化猜测"） | 需要时按词表映射，不做后缀删除 |
| 自动机二进制持久化 | 未实现（`toTransferable` 已具备序列化基础） | 仅在"每次启动重建超过预算"时再做 |
| 高亮可点击 | Highlight API 无事件，交互仍靠 span | 现状即方案设计（可视层 vs 交互层分离） |
| DICT-012 门禁阈值 | 已按 5000 实体阈值启用 Worker | 阈值下调需要先测 Worker 启动开销与消息往返 |

## 5. 回退方式

- 关键词高亮：`supportsHighlightApi()` 为 false 或 `CSS.highlights` 抛错时自动走 `<mark>`；删除 `::highlight()` 规则不影响功能。
- 实体标注：`HighlightController.run` 异常时 `displayMarkdownHtml` 返回原始 HTML（不注入任何标记），保持降级安全。
- 整体回退：删除 `matching/` 与 `workers/`、恢复 `Reader.js` 中旧 TreeWalker 块（git 历史可查），即可回到改动前行为。
