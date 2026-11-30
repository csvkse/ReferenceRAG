using System.Security.Cryptography;
using System.Text.Json;
using ReferenceRAG.Core.Features.KnowledgeBase.Connectors;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.Security;

namespace ReferenceRAG.Core.Features.KnowledgeBase.Jobs;

public sealed record FolderReconciliationRequest(string PlanToken, bool Confirm, bool IncludeExcluded = false,
    IReadOnlyList<string>? DeferredPaths = null, IReadOnlyList<string>? RetainedIndexPaths = null);

public sealed record FolderReconciliationPreview(
    bool IsComplete,
    IReadOnlyList<string> Errors,
    int IndexCount,
    int DiskCount,
    int MatchedCount,
    IReadOnlyList<string> IndexOnly,
    IReadOnlyList<string> DiskOnly,
    IReadOnlyList<string> ExcludedByRule,
    IReadOnlyList<string> Ambiguous,
    bool RequiresConfirmation,
    string? PlanToken,
    IReadOnlyList<string> Modified,
    IReadOnlyList<string> ParseFailures,
    bool IncludeExcluded,
    IReadOnlyList<string> DeferredPaths,
    IReadOnlyList<string> RetainedIndexPaths);

internal sealed record FolderReconciliationPlan(
    ConnectorDefinition Connector,
    FolderFileSnapshot Disk,
    string? Mount,
    string DiskToken,
    ConnectorIndexSnapshot Index,
    FolderReconciliationPreview Preview,
    IReadOnlyList<FolderFileEntry> Upserts,
    IReadOnlyList<ConnectorIndexDeleteCandidate> Deletes,
    IReadOnlyDictionary<string, FolderFileEntry> ExcludedFiles)
{
    private static readonly StringComparer Keys = FolderFileInventory.SourceKeyComparer;

    public static FolderReconciliationPlan Create(ConnectorDefinition connector, FolderFileSnapshot disk,
        string? initialMount, ConnectorIndexSnapshot index, int confirmationCount, double confirmationRatio,
        bool includeExcluded, IReadOnlyList<string>? deferredPaths, IReadOnlyList<string>? retainedIndexPaths)
    {
        var errors = disk.Errors.ToList();
        var diskToken = GetDiskToken(disk, initialMount);
        if (diskToken == null && disk.IsComplete)
            errors.Add("无法验证连接器目录所在的文件系统。");

        var files = disk.Files.ToDictionary(f => f.SourceKey, Keys);
        var all = disk.AllFiles.ToDictionary(f => f.SourceKey, Keys);
        var indexed = new Dictionary<string, List<ConnectorIndexedDocument>>(Keys);
        var ambiguous = new List<string>();
        var protectedKeys = new HashSet<string>(Keys);
        var excluded = new List<string>();
        var excludedFiles = new Dictionary<string, FolderFileEntry>(Keys);
        var deletes = new List<ConnectorIndexDeleteCandidate>();
        var missing = new List<string>();
        var failures = new List<string>();
        foreach (var document in index.Documents)
        {
            var relative = GetRelativeKey(disk.RootPath, document.Locator ?? Path.Combine(disk.RootPath, document.SourceKey));
            if (relative == null || (!Keys.Equals(relative, document.SourceKey) && all.ContainsKey(document.SourceKey)))
            {
                ambiguous.Add(document.SourceKey);
                protectedKeys.Add(document.SourceKey);
                if (relative != null) protectedKeys.Add(relative);
                continue;
            }

            if (!indexed.TryGetValue(relative, out var records))
                indexed.Add(relative, records = []);
            records.Add(document);
        }

        var upserts = new List<FolderFileEntry>();
        var diskOnly = new List<string>();
        var modified = new List<string>();
        var matchedCount = 0;
        foreach (var (key, records) in indexed)
        {
            if (records.Count != 1 || protectedKeys.Contains(key))
            {
                ambiguous.AddRange(records.Select(r => r.SourceKey));
                protectedKeys.Add(key);
                continue;
            }

            var record = records[0];
            if (files.TryGetValue(key, out var file))
            {
                matchedCount++;
                var failed = record.ParseStatus is not (null or "Success");
                if (failed) failures.Add(key);
                if (Keys.Equals(record.SourceKey, key) && (file.SourceRevision != record.SourceRevision || failed))
                {
                    modified.Add(key);
                    upserts.Add(file);
                }
            }
            else if (all.TryGetValue(key, out var excludedFile) && Keys.Equals(record.SourceKey, key))
            {
                excluded.Add(record.SourceKey);
                if (includeExcluded)
                {
                    deletes.Add(new(record.DocumentId, record.SourceKey, record.Version));
                    excludedFiles.Add(record.SourceKey, excludedFile);
                }
            }
            else if (Keys.Equals(record.SourceKey, key) && IsAbsent(disk.RootPath, key))
            {
                deletes.Add(new(record.DocumentId, record.SourceKey, record.Version));
                missing.Add(record.SourceKey);
            }
            else
            {
                ambiguous.Add(record.SourceKey);
            }
        }

        foreach (var (key, file) in files)
        {
            if (indexed.ContainsKey(key) || protectedKeys.Contains(key)) continue;
            diskOnly.Add(key);
            upserts.Add(file);
        }

        deletes.Sort((a, b) => StringComparer.Ordinal.Compare(a.SourceKey, b.SourceKey));
        var deferred = (deferredPaths ?? []).ToHashSet(StringComparer.Ordinal);
        var diskOnlyKeys = diskOnly.ToHashSet(StringComparer.Ordinal);
        if (!deferred.IsSubsetOf(diskOnlyKeys))
            throw new InvalidOperationException("暂缓项必须是本次预览中仅磁盘存在的完整相对路径。");
        var sortedDeferred = Sort(deferred);
        var retained = (retainedIndexPaths ?? []).ToHashSet(StringComparer.Ordinal);
        if (!retained.IsSubsetOf(missing.ToHashSet(StringComparer.Ordinal)))
            throw new InvalidOperationException("保留项必须是本次预览中仅索引存在的完整相对路径。");
        var sortedRetained = Sort(retained);
        deletes.RemoveAll(candidate => retained.Contains(candidate.SourceKey));
        var isComplete = disk.IsComplete && diskToken != null;
        var requiresConfirmation = deferred.Count > 0 || retained.Count > 0 ||
            (deletes.Count > 0 && (excludedFiles.Count > 0 || disk.Files.Count == 0 ||
            deletes.Count >= confirmationCount || deletes.Count >= index.Documents.Count * confirmationRatio));
        var planToken = isComplete
            ? Fingerprint(new { connector.Id, connector.KnowledgeBaseId, connector.TargetPath, connector.FilePattern,
                connector.ConfigRevision, connector.Kind, connector.Enabled,
                diskToken, index.IndexEpoch, index.ReadRevision, deletes, requiresConfirmation, includeExcluded, sortedDeferred, sortedRetained,
                Excluded = excludedFiles.Values.OrderBy(f => f.SourceKey, StringComparer.Ordinal) })
            : null;
        var preview = new FolderReconciliationPreview(isComplete, errors, index.Documents.Count, disk.Files.Count,
            matchedCount, Sort(missing), Sort(diskOnly), Sort(excluded), Sort(ambiguous.Distinct(Keys)),
            requiresConfirmation, planToken, Sort(modified), Sort(failures), includeExcluded, sortedDeferred, sortedRetained);
        return new(connector, disk, initialMount, diskToken ?? "", index, preview,
            upserts.Where(f => !deferred.Contains(f.SourceKey)).OrderBy(f => f.SourceKey, StringComparer.Ordinal).ToArray(),
            deletes, excludedFiles);
    }

    public static string? GetDiskToken(FolderFileSnapshot disk, string? initialMount)
    {
        var mount = GetMount(disk.RootPath);
        return disk.IsComplete && mount != null && mount == initialMount
            ? Fingerprint(new { disk.RootPath, mount, Files = disk.Files.OrderBy(f => f.SourceKey, StringComparer.Ordinal) })
            : null;
    }

    public static string? GetMount(string root)
    {
        try
        {
            root = FolderFileInventory.NormalizeRoot(root);
            FolderFileInventory.EnsureRootIsRegular(root);
            if (OperatingSystem.IsLinux())
                return GetLinuxMountSignature(root, File.ReadLines("/proc/self/mountinfo"));
            var drive = DriveInfo.GetDrives().Where(d => GetRelativeKey(d.Name, root, allowRoot: true) != null)
                .MaxBy(d => d.Name.Length);
            return drive is { IsReady: true } ? Fingerprint(new { drive.Name, drive.DriveFormat, drive.VolumeLabel }) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static string? GetLinuxMountSignature(string root, IEnumerable<string> mountInfo)
    {
        // A vanished child mount can otherwise look like a mass file deletion.
        var mounts = mountInfo.Select(line => line.Split(' '))
            .Where(fields => fields.Length > 5)
            .Select(fields => (Id: fields[0], Device: fields[2], Path: fields[4].Replace("\\040", " ")
                .Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\")))
            .ToArray();
        var covering = mounts.Where(entry => IsAtOrBelow(entry.Path, root))
            .OrderByDescending(entry => entry.Path.Length)
            .ThenByDescending(entry => long.TryParse(entry.Id, out var id) ? id : 0)
            .FirstOrDefault();
        return covering.Id == null ? null : Fingerprint(new
        {
            Covering = new { covering.Id, covering.Device, covering.Path },
            Descendants = mounts.Where(entry => IsAtOrBelow(root, entry.Path))
                .OrderBy(entry => entry.Id, StringComparer.Ordinal)
                .Select(entry => new { entry.Id, entry.Device, entry.Path })
        });
    }

    private static bool IsAtOrBelow(string root, string path)
        => path == root || path.StartsWith(root.EndsWith('/') ? root : root + '/', StringComparison.Ordinal);

    public bool CanDelete(string key)
        => ExcludedFiles.TryGetValue(key, out var file)
            ? VerifyDiskPath(Disk.RootPath, key, file.SourceRevision)
            : IsAbsent(Disk.RootPath, key);

    public bool IsCurrentFile(SourceChange change) => change.SourceRevision != null &&
        VerifyDiskPath(Disk.RootPath, change.SourceKey, change.SourceRevision);

    private static bool IsAbsent(string root, string key) => VerifyDiskPath(root, key, expectedRevision: null);

    internal static bool VerifyDiskPath(string root, string key, string? expectedRevision, IFileSystemLinkProbe? linkProbe = null)
    {
        // Walk from the verified root. A missing entry proves absence, but a
        // permission failure, symlink or non-directory ancestor does not.
        var probe = linkProbe ?? NativeFileSystemLinkProbe.Instance;
        var path = root;
        var entries = key.Split('/');
        for (var i = 0; i < entries.Length; i++)
        {
            try
            {
                path = Path.Combine(path, entries[i]);
                var entry = probe.Inspect(path);
                if (!entry.IsAccessible)
                    return false;
                if (!entry.ExistsOnDisk)
                    return expectedRevision == null;
                if (entry.IsLink || (!entry.IsDirectory && i != entries.Length - 1))
                    return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        if (expectedRevision == null) return false;
        try
        {
            var info = new FileInfo(path);
            return $"{info.LastWriteTimeUtc.Ticks}_{info.Length}" == expectedRevision;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static string? GetRelativeKey(string root, string path, bool allowRoot = false)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path)) return null;
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            return relative == "." ? (allowRoot ? relative : null)
                : relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative)
                    ? null : relative;
        }
        catch (ArgumentException) { return null; }
    }

    private static string[] Sort(IEnumerable<string> keys) => keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

    private static string Fingerprint<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
