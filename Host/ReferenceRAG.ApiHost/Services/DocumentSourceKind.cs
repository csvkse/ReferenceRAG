namespace ReferenceRAG.ApiHost.Services;

internal static class DocumentSourceKind
{
    public const string Folder = "Folder";
    public const string File = "File";

    public static string? NormalizeLocal(string? kind) => kind?.ToLowerInvariant() switch
    {
        "folder" or "localfolder" => Folder,
        "file" or "singlefile" => File,
        _ => null
    };
}
