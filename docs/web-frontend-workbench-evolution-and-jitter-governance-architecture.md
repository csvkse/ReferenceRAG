# ReferenceRAG Web 前端多维工作台演进与防抖治理架构方案

- **日期**：2026-12-29
- **状态**：Approved & Implementing（设计并直接落地验收）
- **前置基线**：
  - `docs/user-entrypoints/capabilities-and-usage-guide.md`（后端 10 大功能域全景）
  - 现有前端栈：纯原生 ESM（Vue 3 + Naive UI，零打包工具，无需 Webpack/Vite）

---

## 1. 前端现状审计与核心缺口

后端已完成 10 大功能域上线，目前前端 `Chat.js` 已挂载「范围分析」「定时任务」「规则中心」三个抽屉，但仍存在 **3 处明显体验与架构缺口**：

| 缺口 | 现状 | 根治方向 |
| :--- | :--- | :--- |
| **1. 缺少统一前端 API 适配器** | 各抽屉各自拼接 `fetch` 并手写 PascalCase/camelCase 兼容 | 抽离 `app/services/workbenchApi.js` 统一适配器（内置 `AbortController` 请求取消、响应归一化与错误收敛） |
| **2. 新后端能力缺少可视化探索入口** | 元信息树多项目识别、20 预设零 Token 普查、小说文笔/合同画像、代码调用链、伏笔检测均仅支持 API/CLI | 新增 `ExplorerWorkbenchDrawer.js` 三合一多维探索工作台（项目树 / 0-Token 普查与画像 / 调用链与伏笔） |
| **3. 规则中心命名空间未同步最新 10 大类** | `RulesCenterDrawer.js` 下拉框仅列了前 5 个命名空间 | 同步补全 `project.markers`、`prompt.templates`、`security.redaction`、`ingest.extensions`、`classifier.profile` 全部 10 大命名空间 |

---

## 2. 核心设计模式与 Mermaid 架构图

```mermaid
flowchart TD
    Chat["Chat.js 顶栏工作台入口"]
    D1["ScopedAnalysisDrawer (范围AI分析)"]
    D2["ExplorerWorkbenchDrawer (多维探索: 项目树/普查/画像/调用链)"]
    D3["SchedulesDrawer (定时任务)"]
    D4["RulesCenterDrawer (10大命名空间规则中心)"]
    API["workbenchApi.js (统一适配器: AbortController + 字段归一化)"]
    BE["ReferenceRAG REST APIs"]

    Chat --> D1 & D2 & D3 & D4
    D2 & D4 --> API --> BE
```

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Loading: 用户发起查询 (签发新 AbortController)
    Loading --> Loading: 快速连续点击 (自动 abort 上一次在途请求防竞态)
    Loading --> Ready: 200 OK (归一化渲染)
    Loading --> Error: 异常/超时 (保留旧视图 + 轻提示)
    Ready --> Idle: 切换 Tab / 关闭抽屉
```

---

## 3. 抖动治理与交叉影响隔离

- **防请求竞态与重复点击抖动**：`workbenchApi.js` 按 `slotKey` 自动中止未完成的前序请求（`AbortController`），避免用户快速切换预设/知识库时旧响应覆盖新结果。
- **零构建兼容与零侵入**：全部采用纯原生 ESM（`import { defineComponent } from 'vue'`）+ 已有 Naive UI 组件，不引入任何第三方 npm 依赖，不修改现有路由与其他视图文件。
