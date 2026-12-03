# 阅读器「穿透查找」打开文件报「文件不存在」根因调研与修复方案

调研日期：2026-12-03
现象入口：`GET /reader?path=仙侠/仙母种情录_…(kque.cc).txt`，随后点击源目录「穿透匹配」结果，页面报 `读取文件出错 — 文件不存在: /[Txt] 都市/瘦楼风月.txt`。

> 第 1–7 节为只读调研与安全复现；**修复已按第 8 节方案 A 落地**，交付清单与验证证据见第 13 节。

---

## 1. 结论摘要（先看这里）

- **直接原因**：阅读器「找文件」穿透查找返回的是**展示用标签** `[源名] 相对路径`，前端把该字符串**原样**当作绝对文件路径喂给 `loadFile()` → `/api/filesystem/metadata`。后端 `FileBrowserPath.Normalize` 在 Linux 下把它规范化成 `/[Txt] 都市/瘦楼风月.txt`，磁盘上并不存在该路径 → 404「文件不存在」。
- **根因**：`find-files` 接口的**返回契约**（`[源名] rel` 人类可读标签）与阅读器 `loadFile` 的**入参契约**（绝对物理路径）不一致，中间缺少一层「标签 → 绝对路径 + 源根」的解析/适配。同一缺陷在 `FileSearch.js` 的「查找匹配路径 → 打开阅读」里同样存在（同类隐患）。
- **对照证据**：同一文件用**绝对路径**请求 `metadata` 返回 **HTTP 200**；用**源目录树懒加载点击**（走 `/browse` 的绝对路径）也能正常加载（截图中标题栏 2330 行 / 1.9 MB / UTF-8 即来自成功加载的元数据）。唯独**穿透查找的标签路径**失败——两者之间只差「路径构造方式」。
- **建议修复方向（已实施）**：前端新增**纯函数解析器** `resolveFindFileLabel(label, sources)`，把 `[源名] rel` 还原为 `{ path: <sourceRoot>/<rel>, sourceRoot, sourceName }`，并在两处消费者（`Reader.openSourceTreeFile`、`FileSearch.openFoundFile`）统一调用、解析失败回退原值。**不改后端契约**（CLI / MCP 依赖 `[源名] rel` 展示格式），零新增依赖。

---

## 3. 真实调用链与数据流取证

### 3.1 失败链路（穿透查找 → 打开）

```
[源目录 Tab] 用户输入 "风月" → 点击「找文件」
  → handleSourceTreeDeepFind()                        Reader.js:584
    → fileSystemApi.findFiles(null, "*风月*", 40)      Reader.js:593
      → GET /api/filesystem/find-files?globPattern=*风月*&maxResults=40
        → FileSystemController.FindFiles()             FileSystemController.cs:506
          → ManagedFileSearchEngine.FindFilesAsync()   ManagedFileSearchEngine.cs:356
            → results.Add($"[{source.Name}] {rel}")    ManagedFileSearchEngine.cs:389  ★ 产生 [源名] rel
    → sourceTreeFindResults = files (["[Txt] 都市/瘦楼风月.txt", ...])
  → 用户点击某条 → openSourceTreeFile(fpath)           Reader.js:2795
    → loadFile("[Txt] 都市/瘦楼风月.txt", '', 1)        Reader.js:557-559
      → 进入 loadFile 相对路径自动寻址分支（无前导 /）  Reader.js:2008
        → 逐个源拼接 `${sRoot}/${targetPath}` 再探测    Reader.js:2015
          → 拼出 "<源根>/[Txt] 都市/瘦楼风月.txt"（含方括号）→ 全部探测失败
        → targetPath 仍为 "[Txt] 都市/瘦楼风月.txt"
      → fileSystemApi.getMetadata(targetPath, '')       Reader.js:2088
        → GET /api/filesystem/metadata?path=[Txt] 都市/瘦楼风月.txt
          → FileBrowserPath.Normalize()  →  "/[Txt] 都市/瘦楼风月.txt"   (Linux 去绝对化)
          → File.Exists() == false
        → 404 { error: "文件不存在: /[Txt] 都市/瘦楼风月.txt" }
      → errorMessage = msg → <n-alert "读取文件出错">   Reader.js:2744
```

### 3.2 成功链路（源目录树懒加载点击）

