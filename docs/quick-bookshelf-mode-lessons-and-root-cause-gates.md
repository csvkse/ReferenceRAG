---
id: projects/referencerag-managed-mode-and-release
title: "ReferenceRAG 托管模式、根因门禁与双环境发版经验书"
category: projects
tags: [referencerag, bookshelf, mcp, gates, deploy]
keywords: [快速书架, 托管知识库, 根因门禁, SpaRoutes, BookshelfService, BookshelfMcpTools, ManagedBookshelfPathGuard, forceRechunk, overlay发版, 假绿灯]
paths: ["**/Bookshelf*.cs", "**/Bookshelves.js", "**/ManagedBookshelfPathGuard.cs", "**/SpaRoutes.cs", "**/bookshelf-gates.test.mjs"]
workspaceMatch: [ReferenceRAG]
taskTypes: [bugfix, coding, deploy, review]
summary: "ReferenceRAG 快速书架与托管知识库共性根因门禁、REST/MCP 契约、双环境 overlay 发版与假绿灯防范 SOP。"
---

# ReferenceRAG 托管模式、根因门禁与双环境发版经验书

适用于修复托管知识库（快速书架）缺陷、新增契约门禁及安全发布 `dev`/`prod`。零真实凭据、零内网地址、零流水账。

## 一、分析与处理流程

## Checklist

- [ ] **调研核实**：核对入口、源码行号、契约与环境，区分事实/推断/缺失。
- [ ] **根因归并**：归入单一真源、边界/脱敏、路由、向量空间、前端并发/降级、构建卫生或部署差异并绑门禁 ID。
- [ ] **复用优先**：复用 `ICatalogStore`/`IEmbeddingAdapterResolver`/`McpResult.Fail`/`SpaRoutes`/`deploy-official.sh`/`check.mjs`/`node --test`/xUnit。
- [ ] **防假绿灯**：先验 `obj/project.assets.json` 存在再跑测试；先补契约门禁再改实现。
- [ ] **发版与清理**：仅在授权后用不可变镜像切换，销毁临时 Key 与暂存目录并复核 `401/403`。

## 二、经验技巧

| 场景 | 采用做法 | 避免做法 |
| --- | --- | --- |
| `dev` vs `prod` 前端 | `dev` 查宿主挂卷；`prod` 查镜像内 `wwwroot` + `.br`/`.gz` 并重建镜像 | 把 `dev` 挂卷套用至 `prod` |
| CIFS 共享盘探测 | `find -maxdepth 3` + `timeout` 限深只读探测 | 递归 `ls -lhR` 挂起 |
| 远端 MCR 超时 | 本地 `dotnet publish` + 回滚标签 overlay + 不可变摘要切换 | 远端反复拉基础镜像 |
| JSON/MCP 契约 | `PropertyNamingPolicy=null`（PascalCase），MCP `/api/mcp`，`CreateApiKeyRequest` 传 JSON 字符串 | 猜 camelCase/传数组 |
| 范围测试 | 受限 Key 显式传 `SourceScopeMode="custom"` + `AllowedSources` | 留空走默认 `"all"` |
| `dotnet test --no-restore` | 先查 `obj/project.assets.json` 与测试发现数 | 只看 `RC=0` 假绿灯 |
| `pwsh` shim 异常 | 先自检 `exit 0`，失败回退 `python3`/SSH/`tar` | 假定 `pwsh` 可用 |
| 多风格 Vue 模板 | `check-mobile.mjs` 同时扫 `component.template = \``、双引号单行与 `template: \`` | 只扫单种写法 |

## 三、通用脚本

