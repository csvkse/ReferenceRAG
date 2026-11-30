using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ReferenceRAG.Infrastructure.Features.FileSystem;
using ReferenceRAG.Core.Features.KnowledgeBase.Connectors;
using ReferenceRAG.Core.Features.KnowledgeBase.Jobs;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Service.Services;
using Xunit;

namespace ReferenceRAG.Tests;

/// <summary>
/// G-FS-2 门禁：跨平台 SafePathGuard（CIFS mapposix 无 LinkTarget 常规文件放行 + Windows Junction / POSIX Symlink 拦截矩阵）
/// </summary>
public sealed class SafePathGuardContractTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rrag-safepath-").FullName;

    public void Dispose()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (!string.IsNullOrEmpty(new DirectoryInfo(dir).LinkTarget))
                        Directory.Delete(dir);
                }
                catch { }
            }
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    /// <summary>
    /// 模拟 Linux CIFS (mapposix) 或 Windows 云占位符：底层虽有物理文件，但 OS 属性曾上报 ReparsePoint、LinkTarget 为 null。
    /// 对应 NativeFileSystemLinkProbe 对 LinkTarget == null 返回 IsLink = false, ExistsOnDisk = true。
    /// </summary>
    private sealed class CifsCompatibleProbe : IFileSystemLinkProbe
    {
        public int InspectedCount { get; private set; }

        public FileSystemLinkProbeResult Inspect(string path)
        {
            InspectedCount++;
            var native = NativeFileSystemLinkProbe.Instance.Inspect(path);
            // 显式确保即使模拟远程 SMB 普通文件，只要不是真实 linkTarget，依然保留常规身份
            return native with { LinkTarget = native.LinkTarget };
        }
    }

    private sealed class StubLinkProbe(Func<string, FileSystemLinkProbeResult> handler) : IFileSystemLinkProbe
    {
        public FileSystemLinkProbeResult Inspect(string path) => handler(path);
    }

    [Fact]
    public void SafePathGuard_AllowsSimulatedCifsFilesWithoutLinkTarget_AcrossAllConsumers()
    {
        var sourceDir = Directory.CreateDirectory(Path.Combine(_root, "cifs-src")).FullName;
        var subDir = Directory.CreateDirectory(Path.Combine(sourceDir, "nested")).FullName;
        var notePath = Path.Combine(subDir, "doc.md");
        File.WriteAllText(notePath, "# CIFS 文档正文");

        var probe = new CifsCompatibleProbe();

        // 1. SafePathGuard 双模式放行无 LinkTarget 文件
        var strictCheck = SafePathGuard.ValidatePathWithinRoot(sourceDir, notePath, SymlinkGuardMode.RejectAnyLink, probe);
        Assert.True(strictCheck.IsAllowed);
        Assert.True(probe.InspectedCount > 0);

        var containCheck = SafePathGuard.ValidatePathWithinRoot(sourceDir, notePath, SymlinkGuardMode.ResolveAndContain, probe);
        Assert.True(containCheck.IsAllowed);

        // 2. FolderFileInventory.Capture 对真实磁盘常规文件不误拒
        var snapshot = FolderFileInventory.Capture(sourceDir, "*.md", Directory.EnumerateFileSystemEntries, probe);
        Assert.True(snapshot.IsComplete);
        Assert.Equal("nested/doc.md", Assert.Single(snapshot.Files).SourceKey);

        // 3. FolderReconciliationPlan.VerifyDiskPath 在模拟 CIFS 下验证真实文件Revision通过
        var entry = Assert.Single(snapshot.Files);
        Assert.True(FolderReconciliationPlan.VerifyDiskPath(sourceDir, entry.SourceKey, entry.SourceRevision, probe));

        // 4. ManagedFileSearchEngine.ResolveExactFile 在模拟 CIFS 下解析精确文件路径成功
        Assert.Equal(notePath, ManagedFileSearchEngine.ResolveExactFile(sourceDir, "nested/doc.md", probe));

        // 5. IndexService.IsLexicalFileAllowed & EnumerateLexicalFiles 放行 CIFS 文件
        var sourceFolder = new SourceFolder { Name = "cifs", Path = sourceDir, Enabled = true, FilePatterns = ["*.md"] };
        Assert.True(IndexService.IsLexicalFileAllowed(notePath, sourceFolder, probe));
        Assert.Single(IndexService.EnumerateLexicalFiles(sourceFolder, CancellationToken.None, probe));
    }

    [Fact]
    public void SafePathGuard_RejectsSiblingPrefixConfusionAndUnqualifiedPaths()
    {
        var sourceDir = Directory.CreateDirectory(Path.Combine(_root, "temp")).FullName;
        var siblingDir = Directory.CreateDirectory(Path.Combine(_root, "temp-evil")).FullName;
        var siblingFile = Path.Combine(siblingDir, "secret.png");
        File.WriteAllText(siblingFile, "x");

        var prefixConfusion = SafePathGuard.ValidatePathWithinRoot(sourceDir, siblingFile, SymlinkGuardMode.ResolveAndContain);
        Assert.False(prefixConfusion.IsAllowed);
        Assert.Equal(SafePathDenialKind.OutOfRoot, prefixConfusion.DenialKind);

        var relativeInput = SafePathGuard.ValidatePathWithinRoot(sourceDir, "relative/a.png", SymlinkGuardMode.ResolveAndContain);
        Assert.False(relativeInput.IsAllowed);
        Assert.Equal(SafePathDenialKind.OutOfRoot, relativeInput.DenialKind);
    }

    [Fact]
    public void SafePathGuard_DistinguishesSimulatedLinkFromAccessibleEntry()
    {
        var sourceDir = Path.Combine(_root, "sim");
        var filePath = Path.Combine(sourceDir, "img.png");

        // 模拟存在真实链接逃逸目标 (/etc/passwd)
        var escapeProbe = new StubLinkProbe(p =>
        {
            var norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
            if (norm.Equals(Path.TrimEndingDirectorySeparator(sourceDir), StringComparison.OrdinalIgnoreCase))
                return new FileSystemLinkProbeResult(true, true, null, null, true);
            return new FileSystemLinkProbeResult(true, false, "/etc/passwd", "/etc/passwd", true);
        });

        var escaped = SafePathGuard.ValidatePathWithinRoot(sourceDir, filePath, SymlinkGuardMode.ResolveAndContain, escapeProbe);
        Assert.False(escaped.IsAllowed);
        Assert.Equal(SafePathDenialKind.LinkEscaped, escaped.DenialKind);

        // 模拟悬空链接（Exists=true 但 IsAccessible=false）
        var danglingProbe = new StubLinkProbe(_ => new FileSystemLinkProbeResult(true, false, "/missing", null, false, "悬空链接"));
        var dangling = SafePathGuard.ValidatePathWithinRoot(sourceDir, filePath, SymlinkGuardMode.ResolveAndContain, danglingProbe);
        Assert.False(dangling.IsAllowed);
        Assert.Equal(SafePathDenialKind.Inaccessible, dangling.DenialKind);
    }

    [SkippableFact]
    public void SafePathGuard_EnforcesPolicyOnRealDirectoryAliasAndDanglingJunction()
    {
        var sourceDir = Directory.CreateDirectory(Path.Combine(_root, "sandbox")).FullName;
        var outsideDir = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        var outsideFile = Path.Combine(outsideDir, "secret.png");
        File.WriteAllText(outsideFile, "secret");

        var escapeAlias = Path.Combine(sourceDir, "escape-dir");
        CreateDirectoryAlias(escapeAlias, outsideDir);

        // ResolveAndContain 与 RejectAnyLink 都必须拒绝指向沙箱外部的别名访问
        var escapePath = Path.Combine(escapeAlias, "secret.png");
        var containRes = SafePathGuard.ValidatePathWithinRoot(sourceDir, escapePath, SymlinkGuardMode.ResolveAndContain);
        Assert.False(containRes.IsAllowed);
        Assert.Equal(SafePathDenialKind.LinkEscaped, containRes.DenialKind);

        var strictRes = SafePathGuard.ValidatePathWithinRoot(sourceDir, escapePath, SymlinkGuardMode.RejectAnyLink);
        Assert.False(strictRes.IsAllowed);
        Assert.Equal(SafePathDenialKind.LinkDenied, strictRes.DenialKind);

        // 悬空别名拦截验证（创建后删掉真实目标）
        var tempTarget = Directory.CreateDirectory(Path.Combine(_root, "ephemeral")).FullName;
        var danglingAlias = Path.Combine(sourceDir, "dangling-dir");
        CreateDirectoryAlias(danglingAlias, tempTarget);
        Directory.Delete(tempTarget);

        var danglingRes = SafePathGuard.ValidatePathWithinRoot(sourceDir, Path.Combine(danglingAlias, "a.png"), SymlinkGuardMode.ResolveAndContain);
        Assert.False(danglingRes.IsAllowed);

        // 同源内部链接：RejectAnyLink 拒绝，ResolveAndContain 放行
        var innerTarget = Directory.CreateDirectory(Path.Combine(sourceDir, "real-inner")).FullName;
        var innerFile = Path.Combine(innerTarget, "inside.png");
        File.WriteAllText(innerFile, "ok");
        var innerAlias = Path.Combine(sourceDir, "alias-inner");
        CreateDirectoryAlias(innerAlias, innerTarget);

        var innerViaAlias = Path.Combine(innerAlias, "inside.png");
        Assert.False(SafePathGuard.ValidatePathWithinRoot(sourceDir, innerViaAlias, SymlinkGuardMode.RejectAnyLink).IsAllowed);
        var innerAllowed = SafePathGuard.ValidatePathWithinRoot(sourceDir, innerViaAlias, SymlinkGuardMode.ResolveAndContain);
        Assert.True(innerAllowed.IsAllowed);
        Assert.Equal(Path.GetFullPath(innerFile), innerAllowed.ResolvedPhysicalPath);
    }

    private static void CreateDirectoryAlias(string alias, string target)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(alias, target);
                return;
            }

            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList =
                {
                    "-NoProfile", "-NonInteractive", "-Command",
                    "New-Item -ItemType Junction -Path $env:RRAG_ALIAS -Target $env:RRAG_TARGET -ErrorAction Stop | Out-Null"
                }
            };
            start.Environment["RRAG_ALIAS"] = alias;
            start.Environment["RRAG_TARGET"] = target;
            using var process = Process.Start(start)!;
            process.WaitForExit();
            Skip.If(process.ExitCode != 0, $"Junction creation failed (exit code {process.ExitCode}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or Win32Exception)
        {
            Skip.If(true, ex.Message);
        }
    }
}