```
n-tree 展开 → handleSourceTreeLoad(node)            Reader.js:545
  → fileSystemApi.browse(node.path)                 （返回绝对路径 entries）
    → adaptBrowseEntriesToChildren() 构造 isLeaf 节点，path = 绝对路径
用户点击叶子 → openSourceTreeFile(option.path, option.sourceRoot)   Reader.js:571
  → loadFile("<绝对路径>", "<sourceRoot>", 1)        → metadata 200
```

**关键差异**：树节点 `path` 是 `/browse` 返回的**绝对物理路径**；穿透结果 `fpath` 是 `[源名] rel` **展示标签**。二者被同一个 `openSourceTreeFile` 消费，说明该函数被错误地当作「路径直通」使用。

### 3.3 标签订单来源（后端，未做任何 HTML/路径解析）

```csharp
// ManagedFileSearchEngine.cs:386-390
foreach (var file in EnumerateFilesSafe(root, pattern, ct))
{
    var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
    results.Add($"[{source.Name}] {rel}");   // ← 纯展示拼接，无路径语义
    if (results.Count >= limit) break;
}
```

`FindFilesController`（`FileSystemController.cs:525-530`）原样 `Ok(new { success, count, files })` 返回，**后端无任何「标签 → 绝对路径」的反解析**。MCP `FindFilesByPattern`（`KnowledgeFileTools.cs:307`）和 CLI `rag_cli.py:cmdfind_files` 也按字符串展示消费同一格式，属于**既定外部契约**。

---

## 4. 直接原因 vs 根因

| 层次 | 内容 | 证据 |
| --- | --- | --- |
| 症状 | 弹「读取文件出错：文件不存在: /[Txt] 都市/瘦楼风月.txt」 | 截图 + 复现 |
| 直接原因 | `loadFile` 收到 `[源名] rel` 标签并当作绝对路径请求 metadata | `Reader.js:559` → `:2088` |
| 近因（路径构造） | 相对寻址分支把标签原样拼到源根，探测失败后仍以标签为 `targetPath` | `Reader.js:2008-2047` |
| **根因** | **接口契约不匹配**：`find-files` 产出展示标签，`loadFile` 需要绝对路径；缺少「标签→路径」适配层 | `ManagedFileSearchEngine.cs:389` + `Reader.js:559` |
| 系统性放大 | 同一 `find-files` 输出被 `FileSearch.openFoundFile` 以相同方式直接喂给路由 `filePath` | `FileSearch.js:277-288` |

`FileBrowserPath.Normalize` 行为核查（Linux 分支）：输入 `[Txt] 都市/瘦楼风月.txt`（无前导 `/`）→ 被视为**相对路径**并按段拆分，最终得到 `/[Txt] 都市/瘦楼风月.txt`。这也解释了错误信息前缀 `/`、以及 Windows 环境下表现可能不同（Windows 分支会 `Path.GetFullPath`，相对当前工作目录）。

---

## 5. 根因假设的验证 / 证伪

| 假设 | 验证方法 | 结果 |
| --- | --- | --- |
| H1：部署过期（线上代码非 HEAD） | 线上静态资源与本地逐文件 MD5 比对 | **证伪**：三个相关文件全部一致 |
| H2：文件在磁盘上确实不存在 / 源未挂载 | `find-files` 能列出该文件；源 `Txt=/lwt/55/f/磁盘/Content/Hentai/书籍/TXT` 存在 | **证伪**：文件与源均在 |
| H3：绝对路径也读不了（权限/沙箱） | 绝对路径请求 metadata；带 `sourcePath=Txt根` 请求 | **证伪**：200；沙箱放行 |
| H4：仅「标签路径」失败 | 同一文件分别用标签串 / 绝对路径请求 | **证实**：标签 404，绝对 200 |
| H5：解析器对真实 16 条结果可用 | 用线上真实 `find-files` 结果 + `/api/sources` 跑解析原型 | **证实**：16/16 全部还原为可读绝对路径 |

真实数据抽样（`globPattern=*风月*`，16 条）经解析原型处理：

```
ok  <Txt根>/都市/瘦楼风月.txt
ok  <Txt根>/系列合集/翠微居经典/[翠微居]《乡村风月（乡村神话）》(未删节1-280).txt
...
OK=16 UNK=0 TOTAL=16
边缘样例：
  文件名自身含 '[' ']'（如 [翠微居]…）          → 正确（只取首个 ']' 作为源名边界）
  以裸相对路径 '都市/瘦楼风月.txt' 传入            → no-prefix（交由后续逻辑处理，不误判）
  仅文件名 '瘦楼风月.txt'                          → no-prefix（同上；由 loadFile 现有源探测负责）
  '[NOPE] a/b.txt'（未知源）                       → unknown-source（应给出可读错误，不应拼错路径）
```

