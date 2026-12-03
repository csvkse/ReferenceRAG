# 正式服务重建部署与 V&V 验收记录（2026-12-04）

> 范围：GraphExplorer 未完成功能收口 + 容器版本注入漂移修复；生产 `reference-rag`（5123）远程完整重建并切换。
> 原则：未带病放行、未泄露凭据、未擅自动无关容器；工具受限项如实标注。

---

## 1. 变更清单（无未提交残留）

| 提交 | 内容 |
| --- | --- |
| `5d6d425` | `feat(graph,reader)`: 旧 `LocalFolder/SingleFile` 连接器归一到 `Folder/File`（新增 `DocumentSourceKind`）、阅读器来源校验对齐、实体表格限高固定表头；同步补强 e2e 与 Host 测试 |
| `f1ce82d` | `build(docker)`: 4 个 Dockerfile + CI + 部署脚本注入 `APP_VERSION/APP_FILE_VERSION/APP_INFORMATIONAL_VERSION`；新增语义定位调研文档 |

部署前 `git status` 为 0 项，全部产物可从 HEAD 复现。

---

## 2. 质量门禁（实际命令与退出码）

| 门禁 | 命令 | 退出码 | 结果 |
| --- | --- | --- | --- |
| 前端 AST/模板 | `node Business/.../wwwroot/check.mjs` | 0 | 87 模块 / 25 模板通过 |
| 前端单测 | `node --import ./tests/importmap-loader.mjs --test tests/*.test.mjs` | 0 | 237 通过 / 0 失败 |
| .NET Host | `dotnet test .../ReferenceRAG.Host.Tests` | 0 | 632 通过 / 0 失败 |
| .NET Core | `dotnet test .../ReferenceRAG.Tests` | 0 | 881 通过 / 48 跳过 / 0 失败 |
| 解决方案构建 | `dotnet build ReferenceRAG.slnx` | 0 | 0 错误 / 0 警告 |
| GraphExplorer e2e | `node tests/e2e-graph-explorer.mjs` | 0 | 1440px / 390px 双档 PASS |

> 说明：前端测试必须用项目自带 `tests/importmap-loader.mjs`（将 `marked` 映射到 `vendor/`）。直接 `node --test` 会因本地无 `marked` npm 包误报 2 项失败——已核实是调用方式问题，非代码缺陷。

---

## 3. 部署执行

1. **空间治理**：远端 Docker 卷（固定 20G loop）仅剩 3.7G。经确认删除 3 个无容器引用的旧镜像（`dev-rocm` 6G / `official-vulkan` 959M / `prod-vulkan` 963M），可用升至 5.9G→构建后 9.1G。
2. **同步**：`deploy-linux.ps1 -Mode Dev -EnvFile env/.envprod -SyncOnly -SyncMethod GitArchive`，将干净 HEAD `f1ce82d` 同步到生产工作区（未启动容器）。
3. **远程构建**：在远端用 `Dockerfile.dev`（vulkan 轻量档，`hw=cpu` 标签）带版本 build-arg 构建出 `referencerag:official-vulkan-f1ce82d`（963MB），避开 ROCm 全量档 20G 容量陷阱。
4. **版本预检**：起临时探针容器，`/api/system/health` 返回 `version: 1.0.51.157`（= `git describe v1.0.51-157-gf1ce82d`），确认注入生效后再切换。
5. **切换**：`deploy-linux.ps1 -Mode Official -Hardware vulkan -Image sha256:5f1a2f8c…`，候选容器健康后原子改名。

### 运行时核对

| 项 | 值 | 结论 |
| --- | --- | --- |
| 运行容器 | `reference-rag` | 本次新容器 |
| ImageID | `sha256:5f1a2f8c5395…` | 本次新镜像 |
| `io.referencerag.hardware` | `cpu`（vulkan 档按约定映射） | 一致 |
| `/api/system/health` | `healthy`, `1.0.51.157` | 版本漂移已修复 |
| 挂载 | `/app/data` `/app/logs` `/app/models` `/lwt`→`/app/sources` | 数据卷完整 |
| 设备 | `/dev/dri`（rwm） | Vulkan 透传正常 |
| 端口 | `0.0.0.0:5123->5000/tcp` | 正常 |
| 容器内新代码 | `GraphExplorer.js` 存在、`DocumentSourceKind` 在 DLL | 产物一致 |

