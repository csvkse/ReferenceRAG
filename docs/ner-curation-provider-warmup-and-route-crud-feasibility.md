# 词法与 NER 治理中心「Provider 懒加载预热 + 渠道路由绑定完整 CRUD」调研与设计方案

> **背景**：在 `/ner-curation`（「词法与 NER 统一治理中心」）页面中：
> 1. `ONNX 中文 BERT/GLiNER 模型 (onnx)` 与 `级联混合 (cascade)` 卡片显示红色 `Uninitialized` 状态；
> 2. 「配置渠道路由绑定」表格仅有 `保存路由`（新增/按 ID 覆盖）和列表展示，缺少行内**编辑回填、启用/停用切换、删除路由**的完整 CRUD 闭环。

---

## 一、头脑风暴：问题本质、可行性与潜在欠缺

| 议题 | 现状与原因剖析 | 潜在风险 / 欠缺 | 优化解法 |
| :--- | :--- | :--- | :--- |
| **1. `onnx` 与 `cascade` 显示 `Uninitialized`** | `OnnxNerProvider.State` 在模型文件存在但 `InferenceSession == null` 时返回 `Uninitialized`（懒加载省启动内存）；`CascadeHybridProvider` 直接透传主模型 `_primary`（即 `onnx`）的状态 | 1) 用户误以为“模型坏了/报错”，不敢选用；<br>2) 在 `NerCuration.js` 尚未提供不运行测试就主动预热的入口；<br>3) 若启动后首次图谱构图才触发懒加载，首篇文档可能承受 1~2s 冷启动尖刺 | 1) 前端对 `Uninitialized` 态用**友好语义徽章**（如 `待预热 (懒加载)` 而非报错红框）并提供一键 **`预热加载`** 按钮；<br>2) 后端新增 `POST /api/ner-curation/providers/{providerId}/warmup` 显式初始化 `InferenceSession` |
| **2. 渠道路由绑定缺少完整 CRUD** | `NerCurationController` 仅有 `GET /providers` 与 `POST /providers`（Upsert）；`ICurationStore` 缺少 `DeleteChannelProviderAsync(id)`；前端表格无操作列 | 1) 无法删除错误的 KB 专属绑定；<br>2) 编辑已有绑定时若未携带原 `id`，会因 `cp_{channel}_{kbId}` 规则新建一条记录而非原地修改；<br>3) 删除最后一个绑定时需确保路由解析安全兜底 | 1) 存储层与控制器补齐 `DELETE /api/ner-curation/providers/{id}`；<br>2) 前端 `cpForm` 维护 `id` 实现真正的“新增 / 编辑态”切换与取消；<br>3) `NerProviderFactory.ResolveForChannelAsync` 在无绑定时安全兜底 `jieba` |

---

## 二、业界主流方案与现有库对比参考

| 方案 / 框架 | 模型生命周期与路由配置设计 | 可借鉴之处 |
| :--- | :--- | :--- |
| **Triton Inference Server / vLLM / Ollama** | 区分 **Model Lifecycle State Machine**（`UNAVAILABLE` → `UNLOADED/LAZY` → `LOADING` → `READY`）并提供显式 `/load`（Warmup）与 `/unload` 控制面接口 | 将「文件缺失 (`Unavailable`)」与「懒加载未预热 (`Uninitialized`)」用不同视觉语义区分，并提供按需 Warmup 接口 |
| **Kong / Envoy / LiteLLM Gateway** | Route Binding 面板支持完整 CRUD + 行内 `Enabled` Toggle + Priority/Scope（`KB` 覆盖 `Global (*)`）+ 一键重置表单 | 上方表单区分「新增绑定」与「正在编辑：xxx（取消编辑）」，表格支持行内 `开关`、`编辑`、`删除` |

---

## 三、当前系统可复用的基础设施

1. **`INerProvider` & `NerProviderFactory`**（[NerProviders.cs](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Ner/NerProviders.cs)）：
   - `OnnxNerProvider` 内部已有线程安全的 `SemaphoreSlim` 会话懒加载锁（首次 `ExtractAsync` 即完成 `InferenceSession` + `vocab` 加载）。
   - `ResolveForChannelAsync` 在 `bindings` 为空或未启用时自动回退 `Resolve(null)` → `jieba`，删除绑定零崩溃风险。