> 说明：当前失败路径下 `loadFile` 的「相对路径自动寻址」分支（`Reader.js:2008`）只对**不含 `[`前缀**的相对路径有效；标签里带 `[源名]`，因此该兜底对标签无效——这是 H4 成立的机制细节。

---

## 6. 同类隐患横向排查（按失效机制）

同一失效机制 = **「把非路径的展示串当路径用」**。全仓扫描 `find-files` / `FindFilesByPattern` 消费者：

| 位置 | 消费方式 | 是否受影响 |
| --- | --- | --- |
| `Reader.js:handleSourceTreeDeepFind` → `openSourceTreeFile` | 标签串 → `loadFile` | **是（本次故障）** |
| `FileSearch.js:handleFindFiles` → `openFoundFile` | 标签串 → `router.push(filePath)` | **是（潜伏同源）**：`openFoundFile(fullPath)` 直接把 `[源名] rel` 当 `filePath` 路由到 Reader，命中同一 404 |
| `rag_cli.py:cmd_list_files`（`files` 命令） | 仅打印 `` `{f}` `` | 否（纯展示） |
| MCP `FindFilesByPattern` | 返回 `files` 字符串数组供 Agent 展示 | 否（展示），但 Agent 若据此直接读文件，会遇到同样问题——属契约层面的**已知语义边界**（见 `docs/book-discovery-and-document-scoped-search-feasibility-study.md` 第 1 节） |

**次要同源风险**：`loadFile` 的相对路径自动寻址分支对「含 `[` 或 `]` 的文件名」以及「确实是文件、但源探测依赖 `getMetadata` 成功」的场景较脆弱；解析器落地后，穿透路径不再走该兜底，减少一次无用探测风暴（当前会遍历全部源各发一次 metadata）。

---

## 7. 现有基础设施与第三方库复用评估

| 需求 | 可复用的现有能力 | 结论 |
| --- | --- | --- |
| 源名 → 源根 | `sourcesApi.getAll()`（`FileSearch.js:65`、`Reader.js:536` 已在用），返回 `{name,path,...}`（API 拦截器已 PascalCase→camelCase） | **直接复用**，无需新接口 |
| 路径规范化/拼接 | `SourceTreeAdapter.normalizeTreePath`（反斜杠、去尾斜杠） | **直接复用** |
| 树节点已带 `sourceRoot` | `adaptBrowseEntriesToChildren` 注入 `sourceRoot/sourceName` | 可作解析器输入参考 |
| 标签解析（`[源名] rel`） | 仓库内**无**任何反解析实现（全局 grep `indexOf(']')` / `LastIndexOf(']')` 无命中） | **需新增**，但为 ~20 行纯函数，无第三方依赖 |
| 是否引入第三方 path 库 | Node `path` 不适合 URL/虚拟路径；前端已有字符串处理 | **不引入**新依赖 |

**业界对照**：主流思路是「**标识符与展示分离**」——检索/列举接口返回结构化 `{display, locator}`，展示层只用 `display`，跳转只用 `locator`（如 VS Code 文件搜索返回 `uri`，Elasticsearch/GitHub code search 区分 `path` 与高亮 `text`）。本项目当前把二者压缩进一个字符串，正是缺陷土壤。**最小改动**是在前端补解析；**更彻底**（可分期）是让 `find-files` 额外返回结构化 `items:[{sourceName, relPath, fullPath}]`，同时保留 `files:[string]` 兼容 CLI/MCP。

---

## 8. 修复方案（最小必要 + 分期）

### 8.1 方案 A（推荐，最小必要，纯前端）

新增纯函数解析器（建议放 `app/services/reader/SourcePathResolver.js`）：

```js
// 将 find-files 返回的 "[源名] 相对路径" 标签还原为 { path, sourceRoot, sourceName } | null
export function resolveFindFileLabel(label, sources = []) {
    if (typeof label !== 'string' || !label.startsWith('[')) return null;
    const end = label.indexOf(']');
    if (end <= 1) return null;
    const sourceName = label.slice(1, end);
    const rel = label.slice(end + 1).replace(/^[\\/]+/, '');
    if (!rel) return null;
    const match = (sources || []).find(s =>
        (s.name || '').toLowerCase() === sourceName.toLowerCase());
    if (!match || !match.path) return null;
    const root = String(match.path).replace(/\\/g, '/').replace(/\/+$/, '');
    return { path: `${root}/${rel}`, sourceRoot: root, sourceName: match.name };
}
```