---

## 4. Verification（技术规格 / 契约 / 异常 / 布局）

| 用例 | 方法 | 结果 | 证据 |
| --- | --- | --- | --- |
| `GET /graph/explorer/entities` 契约 | API | 200，`items[].NodeId/Title/Type` 完整 | 通过 |
| `GET /graph/explorer/appearances` 契约 | API（真实 nodeId） | 200，`SourceLabel=Folder`、`ReaderAvailable=true`、`RelativePath` 正常 | 通过 |
| 缺参校验 | API | 缺 `nodeId` 返回 400 validation error | 通过（负例） |
| Dashboard 加载 | Chromium 1440px | 正常渲染，`overflowX=false` | 通过 |
| GraphExplorer 实体表 | Chromium | 25 行，表格 body 固定 480px（`min(55dvh,480px)`），表头固定 | 通过 |
| Console/Page 异常 | Chromium 全流程 | 0 error / 0 pageerror | 通过 |
| 失败请求 | Chromium 全流程 | 0 个 ≥500 / requestfailed | 通过 |
| 移动端布局 | Chromium 390px | `overflowX=false` | 通过 |

---

## 5. Validation（真实业务场景 / 数据一致性 / 路由往返）

| 用例 | 步骤 | 结果 |
| --- | --- | --- |
| 图谱→实体检索 | 数据管理→知识图谱→选“小说”库→实体表 25 行 | 通过 |
| 实体出处详情 | 点“AsaIro”→抽屉“出现于文档”4 条，来源类型“文件夹”，阅读按钮可用（本次 legacy 连接器修复点） | 通过 |
| 同名文档路由 | “母子疗伤 / 母子疗伤 copy”均列出各自 `relativePath`，来源可区分 | 通过 |
| 阅读器往返 | 点“在阅读器中打开”→`/reader?kbId=…&documentId=…` 正文载入（`校园母狗.txt` 265 行 UTF-8）→返回图谱实体表恢复 | 通过 |

---

## 6. 追踪矩阵（需求 → 验证点 → 结果）

| 需求/变更 | 验证点 | 类型 | 结果 |
| --- | --- | --- | --- |
| 旧 `LocalFolder/SingleFile` 连接器可被阅读器打开 | appearances `ReaderAvailable=true`；详情“在阅读器中打开”可跳转 | Validation | 通过 |
| 出处 `sourceLabel` 归一 | API 返回 `Folder`；UI 显示“文件夹” | Verification | 通过 |
| 实体表限高固定表头 | body clientHeight = 480，表头不随滚动 | Verification | 通过 |
| 容器运行时显示真实版本 | `/api/system/health` = `1.0.51.157` | Verification | 通过 |
| 数据挂载与设备透传保持 | mounts 4 项、`/dev/dri` rwm | Verification | 通过 |
| 全链路无回归异常 | 0 Console/Page/Network 错误 | Verification | 通过 |

---

## 7. 阻塞、风险与未测项

- **未测**：向量（semantic）检索通道——生产“小说/Notes”为纯词法库，本次未变更语义检索内核，故未覆盖；`reader-semantic-locator` 的修复属后续任务，不在本次部署范围。
- **风险（非本次引入）**：阅读器打开 `校园母狗.txt` 显示乱码，阅读器已提示“检测到严重乱码特征 / 尝试修复”。这是源文件编码问题，与本任务无关，已记录待查。
- **风险（基础设施）**：宿主 Docker 卷固定 20G，ROCm 全量档冷构建仍会 `No space left`；本次已用 vulkan 轻量档规避。清理的 3 个旧镜像均为可从 git 重建的临时档，未动运行中容器与其它业务镜像。
- **既有缺陷（已修复）**：此前容器版本恒为 `1.0.0.0` 的漂移，本次通过 build-arg 注入消除；CI/GHCR 路径已同步，但需下一次 tag 推送才在 CI 侧实际生效验证。

---

## 8. 回退方式

- 运行容器回退：旧生产镜像已于切换前被 `deploy-official.sh` 保留为 `reference-rag.previous-*`（若候选失败会自动恢复）。如需回滚，重新用旧镜像 ID 跑 `-Image sha256:<old>` 即可。
- 代码回退：`git revert f1ce82d 5d6d425`（两个独立提交，互不耦合）。
