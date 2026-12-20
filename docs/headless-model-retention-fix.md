# 无窗口宿主模型空闲卸载与策略热更新

## 行为契约

模型管理扩展不再默认注册窗口/托盘状态服务。没有窗口的 Web 宿主因此向懒加载服务提供空状态依赖，并按既有策略允许空闲到期卸载。旧配置中启用“仅托盘时卸载”时也适用，因为 Web 没有可等待的托盘状态。

桌面宿主显式注册原有 `WindowStateService`，保留宿主边界和原有窗口依赖。此变更不调整配置默认值，不迁移用户数据，也不修改模型格式、推理依赖或缓存行为。

`QueryEmbeddingCacheProxy` 实现现有 `IModelRetentionPolicyTarget` 并将配置对象和单字段重载传递给被包装服务。被包装服务不支持该接口时显式抛出 `InvalidOperationException`，避免静默吞掉设置更新。空配置对象通过参数检查后再转发。

## 更新调用链

```text
SettingsController
  -> IEmbeddingService (QueryEmbeddingCacheProxy)
  -> IModelRetentionPolicyTarget
  -> LazyEmbeddingService
  -> ModelLifecycleStateMachine.UpdateRetentionPolicy
```

驻留设置更新直接更新已加载服务的状态机，不重载模型。通过现有租约及空闲状态机完成资源排空。

## 验证

新增测试覆盖以下行为：

- 模型管理扩展不会给无窗口宿主注册托盘服务。
- 默认托盘限制开启时，无窗口 Embedding 空闲到期仍会卸载。
- 缓存代理转发配置对象和单字段策略。
- 内层不支持策略接口时更新会显式失败。

Dev/Official 部署需要更新后端程序集或镜像。仅更新静态前端资源或持久配置不会替换旧进程中的代理代码。源码和自动化测试没有验证生产容器的物理内存或 GPU 显存回落。

## 回退

代码回退时恢复共享模型扩展注册窗口服务，并移除桌面宿主显式注册与代理转发。若已升级部署镜像，回退到升级前固定的镜像摘要。此变更不修改配置、模型文件、SQLite 数据或索引。