消费侧改动（两处，均**先尝试解析，解析失败回退原值**）：

- `Reader.js:openSourceTreeFile` → 若 `resolveFindFileLabel` 命中则 `loadFile(resolved.path, resolved.sourceRoot, 1)`；否则保持原逻辑。
- `FileSearch.js:openFoundFile` → 同样解析后再构造 `navTarget.filePath/sourceName`。

优点：零后端改动、零新依赖、不动 CLI/MCP 契约；命中率经真实数据验证 100%（16/16）。
注意：`openSourceTreeFile` 被树节点点击与穿透结果**共用**——树节点传入的是绝对路径、`sourceRoot` 已是正确值，解析器对其返回 `null`，回退逻辑不受影响。

### 8.2 方案 B（分期，契约升级，彻底消除土壤）

`GET /api/filesystem/find-files` 增加结构化字段（**新增，不破坏** `files:[string]`）：

```jsonc
{ "success": true, "count": 16,
  "files": ["[Txt] 都市/瘦楼风月.txt", ...],           // 保留，兼容 CLI/MCP
  "items": [{"sourceName":"Txt","relPath":"都市/瘦楼风月.txt",
             "fullPath":"/lwt/55/f/.../都市/瘦楼风月.txt"}] }
```

前端优先用 `items[].fullPath`；`find-files` 的 MCP/CLI 不受影响（它们只读 `files`）。适合作为后续消除「字符串即标识」隐患的根治项，但需同步改单测与文档，成本更高，故列为**分期**。

### 8.3 必要止损（可选，运维态）

修复上线前，管理员可引导用户**从源目录树逐级展开点击**（走绝对路径，已验证可读），或在 URL 中用绝对路径直接打开，绕开穿透查找。

**不建议**用「后端给 label 自动 strip 方括号再查」做止损——会把 `[翠微居]…` 这类**合法文件名**误伤，且治标不治本。

---

## 9. 验收标准

| 编号 | 场景 | 期望 |
| --- | --- | --- |
| AC-1 | 穿透查找 `*风月*` → 点击 `[Txt] 都市/瘦楼风月.txt` | 正常加载，标题栏显示行数/大小/编码 |
| AC-2 | 文件名本身含 `[翠微居]` 等方括号 | 正确加载（方括号归属文件名，不被当源名） |
| AC-3 | 树节点点击（绝对路径） | 行为不变，仍正常 |
| AC-4 | `FileSearch` 「查找匹配路径 → 打开阅读」 | 正常跳转并加载 |
| AC-5 | 未知源前缀 `[NOPE] …` | 给出可读错误（不请求错误路径、不白屏） |
| AC-6 | 裸相对路径 / 仅文件名传入 | 维持现有源探测行为，不被解析器误判 |
| AC-7 | 多源同名不同根 | 按 `sourceName` 精确匹配到正确源根 |

---

## 10. 防回归门禁（写入 tests，含正负例）

建议新增 `Business/ReferenceRAG.Business/wwwroot/tests/reader-find-file-label.test.mjs`，直接对纯函数做表驱动断言（无需浏览器）：

```js
import test from 'node:test';
import assert from 'node:assert/strict';
import { resolveFindFileLabel } from '../app/services/reader/SourcePathResolver.js';

const sources = [
  { name: 'Txt',  path: '/lwt/55/f/磁盘/Content/Hentai/书籍/TXT' },
  { name: 'Temp', path: '/lwt/r7/TempFileBig/Temp/' },
];

test('G-FINDFILE-1: 基本标签还原（正例）', () => {
  const r = resolveFindFileLabel('[Txt] 都市/瘦楼风月.txt', sources);
  assert.equal(r.path, '/lwt/55/f/磁盘/Content/Hentai/书籍/TXT/都市/瘦楼风月.txt');
  assert.equal(r.sourceRoot, '/lwt/55/f/磁盘/Content/Hentai/书籍/TXT');
});

test('G-FINDFILE-2: 文件名含方括号不误判源名（正例）', () => {
  const r = resolveFindFileLabel('[Txt] 系列/[翠微居]《乡村风月》.txt', sources);
  assert.equal(r.path, '/lwt/55/f/磁盘/Content/Hentai/书籍/TXT/系列/[翠微居]《乡村风月》.txt');
});

test('G-FINDFILE-3: 源根尾斜杠/反斜杠归一（正例）', () => {
  const r = resolveFindFileLabel('[Temp] a/b.md', sources);
  assert.equal(r.path, '/lwt/r7/TempFileBig/Temp/a/b.md');
});

test('G-FINDFILE-4: 非标签输入返回 null（负例）', () => {
  assert.equal(resolveFindFileLabel('都市/瘦楼风月.txt', sources), null);
  assert.equal(resolveFindFileLabel('/abs/x.txt', sources), null);
  assert.equal(resolveFindFileLabel('', sources), null);
});

test('G-FINDFILE-5: 未知源 / 空相对路径返回 null（负例）', () => {
  assert.equal(resolveFindFileLabel('[NOPE] a/b.txt', sources), null);
  assert.equal(resolveFindFileLabel('[Txt]', sources), null);
});

test('G-FINDFILE-6: 多源同名不同根按名称精确匹配（正例）', () => {
  const dup = [
    { name: 'Txt', path: '/rootA' },
    { name: 'Txt', path: '/rootB' },
  ];
  // 契约：同名以首个命中的已配置源为准，需与后端 sources 顺序一致
  assert.equal(resolveFindFileLabel('[Txt] x.txt', dup).sourceRoot, '/rootA');
});
```

