# Docker/WebHost 模型空闲卸载支持可行性与方案

> 状态：基于当前工作树的只读设计核实；本次仅新增设计文档，不修改业务源码。
> 范围：WebHost/Docker 中 Embedding 与 Rerank 懒加载模型的固定驻留、空闲卸载及托盘条件语义。

## 结论

Docker/WebHost 可以支持现有模型驻留策略，而且当前工作树中的未提交改动已经包含最小实现：无桌面窗口状态服务时，`UnloadOnlyWhenMinimizedToTray` 不会阻止空闲卸载；Embedding 设置经 `QueryEmbeddingCacheProxy` 转发到内部懒加载服务；桌面宿主仍显式注册 `WindowStateService`。因此无需新增 Docker 专用计时器、依赖库、环境变量或第二套模型生命周期实现。

建议保留这条宿主能力边界，补足 Docker 语义说明，并用容器真实模型运行验收确认运行时效果。当前 Dev 后端是否已运行包含这些未提交改动的程序集，不能由本次源码检查确认；此前 Dev 容器仍健康，但本次没有完成重建或重启。

## 目标、非目标与约束

### 目标

- WebHost/Docker 中，Embedding 与 Rerank 模型使用 `SlidingExpiration` 时，在最后一个推理租约释放后按配置空闲时长卸载。
- `Permanent` 或 `ModelIdleTimeoutSeconds <= 0` 继续表示常驻。
- Docker 无窗口/托盘状态时按后台服务处理；Desktop 前台与托盘行为保持现状。
- 在 UI、运行状态说明和验收记录中明确“仅最小化到托盘”的宿主差异。

### 非目标

- 不改变 Chat 模型的独立空闲超时逻辑，也不把该设置扩大到 OCR、NER 或其他独立模型生命周期。
- 不承诺容器退出、主机重启、CUDA 驱动或原生运行时错误时的显存回收；本功能只控制进程内模型适配器的安全卸载。
- 不引入容器编排、跨副本协调、分布式模型缓存、自动缩容或新配置迁移。
- 不改变已有配置名称、默认值和持久化格式。

### 约束

- 配置存放在 `DataPath` 对应的持久化目录中；Dev/Official Compose 与 `deploy-linux.ps1` 均将 `/app/data` 挂载到持久位置。单改 Compose 或前端静态资源不会替换运行中后端程序集。
- 托盘状态是 DesktopHost 能力，WebHost 不应依赖 Windows UI 类型或轮询桌面状态。
- 容器内同一进程共享模型与空闲计时；任一请求使用模型都会刷新该模型的空闲基准。

## 现状证据

| 类型 | 代码事实 | 影响 |
|---|---|---|
| 已确认 | `ObsidianRagConfig` 默认 `SlidingExpiration`、300 秒、`UnloadOnlyWhenMinimizedToTray=true`。 | 旧配置没有该字段时也会进入兼容默认值；保存配置仍使用既有 JSON 契约。 |
| 已确认 | `ModelManagementExtensions.AddModelManagement` 用 `GetService<IWindowStateService>()` 可选解析窗口状态服务，并把结果传给 `LazyEmbeddingService` / `LazyRerankService`。该扩展不再自行注册窗口服务。 | 宿主可以提供桌面能力，也可以不提供该能力。 |
| 已确认 | 当前工作树只在 `ReferenceRAG.DesktopHost/Program.cs` 显式注册 `IWindowStateService`。WebHost 没有该注册。 | Docker/WebHost 构造出的懒加载服务收到 `null`。 |
| 已确认 | 两个懒加载服务的 `CanUnload()` 在策略为 `Permanent` 或超时 `<=0` 时返回 `false`；托盘限制开启时返回 `_windowStateService == null || IsMinimizedToTray`。 | 无窗口宿主视为允许进入卸载倒计时；桌面宿主仍需实际进入托盘。 |
| 已确认 | `ModelLifecycleStateMachine` 使用现有 `System.Threading.Timer`；只对已加载、Ready、没有活跃租约的模型计时。定时到期后再次检查空闲时长和租约，再执行安全卸载。 | 无需常驻轮询；卸载不会主动打断正常在途推理。 |
| 已确认 | `SettingsController` 保存后调用 Embedding/Rerank 的 `IModelRetentionPolicyTarget.UpdateRetentionPolicy(config)`。本工作树的 `QueryEmbeddingCacheProxy` 新增该接口并向内层转发。 | 否则 Embedding 被代理包装后，控制器无法直接发现内层策略目标。 |
| 已确认 | DesktopHost 显式提供窗口服务；窗口恢复时取消计时，最小化到托盘时重新开始完整空闲窗口。 | Desktop 的既有前台保护语义继续成立。 |
| 已确认 | 当前工作树新增了“无窗口宿主、托盘限制仍启用时 Embedding 会空闲卸载”测试，以及代理转发和无窗口 DI 注册测试。 | 这些是源码中的测试变更；本设计任务没有运行测试。所见新增行为测试没有覆盖 Rerank 的无窗口运行路径。 |

### 推断与待验证

