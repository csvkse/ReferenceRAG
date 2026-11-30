using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Domain;

/// <summary>
/// OCR 自定义参数预设仓库契约
/// </summary>
public interface IOcrProfileStore
{
    Task<IReadOnlyList<OcrNamedProfile>> ListAsync(CancellationToken ct = default);
    Task<OcrNamedProfile?> GetAsync(string profileId, CancellationToken ct = default);
    Task<OcrNamedProfile> SaveAsync(OcrNamedProfile profile, CancellationToken ct = default);
    Task<bool> DeleteAsync(string profileId, CancellationToken ct = default);
}