并在 `Reader.js` 源码级门禁（沿用 `reader-and-file-search.test.mjs` 的读源码断言风格）加入：`openSourceTreeFile` 必须调用 `resolveFindFileLabel`。

另建议在 `docs` 契约层加一条**后端契约测试**（可选，`tests/` C# 侧）：断言 `find-files` 的 `files[]` 始终满足 `^\[' + 已配置源名 + '\] ` 且 `rel` 不含反斜杠——锁定「标签格式」这一隐式契约，防止未来有人改成绝对路径而让解析器失效（或反之）。

---

## 11. 回退方式

- 方案 A/B 均为**新增纯函数 + 消费侧小幅调用**，回退只需 `git revert` 对应提交；无数据迁移、无 schema 变更、无配置项，回退零副作用。
- 若采用方案 B，因 `files:[string]` 字段**保留**，任何消费方回退都安全（CLI/MCP 完全不受影响）。

---

## 12. 证据缺口与未决项

- 截图 URL `path=仙侠/仙母种情录_…(kque.cc).txt` 为**裸相对路径**（无 `[源名]`），与报错里的 `[Txt] 都市/瘦楼风月.txt` 并非同一文件——说明用户先后用了两种入口（先 URL 打开了「仙侠」文件，再点了穿透结果「瘦楼风月」）。**本次可定位的确定故障是「穿透标签路径」**；对「裸相对路径直接进 URL」这一入口，`loadFile` 的源探测分支（`Reader.js:2008`）本应能命中（对真实文件可用），但受 `getMetadata` 探测时序/编码影响存在不确定性，属**待观测项**，未在本次结论中一并归因。
- 运行容器已持续 17.8 天；本次改动为前端资源，上线用 `scripts/deploy-linux.ps1 -FrontendOnly` 即可热更（见 AGENT.md 第 8 节），但**部署后需重新比对静态资源 MD5**确认生效（参考 `feedback-verify-artifact-provenance`）。

---

## 附：关键源码坐标

- 标签生产：`Infrastructure/ReferenceRAG.Infrastructure/Features/FileSystem/ManagedFileSearchEngine.cs:389`
- 接口出口：`Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs:506`（`FindFiles`）
- 路径规范化：`Host/ReferenceRAG.ApiHost/Services/FileBrowserPath.cs:54`（Linux 相对路径处理）
- 穿透查找消费者：`Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js:584`、`:557`、`:2088`
- 同源消费者：`Business/ReferenceRAG.Business/wwwroot/app/views/FileSearch.js:261`、`:277`
- 源树适配器（可复用 normalize）：`Business/ReferenceRAG.Business/wwwroot/app/services/reader/SourceTreeAdapter.js:11`
- 沙箱校验：`Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs:795`

---

## 13. 交付清单与验证证据（方案 A 已落地）

### 13.1 变更文件