- **推断：** 对 Web/Docker，托盘限制开关应解释为“桌面前台时阻止卸载”；没有窗口服务时不存在前台状态，因此空闲策略照常生效。这与 `IWindowStateService` 的可选注入及当前 `CanUnload()` 一致。
- **推断：** Settings 页面可用于 Docker 配置 Embedding/Rerank 的驻留策略，但页面现有“仅最小化托盘生效”说明容易让服务端用户误以为容器永不卸载。
- **待验证：** 实际容器镜像/进程是否已包含当前工作树中的后端改动。持久配置或 `wwwroot` 热更新都不能证明后端代理及 DI 已更新。
- **待验证：** 真实 ONNX/GGUF 后端 Dispose 后的进程 RSS、GPU VRAM 是否按预期下降。状态机进入 `Unloaded` 不等于驱动立即把全部物理显存归还给其他进程。
- **待验证：** Rerank 的无窗口超时行为、热更新为 `Permanent`/新的滑动时长/禁用托盘限制的边界，以及实际推理并发期间的容器验收。

## 当前调用链

```mermaid
sequenceDiagram
    participant UI as Settings.js
    participant API as SettingsController
    participant Proxy as QueryEmbeddingCacheProxy
    participant Lazy as LazyEmbeddingService / LazyRerankService
    participant SM as ModelLifecycleStateMachine
    participant Model as 本地模型适配器

    UI->>API: 保存驻留策略与空闲秒数
    API->>Proxy: UpdateRetentionPolicy(config)
    Proxy->>Lazy: 转发到 IModelRetentionPolicyTarget
    Lazy->>SM: 更新 idle timeout 与 CanUnload 谓词
    Note over Lazy: Docker/WebHost 未注册 IWindowStateService，托盘 gate 对该宿主恒允许
    Model-->>SM: 最后一个推理租约释放
    SM->>SM: 以 System.Threading.Timer 等待空闲时长
    SM->>SM: 再检查策略、Ready 状态、租约和真实空闲时间
    SM->>Model: 安全 Dispose/Unload
```

## 可选方案比较

| 方案 | 做法 | 收益 | 代价与风险 | 结论 |
|---|---|---|---|---|
| A. 复用可选窗口能力，空服务即无窗口（当前工作树方案） | DesktopHost 提供 `IWindowStateService`；WebHost 不提供；既有 `CanUnload()` 将 `null` 解释为允许卸载。 | 改动最少；不加配置/库；复用现有 Timer、租约和热更新；Docker 自动支持。 | 需把空依赖语义和 UI 文案说清楚；DI 漏注册会被解释为 headless。 | **推荐。** 代码中已实现，继续补契约与验收即可。 |
| B. 新增 `IModelHostCapabilities` / 显式宿主类型策略 | 由 Host 注入 `Desktop`/`Headless` 能力，策略显式根据宿主类型决定托盘 gate。 | 语义更直观；扩展到多个 GUI 或 server-host 时可集中管理能力。 | 当前只有 Desktop 与 Web 两种边界，新增接口和注册拓扑属于额外抽象；若只表达“是否有窗口”，收益有限。 | 暂不采用；当宿主能力继续增长且有多处消费者时再评估。 |
| C. Docker 专属环境变量或配置项 | 容器启动时强制设置 AlwaysUnload 或覆盖 `UnloadOnlyWhenMinimizedToTray`。 | 运维可显式覆写容器行为。 | 造成持久配置与容器环境两个权威来源；Compose、`deploy-linux.ps1`、Settings 热更新之间需要优先级契约；容易出现环境变量悄悄压过 UI 设置。 | 不采用；现有模型驻留配置已能表达所需策略。 |

不需要第三方 NuGet 计时器或容器库。项目已有 .NET `Timer`、`ModelLifecycleStateMachine`、活动租约与 `IModelRetentionPolicyTarget`；另引入调度库会重复已有功能并扩大依赖面。

## 推荐契约与最小改进

1. 保持 `ModelRetentionStrategy`、`ModelIdleTimeoutSeconds`、`UnloadOnlyWhenMinimizedToTray` 的 JSON 字段、默认值和 Settings API 不变。
2. 固定无窗口语义：`IWindowStateService == null` 表示该宿主没有可观察的前台/托盘窗口，托盘限制不阻止其 idle timer；不能把 `null` 当成“状态未知所以禁止卸载”。
3. 保留桌面语义：服务存在且未最小化到托盘时取消/禁止托盘限定的 idle timer；进入托盘后从完整窗口重新倒计时。
4. Settings 辅助文案明确区分宿主行为：Desktop 前台保持、托盘空闲后卸载；Web/Docker 无窗口状态，按空闲超时卸载。无需为此增加新的主设置项。
5. Runtime status 当前返回配置中的托盘限制值，不代表 headless 宿主的有效卸载 gate。首期用 Settings/帮助文案说明即可；若运维仍无法区分配置值和有效行为，再考虑增加只读 `effectiveRetentionMode`，不要先扩大 API Schema。

## 风险、性能与安全边界

