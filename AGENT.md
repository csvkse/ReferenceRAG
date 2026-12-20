# ReferenceRAG Agent 指南

本文档供各类 AI Agent（如 Claude, Antigravity, Copilot 等）快速理解本项目的核心目录结构、代码位置以及常见任务执行规范。

---

## 1. 前端代码位置 (Frontend Path)

> [!IMPORTANT]
> 本项目的前端代码**并非**存放在根目录常见的 `frontend/`、`web/` 或 `ui/` 目录下，而是作为嵌入静态资源存放在业务库项目下：
> 
> - **相对路径**：`Business/ReferenceRAG.Business/wwwroot`
> - **绝对路径**：`E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot`

### 前端技术栈与架构
- **技术栈**：原生 ES Modules (ESM) + Vue 3 + Naive UI。
- **免构建设计**：无需 Webpack/Vite 繁重编译打包，现代浏览器通过 `index.html` 中的 `<script type="importmap">` 直接解析原生 ESM 模块，依赖全部放置于 `vendor/` 目录下。
- **与后端的集成**：
  - `Business/ReferenceRAG.Business/ReferenceRAG.Business.csproj` 将 `wwwroot/**/*` 打包为嵌入式资源（`EmbeddedResource`）。
  - `Host/ReferenceRAG.WebHost/ReferenceRAG.WebHost.csproj` 在构建和发布阶段将其自动链接并拷贝到宿主程序的 `wwwroot` 输出目录下，由 ASP.NET Core 静态文件中间件提供宿主服务。

---

## 2. 前端目录结构详解

前端源码位于 `Business/ReferenceRAG.Business/wwwroot/`，内部组织如下：

```
Business/ReferenceRAG.Business/wwwroot/
├── index.html               # 前端入口 HTML 与 importmap 依赖映射配置
├── app.js                   # 前端挂载与启动入口
├── check.mjs                # AST 符号绑定、模板检查与导出作用域验证门禁脚本
├── package.json             # 前端测试与检查脚本定义
├── app/                     # 核心应用代码
│   ├── App.js               # 根组件
│   ├── api/                 # 统一 API 客户端与请求封装 (index.js 等)
│   ├── components/          # 业务复用组件 (FolderPicker, SourceFileViewer, VectorMaintenance 等)
│   ├── config/              # 环境配置 (env.js)
│   ├── layouts/             # 页面布局组件 (MainLayout.js)
│   ├── router/              # 前端路由定义 (index.js)
│   ├── stores/              # 全局状态管理 (auth.js, index.js)
│   └── views/               # 页面视图
│       ├── Dashboard.js     # 仪表盘
│       ├── Chat.js          # AI 对话界面
│       ├── Search.js        # 检索测试
│       ├── Sources.js       # 知识源配置与管理
│       ├── Models.js        # 模型生命周期与管理
│       ├── Graph.js         # 知识图谱视图
│       ├── BM25Index.js     # BM25 索引管理
│       ├── Performance.js   # 性能监控与耗时追踪
│       ├── ApiKeys.js       # API Key 授权管理
│       ├── ApiHelp.js       # API 帮助文档
│       ├── Settings.js      # 系统设置
│       ├── System.js        # 系统状态
│       ├── Logs.js          # 系统日志
│       └── Login.js         # 登录界面
├── core/                    # 核心客户端逻辑与工具库
├── shared/                  # 共享组件与工具方法
├── styles/                  # 样式文件 (CSS)
├── tests/                   # 前端自动化单元测试套件 (*.test.mjs)
└── vendor/                  # 本地托管的第三方依赖库 (Vue, Naive UI, Axios, Marked, 字体图标等)
```

---

## 3. 前端常用命令与门禁校验

在修改前端代码后，必须在根目录或前端目录下运行以下门禁以确保质量：

### 1) 语法与模板符号静态检查 (AST 检查)
```bash
# 在项目根目录下运行：
node Business/ReferenceRAG.Business/wwwroot/check.mjs

# 或进入前端目录运行：
cd Business/ReferenceRAG.Business/wwwroot
npm run check
```