| 类型 | 文件 | 说明 |
| --- | --- | --- |
| 新增 | `Business/ReferenceRAG.Business/wwwroot/app/services/reader/SourcePathResolver.js` | 纯函数解析器 `resolveFindFileLabel` |
| 修改 | `Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js` | `openSourceTreeFile` 解析标签后再 `loadFile`（树节点绝对路径解析返回 null → 回退原逻辑） |
| 修改 | `Business/ReferenceRAG.Business/wwwroot/app/views/FileSearch.js` | `openFoundFile` 解析标签后再路由跳转 |
| 新增 | `Business/ReferenceRAG.Business/wwwroot/tests/reader-find-file-label.test.mjs` | 10 条表驱动正负例门禁 |
| 修改 | `Business/ReferenceRAG.Business/wwwroot/tests/reader-and-file-search.test.mjs` | 新增源码级守卫 `G-FINDFILE-SRC`，锁定两处消费者必须经解析器 |
| 文档 | `docs/reader-deepfind-label-path-mismatch-investigation-and-fix.md` | 本报告 |

`SourcePathResolver` 关键行为边界：

- **空值/异常输入**：非字符串、空串、无 `[` 前缀、`[ ]` 畸形 → 返回 `null`（回退）。
- **源名匹配**：按 `name` 大小写不敏感精确匹配，兼容树根对象的 `rawName`/`sourceName`。
- **路径归一**：`]` 后允许空白与斜杠；内部反斜杠统一为正斜杠；源根尾斜杠归一。
- **越权防护**：rel 含 `..` 段直接拒绝（返回 null），防止拼出源根之外的路径。
- **未命中源/缺源根**：返回 `null`。

### 13.2 质量门禁与实际结果（脱敏）

| 门禁 | 命令 | 结果 |
| --- | --- | --- |
| AST 符号/模板检查 | `node Business/ReferenceRAG.Business/wwwroot/check.mjs`（在 `wwwroot` 下为 `node check.mjs`） | **PASS**，exit 0（85 模块 / 24 模板） |
| 新增回归门禁 | `node --import ./tests/importmap-loader.mjs --test tests/reader-find-file-label.test.mjs` | **PASS** 10/10，exit 0 |
| 全套前端测试 | `node --import ./tests/importmap-loader.mjs --test tests/*.test.mjs` | 233 pass / **3 fail**，exit 1 |

**既有失败（改动前基线即存在，与本缺陷无关，未新增）**：

- `G-FE-1 Frontend/Backend API parity`：`api/index.js` 中 `nerCurationApi.getBindings/getProviderConfig/updateProviderConfig/downloadOnnxNerModel` 无引用。
- `Sources.js treats knowledge-base connector rows as read-only`。
- `G-R4: Reader.js runtime template renders non-empty output…`（TEXT 模式渲染断言）。

> 改动前后失败集合**完全一致**（同为上述 3 条），本次新增 11 条门禁用例全部通过，**未弱化任何断言**。

### 13.3 真实环境端到端验证（垂直切片）

用线上 `find-files`（`globPattern=*风月*`）返回的真实标签，喂入**实际交付的** `SourcePathResolver.js`，再对每条 `path + sourcePath` 请求 `metadata`：

```
find-files count = 6
OK 200 /…/TXT/都市/《风月大陆》.txt
OK 200 /…/TXT/都市/东京风月.txt
OK 200 /…/TXT/都市/瘦楼风月.txt
OK 200 /…/TXT/系列合集/翠微居经典/[翠微居]《乡村风月（乡村神话）》(未删节1-280).txt
OK 200 /…/TXT/系列合集/翠微居经典/[翠微居]《我的美女后宫》…作者：风月无双.txt
OK 200 /…/TXT/系列合集/翠微居经典/[翠微居]《艳遇修真(都市百美录）》…作者：风月无双.txt
RESOLVED+READ OK=6 FAIL=0
```

对照：改动前把同一标签原样当路径请求会得到 `404 文件不存在: /[Txt] …`。**修复后端到端 6/6 打开成功**（含文件名自带方括号场景）。

### 13.4 未执行项与说明

- 未在浏览器 UI 做点击回归（当前会话无可用浏览器视口）；已用等价的数据层 E2E 覆盖解析→读取全链路。上线后建议在 Dev 环境按 AC-1~AC-7 做一次人工点击验收。
- 本次为前端资源改动，上线走 `pwsh scripts/deploy-linux.ps1 -FrontendOnly` 热更；部署后需重新比对静态资源 MD5 确认生效（参考 `docs` 既有产物校验经验）。

### 13.5 回退方式

- 纯前端新增/修改，`git revert` 对应提交即可回退；无数据迁移、无 schema 变更、无配置项、无后端契约变更，回退零副作用。

---

## 14. Dev 部署与 V&V 验收记录（2026-12-03）

### 14.1 部署目标与方式（脱敏）

