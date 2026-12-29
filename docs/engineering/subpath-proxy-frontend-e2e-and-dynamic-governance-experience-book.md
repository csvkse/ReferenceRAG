# ReferenceRAG 子路径反代、前端工作台真机验收与动态治理指导经验书

> 本文档沉淀自 ReferenceRAG（.NET 10 + 零构建原生 ESM Vue 3 / Naive UI，经由 LWT 子路径反代 `/plugins/reference-rag/` 部署于 `pfd71`）全栈演进与全站 13 页真机浏览器验收实战。严格按「分析与处理流程、经验技巧、通用脚本、典型问题与解法」四段式组织，按共性根因归并并配套静态/动态双层门禁。

---

## 一、分析与处理流程

在“插件微服务 + 宿主子路径反代 + 零构建 ESM 前端”架构下，排查与交付遵循四阶段闭环，禁止跳过定位直接打单点补丁：

```mermaid
flowchart LR
    A["1. 契约与静态门禁前置\nverify-subpath-and-frontend-gates.mjs"] --> B["2. 远端构建与健康态确认\nlwt-rb -> _control/stop&start -> HEALTHY"]
    B --> C["3. 真机浏览器全站 E2E\naccept-frontend-workbench-browser.mjs"]
    C --> D{"pageErrors / consoleErrors\n/ overflow == 0?"}
    D -- "否" --> E["4. 按共性根因归并修复\n+ 固化新门禁规则"]
    E --> A
    D -- "是" --> F["交付验收通过"]
```

1. **静态门禁前置（秒级）**：提交或构建前运行 `node scripts/verify-subpath-and-frontend-gates.mjs`，在本地即拦截根绝对路径硬编码、Router 缺 `base`、固定像素宽度抽屉等共性回归。
2. **远端优先构建与监督状态机确认**：通过 `lwt-rb` 在远端节点构建；若因运行中二进制触发 `ETXTBSY` 导致监督状态机进入 `RECOVERING`，通过 `_control/stop` → `_control/start` 显式恢复 `HEALTHY` 后再执行验收。
3. **真机浏览器全站 E2E（Node 22 原生 CDP）**：以真实宿主鉴权（JWT + Cookie/Header）访问子路径反代入口，覆盖桌面端（1440×900）与移动端（375×812），采集全量 `Runtime.exceptionThrown`、`Runtime.consoleAPICalled(error)`、`scrollWidth > innerWidth` 及关键交互回执。
4. **共性根因归并（禁止单点补丁）**：每定位一个前端/反代故障，立即全仓扫描同类模式（如发现 `env.js` 硬编码 `/api` 后，同步扫出 `index-events.js`、`auth.js`、`platform.js`、`ApiHelp.js`），一次性根治并写入静态门禁。

---

## 二、经验技巧

1. **子路径反代下的单一真相源（Single Source of Truth）**：
   - 在 [env.js](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/config/env.js) 中统一从 `window.location.pathname` 提取 `APP_BASE_PATH`（匹配 `/^(\/plugins\/[^/]+)/`，独立部署时回退为 `''`），派生 `API_URL`、`HUB_URLS` 与 Router `base`。
   - **铁律**：业务模块、Store、Transport、Swagger 加载器一律消费 `env.js` 导出常量，严禁拼接裸 `/api/`、`/hubs/`、`/swagger/`。
2. **零构建原生 ESM 的 `importmap` 前缀映射**：
   - 浏览器原生 ESM 不经过打包器重写路径。在 `index.html` 中将入口脚本/样式改为 `./...`，并在 `importmap` 中声明 `"/app/": "./app/"`、`"/core/": "./core/"`、`"/shared/": "./shared/"`、`"/vendor/": "./vendor/"`，即可在不改动数百处内部绝对 import 的前提下完整兼容任意子路径反代。
3. **响应式抽屉与零抖动异步槽位**：
   - Naive UI `n-drawer` 在移动端（375px）下使用固定数值宽度（如 `width="600"`）必然溢出视口；统一使用 `width="min(600px, 100vw)"`。
   - 工作台高频切换/检索请求统一收口到 `workbenchApi.js`，按业务槽位维护 `AbortController`，新请求自动取消同槽位在途请求，消除响应乱序与 UI 抖动。
4. **“先 0-Token 预筛 + 动态字典，后 AI 精炼”的分层分析范式**：
   - 对长文档与多项目代码库，优先用 SQLite 顺序切片 + 动态规则快照（`IDynamicRuleRegistry` 双缓冲只读快照）完成 0-Token 普查与项目树扫描，再将命中范围送入 `ScopedAiAnalysisWorkflow`（Map-Reduce），兼顾精度与 Token 成本。

---

## 三、通用脚本

