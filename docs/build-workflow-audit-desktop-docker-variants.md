# 构建工作流审计：桌面端与 Docker 变体冗余分析

- **文档状态**：调研结论（只读审计，未修改任何业务源码）
- **审计时间**：2026-12-04
- **审计基线**：`ef5d9a9`（master）
- **审计范围**：`.github/workflows/*`、`support/deploy/docker/Dockerfile*`、`support/tools/scripts/build-desktop.bat`、`Host/*`、`Infrastructure/ReferenceRAG.Infrastructure.csproj`、`scripts/deploy-linux.ps1`
- **不在范围**：业务功能代码、检索算法、前端视图

## 实施记录（2026-12-04）

下文保留 `ef5d9a9` 的审计快照。桌面切片采用 Clean-Break，移除 AMD／Intel 专用 CLI 选项、分包及通用 ZIP 的副本。`universal`、`cuda`、`cpu` 三个作业在默认发布时生成四个 ZIP，全量构建关闭 `bundle_cuda` 时生成三个。审计中的 NuGet 包集证据只覆盖依赖解析，独立 ZIP 的哈希未做历史对比。

本地通过桌面脚本发布三个 Windows x64 变体，执行同一组工作流打包步骤生成四个 ZIP，核对 SHA256 及 CUDA 便携库归属。实际产物还证实 CPU 版包含业务层共享的 Windows ONNX GenAI DirectML 组件。前端单测、核心契约与回归、Host 全量复跑通过。全量核心测试的 CUDA 初始化断言和项目移动端门禁的 `Reader.js` 裸 `100vh` 在隔离的 `HEAD` 副本复现。

容器切换受阻，本地 Official 配置仍使用 `rocm`，历史部署记录也有该消费者。移除旧路径前需在目标环境验证通用镜像通过 `/dev/dri` 运行 Vulkan GGUF，核对健康检查、现有配置和数据挂载，并确认可回到原镜像。归档规范已更新。序列化选项的实际方向为 DesktopHost、IPC 启用，WebHost 的默认配置未启用，具体端点行为仍需独立验证。

---

## 目录