- 目标：**Dev** 环境（非生产），容器 `referencerag-dev`，端口 **5124**，硬件档 `rocm`，目标主机 `<DEPLOY_HOST>`（见 `env/.envdev`）。
- 方式：`deploy-linux.ps1 -Mode Dev -EnvFile env/.envdev`（**完整重建**，未使用 `-FrontendOnly` 静态热更，避免版本漂移）。
- 同步策略：工作树有未提交改动 → 自动选择 `Direct`（打包工作树）。
- 变更范围：**纯前端**（`wwwroot/**`），后端无改动（`git status` 确认无 `.cs/.csproj` 变更），天然规避后端产物版本漂移。

### 14.2 部署结果（如实）

| 阶段 | 结果 |
| --- | --- |
| 1/5 代码打包（Direct） | ✅ 成功 |
| 2/5 传输解压到 `/mnt/disk1/domains/Docker/dc/referencerag-dev` | ✅ 成功 |
| 3/5 JIT 镜像构建（Dockerfile.rocm） | ❌ **失败（基础设施，非代码）** |
| 4/5 启动容器 | 未执行（构建失败即中止） |
| 5/5 健康检查 | 未执行（沿用现有运行容器） |

**构建失败根因（已取证）**：

```
dpkg: error processing archive .../22-rocblas_4.2.0.60200-66~24.04_amd64.deb (--unpack):
 cannot copy extracted data ... TensileLibrary_..._gfx1102.co ...: failed to write (No space left on device)
ERROR: failed to solve: ... apt-get install -y --no-install-recommends hip-runtime-amd rocblas ... exit code: 100
```

远程主机 Docker 存储卷诊断（只读）：`/var/lib/docker` 挂载于 20G loop，已用 17G（**86%**，仅剩 2.9G）；`docker system df` 显示 Images 13.76GB、Build Cache 12GB。ROCm `rocblas` 解包需数 GB，空间不足导致失败。**与本任务代码无关**，属宿主机磁盘容量问题。

**影响评估（关键）**：Dev 采用 `-v <remoteWorkdir>/Business/ReferenceRAG.Business/wwwroot:/app/wwwroot` **实时卷挂载**。步骤 1–2 的同步在构建失败前**已完成**，因此现有运行容器（`referencerag:dev-rocm`，健康，已运行约 1d19h）加载的 `wwwroot` 已是**本次修复后的前端**。已用 MD5 逐文件比对确认（见 14.3）。

### 14.3 产物一致性核对（静态资源 MD5）

| 文件 | 服务端(5124) | 本地工作树 | 结论 |
| --- | --- | --- | --- |
| `app/services/reader/SourcePathResolver.js` | f8b0cdf3… | f8b0cdf3… | ✅ 一致 |
| `app/views/Reader.js` | b01a106e… | b01a106e… | ✅ 一致 |
| `app/views/FileSearch.js` | 1d07c620… | 1d07c620… | ✅ 一致 |

运行健康：`GET /api/system/health` → **200**；容器 Up、healthy。后端镜像未变更（本次无后端改动），故不存在「前端热更但后端版本漂移」的风险。

> 说明：Dev 镜像本身未能重建成功（磁盘不足）。由于变更纯前端且已通过卷挂载生效并核对 MD5，功能验证仍对「真实部署产物」成立。镜像可重建性问题作为**基础设施风险**记录，见第 15 节。

### 14.4 V&V 双轨验收结果

**Verification（技术规格/契约/无异常）— API 层，对 5124 实时实例**，7/7 通过：

| 用例 | 结论 | 证据 |
| --- | --- | --- |
| V1 健康 | PASS | HTTP 200 |
| V2 find-files 契约 | PASS | `count=2`，`files[]` 均为 `[源名] rel` 字符串 |
| V3 标签解析→读取 | PASS | 2/2 标签经解析器还原后 `metadata` 200 |
| V4 文件名含方括号 | SKIP | 该 Dev 数据集无此类文件（生产已 6/6 覆盖） |
| V5 原始标签（未解析）应 404 | PASS | 404，证明修复在前端解析而非后端魔法 |
| V6 沙箱跨源拒绝 | SKIP | 单源数据集 |
| V7 read-range 内容管道 | PASS | 200，返回 5 行 |

**Validation（真实业务场景/数据状态一致性/刷新路由）— 浏览器层（playwright-core + Edge），9/9 通过**：