### 1. 静态门禁脚本（开发/CI 前置，零外部依赖）
- **路径**：[scripts/verify-subpath-and-frontend-gates.mjs](file:///data/lwt/works/csharp/web/ReferenceRAG/scripts/verify-subpath-and-frontend-gates.mjs)
- **执行**：
  ```bash
  node scripts/verify-subpath-and-frontend-gates.mjs
  ```
- **覆盖门禁**：
  - `GATE-SUBPATH-INDEX-HTML`：校验 `index.html` 无裸根绝对静态资源引用，且 `importmap` 包含 `/app/`、`/core/`、`/shared/`、`/vendor/` 映射。
  - `GATE-SUBPATH-API-HUB-SWAGGER`：全量扫描 `wwwroot/app/` 与 `wwwroot/core/`，拦截硬编码 `/api/`、`/hubs/`、`/swagger/` 的网络请求调用。
  - `GATE-ROUTER-SUBPATH-BASE`：校验 `router/index.js` 的 `createWebHistory(...)` 必须传入 `APP_BASE_PATH`。
  - `GATE-DRAWER-RESPONSIVE-WIDTH`：扫描 `wwwroot/app/components/*Drawer.js`，拦截未包裹 `min(..., 100vw)` 的固定像素宽度。

### 2. 全站真机浏览器 E2E 验收脚本（零第三方依赖，Node 22 原生 WebSocket CDP）
- **路径**：[scripts/accept-frontend-workbench-browser.mjs](file:///data/lwt/works/csharp/web/ReferenceRAG/scripts/accept-frontend-workbench-browser.mjs)
- **执行**：
  ```bash
  set -a && source /data/lwt/works/csharp/web/WebToolForLinux/env/.env.prodfordev.71 && set +a
  node scripts/accept-frontend-workbench-browser.mjs
  ```
- **验收范围**：自动登录 LWT、巡检全站 13 个主页面 + 4 大工作台抽屉（含规则中心沙箱试跑真实交互）+ 1440px/375px 双视口溢出 + 全量 `pageErrors`/`consoleErrors` 捕获。

### 3. 通用多维 0-Token 文档分析脚本
- **路径**：[scripts/analyze-document-dimensions.mjs](file:///data/lwt/works/csharp/web/ReferenceRAG/scripts/analyze-document-dimensions.mjs)
- **用途**：固化实体普查、时间线分布、领域画像与伏笔追踪的命令行自动化调用。

---

## 四、典型问题与解法（按共性根因合并）

### 根因一：子路径反代下的根绝对路径硬编码（静态资源 / Router / API / SignalR / Swagger）

| 表现现象 | 涉及文件 | 统一根治解法 | 配套门禁 |
| :--- | :--- | :--- | :--- |
| 静态资源 404、ESM 加载失败 | `wwwroot/index.html` | 改为 `./...` 相对路径 + `importmap` 目录前缀映射 | `GATE-SUBPATH-INDEX-HTML` |
| 子路径访问白屏（`router-view` 渲染 `<!---->`） | `wwwroot/app/router/index.js` | `createWebHistory(APP_BASE_PATH ? `${APP_BASE_PATH}/` : '/')` | `GATE-ROUTER-SUBPATH-BASE` |
| `/api/auth/check`、`select-folder` 错打宿主；SignalR `negotiate` 报 `405`；Swagger 报 `404` | `env.js`、`index-events.js`、`stores/index.js`、`stores/auth.js`、`core/platform.js`、`ApiHelp.js` | 全部收口至 `env.js` 的 `APP_BASE_PATH` / `API_URL` / `HUB_URLS` | `GATE-SUBPATH-API-HUB-SWAGGER` |

### 根因二：固定像素宽度导致移动端视口横向溢出
- **表现**：375px 移动端打开工作台抽屉时宽度超出视口（`560px ~ 620px > 375px`）。
- **根治**：所有 `*Drawer.js` 统一使用 `width="min(<N>px, 100vw)"`，并纳入 `GATE-DRAWER-RESPONSIVE-WIDTH` 静态门禁 + 375px 真机 E2E 回归。

### 根因三：远端构建覆盖运行中二进制触发 `ETXTBSY` 与监督状态机 `RECOVERING`
- **表现**：`lwt-rb` 编译 `0 Error(s)`，但 `cp` 覆盖运行中可执行文件返回 `Text file busy`，插件监督器进入 `RECOVERING` 状态导致代理返回 503/未就绪。
- **根治**：构建后显式执行 `POST /plugins/reference-rag/_control/stop` → `POST /plugins/reference-rag/_control/start`，确认 FSM 进入 `HEALTHY` 后再执行验收。

---

## 五、现有基础设施复用评估与业界主流方案对比

| 维度 | 业界主流方案 | 现有基础设施与本方案选型 | 选型依据 |
| :--- | :--- | :--- | :--- |
| **子路径部署** | Vite `base: './'` / Webpack `publicPath` 构建期重写 | 零构建原生 ESM + `importmap` 前缀映射 + `env.js` 运行期 `APP_BASE_PATH` | 保持零打包工具链，构建耗时 0s，同时兼容独立部署与任意 `/plugins/<id>` 反代 |
| **静态规则门禁** | ESLint Custom Rules / Biome / Stylelint | 零依赖 Node 脚本（复用 LWT `frontend-gate.cjs` / `verify-fast.mjs` 思路） | 无需维护 `node_modules` 与插件版本冲突，CI/容器内毫秒级执行 |
| **真机浏览器 E2E** | Playwright / Cypress / Puppeteer | Node 22 原生 `WebSocket` 直连现有 Chrome CDP（`127.0.0.1:18093`） | 零依赖安装，直接复用宿主已拉起的调试浏览器，30~40s 完成 13 页 + 4 抽屉全站巡检 |
