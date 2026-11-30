# 阅读器「源管理聚合目录树」：可行性调研、业界对比与架构方案

> **背景**：目前直接点击左侧导航进入 `/reader`（未携带 `?path=` 参数）时，页面呈现空白空状态，左侧侧栏的「大纲 (TOC)」「同级文件」「语义定位」也均为空，用户必须先退回 `/sources`（源管理）逐层打开文件管理抽屉再跳转到阅读器。在 `/reader` 侧栏新增**「源目录（聚合目录树）」**，可直接将「源管理」中的所有物理数据源聚合为可展开浏览的目录树，实现“免跳转切书 / 随点随读”。

---

## 一、头脑风暴：可行性与潜在欠缺（逻辑、性能与安全）

| 维度 | 潜在问题 / 欠缺 | 优化解法 |
| :--- | :--- | :--- |
| **1. 性能：全量递归扫描卡死风险** | 若进入 `/reader` 时递归拉取所有源的子目录，遇到包含数万文件的全量库/源码库会产生数百次 HTTP 请求导致页面卡顿 | **按需异步懒加载（Lazy-Loading `on-load`）**：首屏仅调 1 次 `sourcesApi.getAll()` 生成源根节点；仅当用户展开某文件夹时，才调用 `fileSystemApi.browse(path, false)` 加载该层子节点 |
| **2. 逻辑：多源 / 知识库连接器路径重叠** | 同一物理目录（如 `/app/sources/full`）可能同时被多个知识库连接器挂载，`sourcesApi.getAll()` 会返回多条记录，直接渲染会导致目录树出现重复根目录 | **路径归一化去重（`SourceTreeAdapter`）**：按物理路径 `normalizePath(s.path)` 去重合并（保留主源名称或连接器别名标签），避免重复节点与重复 Key 冲突 |
| **3. 安全：沙箱路径归属（`sourcePath`）校验** | 从聚合树点击任意文件打开时，如果未传入正确的 `sourceRoot`，后端 `TryAuthorizeSandboxPath` 可能拦截或需额外寻址探测 | 在树节点模型中直接携带 `sourceRoot` 与 `sourceName`，点击文件节点时透传 `loadFile(node.path, node.sourceName || node.sourceRoot)` |
| **4. 体验：无文件打开时的默认视图与切书联动** | 进入 `/reader` 无 `?path=` 时如果默认停在空的 `大纲 (TOC)`，用户仍看不到目录树 | **智能默认 Tab 切换**：无 `currentPath` 时侧栏自动默认激活 **`源目录`** Tab；打开文件后自动切至 `大纲 (TOC)`（无大纲则保留在 `同级文件` / `源目录`） |
| **5. 搜索：未展开深层文件搜不到** | 前端 `<n-tree :pattern>` 只能过滤已展开加载到内存的节点，搜不到未展开子文件夹里的书 | 结合“本地已加载树实时过滤 + 回车/按钮触发 `fileSystemApi.findFiles` 穿透搜未展开目录”两级策略 |

---

## 二、业界主流方案与现有库对比参考

| 方案 / 产品 | 多源目录树实现方式 | 可借鉴之处 |
| :--- | :--- | :--- |
| **VS Code Multi-Root Explorer** | 多个物理根目录并列作为树顶层节点，按需展开 + `Reveal Active File` 高亮当前打开文档 | 顶级节点显示源名称与挂载标签，支持右键/按钮刷新，当前阅读文件自动高亮标识 |
| **Obsidian File Explorer** | 虚拟滚动树 + 文件夹优先自然排序 + 顶部快速文件名过滤 | 对大目录启用虚拟滚动，文件夹排在文件前且按中文/数字自然序排列（`localeCompare(..., { numeric: true })`） |
| **Naive UI `<n-tree>`** | 本项目已内置，原生支持 **`on-load` 异步懒加载**、**`virtual-scroll` 虚拟滚动**、**`pattern` 过滤** 与自定义前缀/后缀图标 | **零额外第三方库依赖**，直接复用现有 Naive UI 生态，包体积增量 `0 KB` |

---

## 三、当前系统可复用的基础设施

1. **`sourcesApi.getAll()`**（[api/index.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/api/index.js)）：一次性返回所有可用物理源与知识库连接器（含 `name`, `path`, `enabled`, `fileCount`）。
2. **`fileSystemApi.browse(path, false)`** & **`fileSystemApi.findFiles(sourceName, glob, maxResults)`**：后端已内置权限校验、忽略目录过滤与文件大小元数据，可直接复用于懒加载展开与深层文件名穿透查找（`FolderPickerModal.js` 与 `SourceFileManagerDrawer.js` 已验证稳定）。
3. **Naive UI `<n-tree>`**：无需引入任何新 npm/CDN 库。

---

## 四、设计模式优化方案（Adapter + Strategy + State Machine）

抽离纯 JS 引擎模块 `Business/ReferenceRAG.Business/wwwroot/app/services/reader/SourceTreeAdapter.js`：

### 1. 适配器模式（`SourceTreeAdapter`）
- `adaptSourcesToTreeRoots(sources)`：
  - 过滤停用源（或标注停用态），按归一化物理路径去重合并相同目录；
  - 将源记录适配为 `<n-tree>` 根节点：`{ key, label, path, sourceRoot, sourceName, isLeaf: false, isDirectory: true, fileCount, isLoaded: false }`。
- `adaptBrowseEntriesToChildren(entries, parentNode)`：
  - 过滤常见无意义隐藏目录（`.git`、`node_modules` 等）；
  - 文件夹优先 + 中文数字自然序排序（`localeCompare('zh-CN', { numeric: true })`）；
  - 为文件节点生成可读大小后缀与类型图标标识。

### 2. 策略模式（`ITreeFilterStrategy`）
- **本地过滤模式**：用户键入关键词时通过 `<n-tree :pattern="treeFilterQuery" :show-irrelevant-nodes="false">` 即时过滤已加载节点。
- **跨未展开目录穿透模式**：点击 `穿透查找`（或已加载树无匹配时一键触发）调用 `fileSystemApi.findFiles(null, '*' + q + '*', 50)` 直接列出匹配的深层文件路径供一键打开。

### 3. 状态机模式（`SourceTreeStateMachine`）
- 状态：`idle` → `loading_roots` → `ready` / `error`；
- **防重入并发锁**：维护 `loadingDirKeys: Set<string>` 与 `loadedChildrenCache: Map<string, Array>`，避免快速双击文件夹重复请求 `browse`；提供「刷新目录树」按钮清空缓存并重建根节点。

---

## 五、防回归门禁与测试方案

1. **单元测试门禁（`tests/reader-source-tree.test.mjs`）**：
   - 验证 `adaptSourcesToTreeRoots` 对相同物理路径的多个连接器/源自动去重且保留源信息；
   - 验证 `adaptBrowseEntriesToChildren` 目录优先 + 自然序排序（如 `第2章` 排在 `第10章` 前）及透传 `sourceRoot`；
   - 验证禁用源默认不混入可浏览根节点。
2. **浏览器 E2E 验收**：
   - 直接访问 `/reader`（无 `?path=` 参数）：左侧自动默认停在 `源目录` Tab 并列出聚合的源根节点（如 `jinyong_smoke`、`jinyong_core`、`full`）。
   - 展开目录懒加载子文件（如 `三联版 -> 白马啸西风.md`），点击文件无需离开 `/reader` 直接在右侧加载正文并自动切换至大纲浏览；输入文件名过滤可精确筛选并点击打开。