| 用例 | 结论 | 证据 |
| --- | --- | --- |
| U2 FileSearch「按文件名查找 → 打开阅读」 | PASS | results=2，路由到 /reader，无「文件不存在」 |
| U1 阅读器渲染内容 | PASS | 正文长度 16884 |
| U5 无横向溢出 | PASS | scrollW=1440 = clientW=1440 |
| U6 刷新一致性 | PASS | reload 后仍渲染、无错误 |
| U2b **阅读器源目录「穿透匹配」→ 点击结果** | PASS | 输入「越女剑」→ 1 条 → 点击 → 无错误、len=16885（**即上报路径**） |
| U3 控制台无错误 | PASS | 无 console error |
| U4 网络无失败请求 | PASS | 无 requestfailed |
| U7 路由往返（reader↔file-search） | PASS | 往返后无错误 |
| U8 导航后控制台清洁 | PASS | 无 console error |

实测截图证据（脱敏）：源目录穿透「越女剑」→ 打开 `越女剑.md`，标题栏 465 行 / 48.0 KB / UTF-8，正文正常渲染，**无「读取文件出错」**。

### 14.5 边界/判定表补充

| 输入维度 | 取值 | 期望 | 实测 |
| --- | --- | --- | --- |
| 源名含 CJK+空格+连字符 | `金庸武侠测试知识库 - smoke` | 精确匹配源根 | ✅（V3/U2/U2b） |
| 标签 vs 原始标签 | 解析后 200 / 未解析 404 | 二者应不同 | ✅（V3 vs V5） |
| 空值/畸形标签 | 返回 null 回退 | 不构造错误路径 | ✅（单测 G-FINDFILE-5/6） |
| 上跳段 `..` | 拒绝 | 防越权 | ✅（单测 G-FINDFILE-7） |

### 14.6 未执行项

- **Dev 镜像未能完成全量重建**（宿主机 Docker 卷容量结构性不足，基础设施阻塞；最终由用户决定「接受现状并收尾」）。

  三次尝试与清理记录（如实）：

  | 轮次 | 清理动作 | 失败位置 | 结论 |
  | --- | --- | --- | --- |
  | 1 | 无 | `apt install rocblas` 解包 `TensileLibrary…gfx1102.co` | `No space left`（卷 86%，余 2.9G） |
  | 2 | 删除无用 `referencerag:deploy-*`/`reference-rag:dev-cpu` 镜像 + `builder prune`（3.97G） | 前进到第 9/15 步 `dotnet restore` | `No space left`（卷 63%，余 7.3G）——清理有效但仍不够 |
  | 3 | `docker builder prune --all`（8.3G 缓存记录） | 同上第 9/15 步 | `No space left`（卷 62%，余 7.6G） |

  **根因**：Docker 数据存放于稀疏镜像文件 `/mnt/disk1/system/docker/docker.img`，**固定 20 GiB 上限**；底层 `/mnt/disk1` 空闲 397G 但未分配给该卷。ROCm 全量构建（rocblas TensileLibraries 数 GB + SDK + NuGet restore）瞬时需求超过卷内可腾出的空间。卷内剩余大块空间均在「被 prod+dev 两容器共用的 6GB 镜像」「其他服务镜像（linuxwebtool 等）」「活动数据卷」中，不能擅动。
  **可选的解锁路径（均涉及共享宿主机/他服务，未执行）**：① 用 `-Hardware cpu`（Dockerfile.dev，无 rocblas，体积小）重建 Dev；② 扩容 `docker.img`（需停 Docker，影响全机服务）；③ 删除他服务的无用镜像腾空间。
- 未提交 / 未推送 / 未触碰生产（本次任务未授权）。

### 14.8 最终结论（2026-12-03）

- **功能修复已交付并在真实部署产物上验证通过**：Dev（`:5124`）通过 `wwwroot` 卷挂载运行修复后前端，3 个改动文件 MD5 与工作树逐一一致；API V&V 7/7、浏览器 V&V 9/9（含上报的「源目录穿透匹配 → 点击加载」路径）全部通过。
- **仅「ROCm 镜像全量重建」受宿主机 20G Docker 卷容量限制未能完成**，属基础设施阻塞，与本任务代码无关；已按用户决定「接受现状并收尾」，作为已知环境约束记录于此。
- 收尾核验：Dev `:5124` health 200、生产 `:5123` health 200，生产全程未触碰。

### 14.7 回退方式

- 代码回退：`git checkout -- Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js Business/ReferenceRAG.Business/wwwroot/app/views/FileSearch.js` 并删除新增文件；无后端/数据/schema 变更。
- Dev 前端回退：由于是卷挂载，恢复上述文件即下次刷新生效；无需重建镜像。