```sh
# 1) CIFS 限深只读探测
timeout "${TIMEOUT_SECONDS:-20}" find "${SHARE_ROOT:?}" -maxdepth "${MAX_DEPTH:-3}" -xdev -printf '%y\n' | sort | uniq -c

# 2) 本地 publish + overlay（保留回滚基底层）
trap 'rm -rf "$BUILD_CTX"' EXIT HUP INT TERM
mkdir -p "$BUILD_CTX" && cp -a "${PUBLISH_DIR:?}"/. "$BUILD_CTX"/
printf 'ARG BASE_IMAGE\nFROM ${BASE_IMAGE}\nCOPY . /app\n' > "$BUILD_CTX/Dockerfile.overlay"
docker build --build-arg "BASE_IMAGE=${BASE_IMAGE:?}" -f "$BUILD_CTX/Dockerfile.overlay" -t "${NEW_TAG:?}" "$BUILD_CTX"

# 3) 原子切换: sh scripts/deploy-official.sh "<CONTAINER>" "<PORT>" cpu "<sha256:ID>" "<LOCK>" "<OP>" ...
# 4) 探活与临时 Key 销毁复核（禁回显凭据）
curl -sf --noproxy '*' "${API_BASE_URL:?}/api/system/health"
curl -sf --noproxy '*' -H "Authorization: Bearer ${API_KEY:?}" -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}' "${API_BASE_URL}/api/mcp" >/dev/null
# DELETE /api/apikeys/${TEMP_KEY_ID} 后复查返回 401/403

# 5) 仓内卫生与前端门禁
find . \( -path ./.git -o -path ./packages -o -path '*/bin' -o -path '*/obj' -o -path '*/node_modules' \) -prune -o \
  -type f \( -iname 'nul' -o -iname 'con.*' -o -iname 'prn.*' -o -iname 'aux.*' \) -print
node Business/ReferenceRAG.Business/wwwroot/check.mjs && node scripts/check-mobile.mjs && node scripts/check-frontend-api-parity.mjs
node --import ./Business/ReferenceRAG.Business/wwwroot/tests/importmap-loader.mjs --test Business/ReferenceRAG.Business/wwwroot/tests/bookshelf-gates.test.mjs
```

## 四、典型问题与解法（按共性根因归并）

| 门禁 ID | 共性根因 | 根治解法 | 载体 |
| --- | --- | --- | --- |
| `G-MCP-ENVELOPE-01` | 失败信封无单一构造点 | 全收口 `McpResult.Fail(..., McpErrorCodes.*)`，冲突补 `errorCode=conflict`，拦截手写序列化与裸 JSON | `BookshelfRootCauseGatesTests.cs` |
| `G-SEC-REDACT-02` | 脱敏与写边界漏入口 | `RedactEmbeddingSpec` + `PUT` 留旧钥；全写入口调 `TryBlockManagedBookshelfMutation`；连接器锁 `IsManaged` 且对账跳过 | `BookshelfRootCauseGatesTests.cs` |
| `G-ROUTE-SSOT-03` | 路由清单双端漂移 | `SpaRoutes.PageRoutes`/`WhitelistedPageRoutes` 单一真源，禁消费方硬编码 | `BookshelfRootCauseGatesTests.cs` |
| `G-EMB-PERKB-04` | 向量空间错配/重切跳过 | 优先 `IEmbeddingAdapterResolver.CreateForSpecAsync`（按 KB 解析）；`Rechunk` 传 `forceRechunk: true` | `BookshelfRootCauseGatesTests.cs` |
| `G-HYGIENE-PKG-05` | 包源断裂与跨平台垃圾 | `nuget.config` 指向非空 `./packages`，全仓禁 `nul`/设备名垃圾 | `BookshelfRootCauseGatesTests.cs` |
| `G-FE-QUEUE-01` | 批处理冲突并发竞态 | `waitForConflictDecision` Promise 顺序挂起裁决，支持跳过置 `skipped` | `bookshelf-gates.test.mjs` |
| `G-FE-FLAG-02` | 降级开关漏按钮 | 全写按钮绑 `!featureEnabled`，按 `template: \`` + 完整 `@click` 双向断言 | `bookshelf-gates.test.mjs` |
| `G-FE-API-PARITY-03` | 前后端路由分叉 | `bookshelvesApi` 与 `BookshelvesController` 归一化双向对齐 | `bookshelf-gates.test.mjs` |
| `G-M5`（既有修复） | 模板漏扫与裸 `100vh` | `check-mobile.mjs` 支持 `template: \``，补 `max-width: 95vw;`，`Reader.js` 改 `100dvh` | `scripts/check-mobile.mjs` |

## 五、复用与业界方案对比

| 维度 | 当前选用（零新增依赖） | 业界替代 | 引入阈值 |
| --- | --- | --- | --- |
| 架构门禁 | xUnit 源码契约 + `node --test` + `check.mjs`/`check-mobile.mjs` | NetArchTest / Roslyn Analyzer | 跨层违规难表达、正则连误报 2 次或规则 >20 条 |
| DB 夹具 | 独立临时目录 SQLite | Testcontainers | 需验证容器卷/网络/外部向量服务协议 |
| 镜像发布 | 本地 publish + overlay + `deploy-official.sh` | BuildKit multi-stage + Registry cache | 远端拉取稳定且缓存命中更优 |
| Pre-commit | `.githooks/pre-commit`（`pwsh` 自检，异常回退 `python3`） | gitleaks / trufflehog | 多人协作需全量历史熵扫描 |