### 2) 前端自动化单元测试
```bash
# 在项目根目录下运行：
node --test Business/ReferenceRAG.Business/wwwroot/tests/*.test.mjs

# 或进入前端目录运行：
cd Business/ReferenceRAG.Business/wwwroot
npm test
```

---

## 4. 后端及项目整体结构速览

- **解决方案**：`ReferenceRAG.slnx`（.NET 10.0）
- **Host 层**：
  - `Host/ReferenceRAG.ApiHost`：共享 ASP.NET Core 类库，包含 API、MCP 及 HTTP／IPC 适配。
  - `Host/ReferenceRAG.WebHost`：Web 可执行宿主，提供 HTTP/REST API、MCP、SignalR 和静态文件，也是 Docker 的启动入口。
  - `Host/ReferenceRAG.DesktopHost`：Windows 桌面可执行宿主，通过 InfiniFrame、`app://` 和进程内 IPC 提供桌面界面。
- **业务层**：
  - `Business/ReferenceRAG.Business`：检索调度、索引管道、分块逻辑、图谱关联、聊天工作流，以及前端静态资源（`wwwroot/`）。
- **基础设施层**：
  - `Infrastructure/ReferenceRAG.Infrastructure`：SQLite 存储、向量引擎、BM25 检索、ONNX/GGUF (LLamaSharp) 双引擎推理、显存生命周期调度。
- **测试工程**：
  - `tests/`：包含全链路架构门禁、检索质量测试及性能压测用例。

---

## 5. 凭据安全红线与脱敏规范 (Security & Credential Governance)

在后续所有任务、功能开发、排障文档编写以及测试用例编写中，必须严格遵守以下凭据安全红线：

### 1) 文档规范 (docs/ 目录严禁真实凭据)
- **严禁真实密钥与密码**：编写技术方案、排障复盘（Lessons Learned）、API 调研或 curl 示例时，**绝对禁止**将真实的 OpenAI Key、平台管理员密码（如 `WEB_ADMIN_PASSWORD`）、隧道 ID、EasyTier 组网密钥 (`network_secret`) 或公网对端域名写入文档。
- **强制使用标准占位符**：
  - **Tunnel ID**：统一使用符合格式校验的虚拟占位符 `tunnel_0123456789abcdef0123456789abcdef`。
  - **API Key / Token**：使用 `sk-proj-test-secret-key-1234567890`、`sk-test-super-secret-12345` 或 `lwt_live_8f3a9e...`。
  - **管理员/系统密码**：使用 `your_secure_password_here` 或 `<ADMIN_PASSWORD>`。
  - **EasyTier 组网配置**：使用 `network_name = "demo_net"`, `network_secret = "demo_secret_token"`, `peers = ["wss://easytier-peer.example.com"]`。
  - **网络地址**：使用 RFC 5737 示例域名 `example.com` 或回环地址 `127.0.0.1`。

### 2) 测试用例规范 (tests/ 与 plugins/**/tests)
- **单元与集成测试夹具**：默认使用纯内存/本地 Mock 凭据（例如：`mockPrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nMOCK_KEY_DATA\n-----END OPENSSH PRIVATE KEY-----"`）。
- **动态密码防泄露**：端到端集成测试若需生成真实密码，必须动态随机生成（例如 `[guid]::NewGuid().ToString('N')`），并在测试日志持久化时显式执行脱敏过滤（例如 `.Replace($password, '[REDACTED]')`）。

### 3) 真实密钥与环境连接加载规范 (/env/.envdev)
- **唯一合法来源**：若本地联调、端到端冒烟测试或远程诊断确需使用真实密钥与宿主连接信息，必须且只能从项目根目录的 `/env/.envdev` 文件（或读取系统当前环境变量）中动态提取。
- **Git 隔离防护**：`/env/.envdev` 已被根目录 `.gitignore` 全局严格忽略（`env/`, `.envdev`, `*.envdev`, `docs_secret/`），绝对禁止将其提交到版本库中。
- **环境回退机制**：测试脚本在未检测到 `/env/.envdev` 中的特定凭据时，应设计优雅降级或跳过远程鉴权逻辑，绝不允许通过在代码中硬编码真实密钥来“临时跑通”测试。