2. **`SqliteCurationStore`**（[SqliteCurationStore.cs](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Curation/SqliteCurationStore.cs)）：
   - 已有 `ner_channel_provider_bindings` 表与 `_gate` 并发锁，只需增加 `DeleteChannelProviderAsync(string id, CancellationToken ct)` 即可。
3. **前端 Naive UI 组件库**：复用 `NButton`、`NSwitch`、`NPopconfirm`、`NTag`、`NTooltip` 即可完成全套 CRUD 与 Warmup 交互，零新增依赖。

---

## 四、设计模式优化方案（State Machine + Adapter + Strategy）

### 1. 状态机模式（Provider Lifecycle State Machine）
- 在前端 `NerCuration.js` 中对 `NerProviderLifecycleState` 做语义化状态映射：
  - `Ready` → 绿色 `Ready (已就绪)`
  - `Uninitialized` → 蓝色/青色 `待预热 (懒加载)` + 展示 **`预热加载`** 按钮（点击进入 `loading` 态，调用 `POST /api/ner-curation/providers/{id}/warmup` 后自动刷新列表，使 `onnx` 与 `cascade` 同步转为 `Ready`）
  - `Unavailable` → 橙色 `不可用 (缺模型/未配置)` + 引导提示
- 后端 `INerProvider` 增加默认接口方法 `Task<bool> WarmUpAsync(CancellationToken ct = default)`：`OnnxNerProvider` 直接预加载 `InferenceSession` 与词表；`CascadeHybridProvider` 转发预热 `_primary`。

### 2. 适配器 + 策略模式（Route Binding CRUD Form Adapter）
- **表单状态适配器**：`cpForm` 增加 `id: null` 字段：
  - **新增模式（`cpForm.id === null`）**：按钮显示 `新增路由`，提交按 `(channel, kbId)` 生成唯一 `id`；
  - **编辑模式（`cpForm.id !== null`）**：点击表格某行「编辑」后回填 `id / channel / kbId / providerId / fallbackProviderId / isEnabled`，按钮显示 `更新路由` 并附带 `取消编辑` 按钮；
  - **行内开关（`NSwitch`）**：直接在表格行内切换 `isEnabled` 并立即调用 `upsertChannelProvider` 保存；
  - **安全删除（`NPopconfirm`）与全局默认路由保护**：
  - **知识库专属绑定（`kbId != null`）**：允许完整增/删/改/启停；点击「删除」→ 确认 → 调用 `DELETE /api/ner-curation/providers/{id}` → 失效 `_ruleCache` 并刷新表格。
  - **全局默认绑定（`kbId == null`，即 `全局 (*)`）**：允许编辑（修改主后端/熔断降级）与启停，**禁止删除**（按钮置灰或后端返回 400 拒绝），确保每个渠道始终有明确的默认兜底路由可见、可管理。
- **唯一作用域 `(channel, kbId ?? "*")` 防重拦截**：
  - **新增态（`req.Id == null`）**：若库中已存在同 `(channel, kbId)` 绑定 → 后端返回 `409 Conflict` 并提示「该渠道与知识库组合的路由已存在，请点击列表中的「编辑」修改」，防止误覆盖。
  - **编辑态（`req.Id != null`）**：编辑自身作用域正常更新；若修改为另一条已存在记录的 `(channel, kbId)`（`existing.Id != req.Id`）→ 返回 `409 Conflict` 拦截，杜绝产生重复路由行。

---

## 五、防回归门禁与测试方案

1. **后端单元测试（`tests/ReferenceRAG.Tests/NerCurationTests.cs`）**：
   - 测试 `SqliteCurationStore.UpsertChannelProviderAsync` + `DeleteChannelProviderAsync` 增删改查闭环；
   - 测试唯一性防重拦截（同 `(channel, kbId)` 重复新增或跨记录改名触发冲突拒绝）；
   - 测试全局默认路由删除保护（`kbId == null` 不可删除，KB 专属路由可正常删除且 `ResolveForChannelAsync` 安全回退到全局/Jieba）。
2. **前端 AST 校验 + 浏览器 E2E 验收**：
   - `node check.mjs` 验证模板符号绑定；
   - 访问 `/ner-curation`：验证 `onnx` / `cascade` 显示 `待预热 (懒加载)` 与 `预热加载` 按钮；验证「配置渠道路由绑定」新增一条 KB 专属绑定 → 行内切换启用开关 → 点击「编辑」回填修改降级后端 → 点击「删除」移除并刷新列表。
