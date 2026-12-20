using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage;

/// <summary>
/// 将旧版全局 Sources 清单一次性导入知识库目录。
/// 后续新增来源由来源管理 API 同步写入 connector，不再于每次启动反向导入投影。
/// </summary>
public static class LegacySourceMigrator
{
    public static async Task MigrateLegacySourcesAsync(
        ICatalogStore catalogStore,
        ConfigManager configManager,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        var sources = configManager.Load().Sources?
            .Where(source => !string.IsNullOrWhiteSpace(source.Path))
            .Select(source =>
            {
                string targetPath;
                try
                {
                    targetPath = Path.GetFullPath(source.Path);
                }
                catch
                {
                    targetPath = source.Path;
                }

                var filePattern = source.FilePatterns is { Count: > 0 }
                    ? string.Join(";", source.FilePatterns)
                    : "*.md;*.txt";

                return new LegacySourceConnectorInput(targetPath, filePattern, source.Enabled);
            })
            .ToArray() ?? Array.Empty<LegacySourceConnectorInput>();

        var result = await catalogStore.ApplyLegacySourceMigrationOnceAsync(sources, ct);
        if (result.AlreadyCompleted)
        {
            logger?.LogDebug("[LegacySourceMigrator] 旧 Sources 导入此前已完成，跳过启动期导入");
            return;
        }

        logger?.LogInformation(
            "[LegacySourceMigrator] 旧 Sources 首次导入完成: {SourceCount} 项，新增 {ConnectorCount} 个连接器，KnowledgeBaseId={KnowledgeBaseId}",
            sources.Length, result.AddedConnectorCount, result.KnowledgeBaseId ?? "<none>");
    }
}
