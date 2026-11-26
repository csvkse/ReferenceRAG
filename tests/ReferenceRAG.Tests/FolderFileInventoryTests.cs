using System.ComponentModel;
using System.Diagnostics;
using ReferenceRAG.Core.Features.KnowledgeBase.Connectors;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;

namespace ReferenceRAG.Tests;

public sealed class FolderFileInventoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("folder-inventory-").FullName;

    [Fact]
    public async Task FolderScan_FailsWhenRootIsUnavailable()
    {
        using var connector = new LocalFolderConnector("connector", "kb", Path.Combine(_root, "missing"), "*.md");

        await Assert.ThrowsAsync<IOException>(async () => await ReadChangesAsync(connector));
    }

    [Fact]
    public async Task FolderScan_MatchesMultiplePatternsAndKeepsRelativeKeys()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "note.md"), "note");
        File.WriteAllText(Path.Combine(_root, "readme"), "readme");
        File.WriteAllText(Path.Combine(_root, "ignore.pdf"), "pdf");
        using var connector = new LocalFolderConnector("connector", "kb", _root, " *.md | *.md ; readme ");

        var changes = await ReadChangesAsync(connector);

        Assert.Equal(["nested/note.md", "readme"], changes.Select(change => change.SourceKey).Order());
    }

    [Fact]
    public void Capture_ReportsPartialResultsWhenNestedEnumerationFailsMidway()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "note.md"), "note");
        File.WriteAllText(Path.Combine(_root, "ignore.pdf"), "pdf");

        var snapshot = FolderFileInventory.Capture(_root, "*.md", EnumerateFiles);

        Assert.False(snapshot.IsComplete);
        Assert.Equal("nested/note.md", Assert.Single(snapshot.Files).SourceKey);
        Assert.Equal(2, snapshot.AllFiles.Count);
        Assert.Contains("directory became inaccessible", Assert.Single(snapshot.Errors));

        IEnumerable<string> EnumerateFiles(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                yield return path;
            if (directory == nested)
                throw new IOException("directory became inaccessible");
        }
    }

    [Fact]
    public void Capture_DefaultPatternIncludesFilesWithoutAnExtension()
    {
        File.WriteAllText(Path.Combine(_root, "readme"), "readme");

        var snapshot = FolderFileInventory.Capture(_root, null);

        Assert.True(snapshot.IsComplete);
        Assert.Equal(6, Assert.Single(snapshot.Files).Length);
    }

    [Fact]
    public void Capture_ConfinesDirectoryQualifiedPatternsToTheirSubtree()
    {
        var notes = Directory.CreateDirectory(Path.Combine(_root, "notes", "nested")).FullName;
        File.WriteAllText(Path.Combine(notes, "note.md"), "note");
        File.WriteAllText(Path.Combine(_root, "other.md"), "other");

        var snapshot = FolderFileInventory.Capture(_root, "notes/*.md");

        Assert.True(snapshot.IsComplete);
        Assert.Equal("notes/nested/note.md", Assert.Single(snapshot.Files).SourceKey);
    }

    [Fact]
    public void Capture_HonorsCancellationBeforeInspectingTheRoot()
    {
        Assert.Throws<OperationCanceledException>(
            () => FolderFileInventory.Capture(_root, "*.md", new CancellationToken(canceled: true)));
    }

    [SkippableFact]
    public void Capture_PreservesDistinctLinuxKeysAndMatchesCaseSensitively()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Requires a Linux file system.");
        File.WriteAllText(Path.Combine(_root, "Note.md"), "one");
        File.WriteAllText(Path.Combine(_root, "note.md"), "two");
        File.WriteAllText(Path.Combine(_root, "other.MD"), "three");

        var snapshot = FolderFileInventory.Capture(_root, "*.md");

        Assert.True(snapshot.IsComplete);
        Assert.Equal(["Note.md", "note.md"],
            snapshot.Files.Select(file => file.SourceKey).Order(StringComparer.Ordinal));
        Assert.Equal(3, snapshot.AllFiles.Count);
    }

    [SkippableFact]
    public async Task FolderScan_DoesNotFollowDirectoryAliases()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "note.md"), "note");
        var alias = Path.Combine(_root, "alias");
        CreateDirectoryAlias(alias, nested);

        using var connector = new LocalFolderConnector("connector", "kb", _root, "*.md");

        var changes = await ReadChangesAsync(connector);

        Assert.Equal("nested/note.md", Assert.Single(changes).SourceKey);
    }

    [SkippableFact]
    public void Capture_RejectsARootReachedThroughAnAlias()
    {
        var real = Directory.CreateDirectory(Path.Combine(_root, "real")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(real, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "note.md"), "note");
        var alias = Path.Combine(_root, "alias");
        CreateDirectoryAlias(alias, real);

        var snapshot = FolderFileInventory.Capture(Path.Combine(alias, "nested"), "*.md");

        Assert.False(snapshot.IsComplete);
        Assert.Empty(snapshot.Files);
        Assert.Contains(alias, Assert.Single(snapshot.Errors));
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

            // Junctions exercise the same reparse-point guard without the Windows symlink privilege.
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList =
                {
                    "-NoProfile", "-NonInteractive", "-Command",
                    "New-Item -ItemType Junction -Path $env:REFERENCERAG_TEST_ALIAS -Target $env:REFERENCERAG_TEST_TARGET -ErrorAction Stop | Out-Null"
                }
            };
            start.Environment["REFERENCERAG_TEST_ALIAS"] = alias;
            start.Environment["REFERENCERAG_TEST_TARGET"] = target;
            using var process = Process.Start(start)!;
            process.WaitForExit();
            Skip.If(process.ExitCode != 0, $"Junction creation failed (exit code {process.ExitCode}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or Win32Exception)
        {
            Skip.If(true, ex.Message);
        }
    }

    private static async Task<List<SourceChange>> ReadChangesAsync(LocalFolderConnector connector)
    {
        var changes = new List<SourceChange>();
        await foreach (var change in connector.ScanAsync(new SyncRequest(FullScan: true)))
        {
            changes.Add(change);
        }
        return changes;
    }

    public void Dispose()
    {
        var alias = Path.Combine(_root, "alias");
        if (Directory.Exists(alias))
            Directory.Delete(alias);

        Directory.Delete(_root, recursive: true);
    }
}