---

## 6. 版本发布与构建版本同步规范 (Version Release & Tagging Governance)

> [!IMPORTANT]
> 本项目已全面启用 **MSBuild Git 动态版本注入**（位于根目录 `Directory.Build.props` 的 `PopulateVersionFromGit` Target）。
> **严禁在任何 `.csproj`、代码或配置文件中硬编码静态版本号！**

### 1) 动态版本工作机制
- **动态衍生**：`dotnet build`、`dotnet publish` 及 `build-desktop.bat` 在编译时自动通过 `git describe --tags --always --match "v*"` 动态获取当前标签与提交步长。
- **PE 与二进制属性**：`AssemblyVersion` 与 `FileVersion` 自动匹配为 `Major.Minor.Patch.CommitsAhead`（例如 `1.0.51.64`）；若直接基于 Tag 编译则为 `1.0.52.0`。
- **语义化版本**：`Version` 与 `InformationalVersion` 自动携带完整 Commit 哈希与预发布标记。
- **API 联动**：后端 [SystemController.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/SystemController.cs#L188) 通过程序集反射动态返回最新版本，诊断中心与前端自动显示真实版本号，彻底解决桌面端软件版本停留在 `v1.0.0` 的问题。

### 2) 多元化发版支持 (手动 Git 与脚本双轨制)
- **模式 A：原生手动 Git 发版（完全自由支持）**：
  开发者可直接在终端使用原生 Git 命令或在 GitHub Releases 网页端打标签：
  ```bash
  git tag v1.0.52
  git push origin v1.0.52
  ```
  打标后，本地构建或打包产物将自动被标记为 `1.0.52`。

- **模式 B：AI 状态机辅助发版（推荐自动化操作）**：
  若由 AI Agent 协助发版，建议调用 [scripts/release.ps1](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/scripts/release.ps1) 自动完成纯净度校验与防呆检查：
  ```powershell
  pwsh scripts/release.ps1 -Version 1.0.52 -Message "Release v1.0.52: ..." -Push
  ```

推送版本标签会触发桌面构建和 GHCR 镜像发布。Docker 作业成功推送后，会在任务摘要列出各变体的 `镜像仓库@sha256:…`。生产容器切换由 `scripts/deploy-linux.ps1 -Mode Official` 单独执行，开始前核对生产目标、镜像引用、硬件档位和数据挂载。

### 3) 本地桌面端打包规范与自动标签同步
```powershell
# 本地打包桌面软件 (自动感应远程已推送标签并继承为软件版本):
.\build-desktop.bat
```
- **智能标签同步器**：打包前自动调用 [support/tools/scripts/sync-git-tags.ps1](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/support/tools/scripts/sync-git-tags.ps1)，采用 **5 分钟 TTL 缓存代理** 与 **2 秒严格超时熔断**：
  - 缓存期内 0 毫秒跳过，不影响打包速度；
  - 自动增量抓取 GitHub 网页端或其他成员新推送的标签；
  - 离线或弱网环境下自动静默降级为本地已有标签构建，绝不中断打包。
  - 支持参数：`.\build-desktop.bat --sync-tags`（强制同步）或 `--no-sync-tags`（纯离线跳过）。

### 4) Git 客户端门禁与守门员钩子
项目统一使用 `.githooks` 进行版本化管理。新工作区或 Agent 协助配置环境时，执行：
```powershell
pwsh scripts/install-hooks.ps1
```
- **`pre-commit`**：自动运行 [scripts/security-scan.ps1](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/scripts/security-scan.ps1) 进行安全凭据与敏感信息扫描。
- **`pre-push`**：作为防呆守门员，拦截不合规的标签推送（非 `v*` 格式）、提醒未提交代码，并确认 MSBuild 动态版本注入状态。

---

## 7. Git 工作树开发与管理规范 (Git Worktree Governance)

为支持多任务并发开发、AI Agent 隔离实验及无缝切换分支，本项目统一采用 **`.worktrees/` 集中工作树架构**。

> [!IMPORTANT]
> - 所有衍生工作树必须统一存放在根目录的 `.worktrees/` 目录下（如 `.worktrees/feature-xxx`）。
> - 根目录 `.gitignore` 已配置全局忽略 `.worktrees/`，**严禁将工作树内容提交到主仓库版本库中**。
> - 同一个 Git 分支不能在多个工作树中被同时检出。

### 1) 目录结构标准
```text
ReferenceRAG/
├── .git/
├── .gitignore               # 已配置 .worktrees/
├── Business/
├── Host/
├── ...
└── .worktrees/              # 忽略整个目录，集中管理所有工作树
    ├── feature-login/       # 业务功能工作树 A
    ├── fix-onnx-hang/       # 缺陷修复工作树 B
    └── agent-experiment/    # Agent 隔离实验工作树 C
```

### 2) 工作树生命周期：创建 -> 合并 -> 删除

```mermaid
flowchart LR
    A["1. 创建工作树<br/>git worktree add -b &lt;branch&gt; .worktrees/&lt;dir&gt;"] --> B["2. 独立开发与验证<br/>在 .worktrees/&lt;dir&gt; 下编写/提交代码"]
    B --> C["3. 确保改动全部提交<br/>git status 确认 clean"]
    C --> D["4. 切回主工作区合并<br/>git checkout master<br/>git merge &lt;branch&gt;"]
    D --> E["5. 安全移除工作树<br/>git worktree remove .worktrees/&lt;dir&gt;"]
    E --> F["6. 清理已合入分支<br/>git branch -d &lt;branch&gt;"]
```

#### 步骤一：创建工作树
按任务类型选择对应的创建命令：
```bash
# 场景 A：基于主分支创建新功能/修复分支（最常用）
git worktree add -b feature-xxx .worktrees/feature-xxx

# 场景 B：检出已有的本地或远程分支进行协同
git worktree add .worktrees/feature-xxx feature-xxx

# 场景 C：临时排障或一次性实验（Detached HEAD，不占用/创建分支）
git worktree add -d .worktrees/agent-experiment
```

#### 步骤二：独立开发与提交
在工作树目录内完成开发、构建与验证，所有提交会自动写入同一底层的 `.git` 仓库中：
```bash
cd .worktrees/feature-xxx
# 正常修改、运行测试与提交
git add .
git commit -m "feat: 实现 xxx 功能"
```

#### 步骤三：合并到目标分支
合并前**务必先确保工作树中无未提交的改动**：
1. **本地直接合并**：
   ```bash
   # 回到主工作区
   cd ../..
   git checkout master
   git merge feature-xxx
   ```
2. **远程 PR/MR 协作**：
   ```bash
   # 在工作树中推送到远程，走评审流程
   git push -u origin feature-xxx
   ```

#### 步骤四：安全清理与删除
完成合并后，按规范释放工作树与分支资源：
```bash
# 1. 移除工作树目录及 Git 元数据登记（Git 会自动检查未提交改动，有未保存代码时会拒绝删除）
git worktree remove .worktrees/feature-xxx

# 2. 删除已合并的本地分支（小写 -d 具备未合并保护机制）
git branch -d feature-xxx
```

### 3) 异常清理与维护命令
- **查看当前所有工作树状态**：
  ```bash
  git worktree list
  ```
- **清理已手动删除的失效工作树信息**（如直接在文件管理器中删除了文件夹）：
  ```bash
  git worktree prune
  ```
- **强制丢弃未保存的实验工作树**：
  ```bash
  git worktree remove -f .worktrees/agent-experiment
  ```

### 4) 安全防护与避坑机制
1. **`git clean` 免疫机制**：虽然 `.worktrees/` 在 `.gitignore` 中，但 Git 会识别内部的 `.git` 指针并视其为嵌套仓库，在主工作区执行 `git clean -fdx` 时会自动跳过（`Would skip repository`），不会误删工作树代码。
2. **分支唯一性冲突防范**：若创建工作树时提示 `fatal: '...' is already checked out at '...'`，说明该分支已在另一个工作树中挂载，不可重复检出。

---

## 8. 前端热更新快速部署规范 (-FrontendOnly)

### 8.1 为什么可以「热更」而不重建镜像

前端是**原生 ESM 无打包架构**，ASP.NET 直接静态托管 `Business/ReferenceRAG.Business/wwwroot/`，浏览器每次按 importmap 拉取源文件。故改动前端**无需编译 .NET、无需重建镜像**，覆盖运行容器的 `/app/wwwroot` 后 `Ctrl+F5` 即生效。

两者的持久性差异**决定了热更能否作为常规发布**：

| 环境 | 容器 | 端口 | `wwwroot` 来源 | 热更持久性 |
| --- | --- | --- | --- | --- |
| **Dev** | `referencerag-dev` | 5124 | **宿主机卷挂载**（`…/workspace/Business/…/wwwroot → /app/wwwroot`） | **持久**（落盘到宿主，重启/重建容器仍在） |
| **Prod** | `reference-rag` | 5123 | **烘焙进镜像**（无卷挂载） | **临时**（写入容器可写层，`docker rm`/重建镜像即丢失） |

Dev 热更用于日常迭代。Official 热更仅用于应急，永久交付通过 CI 构建镜像后执行 Official 切换。

### 8.2 Dev 热更新（默认，日常推荐）

```powershell
# 仅改动 wwwroot/ 前端时（未指定 -Mode 时默认 Dev → referencerag-dev:5124）
pwsh scripts/deploy-linux.ps1 -FrontendOnly

# 工作区同时有未提交的后端 .cs 改动、但本次只想热更前端验证时：
pwsh scripts/deploy-linux.ps1 -FrontendOnly -Force
```

脚本从 Git 索引列出运行时资源，读取工作树中的当前版本并排除测试、开发依赖及隐藏文件。新增资源需先进入 Git 索引。远端先确认运行中的 Dev 容器绑定了预期目录，再通过此目录更新。首次热更建立文件清单，后续热更只删除旧清单中已消失的文件。写入或 HTTP 校验失败时尝试恢复本次改动的文件。

Dev 完整部署默认执行健康检查，检查失败时返回非零退出码。`-NoHealthCheck` 只供明确需要跳过 Dev 健康检查的调试流程使用。

### 8.3 生产热更新（应急 / 精确补丁）

`-FrontendOnly` 在不显式指定 `-Mode` 时**默认按 Dev 处理**，会打到 `referencerag-dev`。**要更新生产必须显式加 `-Mode Official`**：

```powershell
# 将前端热补丁打到生产容器 reference-rag:5123（只覆盖文件、不重建/不重启容器）
pwsh scripts/deploy-linux.ps1 -Mode Official -FrontendOnly
```

- 应急补丁覆盖运行中容器里的资源。先备份受影响的文件，并把补丁纳入下一次镜像发布。
- 脚本要求目标容器正在运行。写入或 HTTP 验证失败时返回非零退出码。补丁失败时根据更新前备份恢复文件。

### 8.4 防错门禁与产物核验

- **G-REL-1 门禁**：检测到未提交的后端源码、项目文件、解决方案或 MSBuild 配置变更时拦截前端热更。确认只需覆盖前端时可显式传 `-Force`。
- **先提交再热更**：热更前应先 `git commit`（经 pre-commit 安全门禁），避免被部署内容游离于版本库之外、日后无法重建复现。
- **产物核验**：脚本通过目标 HTTP 端口读取 `index.html` 和 `app.js`，验证响应内容与本次上传一致。涉及其他文件时，可在 DevTools Network 面板进一步核对该文件。

### 8.5 回退

- **Dev**：恢复 `wwwroot/` 源文件后重跑 `-FrontendOnly`（卷挂载即时生效，无镜像负担）。
- **Prod（临时补丁）**：热更前先用 `docker cp` 备份容器内原文件（如 `/app/wwwroot/.bak_xxx/`）；回退时 `docker cp` 拷回，或直接重建镜像（补丁未入镜像则自动回到镜像版本）。

### 8.6 Official 常规部署确认

- `-Mode Official` 默认读取 `env/.envprod`，也可通过 `-EnvFile` 指定现有生产配置。填入目标 `DEPLOY_HOST` 和 CI 摘要中的镜像 digest。命令的 `-Image` 可覆盖 digest，应急本地构建可通过 `-Image sha256:<本地镜像ID>` 指定已在目标主机存在的镜像。
- 切换前核对镜像的 `io.referencerag.hardware` 标签。`cpu` 和 `vulkan` 使用通用 `cpu` 镜像，其余硬件档须与镜像标签一致。需要先构建带标签的镜像，旧镜像可以通过原容器回退。
- 候选容器通过健康检查后才清理已停止的旧容器。切换失败时，脚本恢复旧容器原名和原运行状态。原先运行的容器须重新通过健康检查，部署命令仍返回非零以标记本次发布失败。切换会短暂停机。容器回退保留原挂载和启动配置，持久卷内容需要单独备份。
- Linux 目标需提供 Docker、`flock`、`timeout` 和 `curl`。同一 `DEPLOY_REMOTE_DIR` 下，同一容器的热更与容器切换使用同一把锁。应急恢复前查看脚本报告及旧容器状态。
- 本地可运行 `pwsh -NoProfile -File scripts/test-deploy-linux.ps1` 和 `python scripts/test-deployment-remote.py`。Windows 运行后一项时，可把 `REFERENCERAG_TEST_SH` 指向 Git for Windows 的 `bin/sh.exe`。两套测试均使用隔离夹具。

### 8.7 构建与验证产物清理规范 (`support/artifacts` 体积治理)

`support/artifacts/` 用于存放本地桌面变体打包验证（`desktop-variant-qa-*`）、端到端测试运行快照（`test-runs/*`）及性能冒烟报告。由于自包含发布（self-contained `dotnet publish`）会反复拷贝完整 .NET 运行时与 CUDA/ONNX/LLamaSharp 原生库，单次 QA 或多轮 `publish`/`publish-v2` 测试极易累积数 GB 冗余文件。

虽已在 `.gitignore` 与 `.dockerignore` 中排除（不会进入 Git 仓库或 Docker 构建上下文），但为避免本地磁盘膨胀及干扰后续部署/排障，**每次完成桌面打包验证、端到端测试或正式发布部署后，应按以下规范清理**：

1. **禁止跨轮次堆积全量发布目录**：
   - 端到端测试或 QA 验证结束后，及时删除 `support/artifacts/desktop-variant-qa-*` 与 `support/artifacts/test-runs/*/publish*`；如需留档，仅保留体积极小的报告/日志（如 `smoke-perf-report.*`、`fixture.json`、`logs/`）。
2. **部署前/发版后一键清理命令（PowerShell）**：
   ```powershell
   # 查看 support/artifacts 各子目录占用
   Get-ChildItem support/artifacts -Directory | ForEach-Object {
       $mb = ((Get-ChildItem $_.FullName -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum) / 1MB
       "{0,-55} {1,8:N2} MB" -f $_.Name, $mb
   }

   # 清理一次性桌面变体 QA 产物与测试运行中的冗余 publish 目录（保留顶层报告与 logs）
   Remove-Item support/artifacts/desktop-variant-qa-* -Recurse -Force -ErrorAction SilentlyContinue
   Get-ChildItem support/artifacts/test-runs -Directory -ErrorAction SilentlyContinue | ForEach-Object {
       Get-ChildItem $_.FullName -Directory -Filter "publish*" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
   }
   ```
3. **脚本与自动化约束**：
   - 新增 QA 或验证脚本若需在 `support/artifacts/` 下生成 `dotnet publish` 产物，应优先复用单一输出目录（覆盖而非递增 `publish-v2`/`publish-v3`），并在验证通过后自动清理二进制目录，仅保留摘要报告。



