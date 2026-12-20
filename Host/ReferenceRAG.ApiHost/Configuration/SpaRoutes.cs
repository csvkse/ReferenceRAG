namespace ReferenceRAG.ApiHost.Configuration;

/// <summary>
/// 前端 SPA 页面路由单一事实源（Single Source of Truth）：
/// 同时驱动 ApiKeyMiddleware 白名单与 RagWebHostExtensions 的 index.html 回退映射，
/// 彻底杜绝新增页面路由（如 /bookshelves、/ner-curation）时两端漂移导致刷新 401/404。
/// </summary>
public static class SpaRoutes
{
    public static readonly string[] PageRoutes =
    {
        "/",
        "/login",
        "/dashboard",
        "/search",
        "/sources",
        "/knowledge-bases",
        "/bookshelves",
        "/file-search",
        "/reader",
        "/settings",
        "/performance",
        "/api-help",
        "/models",
        "/system",
        "/bm25-index",
        "/guide",
        "/graph",
        "/ner-curation",
        "/chat",
        "/logs",
        "/apikeys"
    };

    public static readonly HashSet<string> WhitelistedPageRoutes = new(
        PageRoutes.Append("/index.html"),
        StringComparer.OrdinalIgnoreCase);
}
