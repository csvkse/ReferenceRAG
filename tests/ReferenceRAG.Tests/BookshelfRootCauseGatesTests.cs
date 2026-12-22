using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using Xunit;

namespace ReferenceRAG.Tests;

/// <summary>
/// Bookshelf 共性根因门禁：
/// 从单一真源、凭据脱敏、路由一致、按库向量空间与仓库构建契约五个根因面固化约束，
/// 防止同类缺陷在不同入口/模块中重复出现。
/// </summary>
public sealed class BookshelfRootCauseGatesTests
{
    // ── G-MCP-ENVELOPE-01：MCP 失败信封单一真源 ──
    [Fact]
    public void G_MCP_ENVELOPE_01_FailureEnvelopeHasSingleSourceOfTruth()
    {
        var root = FindSolutionRoot();
        var mcpDir = Path.Combine(root, "Host", "ReferenceRAG.ApiHost", "McpTools");
        Assert.True(Directory.Exists(mcpDir), $"未找到 MCP 工具目录: {mcpDir}");
        var mcpFiles = Directory.EnumerateFiles(mcpDir, "*.cs").OrderBy(f => f, StringComparer.Ordinal).ToList();
        Assert.NotEmpty(mcpFiles);

        // 1) 任何工具文件都不得自行 JsonSerializer.Serialize 一个 success=false 失败信封绕过 McpResult.Fail
        var failureMarker = new Regex(
            @"(?:\bsuccess\s*=\s*false\b|\[\s*""success""\s*\]\s*=\s*false\b|""success""\s*:\s*false\b)",
            RegexOptions.Compiled);
        var serializeCall = new Regex(@"\bJsonSerializer\s*\.\s*Serialize\s*\(", RegexOptions.Compiled);
        var envelopeViolations = new List<string>();

        foreach (var file in mcpFiles)
        {
            if (string.Equals(Path.GetFileName(file), "McpResult.cs", StringComparison.OrdinalIgnoreCase))
                continue; // McpResult.cs 是失败信封唯一合法构造点

            var raw = File.ReadAllText(file);
            var commentFree = StripComments(raw);
            var structure = MaskSource(raw, maskStrings: true);

            foreach (Match match in serializeCall.Matches(structure))
            {
                var openParen = match.Index + match.Length - 1;
                var closeParen = FindMatchingDelimiter(structure, openParen, '(', ')');
                var argument = commentFree.Substring(openParen + 1, closeParen - openParen - 1);
                if (failureMarker.IsMatch(argument))
                {
                    envelopeViolations.Add(
                        $"{Path.GetRelativePath(root, file)}:{GetLineNumber(raw, match.Index)} 手写 JsonSerializer.Serialize 输出 success=false，应改用 McpResult.Fail");
                }
            }

            // 亦拦截直接以 JSON 字面量返回 {"success": false, ...} 绕过 McpResult.Fail 的写法
            if (Regex.IsMatch(commentFree, @"return\s+(?:\$?@?""|\$?"""""")[^;]*\\?""success\\?""\s*:\s*false"))
            {
                envelopeViolations.Add(
                    $"{Path.GetRelativePath(root, file)} 存在直接返回 success:false JSON 字面量的路径，应改用 McpResult.Fail");
            }
        }

        Assert.True(
            envelopeViolations.Count == 0,
            "G-MCP-ENVELOPE-01 失败：发现绕过 McpResult.Fail 的手写失败信封：\n" + string.Join("\n", envelopeViolations));

        // 确认单一真源本身仍然输出 isError=true 与 success=false
        var mcpResult = StripComments(ReadRepoFile(root, Path.Combine("Host", "ReferenceRAG.ApiHost", "McpTools", "McpResult.cs")));
        Assert.Matches(@"\[\s*""success""\s*\]\s*=\s*false", mcpResult);
        Assert.Matches(@"\[\s*""isError""\s*\]\s*=\s*true", mcpResult);
        Assert.Matches(@"public\s+static\s+string\s+Fail\s*\(\s*string\?\s+error\s*,\s*string\s+errorCode\s*\)", mcpResult);

        // 2) McpPermissionGuard 全部拒绝路径必须走 McpResult.Fail(..., McpErrorCodes.Forbidden)
        var guard = MaskSource(
            ReadRepoFile(root, Path.Combine("Host", "ReferenceRAG.ApiHost", "McpTools", "McpPermissionGuard.cs")),
            maskStrings: true);
        var guardViolations = new List<string>();
        var forbiddenFailCount = 0;
        foreach (Match assignment in Regex.Matches(guard, @"\berrorJson\s*="))
        {
            var semi = guard.IndexOf(';', assignment.Index);
            Assert.True(semi > assignment.Index, "McpPermissionGuard 的 errorJson 赋值缺少分号");
            var statement = guard.Substring(assignment.Index, semi - assignment.Index + 1);
            if (Regex.IsMatch(statement, @"\berrorJson\s*=\s*null\s*;"))
                continue;
            if (Regex.IsMatch(statement, @"\berrorJson\s*=\s*McpResult\s*\.\s*Fail\s*\(") &&
                Regex.IsMatch(statement, @"McpErrorCodes\s*\.\s*Forbidden\b"))
            {
                forbiddenFailCount++;
                continue;
            }
            guardViolations.Add(statement.Trim());
        }

        var returnFalseCount = Regex.Matches(guard, @"\breturn\s+false\s*;").Count;
        Assert.True(forbiddenFailCount > 0, "McpPermissionGuard 未发现 Forbidden 失败路径");
        Assert.Equal(returnFalseCount, forbiddenFailCount);
        Assert.True(
            guardViolations.Count == 0,
            "McpPermissionGuard 存在未走 McpResult.Fail(..., McpErrorCodes.Forbidden) 的拒绝路径：\n" +
            string.Join("\n", guardViolations));

        // 3) BookshelfMcpTools 的 FileAlreadyExists 冲突响应必须携带 errorCode = McpErrorCodes.Conflict
        var bookshelfMcpRaw = ReadRepoFile(
            root,
            Path.Combine("Host", "ReferenceRAG.ApiHost", "McpTools", "BookshelfMcpTools.cs"));
        var bookshelfMcpCommentFree = StripComments(bookshelfMcpRaw);
        var bookshelfMcpStructure = MaskSource(bookshelfMcpRaw, maskStrings: true);
        var fileAlreadyExistsIndex = bookshelfMcpCommentFree.IndexOf("\"FileAlreadyExists\"", StringComparison.Ordinal);
        Assert.True(fileAlreadyExistsIndex >= 0, "BookshelfMcpTools 未找到 FileAlreadyExists 响应");

        var catchStart = bookshelfMcpCommentFree.LastIndexOf(
            "catch (BookshelfFileConflictException",
            fileAlreadyExistsIndex,
            StringComparison.Ordinal);
        Assert.True(catchStart >= 0, "FileAlreadyExists 响应必须位于 BookshelfFileConflictException 处理块内");
        var catchBrace = bookshelfMcpStructure.IndexOf('{', catchStart);
        Assert.True(catchBrace > catchStart, "BookshelfFileConflictException 处理块缺少方法体");
        var catchClose = FindMatchingDelimiter(bookshelfMcpStructure, catchBrace, '{', '}');
        var conflictResponse = bookshelfMcpCommentFree.Substring(catchBrace + 1, catchClose - catchBrace - 1);

        Assert.Matches(@"errorCode\s*=\s*McpErrorCodes\s*\.\s*Conflict\b", conflictResponse);
        Assert.Matches(@"success\s*=\s*false\b", conflictResponse);
        Assert.Matches(@"code\s*=\s*""FileAlreadyExists""", conflictResponse);
    }

    // ── G-SEC-REDACT-02：凭据脱敏与托管边界全入口覆盖 ──
    [Fact]
    public void G_SEC_REDACT_02_CredentialRedactionAndManagedBoundaryCoverAllEntries()
    {
        var root = FindSolutionRoot();

        // 1) KnowledgeBasesController embedding-specs GET/POST/PUT 全部脱敏，PUT 保留原密钥
        var kbController = ReadRepoFile(
            root,
            Path.Combine("Host", "ReferenceRAG.ApiHost", "Controllers", "KnowledgeBasesController.cs"));
        var kbControllerCommentFree = StripComments(kbController);
        Assert.Matches(@"private\s+const\s+string\s+RedactedSecret\s*=\s*""\*\*\*""\s*;", kbControllerCommentFree);
        var redactBody = StripComments(ExtractMethodBody(kbController, "RedactEmbeddingSpec"));
        Assert.Matches(@"IngestionApiKey\s*=\s*RedactedSecret", redactBody);

        var listSpecsBody = StripComments(ExtractMethodBody(kbController, "ListEmbeddingSpecs"));
        Assert.Matches(@"Select\s*\(\s*RedactEmbeddingSpec\s*\)", listSpecsBody);
        Assert.Matches(@"return\s+Ok\s*\(", listSpecsBody);

        var createSpecBody = StripComments(ExtractMethodBody(kbController, "CreateEmbeddingSpec"));
        Assert.Matches(@"return\s+Ok\s*\(\s*RedactEmbeddingSpec\s*\(\s*target\s*\)\s*\)\s*;", createSpecBody);

        var updateSpecBody = StripComments(ExtractMethodBody(kbController, "UpdateEmbeddingSpec"));
        Assert.Matches(
            @"string\s*\.\s*IsNullOrWhiteSpace\s*\(\s*effectiveKey\s*\)\s*\|\|\s*effectiveKey\s*==\s*RedactedSecret",
            updateSpecBody);
        Assert.Matches(@"_kbService\s*\.\s*GetEmbeddingSpecAsync\s*\(\s*specId\s*,\s*ct\s*\)", updateSpecBody);
        Assert.Matches(@"effectiveKey\s*=\s*existing\s*\?\s*\.\s*IngestionApiKey", updateSpecBody);
        Assert.Matches(@"IngestionApiKey\s*=\s*effectiveKey", updateSpecBody);
        Assert.Matches(@"return\s+Ok\s*\(\s*RedactEmbeddingSpec\s*\(\s*target\s*\)\s*\)\s*;", updateSpecBody);

        // 2) FileSystemController 所有写入口均调用 TryBlockManagedBookshelfMutation
        var fsController = ReadRepoFile(
            root,
            Path.Combine("Host", "ReferenceRAG.ApiHost", "Controllers", "FileSystemController.cs"));
        var fsCommentFree = StripComments(fsController);
        Assert.Matches(@"\[HttpPost\s*\(\s*""mkdir""\s*\)\]", fsCommentFree);
        Assert.Matches(@"\[HttpPost\s*\(\s*""write-text""\s*\)\]", fsCommentFree);
        Assert.Matches(@"\[HttpPost\s*\(\s*""action""\s*\)\]", fsCommentFree);
        Assert.Matches(@"\[HttpPost\s*\(\s*""upload""\s*\)\]", fsCommentFree);

        var mkdirBody = StripComments(ExtractMethodBody(fsController, "CreateDirectory"));
        Assert.Matches(@"TryBlockManagedBookshelfMutation\s*\(\s*normalized\b", mkdirBody);

        var writeTextBody = StripComments(ExtractMethodBody(fsController, "WriteText"));
        Assert.Matches(@"TryBlockManagedBookshelfMutation\s*\(\s*normalized\b", writeTextBody);

        var actionBody = StripComments(ExtractMethodBody(fsController, "ExecuteAction"));
        Assert.Matches(@"TryBlockManagedBookshelfMutation\s*\(\s*from\b", actionBody);
        Assert.Matches(@"TryBlockManagedBookshelfMutation\s*\(\s*normActionTarget\b", actionBody);
        Assert.True(
            Regex.Matches(actionBody, @"TryBlockManagedBookshelfMutation\s*\(").Count >= 2,
            "ExecuteAction 必须同时校验源路径与目标路径的托管边界");

        var uploadBody = StripComments(ExtractMethodBody(fsController, "Upload"));
        Assert.Matches(@"TryBlockManagedBookshelfMutation\s*\(\s*normalized\b", uploadBody);

        var blockBody = StripComments(ExtractMethodBody(fsController, "TryBlockManagedBookshelfMutation"));
        Assert.Matches(@"ManagedBookshelfPathGuard\s*\.\s*IsProtectedManagedPath\s*\(\s*dataRoot\s*,\s*normalizedPath\s*,\s*_linkProbe\s*\)", blockBody);

        // 3) KnowledgeBaseService 连接器变更入口全部受托管锁保护，ReconcileAsync 跳过托管连接器
        var kbService = ReadRepoFile(
            root,
            Path.Combine("Business", "ReferenceRAG.Business", "Features", "KnowledgeBase", "Services", "KnowledgeBaseService.cs"));
        var addBody = StripComments(ExtractMethodBody(kbService, "AddConnectorAsync"));
        var ensureBody = StripComments(ExtractMethodBody(kbService, "EnsureConnectorAsync"));
        var updateBody = StripComments(ExtractMethodBody(kbService, "UpdateConnectorAsync"));
        var rebindBody = StripComments(ExtractMethodBody(kbService, "RebindConnectorAsync"));
        var deleteBody = StripComments(ExtractMethodBody(kbService, "DeleteConnectorAsync"));

        foreach (var (name, body) in new[]
                 {
                     ("AddConnectorAsync", addBody),
                     ("EnsureConnectorAsync", ensureBody)
                 })
        {
            Assert.True(
                Regex.IsMatch(body, @"KnowledgeBaseMutationPolicies\s*\.\s*For\s*\(\s*kb\s*\)\s*\.\s*CanManageConnectors"),
                $"{name} 必须经 KnowledgeBaseMutationPolicies.For(kb).CanManageConnectors 保护");
            Assert.Contains("throw new KnowledgeBaseForbiddenOperationException", body);
        }

        foreach (var (name, body) in new[]
                 {
                     ("UpdateConnectorAsync", updateBody),
                     ("RebindConnectorAsync", rebindBody),
                     ("DeleteConnectorAsync", deleteBody)
                 })
        {
            // 与 BookshelfKnowledgeBaseMutationPolicy.CanManageConnectors=false 同源：托管连接器一律锁定
            Assert.Matches(@"\bIsManaged\b", body);
            Assert.Matches(
                @"if\s*\(\s*\w+\s*\.\s*IsManaged\s*\)\s*\{?\s*throw\s+new\s+KnowledgeBaseForbiddenOperationException",
                body);
        }

        var now = DateTime.UtcNow;
        var bookshelfKb = new KnowledgeBaseDefinition(
            "kb_shelf", "shelf", null, true, 1, 1, "spec_lexical_only", now, now, Kind: "Bookshelf");
        var standardKb = bookshelfKb with { Id = "kb_standard", Name = "standard", Kind = "Standard" };
        var bookshelfPolicy = KnowledgeBaseMutationPolicies.For(bookshelfKb);
        Assert.False(bookshelfPolicy.CanManageConnectors);
        Assert.False(bookshelfPolicy.CanEditConnectorTarget);
        Assert.False(bookshelfPolicy.CanModifyPhysicalFiles);
        Assert.True(KnowledgeBaseMutationPolicies.For(standardKb).CanManageConnectors);

        var reconcileBody = StripComments(ExtractMethodBody(kbService, "ReconcileAsync"));
        Assert.Matches(@"!\s*x\s*\.\s*Connector\s*\.\s*IsManaged\s*&&\s*!\s*x\s*\.\s*Kb\s*\.\s*IsBookshelf", reconcileBody);
    }

    // ── G-ROUTE-SSOT-03：SPA 路由单一真源 ──
    [Fact]
    public void G_ROUTE_SSOT_03_SpaRoutesIsSharedByMiddlewareAndFallbackMapping()
    {
        var root = FindSolutionRoot();
        var routesPath = Path.Combine("Host", "ReferenceRAG.ApiHost", "Configuration", "SpaRoutes.cs");
        var routes = StripComments(ReadRepoFile(root, routesPath));

        var pageRoutesMatch = Regex.Match(routes, @"PageRoutes\s*=\s*\{(?<body>[^}]*)\};", RegexOptions.Singleline);
        Assert.True(pageRoutesMatch.Success, "SpaRoutes.PageRoutes 初始化器未找到");
        var routeLiterals = Regex.Matches(pageRoutesMatch.Groups["body"].Value, @"""([^""]+)""")
            .Select(m => m.Groups[1].Value)
            .ToList();
        Assert.Contains("/bookshelves", routeLiterals);
        Assert.Contains("/ner-curation", routeLiterals);
        Assert.True(routeLiterals.Count >= 10, "SpaRoutes.PageRoutes 路由集合异常偏小");
        Assert.Equal(routeLiterals.Count, routeLiterals.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        Assert.Matches(
            @"WhitelistedPageRoutes\s*=\s*new\s*\(\s*PageRoutes\s*\.\s*Append\s*\(\s*""/index\.html""\s*\)",
            routes);

        var middlewareCode = StripComments(
            ReadRepoFile(root, Path.Combine("Host", "ReferenceRAG.ApiHost", "Middleware", "ApiKeyMiddleware.cs")));
        Assert.Matches(@"\bSpaRoutes\s*\.\s*WhitelistedPageRoutes\b", middlewareCode);

        var extensionsCode = StripComments(
            ReadRepoFile(root, Path.Combine("Host", "ReferenceRAG.ApiHost", "Extensions", "RagWebHostExtensions.cs")));
        Assert.Matches(@"\bSpaRoutes\s*\.\s*PageRoutes\b", extensionsCode);
        Assert.Matches(@"foreach\s*\(\s*var\s+route\s+in\s+[\w\.]*SpaRoutes\s*\.\s*PageRoutes\s*\)", extensionsCode);

        // 消费方不得再次硬编码任何 SPA 页面路由，避免新增页面时两端漂移
        var routeSet = routeLiterals
            .Where(r => !string.Equals(r, "/", StringComparison.Ordinal))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (consumerName, code) in new[]
                 {
                     ("ApiKeyMiddleware.cs", middlewareCode),
                     ("RagWebHostExtensions.cs", extensionsCode)
                 })
        {
            var hardcoded = Regex.Matches(code, @"""([^""]+)""")
                .Select(m => m.Groups[1].Value)
                .Where(routeSet.Contains)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            Assert.True(
                hardcoded.Count == 0,
                $"{consumerName} 仍硬编码重复 SPA 路由（应引用 SpaRoutes）：{string.Join(", ", hardcoded)}");
        }
    }

    // ── G-EMB-PERKB-04：向量空间按库一致性与显式失败 ──
    [Fact]
    public void G_EMB_PERKB_04_EmbeddingResolutionIsPerKnowledgeBaseAndRechunkIsForced()
    {
        var root = FindSolutionRoot();

        // 1) KnowledgeBaseSearchService 通过 IEmbeddingAdapterResolver 按目标 KB 的 EmbeddingSpec 解析查询向量
        var searchService = StripComments(
            ReadRepoFile(
                root,
                Path.Combine("Business", "ReferenceRAG.Business", "Features", "KnowledgeBase", "Services", "KnowledgeBaseSearchService.cs")));
        Assert.Matches(@"IEmbeddingAdapterResolver\?\s+_adapterResolver\b", searchService);
        Assert.Matches(@"_adapterResolver\s*=\s*adapterResolver\s*;", searchService);
        Assert.Matches(@"_adapterResolver\s*\.\s*CreateForSpecAsync\s*\(\s*spec\s*,\s*ct\s*\)", searchService);
        Assert.Matches(@"specQueryVectors\s*\[\s*specId\s*\]\s*=\s*batch\s*\[\s*0\s*\]", searchService);
        Assert.Matches(@"specQueryVectors\s*\.\s*TryGetValue\s*\(\s*kbDef\s*\.\s*EmbeddingSpecId", searchService);
        Assert.Matches(@"kbDefs\s*\.\s*Values[\s\S]{0,400}?\.\s*Select\s*\(\s*k\s*=>\s*k\s*\.\s*EmbeddingSpecId\s*\)", searchService);

        // 2) BookshelfService 优先走 IEmbeddingAdapterResolver.CreateForSpecAsync，模型路由器仅作回退
        var bookshelfService = ReadRepoFile(
            root,
            Path.Combine("Business", "ReferenceRAG.Business", "Features", "KnowledgeBase", "Services", "BookshelfService.cs"));
        Assert.Matches(@"IEmbeddingAdapterResolver\?\s+_adapterResolver\b", StripComments(bookshelfService));
        var embedBody = StripComments(ExtractMethodBody(bookshelfService, "EmbedBookAsync"));
        Assert.Matches(@"if\s*\(\s*_adapterResolver\s*!=\s*null\s*\)", embedBody);
        Assert.Matches(@"_adapterResolver\s*\.\s*CreateForSpecAsync\s*\(\s*spec\s*,\s*ct\s*\)", embedBody);
        var resolverPos = embedBody.IndexOf("CreateForSpecAsync", StringComparison.Ordinal);
        var routerPos = embedBody.IndexOf("_modelRouter.AcquireLeaseAsync", StringComparison.Ordinal);
        Assert.True(resolverPos >= 0, "EmbedBookAsync 未调用 IEmbeddingAdapterResolver.CreateForSpecAsync");
        Assert.True(routerPos > resolverPos, "IEmbeddingAdapterResolver.CreateForSpecAsync 必须先于模型路由器回退执行");
        Assert.Matches(@"if\s*\(\s*resolvedAdapter\s*==\s*null\s*&&\s*_modelRouter\s*!=\s*null\s*\)", embedBody);

        // 3) KnowledgeBaseJobWorker 对 Rechunk 子任务必须传递 forceRechunk: true
        var workerRaw = ReadRepoFile(
            root,
            Path.Combine("Business", "ReferenceRAG.Business", "Features", "KnowledgeBase", "Services", "KnowledgeBaseJobWorker.cs"));
        var workerStructure = MaskSource(workerRaw, maskStrings: true);
        var rechunkMarker = "else if (request.Kind == KnowledgeBaseJobKind.Rechunk)";
        var rechunkIndex = workerStructure.IndexOf(rechunkMarker, StringComparison.Ordinal);
        Assert.True(rechunkIndex >= 0, "KnowledgeBaseJobWorker 未找到 Rechunk 任务分支");
        var branchBrace = workerStructure.IndexOf('{', rechunkIndex);
        Assert.True(branchBrace > rechunkIndex, "Rechunk 分支缺少代码块");
        var branchClose = FindMatchingDelimiter(workerStructure, branchBrace, '{', '}');
        var branch = workerStructure.Substring(branchBrace + 1, branchClose - branchBrace - 1);
        Assert.Matches(
            @"ExecuteSyncAsync\s*\(\s*childJob\s*,\s*connectorInstance\s*,\s*linkedToken\s*,\s*forceRechunk\s*:\s*true\s*\)",
            branch);
    }

    // ── G-HYGIENE-PKG-05：仓库构建契约与本地包源完整性 ──
    [Fact]
    public void G_HYGIENE_PKG_05_NugetConfigPointsToPopulatedLocalPackagesAndNoDeviceNameJunk()
    {
        var root = FindSolutionRoot();
        var nugetConfigPath = Path.Combine(root, "nuget.config");
        Assert.True(File.Exists(nugetConfigPath), $"未找到 nuget.config: {nugetConfigPath}");

        var doc = XDocument.Load(nugetConfigPath);
        var localSource = doc.Descendants("packageSources")
            .Elements("add")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("key"), "LocalPackages", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(localSource);
        var configuredValue = ((string?)localSource!.Attribute("value") ?? string.Empty).Trim();
        Assert.False(string.IsNullOrWhiteSpace(configuredValue), "nuget.config 的 LocalPackages value 为空");
        Assert.Equal("./packages", configuredValue.Replace('\\', '/'));

        var packagesDir = Path.GetFullPath(
            Path.Combine(root, configuredValue.Replace('/', Path.DirectorySeparatorChar)));
        Assert.True(Directory.Exists(packagesDir), $"本地包源目录不存在: {packagesDir}");
        var nupkgs = Directory.GetFiles(packagesDir, "*.nupkg", SearchOption.AllDirectories);
        Assert.NotEmpty(nupkgs);
        Assert.All(nupkgs, f => Assert.True(new FileInfo(f).Length > 0, $"本地包文件为空: {f}"));

        // 扫描仓库主要目录，禁止残留 Windows 设备名垃圾文件（如 nul、con.txt、com1.log 等）
        var reservedDeviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };
        var ignoredDirectoryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", "bin", "obj", "node_modules"
        };

        var junkFiles = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(subDir);
                if (!ignoredDirectoryNames.Contains(name))
                    pending.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var fileName = Path.GetFileName(file);
                var deviceStem = fileName.Split('.')[0];
                if (reservedDeviceNames.Contains(deviceStem))
                    junkFiles.Add(Path.GetRelativePath(root, file));
            }
        }

        Assert.True(
            junkFiles.Count == 0,
            "发现 Windows 设备名垃圾文件（跨平台构建/归档会损坏仓库）：\n" + string.Join("\n", junkFiles));
    }

    private static string FindSolutionRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ReferenceRAG.slnx")) ||
                File.Exists(Path.Combine(dir.FullName, "ReferenceRAG.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException($"无法从 {AppContext.BaseDirectory} 向上定位解决方案根目录");
    }

    private static string ReadRepoFile(string root, string relativePath)
    {
        var path = Path.Combine(root, relativePath);
        Assert.True(File.Exists(path), $"未找到目标源码文件: {path}");
        return File.ReadAllText(path);
    }

    private static string StripComments(string source) => MaskSource(source, maskStrings: false);

    /// <summary>
    /// 保持字符位置不变，将注释（以及可选字符串字面量）替换为空格，用于可靠的结构定位与正则断言。
    /// 支持行/块注释、普通/逐字/原始/插值字符串与字符字面量，避免字符串中的花括号或关键字干扰。
    /// </summary>
    private static string MaskSource(string source, bool maskStrings)
    {
        var chars = source.ToCharArray();
        var length = chars.Length;
        var i = 0;

        void Blank(int start, int endExclusive)
        {
            var limit = Math.Min(endExclusive, length);
            for (var k = start; k < limit; k++)
            {
                if (chars[k] != '\n' && chars[k] != '\r')
                    chars[k] = ' ';
            }
        }

        while (i < length)
        {
            var c = source[i];

            if (c == '/' && i + 1 < length && source[i + 1] == '/')
            {
                var start = i;
                i += 2;
                while (i < length && source[i] != '\n') i++;
                Blank(start, i);
                continue;
            }

            if (c == '/' && i + 1 < length && source[i + 1] == '*')
            {
                var start = i;
                i += 2;
                while (i + 1 < length && !(source[i] == '*' && source[i + 1] == '/')) i++;
                i = Math.Min(length, i + 2);
                Blank(start, i);
                continue;
            }

            if (c == '\'')
            {
                var start = i++;
                while (i < length)
                {
                    if (source[i] == '\\') { i += 2; continue; }
                    if (source[i] == '\'') { i++; break; }
                    i++;
                }
                if (maskStrings) Blank(start, i);
                continue;
            }

            if (c == '"' || c == '$' || c == '@')
            {
                var end = TrySkipStringLiteral(source, i);
                if (end > i)
                {
                    if (maskStrings) Blank(i, end);
                    i = end;
                    continue;
                }
            }

            i++;
        }

        return new string(chars);
    }

    private static int TrySkipStringLiteral(string source, int start)
    {
        var length = source.Length;
        var pos = start;
        var verbatim = false;
        var interpolated = false;

        while (pos < length && (source[pos] == '$' || source[pos] == '@'))
        {
            if (source[pos] == '@') verbatim = true;
            else interpolated = true;
            pos++;
        }

        if (pos >= length || source[pos] != '"')
            return start;

        var quoteCount = 0;
        while (pos + quoteCount < length && source[pos + quoteCount] == '"')
            quoteCount++;

        // 原始字符串字面量（"""..."""）
        if (quoteCount >= 3)
        {
            var scan = pos + quoteCount;
            while (scan < length)
            {
                if (source[scan] == '"')
                {
                    var run = 0;
                    while (scan + run < length && source[scan + run] == '"') run++;
                    if (run >= quoteCount) return scan + run;
                    scan += run;
                }
                else
                {
                    scan++;
                }
            }
            return length;
        }

        var index = pos + 1;
        while (index < length)
        {
            var ch = source[index];
            if (verbatim)
            {
                if (ch == '"')
                {
                    if (index + 1 < length && source[index + 1] == '"') { index += 2; continue; }
                    return index + 1;
                }
            }
            else
            {
                if (ch == '\\') { index += 2; continue; }
                if (ch == '"') return index + 1;
            }

            if (interpolated && ch == '{')
            {
                if (index + 1 < length && source[index + 1] == '{')
                {
                    index += 2;
                    continue;
                }
                index = SkipInterpolationExpression(source, index + 1);
                continue;
            }

            index++;
        }

        return length;
    }

    private static int SkipInterpolationExpression(string source, int start)
    {
        var length = source.Length;
        var depth = 1;
        var i = start;
        while (i < length && depth > 0)
        {
            var c = source[i];
            if (c == '/' && i + 1 < length && source[i + 1] == '/')
            {
                i += 2;
                while (i < length && source[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < length && source[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < length && !(source[i] == '*' && source[i + 1] == '/')) i++;
                i = Math.Min(length, i + 2);
                continue;
            }
            if (c == '\'')
            {
                i++;
                while (i < length)
                {
                    if (source[i] == '\\') { i += 2; continue; }
                    if (source[i] == '\'') { i++; break; }
                    i++;
                }
                continue;
            }
            if (c == '"' || c == '$' || c == '@')
            {
                var end = TrySkipStringLiteral(source, i);
                if (end > i) { i = end; continue; }
            }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return i + 1;
            }
            i++;
        }
        return i;
    }

    private static int FindMatchingDelimiter(string masked, int openIndex, char open, char close)
    {
        var depth = 0;
        for (var i = openIndex; i < masked.Length; i++)
        {
            if (masked[i] == open)
            {
                depth++;
            }
            else if (masked[i] == close)
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        throw new InvalidOperationException($"未找到匹配的 '{open}'/'{close}'（起点 {openIndex}）");
    }

    /// <summary>
    /// 从源码中提取指定方法体（支持块体与表达式体），使用掩码源码做结构定位，返回原始文本切片。
    /// </summary>
    private static string ExtractMethodBody(string source, string methodName)
    {
        var masked = MaskSource(source, maskStrings: true);
        var pattern = new Regex(@"\b" + Regex.Escape(methodName) + @"\s*\(", RegexOptions.Singleline);
        Match? declaration = null;
        foreach (Match match in pattern.Matches(masked))
        {
            var lineStart = masked.LastIndexOf('\n', Math.Max(0, match.Index - 1)) + 1;
            var linePrefix = masked.Substring(lineStart, match.Index - lineStart);
            if (Regex.IsMatch(linePrefix, @"\b(public|private|protected|internal)\b"))
            {
                declaration = match;
                break;
            }
        }

        Assert.True(declaration != null, $"未找到方法声明: {methodName}");
        var openParen = declaration!.Index + declaration.Length - 1;
        var closeParen = FindMatchingDelimiter(masked, openParen, '(', ')');

        var scan = closeParen + 1;
        while (scan < masked.Length)
        {
            var c = masked[scan];
            if (c == '{')
            {
                var closeBrace = FindMatchingDelimiter(masked, scan, '{', '}');
                return source.Substring(scan + 1, closeBrace - scan - 1);
            }
            if (c == '=' && scan + 1 < masked.Length && masked[scan + 1] == '>')
            {
                var semicolon = masked.IndexOf(';', scan + 2);
                Assert.True(semicolon > scan, $"表达式体方法缺少分号: {methodName}");
                return source.Substring(scan + 2, semicolon - scan - 2);
            }
            if (c == ';')
                break;
            scan++;
        }

        throw new InvalidOperationException($"无法解析方法体: {methodName}");
    }

    private static int GetLineNumber(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
        {
            if (text[i] == '\n') line++;
        }
        return line;
    }
}
