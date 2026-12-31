using System;
using System.IO;
using System.Linq;
using Xunit;

namespace ReferenceRAG.Host.Tests;

public sealed class LegacyCleanupAntiRegressionGateTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Packages.props")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Cannot locate ReferenceRAG repository root.");
    }

    [Fact]
    public void LegacySingleDbFiles_MustRemainDeleted()
    {
        var root = FindRepoRoot();
        string[] forbiddenFiles =
        [
            "Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteVectorStore.cs",
            "Infrastructure/ReferenceRAG.Infrastructure/Features/Database/JsonVectorStore.cs",
            "Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SharedSqliteConnection.cs",
            "Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteGraphStore.cs",
            "Business/ReferenceRAG.Business/Features/Search/Services/SearchService.cs",
            "Business/ReferenceRAG.Business/Features/Search/Services/HybridSearchService.cs",
            "Host/ReferenceRAG.ApiHost/Controllers/IndexController.cs",
            "Host/ReferenceRAG.ApiHost/Controllers/BM25IndexController.cs",
            "Host/ReferenceRAG.ApiHost/Controllers/AIQueryController.cs"
        ];

        foreach (var rel in forbiddenFiles)
        {
            Assert.False(File.Exists(Path.Combine(root, rel)), $"Legacy file regressed back into repo: {rel}");
        }
    }

    [Fact]
    public void SqliteVecPreviewPackage_MustRemainRemoved()
    {
        var root = FindRepoRoot();
        var props = File.ReadAllText(Path.Combine(root, "Directory.Packages.props"));
        var infraCsproj = File.ReadAllText(Path.Combine(root, "Infrastructure/ReferenceRAG.Infrastructure/ReferenceRAG.Infrastructure.csproj"));

        Assert.DoesNotContain("SqliteVec", props, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SqliteVec", infraCsproj, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SqliteKnowledgeBaseStore_UsesPragmaUserVersion()
    {
        var root = FindRepoRoot();
        var store = File.ReadAllText(Path.Combine(root, "Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs"));
        Assert.Contains("PRAGMA user_version", store, StringComparison.OrdinalIgnoreCase);
    }
}
