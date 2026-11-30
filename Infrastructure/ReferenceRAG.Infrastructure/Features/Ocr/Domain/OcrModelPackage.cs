using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Core.Features.Ocr.Domain;

public sealed record OcrModelAsset(string RelativeUrl, string Sha256, long Bytes)
{
    public string FileName => Path.GetFileName(RelativeUrl);
    public Uri DownloadUri => new("https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/" + RelativeUrl);
}

public sealed record OcrModelPackage(string Id, string Name, string Description, double SizeMb,
    OcrModelAsset Detector, OcrModelAsset Classifier, OcrModelAsset Recognizer, OcrModelAsset Dictionary)
{
    // Model hashes are published in the versioned RapidOCR catalog. The dictionary hash is for the matching PP-OCRv4 alphabet.
    private static readonly OcrModelAsset Angle = new("onnx/PP-OCRv4/cls/ch_ppocr_mobile_v2.0_cls_mobile.onnx",
        "e47acedf663230f8863ff1ab0e64dd2d82b838fceb5957146dab185a89d6215c", 585532);
    private static readonly OcrModelAsset Keys = new("paddle/PP-OCRv4/rec/ch_PP-OCRv4_rec_mobile/ppocr_keys_v1.txt",
        "28b2362ad4ab2dc38769aa72feb535e3a9ddb3fd2a7585a05920e6393b1dc7f7", 26249);

    public static IReadOnlyList<OcrModelPackage> All { get; } =
    [
        new("pp-ocrv4-mobile", "PP-OCRv4 Mobile 极速超轻量包", "端侧文本检测、方向校正及中英文识别", 16.2,
            new("onnx/PP-OCRv4/det/ch_PP-OCRv4_det_mobile.onnx", "d2a7720d45a54257208b1e13e36a8479894cb74155a5efe29462512d42f49da9", 4745517),
            Angle,
            new("onnx/PP-OCRv4/rec/ch_PP-OCRv4_rec_mobile.onnx", "48fc40f24f6d2a207a2b1091d3437eb3cc3eb6b676dc3ef9c37384005483683b", 10857958), Keys),
        new("pp-ocrv4-server", "PP-OCRv4 Server 高精全量包", "高精度文本检测与中英文识别，适合复杂排版", 204.5,
            new("onnx/PP-OCRv4/det/ch_PP-OCRv4_det_server.onnx", "cfa39a3f298f6d3fc71789834d15da36d11a6c59b489fc16ea4733728012f786", 113352104),
            Angle,
            new("onnx/PP-OCRv4/rec/ch_PP-OCRv4_rec_server.onnx", "6a2676219be9907c7fc9cf61ebaa843bf2898777def567925b78886fcd90c07a", 90530732), Keys)
    ];

    public OcrModelAsset[] Assets => [Detector, Classifier, Recognizer, Dictionary];

    public static OcrModelPackage? Find(string id) => All.FirstOrDefault(package => package.Id == id);

    public static string ResolveRoot(ConfigManager configManager, OcrExecutionOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.CustomModelDirectory)) return Path.GetFullPath(options.CustomModelDirectory);
        var root = configManager.Load().ModelsRootPath;
        return Path.GetFullPath(Path.Combine(string.IsNullOrWhiteSpace(root) ? Path.Combine(AppContext.BaseDirectory, "models") : root, "ocr"));
    }

    public string DirectoryUnder(string root) => Path.Combine(root, Id);

    public bool IsInstalled(string root) => Assets.All(asset =>
    {
        var file = new FileInfo(Path.Combine(DirectoryUnder(root), asset.FileName));
        return file.Exists && file.Length == asset.Bytes;
    });
}
