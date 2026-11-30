# OCR `filePath` CIFS 误拒与 `LocalVlm` 思维链泄漏深度调研、架构方案与反回归门禁设计

> **文档状态**: 调研与方案设计已完成（待评审执行）  
> **关联部署基线**: `v1.0.51+113`（容器 `referencerag:deploy-a7050fd71d14`，提交 `a7050fd`）  
> **核心问题**:  
> 1. **P1 缺陷一（跨平台文件系统语义泄漏）**：在 Linux 容器挂载 CIFS（`mapposix`）数据源的场景下，`filePath` 模式通过 REST 与 MCP 调用 **100% 触发 `path_denied`（HTTP 403）**；全仓审计发现同类裸 `FileAttributes.ReparsePoint` 误判共 **6 个生产文件 / 13 处调用点**，而另一端 `SourceScopedFileAccessPolicy` 与 `FileSystemController` 读接口则完全缺少符号链接逃逸校验。  
> 2. **P1 缺陷二（非对话任务思维链协议混用）**：当通用 OCR 路由到 `LocalVlmOcrAdapter`（如 `Qwen3.5-0.8B`）时，`fullText` 与 `lines` 混入原始 `<think>...</think>` 推理过程，且强制思维链推理会额外消耗小模型 Token 与推理时延、甚至因 `MaxTokens` 截断导致剥离后结果为空。  
> 3. **环境性与契约性关联项核查**：`rapid_ocr`（`pp-ocrv4-mobile`）未随容器镜像预置安装（`installedFiles: []`）、`OcrExternalImageFetcher` 严格禁代理直连引发的部分外网超限，以及 MCP `ocr_recognize_image` 的 `RiskLevel = "Execute"`（`readOnlyHint: false`）在只读客户端触发 `tool_read_only_denied` 的设计边界澄清。

---

## 1. 问题现象与代码链路实证

### 1.1 现场复现事实核对

基于 `1.0.51.113` 正式环境的实测反馈与源码逐行核对，各通道行为差异如下：