- **卸载安全：** 复用状态机的租约与生命周期门；空闲到期前再次检查活动租约，不实现新的强制中断路径。
- **请求延迟：** 空闲后首个请求需重新加载本地模型，增加冷启动延迟；固定常驻与滑动超时本身就是现有用户可选的性能/内存取舍。
- **资源释放：** Adapter `Dispose` 后托管状态应转为 Unloaded。RSS/VRAM 实际回落受 ONNX/GGUF 原生后端、CUDA/Vulkan 驱动及分配器缓存影响，须用目标硬件实测，不能只凭状态码承诺归还全部物理显存。
- **并发与多请求：** 所有使用共享模型的请求都通过该模型生命周期租约；容器级计时是进程内状态，不跨容器副本协调。
- **配置一致性：** 不新增环境变量和秘密；继续使用受 API Key 保护的 Settings 写接口和既有 DataPath 持久化。部署新后端代码需重建并切换镜像/容器，前端热更不能替代它。
- **默认策略：** `Permanent` 与 `<=0` 超时明确不卸载，避免错误地把“托盘限制启用”当作强制卸载命令。

## 分期实施与验收

### 阶段 1：收敛当前工作树实现

- 评审并保留当前可选宿主能力、无窗口 `CanUnload()` 行为及 Embedding 代理转发改动。
- 补充或确认针对 Rerank 的 headless 行为测试；确认有效设置更新可重置/取消计时器，且不需要重载模型。
- 确认 Desktop 前台保护和进入托盘倒计时测试继续成立。

### 阶段 2：澄清 UI 与诊断契约

- 调整 Settings 驻留区帮助说明，让 Web/Docker 用户知道托盘 gate 在无窗口宿主不会阻止卸载。
- 不新增数据库字段或运维环境覆盖项。若后续加入状态 API 字段，应表达“配置值”与“当前宿主有效 gate”的区别，并保持老客户端兼容。

### 阶段 3：Docker 真实模型验收

| 场景 | 可测验收标准 |
|---|---|
| `SlidingExpiration`，托盘限制 true，WebHost 无窗口服务 | 运行真实 Embedding/Rerank 推理后，在最后一个租约释放且超过配置时长后，状态从 Ready 变为 Unloaded；容器保持健康。 |
| 空闲计时中再次请求 | 再次请求完成后重新开始完整滑动窗口；不能被旧定时器卸载。 |
| 超时期间存在活动租约 | 模型不被销毁；租约归零后按完整空闲窗口重新计时。 |
| `Permanent` 或空闲秒数 `<=0` | 超过空闲时间仍保持 Ready。 |
| Settings 热更新 | 改短/改长超时、切换 Permanent/Sliding 后无需重启即时改变计时器策略；代理不会吞掉更新。 |
| Desktop 回归 | 开启托盘限制时，前台空闲不卸载；进入托盘并超过超时后卸载；恢复窗口取消托盘限定计时。 |
| 资源观测 | 记录模型状态、容器 RSS 与目标硬件可观测 VRAM；以目标后端实测结果判断资源回落，不以 `/health` 单项代替。 |

当前工作树已有部分阶段 1 单测变更，但本设计任务未运行它们；Docker 真实模型及物理显存场景仍待验收。

## 回退

- 若出现安全卸载或状态错误，先回退到已记录的前一个 Dev/Official 镜像摘要，并确认容器健康；不删除或重建 `/app/data`、模型目录或用户索引数据。
- 若仅为 UI 说明不准确，单独回退文案即可，不需回退后端。
- 回退到旧后端前，应接受旧版本在 `UnloadOnlyWhenMinimizedToTray=true` 且没有真实托盘状态时可能保持常驻的行为；持久配置无需迁移。
- 如修改被拒绝但希望通过现有配置临时让服务器卸载，可将托盘限制关闭并保留 `SlidingExpiration` 与正的 idle timeout；这属于配置回退，不应覆盖其他设置。

## 参考代码与文档

- `Infrastructure/ReferenceRAG.Infrastructure/Features/ModelManagement/ModelManagementExtensions.cs`
- `Infrastructure/ReferenceRAG.Infrastructure/Features/ModelManagement/Services/LazyModelServices.cs`
- `Infrastructure/ReferenceRAG.Infrastructure/Features/ModelManagement/Services/QueryEmbeddingCacheProxy.cs`
- `Infrastructure/ReferenceRAG.Infrastructure/Features/ModelManagement/StateMachine/ModelLifecycleStateMachine.cs`
- `Infrastructure/ReferenceRAG.Infrastructure/Models/ObsidianRagConfig.cs`
- `Host/ReferenceRAG.ApiHost/Controllers/SettingsController.cs`
- `Host/ReferenceRAG.ApiHost/Controllers/ModelsController.cs`
- `Host/ReferenceRAG.DesktopHost/Program.cs`
- `support/deploy/docker/compose.yml`、`support/deploy/docker/compose.dev.yml`、`scripts/deploy-linux.ps1`
- `docs/model-retention-strategy-and-tray-sliding-expiration-design.md`
- `docs/settings-hot-reload-design-and-implementation.md`
- `docs/headless-model-retention-fix.md`