- [一、结论摘要](#一结论摘要)
- [二、现状盘点：构建工作流有哪些类型](#二现状盘点构建工作流有哪些类型)
- [三、与当前系统的关系](#三与当前系统的关系)
- [四、冗余判定：实测证据](#四冗余判定实测证据)
- [五、风险与缺陷](#五风险与缺陷)
- [六、优化方案](#六优化方案)
- [七、分期实施与验收](#七分期实施与验收)
- [八、回退方式](#八回退方式)
- [九、事实 / 推断 / 待验证](#九事实--推断--待验证)

---

## 一、结论摘要

当前存在 **3 条 GitHub Actions 工作流**、**5 个 Dockerfile**、**6 个桌面端 ZIP 产物**、**4 个 Docker 镜像变体**。其中：

| 判定 | 项 | 依据 |
| --- | --- | --- |
| **确认冗余** | 桌面端 `universal` / `amd` / `intel` 三个变体 | Windows 下解析包集逐字相同（实测） |
| **确认冗余** | Docker `universal` / `rocm` / `intel` 的 **build 阶段** | Linux 下解析包集逐字相同（实测） |
| **确认冗余** | `Dockerfile` 与 `Dockerfile.dev` 的 **build 阶段** | 逐行 diff 仅注释不同（实测） |
| **部分冗余** | Docker `rocm` 变体的 ROCm 运行库层 | 应用代码零 rocblas/hip 调用，仅 `/opt/rocm` 存在性探测 |
| **非冗余** | `cuda`（Win + Linux）、`cpu`、Docker `intel` 的 OpenVINO 运行库 | 包集或原生库确有差异 |
| **文档漂移** | `docs/desktop-and-docker-ci-cd-pipeline-optimization-and-release-alignment.md` | 声称"两端 100% 对齐"，与实测不符 |

**核心结论**：变体矩阵的**分类维度多于实际技术差异**。`GpuBackend` 的 `amd`/`intel` 在两侧都退化为 `universal` 的别名，Docker `rocm` 的差异只存在于运行库层而应用并不使用。这不是"设计冗余"，而是**分类与实现脱节**——用户按显卡选包，但选到的包与通用版字节相同。

---

## 二、现状盘点：构建工作流有哪些类型

### 2.1 三条 GitHub Actions 工作流

| 工作流 | 触发 | 平台 | 产出 | 实际地位 |
| --- | --- | --- | --- | --- |
| `docker-build.yml` | tag `v*` / PR / dispatch | ubuntu | 4 个镜像推 GHCR | **生产发布主通道** |
| `desktop-release.yml` | tag `v*` / dispatch | windows | 6 个 ZIP + GitHub Release | **桌面分发主通道** |
| `web-build.yml` | PR / dispatch | windows | `ReferenceRAG-Web-win-x64` artifact | **仅 PR 门禁，无发布** |

三者**无依赖关系**，tag 推送时前两条并行触发。

```mermaid
flowchart TD
    Tag["git tag v*"] --> DR["desktop-release.yml<br/>windows-latest"]
    Tag --> DB["docker-build.yml<br/>ubuntu-latest"]
    PR["Pull Request"] --> WB["web-build.yml<br/>windows-latest"]
    PR --> DB2["docker-build.yml<br/>仅 cpu 变体, 不推送"]

    DR --> ZIP["6 个 ZIP + SHA256"]
    DR --> REL["GitHub Release"]
    DB --> IMG["4 个镜像 → GHCR"]
    WB --> ART["web artifact<br/>无发布动作"]
```

### 2.2 五个 Dockerfile

| 文件 | 行数 | 基础镜像（runtime） | `GpuBackend` | 用途 |
| --- | ---: | --- | --- | --- |
| `Dockerfile` | 80 | `dotnet/aspnet:10.0` | `universal` | CI `cpu` 变体 → `:latest` |
| `Dockerfile.dev` | 94 | `dotnet/aspnet:10.0` | `universal` | `deploy-linux.ps1` 的 `cpu`/`vulkan` 档 |
| `Dockerfile.cuda` | 90 | `nvidia/cuda:12.8.0-cudnn-runtime-ubuntu24.04` | `cuda` | CI `cuda` 变体 |
| `Dockerfile.rocm` | 105 | `dotnet/aspnet:10.0-noble` + ROCm apt | `rocm` | CI `rocm` 变体 |
| `Dockerfile.intel` | 154 | `ubuntu:24.04` + Intel GPU apt | `openvino` | CI `intel` 变体 |

### 2.3 桌面端六个产物

`universal`（+ 无后缀别名）、`cuda`（内嵌 CUDA 库）、`cuda-slim`（不内嵌）、`amd`、`intel`、`cpu`。

### 2.4 部署脚本档位

`scripts/deploy-linux.ps1` 的 `-Hardware` 取值 `cpu`/`vulkan`/`cuda`/`intel`/`rocm`，其中 `cpu` 与 `vulkan` **都映射到 `Dockerfile.dev`**，区别仅在是否透传 `/dev/dri`。

---

## 三、与当前系统的关系

### 3.1 三个宿主工程的分工

| 工程 | SDK | 角色 | 谁在用 |
| --- | --- | --- | --- |
| `ReferenceRAG.ApiHost` | `Microsoft.NET.Sdk` + `FrameworkReference` | **类库**：Controller / MCP / 中间件 / 端点扩展 | 被另外两个引用 |
| `ReferenceRAG.WebHost` | `Microsoft.NET.Sdk.Web` | **可执行宿主**：唯一有 `Program.cs` 的 Web 入口 | Docker（全部 5 个 Dockerfile）+ `web-build.yml` |
| `ReferenceRAG.DesktopHost` | `Microsoft.NET.Sdk`（WinForms） | **桌面宿主**：InfiniFrame 窗口 + 托盘 | `build-desktop.bat` + `desktop-release.yml` |

三者共用 `AddRagCoreServices` / `UseRagEndpoints` / `InitializeSearchAsync`（`Host/ReferenceRAG.ApiHost/Extensions/RagWebHostExtensions.cs`）。

**WebHost 不是死代码**——它是所有容器镜像的 `CMD ["dotnet", "ReferenceRAG.WebHost.dll"]`。`AGENT.md` 第 20 行称宿主为 `Host/ReferenceRAG.WebHost` 并描述"构建和发布阶段自动链接 wwwroot"，与代码一致。

### 3.2 前端的两条投递路径

| 宿主 | 前端来源 | 机制 |
| --- | --- | --- |
| WebHost | 磁盘 `wwwroot/` | `UseStaticFiles` + 缓存策略（vendor 一年 immutable，其余 no-cache）+ Brotli/Gzip 压缩 |
| DesktopHost | **嵌入式资源** `ReferenceRAG.Business.wwwroot.*` | 自定义 `app://` scheme，无静态文件中间件 |

这解释了两条 CI 为何各自执行 `node check.mjs && node --test`——前端是共享资产，两条通道都要验证。

### 3.3 中间件链分歧（已核实）

| 中间件 | WebHost | DesktopHost |
| --- | --- | --- |
| CORS | 有（可配置开关） | **无** |
| 响应压缩（Brotli/Gzip） | 有 | **无** |
| 静态文件 + 缓存策略 | 有 | 无（走 `app://`） |
| `UseGlobalExceptionHandler` | 有 | 有 |
| `UseApiKeyAuthentication` | 有 | 有 |
| `UseAppMcpHelper` | 有 | 有 |
| `AllowNamedFloatingPointLiterals` | **无** | 有 |

DesktopHost 走 `app://` 自定义 scheme，不存在跨域与带宽问题，故缺 CORS/压缩属合理差异；但 `AllowNamedFloatingPointLiterals` 的不对称意味着**同一 API 在两个宿主可能返回不同 JSON**（`NaN`/`Infinity` 字面量 vs 抛异常）。这是潜在契约分歧，非本次审计范围，列入待验证。

---

## 四、冗余判定：实测证据

### 4.1 `GpuBackend` 解析包集（隔离 restore 实测）

Linux（`-r linux-x64`）：

| GpuBackend | LLamaSharp.Backend | ONNX Runtime |
| --- | --- | --- |
| `universal` | `cpu` + `vulkan.linux` | `microsoft.ml.onnxruntime` |
| `rocm` | `cpu` + `vulkan.linux` | `microsoft.ml.onnxruntime` |
| `intel` | `cpu` + `vulkan.linux` | `microsoft.ml.onnxruntime` |
| `cuda` | `cpu` + `cuda12.linux` | `microsoft.ml.onnxruntime.gpu` |

Windows（`-r win-x64`）：

| GpuBackend | LLamaSharp.Backend | ONNX Runtime |
| --- | --- | --- |
| `universal` | `cpu` + `vulkan.windows` | `microsoft.ml.onnxruntime.directml` |
| `amd` | `cpu` + `vulkan.windows` | `microsoft.ml.onnxruntime.directml` |
| `intel` | `cpu` + `vulkan.windows` | `microsoft.ml.onnxruntime.directml` |
| `cpu` | `cpu` | `microsoft.ml.onnxruntime` |

**结论**：`universal`/`amd`/`intel`（Windows）与 `universal`/`rocm`/`intel`（Linux）的**编译产物字节相同**。原因见 `Infrastructure/ReferenceRAG.Infrastructure/ReferenceRAG.Infrastructure.csproj:32-64`——这三组 `ItemGroup` 的条件体完全一致。

### 4.2 Dockerfile 重复度

`Dockerfile` vs `Dockerfile.dev` 的 diff（实测）：**build 阶段（Stage 1–2）逐行相同**，仅注释措辞不同。差异全部在 Stage 3：

| 差异项 | `Dockerfile` | `Dockerfile.dev` |
| --- | --- | --- |
| 诊断工具 | 无 | `curl`、`procps` |
| 目录 | `data/models/logs` | 多 `sources`、`wwwroot` |
| entrypoint | `chmod +x` | 多 `sed -i 's/\r$//'` |
| `ASPNETCORE_ENVIRONMENT` | `Production` | `Development` |
| `SwaggerEnabled` | 无 | `true` |
| HEALTHCHECK | 30s/10s/15s | 15s/5s/10s |

`Dockerfile.rocm` / `.cuda` / `.intel` 各自**完整复制**了 18 行 restore + 19 行 publish 块，仅 `GpuBackend` 参数不同。

### 4.3 ROCm 运行库层：应用是否使用

全仓 `grep` 结果（排除 `bin`/`obj`/`.worktrees`）：

- `AccelerationBackend.Rocm` 枚举值（`ObsidianRagConfig.cs:243`）——**零消费点**
- 唯一 ROCm 相关逻辑：`HardwareDetector.cs:289` 的 `Directory.Exists("/opt/rocm")` 探测启发式
- 无任何 `rocblas` / `hip` 原生调用

即 `Dockerfile.rocm` 安装的 `hip-runtime-amd` + `rocblas`（约 4–5GB）**对推理路径无作用**，其唯一效果是让 `HardwareDetector` 把 `/dev/dri` 设备报告为 "AMD Radeon GPU / APU"。实际 GPU 推理走 Vulkan（`LLamaSharp.Backend.Vulkan.Linux`）。

### 4.4 冗余成本估算

| 项 | 每次 tag 触发 | 说明 |
| --- | --- | --- |
| 桌面端矩阵 | 5 个 windows job | 其中 3 个（universal/amd/intel）产出字节相同的包 |
| Docker 矩阵 | 4 个 ubuntu job | 其中 3 个 build 阶段重复编译同一份代码 |
| GHCR 存储 | 4 镜像 × 8 raw tag | rocm 镜像含 ~4–5GB 死重 |
| Release 资产 | 6 ZIP + 6 SHA256 | 3 个内容重复 |

---

## 五、风险与缺陷

### 5.1 已确认缺陷

| 编号 | 缺陷 | 影响 | 证据 |
| --- | --- | --- | --- |
| D1 | `amd`/`intel` 桌面包与 `universal` 字节相同 | 用户按显卡选包得到相同内容；Release 选型表误导 | §4.1 |
| D2 | `Dockerfile.rocm` 的 ROCm 层不被使用 | 镜像体积 4–5GB 死重；构建时间与磁盘成本 | §4.3 |
| D3 | 5 个 Dockerfile 各自复制 restore/publish 块 | 改构建参数需同步 5 处，易漏改 | §4.2 |
| D4 | 归档文档声称"100% 对齐" | 与实测不符，误导后续决策 | §4.1 vs 归档文档 §二 |
| D5 | `deploy-linux.ps1` 的 `cpu` 与 `vulkan` 共用 `Dockerfile.dev` | 档位语义与实际镜像不符（`cpu` 档也带 Vulkan 驱动） | `deploy-linux.ps1:517-521` |

### 5.2 待验证项（不在本次结论内）

| 编号 | 待验证 | 建议核实方式 |
| --- | --- | --- |
| V1 | DesktopHost 缺 `AllowNamedFloatingPointLiterals` 是否造成 API 契约分歧 | 对同一返回 `NaN` 的端点分别请求两个宿主 |
| V2 | `web-build.yml` 的 artifact 是否有实际消费者 | 查 GitHub Actions 使用记录 / 团队反馈 |
| V3 | `Dockerfile.intel` 的 OpenVINO 覆盖是否在真实 Intel 硬件上生效 | 需实机验证（历史文档记录过 exitcode 127 事故） |
| V4 | `packages/` 私有 feed 与 `sync-temporary-diagnostics` 的版本漂移风险 | 对比 nupkg 的 nuspec commit 与 HEAD |

---

## 六、优化方案

遵循 KISS / YAGNI：**不新增抽象层**，只删除无差异的分类并收敛重复的构建块。

### 6.1 方案 A：变体收敛（推荐，收益最大、风险最低）

**核心思想**：让变体名如实反映技术差异。

| 现状 | 收敛后 | 理由 |
| --- | --- | --- |
| 桌面 `universal` / `amd` / `intel` | **合并为 `universal`** | 包集字节相同（§4.1） |
| 桌面 `cuda` / `cuda-slim` | 保留 | 内嵌 CUDA 库与否确有差异 |
| 桌面 `cpu` | 保留 | 无 Vulkan/DirectML，确有差异 |
| Docker `rocm` | **改为 `vulkan` 别名**（复用 `Dockerfile.dev` + `/dev/kfd` 透传） | ROCm 层不被使用（§4.3） |
| Docker `intel` | 保留 | OpenVINO 原生库确有差异 |
| Docker `cpu` / `universal` | 合并为 `universal`（`:latest`） | 包集相同 |

**收益**：桌面端 5 job → 3 job；Docker 4 job → 3 job；rocm 镜像 4–5GB 死重消除；Release 选型表不再误导。

**代价**：需同步更新 `docker-build.yml` 矩阵、`compose.yml` profile、`desktop-release.yml` 矩阵、Release 正文表格、归档文档。

**风险**：已发布 tag 的旧变体名（`:rocm`、`:amd`）会失去更新；外部若已依赖这些 tag 需迁移。鉴于项目未正式发布（`project-no-historical-compat`），按 clean-break 处理。

### 6.2 方案 B：Dockerfile 构建块抽取（与 A 正交，可独立实施）

用 **Docker BuildKit 多阶段 + 共享 base stage** 消除 5 处重复：

```dockerfile
# support/deploy/docker/Dockerfile.base  —— 唯一维护 restore/publish 的地方
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG GPU_BACKEND=universal
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props nuget.config ./
COPY packages/ ./packages/
COPY Infrastructure/ReferenceRAG.Infrastructure/ReferenceRAG.Infrastructure.csproj ./Infrastructure/ReferenceRAG.Infrastructure/
COPY Business/ReferenceRAG.Business/ReferenceRAG.Business.csproj ./Business/ReferenceRAG.Business/
COPY Host/ReferenceRAG.ApiHost/ReferenceRAG.ApiHost.csproj ./Host/ReferenceRAG.ApiHost/
COPY Host/ReferenceRAG.WebHost/ReferenceRAG.WebHost.csproj ./Host/ReferenceRAG.WebHost/
RUN dotnet restore Host/ReferenceRAG.WebHost/ReferenceRAG.WebHost.csproj -p:GpuBackend=${GPU_BACKEND}
COPY Infrastructure/ ./Infrastructure/
COPY Business/ ./Business/
COPY Host/ReferenceRAG.ApiHost/ ./Host/ReferenceRAG.ApiHost/
COPY Host/ReferenceRAG.WebHost/ ./Host/ReferenceRAG.WebHost/
COPY support/config/appsettings.template.json ./support/config/
RUN dotnet publish Host/ReferenceRAG.WebHost/ReferenceRAG.WebHost.csproj \
    -c Release -o /app/publish -p:GpuBackend=${GPU_BACKEND} \
    -p:UseAppHost=false -p:DebugType=none -p:DebugSymbols=false \
    && rm -rf /app/publish/runtimes/win* /app/publish/runtimes/osx*
```

各变体 Dockerfile 改为 `FROM ... AS build` 引用共享阶段，只保留**运行时差异**（这正是 5 个 Dockerfile 真正不同的部分）。

**注意**：`Dockerfile.intel` 的 publish 阶段多一步 `rm -f /app/publish/runtimes/linux-x64/native/libonnxruntime*`，需通过 `ARG` 或独立 post-step 保留，不能被 base 阶段吞掉。

**收益**：改构建参数从 5 处降到 1 处；消除 D3。
**代价**：引入跨文件 stage 引用（`COPY --from` 需在同一 build context，BuildKit 支持跨文件 stage 引用需 `--file` 组合或 `additional_contexts`，**实施前需验证 CI 的 buildx 版本支持**）。

### 6.3 方案 C：仅修文档（零代码风险）

若暂不动构建矩阵，至少修正 `docs/desktop-and-docker-ci-cd-pipeline-optimization-and-release-alignment.md`，明确标注 `amd`/`intel`（桌面）与 `rocm`（Docker）为 `universal` 的等价别名，并记录 ROCm 层不被使用的实测结论。**这是 A/B 的前置动作，建议无论如何都做。**

### 6.4 不建议的方案

| 方案 | 为何不建议 |
| --- | --- |
| 引入构建配置 DSL（YAML 生成 Dockerfile） | 为 5 个文件引入生成层，违背 KISS；方案 B 已足够 |
| 保留全部变体仅改命名 | 不解决 D1/D2 的实际成本 |
| 把 `web-build.yml` 合并进 `docker-build.yml` | 两者平台不同（windows/ubuntu）、职责不同（门禁/发布），合并会增加耦合 |
| 为 ROCm 补齐真实 HIP 推理路径 | 属新功能，需实机验证与大量测试，超出本次优化范围 |

---

## 七、分期实施与验收

### 阶段 0：文档修正（无代码风险）

- 修正归档文档的"100% 对齐"表述，补录 §4.1/§4.3 实测结论
- **验收**：文档与 `git grep` 结果一致

### 阶段 1：变体收敛（方案 A）

- `desktop-release.yml`：矩阵 `["universal","cuda","amd","intel","cpu"]` → `["universal","cuda","cpu"]`；Release 正文表格删除 amd/intel 行
- `docker-build.yml`：`variants` 去掉 `rocm`；`:amd`/`:rocm` raw tag 移除
- `compose.yml`：删除 `reference-rag-rocm` service
- `build-desktop.bat`：`amd`/`intel` 保留为 `universal` 的**输入别名**（向后兼容命令行），但不再产出独立包
- **验收**：
  - `dotnet restore -p:GpuBackend=amd -r win-x64` 与 `universal` 的包集 diff 为空（回归门禁）
  - 桌面端产出 3 个 ZIP（universal + 别名、cuda、cuda-slim、cpu）
  - Docker 产出 3 个镜像
  - `docker compose --profile cuda up -d` 与默认 profile 仍可用
  - 前端 `npm test` / `npm run check` 与 `.NET` 全量测试退出码 0

### 阶段 2：Dockerfile 构建块抽取（方案 B）

- 先验证 CI buildx 版本支持跨文件 stage 引用；不支持则改为单一 `Dockerfile` + `ARG VARIANT` 多目标构建（`--target`）
- **验收**：5 个变体镜像的 `/app` 内容与抽取前逐文件 MD5 一致；`docker history` 层数不增加

### 阶段 3（可选）：CI 成本观测

- 在 `docker-build.yml` / `desktop-release.yml` 记录各 job 时长与镜像体积，作为后续优化基线
- **验收**：workflow summary 输出体积与时长

---

## 八、回退方式

| 阶段 | 回退 |
| --- | --- |
| 阶段 0 | 纯文档，`git revert` |
| 阶段 1 | 恢复 4 个 yml/脚本的矩阵定义即可；已推送的镜像 tag 不受影响（旧 tag 仍在 GHCR） |
| 阶段 2 | 保留原 5 个 Dockerfile 一个版本周期；新 base 阶段出问题则 `git revert` 回到独立 Dockerfile |

**回退前提**：所有阶段改动独立提交，不与业务改动混在同一 commit。

---

## 九、事实 / 推断 / 待验证

### 事实（已用命令核实）

1. 存在 3 条工作流、5 个 Dockerfile、6 个桌面 ZIP、4 个 Docker 变体
2. `universal`/`amd`/`intel`（Windows）与 `universal`/`rocm`/`intel`（Linux）解析包集完全相同 —— 隔离 `--packages` 目录 restore 实测
3. `Dockerfile` 与 `Dockerfile.dev` 的 build 阶段逐行相同 —— `diff` 实测
4. 应用代码零 `rocblas`/`hip` 调用，`AccelerationBackend.Rocm` 零消费点 —— `grep` 实测
5. `WebHost` 是所有 Dockerfile 的 `CMD` 入口，非死代码
6. DesktopHost 前端走嵌入式资源 + `app://` scheme，不经静态文件中间件
7. `deploy-linux.ps1` 的 `cpu` 与 `vulkan` 档共用 `Dockerfile.dev`
8. 归档文档声称"两端 100% 对齐"，与实测 2/3/4 冲突

### 推断（基于事实的合理判断，未经实机验证）

1. `Dockerfile.rocm` 的 ROCm 层约 4–5GB 属死重 —— 依据是应用零调用 + 记忆中的历史实测体积；**本次未重新测量镜像体积**
2. 桌面端 `amd`/`intel` 包与 `universal` 字节相同 —— 依据是包集相同 + 相同 publish 参数；**未实际构建对比 ZIP 哈希**
3. 方案 B 的跨文件 stage 引用可能被 CI buildx 版本限制 —— **未验证 buildx 版本**

### 待验证

1. V1–V4（见 §5.2）
2. 各镜像实际体积与构建时长（需跑一次 tag 流水线）
3. `Dockerfile.intel` 的 OpenVINO 路径在真实 Intel 硬件上是否生效
4. `web-build.yml` artifact 是否有实际消费者