| 调用通道 / 工具 | 实际执行路径 | 对 CIFS 源内图片/文件的表现 | 原因（源码实证） |
|---|---|---|---|
| MCP `ocr_recognize_image(filePath=...)` | [`OcrMcpTools.cs#L154-L160`](../Host/ReferenceRAG.ApiHost/McpTools/OcrMcpTools.cs#L154-L160) → `OcrImageInput.ReadPathAsync` | **100% 失败**（`path_denied`） | `OcrImageInput.ReadPathAsync` 在祖先链循环第 0 轮检查目标文件本身 `(File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0` 命中即抛 `FileAccessDeniedException` |
| REST `POST /api/ocr/recognize`（JSON `{ "filePath": ... }`） | [`OcrController.cs#L233-L239`](../Host/ReferenceRAG.ApiHost/Controllers/OcrController.cs#L233-L239) → [`ResolveInputBytesAsync#L708`](../Host/ReferenceRAG.ApiHost/Controllers/OcrController.cs#L708) → `OcrImageInput.ReadPathAsync` | **同样触发 `ReparsePoint` 拒访**（HTTP 403） | 与 MCP 共用同一个 `OcrImageInput.ReadPathAsync` 逻辑 |
| REST `POST /api/ocr/recognize`（Multipart 上传文件 / 原始 Body） | [`OcrController.cs#L201-L209`](../Host/ReferenceRAG.ApiHost/Controllers/OcrController.cs#L201-L209) → `OcrImageInput.ReadStreamAsync` | **正常识别** | 注：源码 `OcrController` 仅有 `[HttpPost("recognize")]`（无 `GET /api/ocr/recognize` 路由）；表单上传直走 `ReadStreamAsync`，不经过 `ReadPathAsync` 路径检查 |
| MCP `read_note_content` / `get_note_outline` | [`KnowledgeFileTools.cs#L360-L382`](../Host/ReferenceRAG.ApiHost/McpTools/KnowledgeFileTools.cs#L360-L382) → `SourceScopedFileAccessPolicy.ResolveAsync` | **正常读取** | [`SourceCatalog.cs#L131-L182`](../Host/ReferenceRAG.ApiHost/McpTools/SourceCatalog.cs#L131-L182) 仅做词法规范化 `FileBrowserPath.Normalize` + `IsWithin`，**完全不检查 `ReparsePoint` 或符号链接** |
| 容器内 `appuser` shell 直读 | Linux VFS `open()` / `read()` | **正常读取** | 普通文件无 POSIX DAC 权限问题，底层 inode 为常规文件而非断裂链接 |
| `LocalVlm`（默认落到 `Qwen3.5-0.8B`） | `OcrService` → [`LocalVlmOcrAdapter.cs#L96-L102`](../Business/ReferenceRAG.Business/Features/Ocr/LocalVlmOcrAdapter.cs#L96-L102) | **识别结果混入 `<think>...</think>`** | Prompt 阶段强行注入 `<think>\n`，消费阶段未剥离思维链 |
| `CloudVlm` | `OcrService` → [`CloudVlmOcrEngine.cs#L177-L191`](../Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/CloudVlmOcrEngine.cs#L177-L191) | 云端非推理视觉模型输出干净 | 若未来配置推理型云端 VLM（内联返回 `<think>`），当前同样缺少剥离防线 |

---

## 2. 根因深挖与全仓同类隐患清点

### 2.1 缺陷一：把 Windows `FileAttributes.ReparsePoint` 当作跨平台“符号链接禁用检查”

#### A. 直接触发点解剖（[`OcrImageInput.cs#L90-L100`](../Host/ReferenceRAG.ApiHost/Services/OcrImageInput.cs#L90-L100)）

```csharp
var current = absolute;
while (true)
{
    if (File.Exists(current) || Directory.Exists(current))
    {
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            throw new FileAccessDeniedException(denied);
    }
    if (string.Equals(current, matchedRoot, ...)) break;
    current = Path.GetDirectoryName(current) ?? throw new FileAccessDeniedException(denied);
}
```

这里同时存在**四个工程缺陷**：

1. **跨平台语义错配（CIFS `mapposix` 误杀）**：在 Windows NTFS 上，重解析点（Reparse Point）涵盖符号链接（`IO_REPARSE_TAG_SYMLINK`）、目录联接点/Junction（`IO_REPARSE_TAG_MOUNT_POINT`）、挂载点、OneDrive 占位文件等；而在 Linux 上挂载 Windows/NAS 共享目录（SMB/CIFS，现代内核默认启用 `mapposix` 映射特殊字符并由 `cifs.ko` 翻译 SMB 文件属性 `ATTR_REPARSE` 与元数据）或特定虚拟化文件系统（WSL DrvFS / FUSE）时，.NET 运行时通过 `File.GetAttributes` 读取的标志位会将 SMB 文件条目暴露为 `FileAttributes.ReparsePoint`，但该文件并非 POSIX 符号链接（`FileInfo.LinkTarget == null`、`ResolveLinkTarget(...) == null`）。由于 `while` 循环第一轮检查的就是文件本身 `absolute`，导致合法文件 **100% 误命中并在第 96 行抛 `FileAccessDeniedException`**。
2. **错误掩盖导致诊断盲区**：第 96 行抛出的异常文案与“越界访问/无权访问数据源”完全一致（`"图像路径不在当前调用者可访问的数据源或授权目录内。"`），且全方法**未记录任何 `ILogger` 告警日志**（静态类未注入日志），线上难以一眼区分是权限配置错误、路径越界还是重解析点误拦截。
3. **悬空符号链接检查缺口**：第 93 行先调用 `File.Exists(current) || Directory.Exists(current)`，而对目标不存在的**悬空符号链接（Dangling Symlink）**，`Exists` 返回 `false`，反而绕过了 `ReparsePoint` 检查（虽随后 `File.OpenRead` 会抛 `FileNotFoundException` 并被 MCP 映射为 `not_found` 而非 `path_denied`，语义不一致）。
4. **策略割裂（一端过度误杀，另一端完全裸奔）**：`OcrImageInput` 严格拒止所有 `ReparsePoint`，但同源的 [`SourceScopedFileAccessPolicy`](../Host/ReferenceRAG.ApiHost/McpTools/SourceCatalog.cs#L131-L182) 和 [`FileSystemController`](../Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs#L280-L380) 读接口却只做词法前缀 `IsWithin`，对数据源目录内刻意放置的向外符号链接（例如 `ln -s /app/data/appsettings.json leak.md`）**没有任何链接目标校验**。

#### B. 全仓同类 `ReparsePoint` 隐患全量审计表

经全局检索（覆盖 `Host`、`Business`、`Infrastructure`、`tests` 全部 C# 源码），共有 **6 个生产文件 / 13 处调用点** 直接裸用 `FileAttributes.ReparsePoint`，另有 **2 组文件访问通道** 完全缺少符号链接检查：

| 序号 | 文件与行号 | 所属层级 | 当前行为 | 在 CIFS（`mapposix`）或跨平台下的影响 |
|---|---|---|---|---|
| 1 | [`Host/ReferenceRAG.ApiHost/Services/OcrImageInput.cs#L95`](../Host/ReferenceRAG.ApiHost/Services/OcrImageInput.cs#L95) | Host | `ReadPathAsync` 自叶向根检测 `ReparsePoint`，命中即拒 | **P1 已实证**：OCR `filePath` 输入 100% 返回 `path_denied` / 403 |
| 2 | [`Infrastructure/.../FileSystem/ManagedFileSearchEngine.cs#L330`](../Infrastructure/ReferenceRAG.Infrastructure/Features/FileSystem/ManagedFileSearchEngine.cs#L330) | Infrastructure | `ResolveExactFile` 逐段检查 `File.GetAttributes(current).HasFlag(ReparsePoint)`，命中返回 `null` | 对 CIFS 挂载源内的精确 `filePath` 检索（`search_file_content(filePath=...)`）会悄悄返回空/失败 |
| 3 | [`Infrastructure/.../Connectors/FolderFileInventory.cs#L95`](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Connectors/FolderFileInventory.cs#L95) | Infrastructure | `Capture` 枚举条目时 `if ((attributes & ReparsePoint) != 0) continue;` | 当 CIFS 文件携带 `ReparsePoint` 标志时，文件盘点会静默跳过这些文件 |
| 4 | [`Infrastructure/.../Connectors/FolderFileInventory.cs#L146`](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Connectors/FolderFileInventory.cs#L146) | Infrastructure | `EnsureRegularDirectory` 检查 `(attributes & (Directory \| ReparsePoint)) != Directory` | 若数据源根或上级祖先携带 `ReparsePoint`（如部分 NTFS Junction / 挂载边界），整个源快照报错不可用 |
| 5 | [`Infrastructure/.../Jobs/FolderReconciliation.cs#L231`](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/FolderReconciliation.cs#L231) | Infrastructure | `VerifyDiskPath` 逐段判定 `(attributes & ReparsePoint) != 0` 直接返回 `false` | 增量对账会把磁盘上仍存在但带 `ReparsePoint` 标志的文件误判为不可信/缺失，影响向量库与磁盘一致性 |
| 6 | [`Business/.../Indexing/Services/IndexService.cs#L352,356,379,389`](../Business/ReferenceRAG.Business/Features/Indexing/Services/IndexService.cs#L352-L389) | Business | `IsLexicalFileAllowed` 与 `EnumerateLexicalFiles` 拒绝并跳过 `ReparsePoint` | 词法检索/索引允许判定与枚举会漏掉携带该标志的 SMB 文件 |
| 7 | [`Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs#L785,789,797`](../Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs#L785-L797) | Host | `BuildDirectoryZip` 跳过 `ReparsePoint` 目录与文件 | 文件夹打包下载遇到带 `ReparsePoint` 标志的 CIFS 文件会静默打包出“仅有空目录、无文件”的 ZIP |
| 8（反面缺口） | [`Host/ReferenceRAG.ApiHost/McpTools/SourceCatalog.cs#L131-L182`](../Host/ReferenceRAG.ApiHost/McpTools/SourceCatalog.cs#L131-L182) & [`FileSystemController.cs#L280-L380`](../Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs#L280-L380) | Host | `SourceScopedFileAccessPolicy` 与 `read-text/read-range/metadata` 无符号链接检查 | 允许词法位于源内但目标指向源外（如系统密钥或配置）的真实符号链接，存在符号链接逃逸面 |
| 9（既有单测约束） | [`tests/ReferenceRAG.Tests/FolderFileInventoryTests.cs#L120-L166`](../tests/ReferenceRAG.Tests/FolderFileInventoryTests.cs#L120-L166) | Tests | `Capture_RejectsARootReachedThroughAnAlias` 显式用 Windows NTFS **Junction** 与 Linux Symlink 测试别名拦截 | **关键约束**：修改 `ReparsePoint` 判断时，Windows 上必须继续准确识别 **NTFS Junction**，绝不能简单删除或只判断 Windows Symlink |

> **关键测试空白发现**：全库检索证实，[`OcrImageInput.ReadPathAsync`](../Host/ReferenceRAG.ApiHost/Services/OcrImageInput.cs#L45) 与 [`LocalVlmOcrAdapter`](../Business/ReferenceRAG.Business/Features/Ocr/LocalVlmOcrAdapter.cs#L19) 当前在 `tests/` 目录下 **没有任何单元测试覆盖**（[`OcrPackageGateTests.cs#L29`](../tests/ReferenceRAG.Host.Tests/OcrPackageGateTests.cs#L29) 只测了不在源内的路径，[`OcrCustomApiAndMcpTests.cs#L651`](../tests/ReferenceRAG.Host.Tests/OcrCustomApiAndMcpTests.cs#L651) 只用 `StubAdapter` 测了 `base64Data`）。

---

### 2.2 缺陷二：`LocalVlmOcrAdapter` 思维链泄漏的双重根因

问题不仅是“输出忘调用 `StripThoughtBlocks`”，而是 **上游强行激活思考 + 下游未剥离残留** 的双重链路耦合所致：

```text
OcrService.RecognizeAsync
  └─▶ LocalVlmOcrAdapter.RecognizeAsync (未传递 EnableThinking=false，MaxTokens 默认 2048)
        └─▶ MafChatService / IChatClient.GetResponseAsync([userMessage], chatOptions)
              └─▶ LocalLlamaChatClient.GetStreamingResponseAsync (L377)
                    └─▶ ChatToolCallingHelper.BuildChatMlPrompt (L114-120, L179-181)
                          ├─ isReasoningModel 匹配 qwen3.5 / deepseek-r1 / r1-distill
                          └─ 强制将 assistantTrigger 设为 "<|im_start|>assistant\n<think>\n"
                    └─▶ LocalLlamaChatClient (L482-490)
                          └─ 检测 prompt.EndsWith("<think>\n") → 首帧主动输出 TextContent("<think>\n")
              └─▶ 推理输出: "<think>\n...\n</think>\n\n真实OCR文本"（或超限时尚未闭合 "</think>"）
        └─▶ LocalVlmOcrAdapter (L97): var text = response.Text?.Trim() ?? string.Empty;  ❌ 原样拆行返回
  └─▶ OcrService.RecognizeAsync (L260-290): FilterLines → _formatter.Format → _cache.Set  ❌ 污染结果还被缓存！
```

逐点剖析如下：

1. **Prompt 构造层无差别强推 `<think>` 触发器**：[`ChatToolCallingHelper.BuildChatMlPrompt`](../Business/ReferenceRAG.Business/Features/Chat/Services/ChatToolCallingHelper.cs#L114-L181) 为适配 Web 对话气泡展示了思维链，对所有 `qwen3.5` / `qwen35` / `qwen3_5` / `deepseek-r1` 模型无条件注入 `"<|im_start|>assistant\n<think>\n"`；[`LocalLlamaChatClient.GetStreamingResponseAsync`](../Business/ReferenceRAG.Business/Features/Chat/Services/LocalLlamaChatClient.cs#L482-L490) 只要看到该结尾就强行前置吐出 `<think>\n`。对交互式对话这是预期行为，但对 **OCR 转录与结构化抽取（`prompt` / `json`）** 是双重伤害：
   - **性能与成本灾难**：0.8B 视觉模型本就处于端侧算力紧约束，强制进入思考模式会导致推理延迟放大数倍；
   - **空结果风险**：若调用方设置较小 `maxTokens`（例如 `256`~`512`）或复杂图片触发长 CoT，推理耗尽 `MaxTokens` 时模型尚未吐出 `</think>` 就触发 EOS，即便后期加了正则剥离，也会因 `StripThoughtBlocks` 清除未闭合块而得到 **空字符串**！
2. **适配器消费层与核心门面层双重缺位**：[`LocalVlmOcrAdapter.cs#L96-L105`](../Business/ReferenceRAG.Business/Features/Ocr/LocalVlmOcrAdapter.cs#L96-L105) 与 [`CloudVlmOcrEngine.cs#L177-L191`](../Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/CloudVlmOcrEngine.cs#L177-L191) 均直接消费原始文本，而 [`OcrService.cs#L259-L268`](../Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Services/OcrService.cs#L259-L268) 在 `PostProcessing` 阶段也未调用任何推理标签清洗器。
3. **现有 `StripThoughtBlocks` 复用受阻与边界缺失**：
   - **架构分层阻塞**：[`ChatToolCallingHelper.StripThoughtBlocks`](../Business/ReferenceRAG.Business/Features/Chat/Services/ChatToolCallingHelper.cs#L262-L281) 定义在 `ReferenceRAG.Business` 中，而 `OcrService` 与 `CloudVlmOcrEngine` 位于底层 `ReferenceRAG.Core`（[`ReferenceRAG.Business.csproj`](../Business/ReferenceRAG.Business/ReferenceRAG.Business.csproj) 引用 `ReferenceRAG.Infrastructure.csproj`，`Core` 无法逆向依赖 `Business`）。
   - **孤立闭合标签盲区**：现行正则只处理“成对 `<think>...</think>`”及“未闭合的 `<think>...$` 尾部”。若外部或模板预填了前缀 `<think>` 而返回正文只包含 `思考内容...\n</think>\n\n正文`（缺省开头 `<think>` 的孤立闭合 `</think>`），现有正则会**原封不动漏掉前半段思考内容**。
   - **未利用 MEAI 原生推理内容分离类型**：[`OpenAiToolCallSanitizingHandler.cs#L130-L159`](../Business/ReferenceRAG.Business/Features/Chat/Services/OpenAiToolCallSanitizingHandler.cs#L130-L159)（及非流式 [`#L252-L266`](../Business/ReferenceRAG.Business/Features/Chat/Services/OpenAiToolCallSanitizingHandler.cs#L252-L266)）在对话通道故意把 OpenAI 兼容接口的 `reasoning_content` 塞回 `<think>...</think>`（供前端展示），而 `CloudVlmOcrEngine` 未接管 `reasoning_content` 且对 `content` 中的 `<think>` 零防御；在 `Microsoft.Extensions.AI` (`10.10.0`) 中，`ChatResponse.Messages` 可能同时承载 `TextReasoningContent` 与 `TextContent`。

---

### 2.3 环境性与协议契约关联项核查

1. **`rapid_ocr`（`pp-ocrv4-mobile`）未预下载**：
   - [`RapidOcrOnnxEngine.cs#L76-L83`](../Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/RapidOcrOnnxEngine.cs#L76-L83) 的 `IsAvailable` 依赖 [`OcrModelPackage.IsInstalled`](../Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Domain/OcrModelPackage.cs#L46-L50) 严格校验 4 个资产（`det`/`cls`/`rec` `.onnx` + `ppocr_keys_v1.txt`）的文件存在性与精确字节数（`pp-ocrv4-mobile` 共 16.2 MB，`pp-ocrv4-server` 共 204.5 MB）。
   - 检查 `support/deploy/docker/Dockerfile*` 与 `docker-entrypoint.sh`，镜像仅创建了 `/app/models` 挂载目录（由 `compose*.yml` 映射到宿主机目录），未在构建期或启动期自动拉取轻量模型包。因此全新部署环境中 `installedFiles: []`、`rapid_ocr` 返回 `IsAvailable: false`，仅靠后续手动调用 `POST /api/ocr/packages/pp-ocrv4-mobile/download`（走 [`OcrPackageInstaller.cs`](../Host/ReferenceRAG.ApiHost/Services/OcrPackageInstaller.cs) 带 SHA-256 校验拉取）才能激活端侧引擎。
2. **外网图片个别域名超限与 SSRF 策略关系**：
   - [`OcrExternalImageFetcher.cs#L53-L57`](../Host/ReferenceRAG.ApiHost/Services/OcrExternalImageFetcher.cs#L53-L57) 出于安全红线明确设置 `UseProxy = false`（防止代理绕过 `ConnectCallback` 的私有/回环网段 IP 拦截）与 `ConnectTimeout = TimeSpan.FromSeconds(5)`。因此部署所在容器对外部被墙或 TLS 受限主机出现 5.1s 连接超时，与已观察到的 5s `ConnectTimeout` 完全吻合，属容器网络策略与 SSRF 安全边界的正常行为。
3. **AITool 侧 `readOnly=true` 触发 `tool_read_only_denied`**：
   - [`McpCatalogRegistry.cs#L220-L231`](../Infrastructure/ReferenceRAG.Infrastructure/Features/Security/McpCatalogRegistry.cs#L220-L231) 将 `OcrListProfiles` 标记为 `RiskLevel = "Read"`，而将 `OcrRecognizeImage` 标记为 `RiskLevel = "Execute"`（对应 REST 作用域 `ocr:recognize`）；[`RagWebHostExtensions.cs#L140`](../Host/ReferenceRAG.ApiHost/Extensions/RagWebHostExtensions.cs#L140) 启动时将 `RiskLevel` 写入工具元数据并由 `McpHelper.Core (2.4.0)` 投影为 MCP `ToolAnnotations`（`readOnlyHint`）。
   - 虽然 OCR 本身不修改知识库数据库或磁盘文件（仅写临时内存 LRU 缓存），但它允许发起受控外网 HTTP 请求（`imageUrl`）及触发计费云端 VLM/本地算力消费（本地并发槽位限流 `MaxLocalConcurrency = 2`），因此归类为 `"Execute"`（`readOnlyHint: false`）促使只读沙箱/客户端走审批流程，具有明确的成本与出网控制依据（详见 3.3 节业界规范对比）。

---

## 3. 现有库、.NET 运行时能力与业界主流方案调研

### 3.1 跨平台文件系统链路校验与路径沙箱方案

#### A. .NET 10 BCL 原生能力与现有第三方库盘点
1. **`.NET 6+ / .NET 10` BCL 原生符号链接 API（零额外依赖）**：
   - `FileSystemInfo.LinkTarget`（`new FileInfo(path).LinkTarget` / `new DirectoryInfo(path).LinkTarget`）：直接通过底层 `readlink`（Unix）或 `FSCTL_GET_REPARSE_POINT`（Windows `IO_REPARSE_TAG_SYMLINK` / `IO_REPARSE_TAG_MOUNT_POINT`）解析链接目标。**关键特性**：
     - 对 Linux 普通文件（含 CIFS `mapposix` 暴露 `ReparsePoint` 标志的常规 SMB 文件），`LinkTarget` 严格返回 **`null`**；
     - 对 Linux POSIX 符号链接（含目标不存在的悬空链接），`LinkTarget` 返回 **非 `null` 目标字符串**；
     - 对 Windows NTFS 符号链接与 **NTFS 目录联接点（Junction）**，`LinkTarget` 同样返回 **非 `null` 目标字符串**（不需管理员特权即可测试覆盖）；对 Windows OneDrive 占位等非链接重解析点，`LinkTarget` 返回 **`null`**。
   - `File.ResolveLinkTarget(path, returnFinalTarget: true)` / `Directory.ResolveLinkTarget(path, returnFinalTarget: true)`：跨平台多跳追踪最终物理目标（Windows 上限 63 跳，Unix 上限 40 跳），可防止多层嵌套/相对路径链接逃逸。
   - `File.OpenHandle`（`SafeFileHandle`）：支持以句柄方式安全打开，配合系统能力降低检查后使用（TOCTOU）竞态风险。
   - `UnixFileMode`（`File.GetUnixFileMode` on .NET 7+）：可辅助获取 POSIX `SymbolicLink` 模式做诊断日志。
2. **已有及开源生态库评估**：
   - `Microsoft.Extensions.FileProviders.PhysicalFileProvider`：ASP.NET Core 官方明确声明 **不可用作对抗符号链接逃逸的安全沙箱**（会跟随 root 内的符号链接读到外部文件），不适合直接用于安全边界校验。
   - `System.IO.Abstractions`（`TestableIO`）：对单元测试虚拟文件系统友好，但生产实现仍透传原生 `System.IO`，未内置防符号链接沙箱或 CIFS 属性兼容层，引入意义低于在 `ReferenceRAG.Core` 抽象一个轻量的内部端口（Adapter Pattern：`IFileSystemLinkProbe`）并配内存测试替身。

#### B. 业界主流路径与符号链接防御方案对比

| 方案路线 | 安全性（防逃逸/防成环） | Linux CIFS / 云盘兼容性 | Windows Junction 兼容性 | 性能与复杂度 | 评价 |
|---|---|---|---|---|---|
| **方案 1：裸查 `FileAttributes.ReparsePoint`**（当前 `OcrImageInput` 等 6 处） | 拦截所有重解析点（含非链接类），但 `Exists` 前置导致悬空链接行为不一致 | **差（误杀 CIFS `mapposix` 普通文件）** | 兼容 | $O(depth)$ 次 stat | ❌ **已引发 P1 故障，必须淘汰** |
| **方案 2：纯词法 `Path.GetFullPath + StartsWith`**（当前 `SourceScopedFileAccessPolicy`） | ❌ **无法防御源目录内已存在的符号链接指向 `/etc` 或配置密钥** | 不受 CIFS 属性干扰 | 不拦截 Junction | 最快 | ⚠️ **缺链接逃逸防线，不可单独依赖** |
| **方案 3：策略化 `SafePathGuard`（`LinkTarget != null` + `ResolveLinkTarget(true)` 边界判定）** | ✅ 可按场景配置策略：`RejectAnyLink`（防盘点成环）或 `ResolveAndContain`（解析最终实体必须在 `allowedRoots` 内），且覆盖悬空链接 | ✅ **CIFS 普通文件 `LinkTarget == null` 零误杀** | ✅ **`LinkTarget != null` 原生捕获 Junction 与 Symlink** | $O(depth)$ 次 `readlink`/`lstat`，轻量无外部依赖 | ✅ **推荐标准方案** |
| **方案 4：全内核句柄锚定（Linux `openat2(RESOLVE_IN_ROOT)` + Win32 `GetFinalPathNameByHandle` P/Invoke）** | 最高（抗极端 TOCTOU 竞争） | ✅ | ✅ | 需维护 P/Invoke 与平台特定 fd 递归打开 | ⏳ 本系统文件均位于管理员配置的可信源内，成本偏高，可在关键读点结合 `File.OpenHandle` 渐进增强 |

---

### 3.2 推理模型（Reasoning VLM/LLM）思维链控制与清洗方案

#### A. 业界主流实践调研

1. **Qwen3 / Qwen3.5 与 `llama.cpp` 非思考模式约定**：
   - Qwen3 / Qwen3.5 原生 Jinja 聊天模板通过 `enable_thinking` 控制思考模式：当需要关闭思维链以追求低延迟和确定性抽取时，模板向助手起始位填入空思考块 **`<|im_start|>assistant\n<think>\n\n</think>\n\n`**，引导模型直接生成最终回答；`llama.cpp` 在服务端亦通过 `--chat-template-kwargs '{"enable_thinking":false}' --jinja` 控制。
2. **vLLM 与 OpenAI 兼容生态**：
   - vLLM 部署推荐配合 `--reasoning-parser qwen3` / `deepseek_r1` 将 `<think>...</think>` 剥离进独立响应字段 `reasoning` / `reasoning_content`，保持 `message.content` 纯净；客户端也可按需通过 `extra_body.chat_template_kwargs.enable_thinking` 请求级开关，但需注意**部分严格遵循 OpenAI Schema 的第三方供应商会因未知根字段返回 HTTP 400**，不可无条件盲发。
3. **.NET `Microsoft.Extensions.AI` (`10.10.0`) 原生模型**：
   - MEAI 已提供一等公民 [`TextReasoningContent`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.textreasoningcontent)（与用户可见的 [`TextContent`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.textcontent) 同继承 `AIContent`）及 `ChatOptions.Reasoning`（`ReasoningOptions`），行业最佳实践是在消费端只聚合 `TextContent`（丢弃 `TextReasoningContent`），并对 `TextContent` 内部仍可能由底层推理后端内联输出的标签执行清洗。

#### B. 思维链防泄漏方案对比

| 方案路线 | 延迟与 Token 节省 | 准确性 / 防截断丢失 | 跨引擎覆盖（LocalVlm + CloudVlm） | 回归风险 | 评价 |
|---|---|---|---|---|---|
| **方案 A：仅靠 Prompt 提示“不要思考”** | 差（对预填了 `<think>\n` 的 `BuildChatMlPrompt` 几乎无效） | 低 | 不稳定 | 高 | ❌ 治标不治本 |
| **方案 B：仅在结果侧加正则剥离** | 无优化（依然白白推理数百思考 Token） | 低（小模型 `maxTokens` 用尽未闭合 `</think>` 时清洗后变空串） | 可覆盖展示端 | 中 | ⚠️ 缺源头抑制，仍慢且易空响应 |
| **方案 C：向所有 CloudVlm HTTP 请求硬塞 `enable_thinking=false`** | 可降云端延迟 | 部分供应商不支持或报错 400 | 仅云端 | 中（第三方 OpenAI 兼容网关兼容风险） | ⚠️ 需做成按能力/配置可选开关，不可无条件硬编码 |
| **方案 D：源头抑制 + 核心层统一清洗双防线（推荐）** | ✅ **LocalVlm 默认走非思考触发模板，延迟与 Token 显著下降** | ✅ **杜绝思考耗尽 `maxTokens`，且兼容成对/未闭合/孤立 `</think>`** | ✅ **`LocalVlm` + `CloudVlm` + `OcrService` PostProcessing 全覆盖** | ✅ 低，与 Chat 对话能力正交解耦 | ✅ **推荐标准架构** |

---

### 3.3 MCP `readOnlyHint` 与外部推理工具分类对比

根据 MCP 规范，`readOnlyHint: true` 声明工具“不修改环境状态”；虽可包含只读外部 HTTP 获取（如查询天气），但若伴随持久化变更、计费调用或外部系统动作，业界通常保留 `readOnlyHint: false`（由客户端弹确认或只读策略拦截），仅在客户端明确需要自动只读放行且服务端已封禁高危参数时才标注只读。ReferenceRAG 中：
- `ocr_list_profiles` 为纯配置/状态查询 → `RiskLevel = "Read"`（`readOnlyHint: true`）；
- `ocr_recognize_image` 允许访问外网 `imageUrl` 并触发云端计费 VLM / 本地独占推理槽 → 当前保持 `RiskLevel = "Execute"`（`readOnlyHint: false`）符合安全默认拒绝与算力/费用保护原则；只需在契约文档与报错引导中阐明只读智能体需获审批调用（而不是把一个可发任意外网请求、耗费付费 Token 的执行型工具降级为“只读无害”）。

---

## 4. 当前系统可复用基础设施盘点

按 [`ReferenceRAG.Infrastructure.csproj`](../Infrastructure/ReferenceRAG.Infrastructure/ReferenceRAG.Infrastructure.csproj) → [`ReferenceRAG.Business.csproj`](../Business/ReferenceRAG.Business/ReferenceRAG.Business.csproj) → [`ReferenceRAG.ApiHost.csproj`](../Host/ReferenceRAG.ApiHost/ReferenceRAG.ApiHost.csproj) 的单向依赖拓扑，系统已具备以下可直接复用或轻量重构后复用的组件与包：

| 现有资产 | 位置与版本 | 当前能力 | 本次可直接复用 / 上收方式 |
|---|---|---|---|
| `Microsoft.Extensions.AI` | `10.10.0`（`Directory.Packages.props`） | 提供 `IChatClient`、`ChatOptions`（含 `AdditionalProperties` 与 `Reasoning`）、`TextContent` / `TextReasoningContent` | 直接利用 `ChatOptions` 向 `LocalLlamaChatClient` 传递 `EnableThinking` 抑制信号，无需自造通道接口 |
| `ChatToolCallingHelper.StripThoughtBlocks` | [`ChatToolCallingHelper.cs#L262-L281`](../Business/ReferenceRAG.Business/Features/Chat/Services/ChatToolCallingHelper.cs#L262-L281) | 已有 `<think>` / `<thought>` 成对及未闭合尾部剥离正则及单测 | **上收（Promote）到 `ReferenceRAG.Core`** 并强化孤立闭合标签处理，`ChatToolCallingHelper` 保留薄委托保持向后兼容 |
| `OpenAiToolCallSanitizingHandler` | [`OpenAiToolCallSanitizingHandler.cs#L130-L266`](../Business/ReferenceRAG.Business/Features/Chat/Services/OpenAiToolCallSanitizingHandler.cs#L130-L266) | 已有 SSE 与非流式 `reasoning_content` 识别逻辑 | 作为思维链多格式语义边界的参考与同步测试基准 |
| `OcrService` 状态机与后处理管道 | [`OcrService.cs#L131-L293`](../Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Services/OcrService.cs#L131-L293) | `ResolvingOptions → Preprocessing → CheckingCache → Inferring → PostProcessing → Cached` 五段式管道及 `OcrExecutionStateMachine` | 仅需在 `PostProcessing`（`FilterLines` 之前）注入统一下沉清洗步骤，即保护全部适配器与缓存键结果 |
| `OcrCustomParameters` / `OcrVlmOptions` / `OcrParameterResolver` | [`OcrCustomContracts.cs#L208-L227`](../Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Domain/OcrCustomContracts.cs#L208-L227)、[`OcrParameterResolver.cs`](../Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Services/OcrParameterResolver.cs) | 四级参数合并与强校验责任链 | 如需支持显式开启/关闭推理（如复杂 `JsonSchema` 推理），可直接扩展 `OcrVlmOptions.EnableThinking`（`bool?`），无需重搭参数管道 |
| `ISourceCatalog` 与 `IFileAccessPolicy` | [`SourceCatalog.cs#L34-L182`](../Host/ReferenceRAG.ApiHost/McpTools/SourceCatalog.cs#L34-L182) | 统一合并 `config.Sources` 与 `KB 连接器`，已注册为 Host 单例 | 与 `SafePathGuard` 融合后，让 `KnowledgeFileTools` 与 `OcrImageInput` 真正共用同一套源解析 + 链接校验沙箱 |
| `OcrPackageInstaller` & `OcrModelPackage` | [`OcrPackageInstaller.cs`](../Host/ReferenceRAG.ApiHost/Services/OcrPackageInstaller.cs)、[`OcrModelPackage.cs`](../Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Domain/OcrModelPackage.cs) | 内置带 SHA-256 与字节长度强校验的模型下载安装器 | 运维或启动脚本可直接触发安装 `pp-ocrv4-mobile`（16.2 MB），无需自研下载机制 |

---

## 5. 具体架构修复方案

### 5.1 模块 A：Core 层统一跨平台路径与符号链接守卫（`SafePathGuard`）

**架构定位**：利用 **策略模式（Strategy Pattern）+ 适配器模式（Adapter Pattern）**，下沉至 `ReferenceRAG.Infrastructure`（命名空间 `ReferenceRAG.Core.Features.Security` 或 `ReferenceRAG.Core.Features.FileSystem`），供 `Infrastructure`、`Business` 与 `Host` 共享，彻底消除 6 个文件各自实现 `ReparsePoint` 的散落状态。

#### 1. 核心接口与适配器抽象

```csharp
public enum SymlinkGuardMode
{
    /// <summary>拒绝路径及祖先链上任何真实符号链接/NTFS Junction（防盘点成环、严格目录隔离）</summary>
    RejectAnyLink = 0,
    /// <summary>允许合法链接，但强制 ResolveLinkTarget(returnFinalTarget: true) 最终实体仍位于授权根内</summary>
    ResolveAndContain = 1
}

public interface IFileSystemLinkProbe
{
    bool Exists(string path, out bool isDirectory);
    /// <summary>返回真实链接目标（Unix readlink 或 Windows Symlink/Junction 目标）；普通文件/CIFS常规条目/云占位返回 null</summary>
    string? GetLinkTarget(string path, bool isDirectory);
    string? ResolveFinalTarget(string path, bool isDirectory);
}
```

- **默认系统探测器 `NativeFileSystemLinkProbe` 实现要点**：
  1. **绝不再直接使用 `(File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0` 判定符号链接！**
  2. 直接通过 `var info = isDirectory ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);` 读取 `info.LinkTarget`：
     - Linux CIFS（`mapposix`）常规文件/目录：`LinkTarget` 为 `null` → **正常放行**；
     - Linux POSIX 符号链接（含悬空链接）：`LinkTarget` **非 `null`**（`FileInfo.LinkTarget` 在目标是坏链接时仍可读出目标字符串！）；
     - Windows NTFS Symlink 与 NTFS Junction（目录联接点）：`LinkTarget` **均非 `null`** → 完美通过 [`FolderFileInventoryTests.Capture_RejectsARootReachedThroughAnAlias`](../tests/ReferenceRAG.Tests/FolderFileInventoryTests.cs#L120) 等所有 Junction 门禁；
     - Windows OneDrive/SMB 非链接重解析点：`LinkTarget` 为 `null` → 避免误伤。
  3. 对悬空链接兜底检查：由于 `File.Exists(danglingLink)` 为 `false`，在 `SafePathGuard` 逐段检查时先尝试读取 `info.LinkTarget`（捕获 `IOException` / `UnauthorizedAccessException` 作为拒绝安全边界），确保 **悬空符号链接在路径检查阶段即明确被拒（归类 `PathDenied`）**，而非逃逸到底层 `FileStream` 变成 `NotFound`。

#### 2. 全仓 6+1 处改造落地映射

| 目标组件 | 修复策略与改造要点 |
|---|---|
| `OcrImageInput.ReadPathAsync`（`OcrImageInput.cs:90-103`） | 接入 `SafePathGuard`，使用 `SymlinkGuardMode.ResolveAndContain`（或 `RejectAnyLink`；推荐 **`ResolveAndContain`**：只要 `LinkTarget` 为 `null` 直接过；若确实存在人为设置的源内相对链接，解析最终真实目标仍严格校验落在 `matchedRoot` / `allowedRoots` 沙箱内，绝不允许指向外部！）。同时在拒访分支写入结构化 `ILogger.LogWarning`（区分 `OutOfRoot` / `ForbiddenScope` / `SymlinkEscaped`），对外保持统一脱敏报错 `denied`。最后读取打开流时使用 `File.OpenHandle(verifiedPath, FileMode.Open, FileAccess.Read, FileShare.Read)` 包裹为 `FileStream`。 |
| `SourceScopedFileAccessPolicy`（`SourceCatalog.cs:131-182`）与 `FileSystemController`（`read-text`/`read-range`/`metadata`） | 补齐同等层级的 `SafePathGuard(SymlinkGuardMode.ResolveAndContain)` 检查！确保 `read_note_content` / `get_note_outline` / REST 文件接口在 **不误伤 CIFS 文件的前提下**，消除原先纯词法检查的符号链接逃逸盲区。 |
| `ManagedFileSearchEngine.ResolveExactFile`（`:330`） | 将 `File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)` 替换为 `SafePathGuard` 逐段链接检查（CIFS 普通文件恢复可用）。 |
| `FolderFileInventory.Capture` / `EnsureRegularDirectory`（`:95, 146`） | 将节点跳过与 `EnsureRootIsRegular` 统一接入 `SafePathGuard(RejectAnyLink)`：目录遍历避免符号链接/Junction 成环，常规 CIFS 文件不再被静默忽略；并保留 `IFileSystemLinkProbe` 重载以便单元测试直接注入 Mock 门禁。 |
| `FolderReconciliation.VerifyDiskPath`（`:231`） | 替换为 `SafePathGuard.IsRegularSegmentChain(...)`，避免 CIFS 挂载下增量对账误将存在文件判失。 |
| `IndexService.IsLexicalFileAllowed` / `EnumerateLexicalFiles`（`:352-389`） | 统一替换为 `SafePathGuard(RejectAnyLink)`，确保词法检索源统计与物理文件盘点口径一致。 |
| `FileSystemController.BuildDirectoryZip`（`:785-797`） | 替换目录/文件 `ReparsePoint` 检查为 `SafePathProbe.IsLink(fsInfo)`，恢复 CIFS 目录 ZIP 打包完整性同时继续防范符号链接成环与越界打包。 |

---

### 5.2 模块 B：VLM 思维链“源头抑制 + 核心清洗”双防线设计

采用 **策略模式（非思考 vs 思考 Prompt 触发）+ 责任链后处理（核心层统一剥离）**：

#### 1. 核心层新增公共能力 `ReasoningOutputSanitizer`（位于 `ReferenceRAG.Core`）

从 `Business` 层上收并增强 `StripThoughtBlocks`，覆盖四类真实畸形输出：
1. **成对完整标签**：`<\s*(?:think|thought|reasoning)\b[^>]*>[\s\S]*?<\s*/(?:think|thought|reasoning)\s*>`（含大小写与可选属性）。
2. **未闭合尾部标签（截断残留）**：`<\s*(?:think|thought|reasoning)\b[^>]*>[\s\S]*$`。
3. **孤立闭合前导块（Prompt 预填 `<think>` 场景）**：若文本开端不包含开放 `<think>` 但出现 `</think>` / `</thought>`，仅当其前文（开头至第一个闭合标签）处于前置思考区域（不包含 JSON 起始 `{` 或明确闭合结构，且命中 `<\s*/(?:think|thought)\s*>`）时，剥离起始至 `</think>\s*`。
4. **MEAI 结构化消息内容过滤**：提供辅助方法 `ExtractVisibleText(ChatResponse? response)`：若 `Message.Contents` 包含多个 `AIContent`，**忽略所有 `TextReasoningContent`**，仅拼接 `TextContent`，然后再执行上述标签剥离。

> **副作用防护设计**：切勿直接剥离正文内部仅出现作为普通代码文本的极罕见转义字符；并且当清洗前非空但清洗后变为空白时，在 `LocalVlmOcrAdapter` / `OcrService` 中准确记录日志（例如 `"推理输出仅含未闭合思维链，已触发清洗为空"`），避免无声丢失故障线索。

#### 2. 源头抑制：LocalVlm / ChatML 非思考开关（`LocalLlamaChatClient` + `ChatToolCallingHelper`）

- 在 [`ChatToolCallingHelper.BuildChatMlPrompt`](../Business/ReferenceRAG.Business/Features/Chat/Services/ChatToolCallingHelper.cs#L105-L182) 增加可选参数 `bool enableThinking = true`（保持默认值 `true`，**100% 保留 Web 对话原有的思维链交互体验**）：
  ```csharp
  var assistantTrigger = isPhi
      ? "<|assistant|>\n"
      : (isReasoningModel
          ? (enableThinking
              ? "<|im_start|>assistant\n<think>\n"
              : "<|im_start|>assistant\n<think>\n\n</think>\n\n")
          : "<|im_start|>assistant\n");
  ```
- 在 [`LocalLlamaChatClient.GetStreamingResponseAsync`](../Business/ReferenceRAG.Business/Features/Chat/Services/LocalLlamaChatClient.cs#L376-L384) 读取 `ChatOptions`：
  - 若 `options?.AdditionalProperties` 显式传入 `"EnableThinking" == false`（或 `options?.Reasoning?.Effort == ReasoningEffort.None`），则以 `enableThinking: false` 调用 `BuildChatMlPrompt`；
  - 相应地，[`LocalLlamaChatClient.cs#L482`](../Business/ReferenceRAG.Business/Features/Chat/Services/LocalLlamaChatClient.cs#L482) 仅检查 `prompt.EndsWith("<|im_start|>assistant\n<think>\n", ...)` 才首帧发送 `<think>\n`，当 `enableThinking == false` 时结尾为 `</think>\n\n`，**既不会首帧吐 `<think>`，也能让 `Qwen3.5-0.8B` 跳过内部推导直接转录文字**。
- 在 [`LocalVlmOcrAdapter.RecognizeAsync`](../Business/ReferenceRAG.Business/Features/Ocr/LocalVlmOcrAdapter.cs#L90-L105) 构造 `chatOptions`：
  - 默认设置 `chatOptions.AdditionalProperties = new AdditionalPropertiesDictionary { ["EnableThinking"] = options.EnableThinking ?? false }`（默认关闭思考；如后续用户在 `OcrVlmOptions` 显式传入 `enableThinking: true` 用于复杂推理抽取，亦可按需开启）。
  - 获取 `response` 后调用 `ReasoningOutputSanitizer.ExtractVisibleText(response)`，再拆分生成 `lines`。

#### 3. 下游统一兜底防线（`CloudVlmOcrEngine` & `OcrService`）

- **`OcrService.RecognizeAsync`（[`OcrService.cs#L259-L268`](../Infrastructure/ReferenceRAG.Infrastructure/Features/Ocr/Services/OcrService.cs#L259-L268)）**：在进入 `OcrExecutionPhase.PostProcessing` 后、`FilterLines` 与 `_formatter.Format` 与 `_cache.Set` 之前，对 VLM 系引擎输出（`usedAdapter.Capabilities.SupportsPrompt` 或包含 `<think>`/`<thought>`）统一执行 `ReasoningOutputSanitizer.StripReasoningBlocks`，同步清洗 `finalOutput.Text` 与 `finalOutput.Lines`（过滤清洗后为空的行，或由清洗后的 `Text` 重建一致行列表）。
- **`CloudVlmOcrEngine`（[`CloudVlmOcrEngine.cs#L130-L191`](../Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Engines/CloudVlmOcrEngine.cs#L130-L191)）**：
  - 同样接入 `ReasoningOutputSanitizer.StripReasoningBlocks(content)`；
  - 仅在配置层显式允许（或明确已知为 SiliconFlow/vLLM Qwen3 系列端点）时按需附带 `chat_template_kwargs: { enable_thinking = false }`，避免对严格校验 OpenAI Schema 的第三方供应商造成意外 400 拒绝。

---

### 5.3 模块 C：端侧 RapidOCR 环境自愈与运维闭环

针对正式环境 `rapid_ocr` 因缺失权重不可用导致所有低延迟识别全部路由到 VLM 的环境限制：

1. **立即运维闭环（无需发版）**：在正式环境执行一次 `POST /api/ocr/packages/pp-ocrv4-mobile/download`（仅 16.2 MB，`OcrPackageInstaller` 自带 ModelScope 拉取与 SHA-256 原子替换，不中断服务），随后调用 `GET /api/ocr/status` 确认 `installedFiles` 包含 3 个 `.onnx` 且 `rapid_ocr.isAvailable == true`。
2. **容器部署增强建议**：在 [`support/deploy/docker/docker-entrypoint.sh`](../support/deploy/docker/docker-entrypoint.sh) 增加可选环境变量 `PREFETCH_OCR_PACKAGE`（如 `pp-ocrv4-mobile`，非强制阻塞或后台初始化），或将轻量 16 MB `pp-ocrv4-mobile` 模型权重在运维挂载卷初始化脚本中预设，避免新节点启动后端侧 OCR 处于冷缺状态。

---

## 6. 问题本质与同类反回归门禁设计（Gate Specification）

这两类问题本质上分别是：
1. **平台抽象泄漏 + 防线分散（Platform Leakage & Fragmentation）**：把仅在 Windows NTFS 成立的位掩码 `FileAttributes.ReparsePoint` 作为全局“安全符号链接禁用器”复制粘贴到 6 处代码，却又在另外 2 处文件读取链路完全遗漏符号链接检测，且核心 `OcrImageInput.ReadPathAsync` 无单元测试。
2. **交互契约混用（Chat-to-Task Protocol Bleed）**：将面向“前端 UI 展示思维气泡”的 Chat Prompt 触发器不加开关地用于“纯转录/结构化提取”的 OCR 适配器，且缺乏底层核心库级的输出清洗不变量。

为此，按仓内现有 `*GateTests.cs` 规范，建议补充以下 **6 道自动化反回归门禁**（零外部环境依赖，直接纳入 `dotnet test` 必过门禁）：

| 门禁编号与建议位置 | 检查性质 | 门禁不变量与验证用例设计 |
|---|---|---|
| **G-FS-1：裸 `ReparsePoint` 静态源码禁令**<br>`QualityGateContractTests.cs` | 源码静态扫描门禁（参考 `MafChatService` 无 HTTP 环路门禁） | 扫描 `Infrastructure/`、`Business/`、`Host/` 全部 `.cs` 文件：**严禁在 `SafePathGuard` / `NativeFileSystemLinkProbe` 单一封装之外的任何地方出现 `FileAttributes.ReparsePoint`**。彻底封死未来手写重复或误用该标志的回归路径。 |
| **G-FS-2：跨平台文件与链接行为矩阵门禁**<br>`SafePathGuardGateTests.cs` | 行为 + 注入替身矩阵测试 | 1. **Linux CIFS `mapposix` 仿真场景**：通过 `IFileSystemLinkProbe` 桩返回 `Attributes` 模拟无 `LinkTarget` 的常规文件（`LinkTarget == null`），验证 `OcrImageInput.ReadPathAsync`、`ManagedFileSearchEngine`、`FolderFileInventory`、`FolderReconciliation`、`IndexService`、`FileSystemController.BuildDirectoryZip` **100% 放行通过**；<br>2. **真实链接与 Windows Junction 拦截**：真机创建 Windows NTFS Junction / POSIX Symlink（外指越界目录 & 悬空链接 & 循环目录），验证按策略严格拦截（保留 [`FolderFileInventoryTests.Capture_RejectsARootReachedThroughAnAlias`](../tests/ReferenceRAG.Tests/FolderFileInventoryTests.cs#L120) 全绿）；<br>3. **同源前缀混淆与越界**：验证 `/sources/temp-evil/a.png` 无法绕过 `/sources/temp` 白名单。 |
| **G-FS-3：REST 与 MCP 文件路径沙箱一致性门禁**<br>`OcrCustomApiAndMcpTests.cs` + `McpToolContractHardeningGateTests.cs` | 跨通道契约一致性测试 | 验证 `OcrMcpTools.OcrRecognizeImage(filePath)`、`OcrController.Recognize({ filePath })`、`KnowledgeFileTools.ReadNoteContent` 三条路径通道均受统一 `SafePathGuard` + `ISourceCatalog` 约束：外指符号链接一律返回 `path_denied` / 403，源内正常文件（含 CIFS 模拟属性）均一致放行。 |
| **G-OCR-4：VLM 思维链防泄漏输出门禁**<br>`OcrCustomApiAndMcpTests.cs` | 端到端契约行为测试 | 注入包含以下 5 类畸形输出的 Mock VLM 响应至 `LocalVlmOcrAdapter`、`CloudVlmOcrEngine` 与 `OcrService`：<br>① 成对 `<think>...</think>文本`；② `<thought>...</thought>文本`；③ 孤立闭合 `思考...\n</think>\n文本`；④ 未闭合截断 `<think>思考中...`；⑤ 混合 `TextReasoningContent` + `TextContent`。<br>断言 `OcrResult.FullText`、`Lines` 及二次命中的缓存结果中 **均不含 `<think` / `</think>` / `<thought` 与思考正文**。 |
| **G-OCR-5：`LocalLlama` 非思考 Trigger 隔离门禁**<br>`ChatThoughtAndContextUsageTests.cs` | Prompt 与流式协议门禁 | 1. 调用 `BuildChatMlPrompt(..., modelName: "Qwen3.5-0.8B-Instruct-Q4", enableThinking: false)`，断言末尾严格以 `<think>\n\n</think>\n\n` 结束，而非开放的 `<think>\n`；<br>2. 默认对话 `enableThinking: true` 仍以 `<think>\n` 结尾；<br>3. `LocalLlamaChatClient` 在 `EnableThinking = false` 下的 `SimulationMode` 不会向流首帧硬插入 `<think>\n`。 |
| **G-ARCH-6：Core 分层边界与依赖倒置门禁**<br>`QualityGateContractTests.cs` | 架构纯洁性门禁 | 验证 `ReasoningOutputSanitizer` 与 `SafePathGuard` 位于 `ReferenceRAG.Core` 程序集，且 `ReferenceRAG.Core` 无任何对 `Business`/`ApiHost` 的反向耦合。 |

---

## 7. 推荐实施顺序

1. **阶段一（核心基础设施收敛）**：在 `ReferenceRAG.Infrastructure`（`Core`）新增 `IFileSystemLinkProbe` + `SafePathGuard` 与 `ReasoningOutputSanitizer`，并迁移全仓 6 个生产文件共 13 处 `ReparsePoint` 检查及 `SourceScopedFileAccessPolicy` / `FileSystemController` 读接口。
2. **阶段二（LocalVlm / ChatML 源头抑制 + CloudVlm 兜底）**：在 `ChatToolCallingHelper`、`LocalLlamaChatClient` 支持 `EnableThinking = false` 默认闭关；在 `LocalVlmOcrAdapter`、`CloudVlmOcrEngine`、`OcrService.PostProcessing` 全线接入 `ReasoningOutputSanitizer`。
3. **阶段三（门禁测试落地与验证）**：编写上述 G-FS-1 ~ G-ARCH-6 反回归门禁并运行全量 `dotnet test`；确认通过后在正式环境触发一次 `pp-ocrv4-mobile` 模型包下载，重测 `filePath`（CIFS 源图）、`LocalVlm`、`CloudVlm` 与 `RapidOCR` 四条主链路闭环。
