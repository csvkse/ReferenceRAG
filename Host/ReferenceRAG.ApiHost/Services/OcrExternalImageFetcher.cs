using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;

namespace ReferenceRAG.ApiHost.Services;

/// <summary>
/// SSRF 防护外部图像/文档获取异常
/// </summary>
public sealed class ExternalFetchDeniedException : UnauthorizedAccessException
{
    public ExternalFetchDeniedException(string message) : base(message) { }
}

/// <summary>
/// 具备纵深 SSRF 防御与流式体积截断的外部图像/文档 URL 拉取适配器
/// 1. 协议仅限 HTTP/HTTPS；
/// 2. ConnectCallback 内解析 DNS 并强制校验目标 IP（拦截回环/私网/链路本地/元数据/CGNAT/组播），杜绝 DNS 重绑定；
/// 3. 禁用自动重定向（最多安全跟随 2 跳且每跳重验）；
/// 4. 边读边校验字节上限及二进制图像/PDF 魔数。
/// </summary>
public static class OcrExternalImageFetcher
{
    private const int MaxRedirects = 2;

    public static async Task<byte[]> FetchAsync(
        string rawUrl,
        OcrExecutionOptions options,
        bool allowPdf = false,
        CancellationToken ct = default)
    {
        if (!options.AllowExternalUrl)
            throw new ExternalFetchDeniedException("管理员已禁用外部 URL 图片抓取功能。");

        if (!Uri.TryCreate(rawUrl?.Trim(), UriKind.Absolute, out var currentUri) ||
            (currentUri.Scheme != Uri.UriSchemeHttp && currentUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("imageUrl 必须是合法的 http:// 或 https:// 地址。");
        }

        var maxBytes = options.MaxExternalImageBytes > 0 ? options.MaxExternalImageBytes : OcrImageInput.MaxBytes;
        var timeoutSeconds = Math.Clamp(options.ExternalFetchTimeoutSeconds, 3, 60);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false, // 直连经 ConnectCallback 校验，防止代理绕过本地 IP 封锁
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = async (ctx, token) =>
            {
                var host = ctx.DnsEndPoint.Host;
                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literalIp))
                {
                    addresses = [literalIp];
                }
                else
                {
                    addresses = await Dns.GetHostAddressesAsync(host, token);
                }

                if (addresses.Length == 0)
                    throw new ExternalFetchDeniedException($"无法解析目标主机地址: {host}");

                IPAddress? safeIp = null;
                foreach (var addr in addresses)
                {
                    if (!options.AllowPrivateNetworkUrls && IsBlockedIpAddress(addr))
                    {
                        throw new ExternalFetchDeniedException($"安全策略拒绝访问内网或保留地址 ({addr})。");
                    }
                    safeIp ??= addr;
                }

                var socket = new Socket(safeIp!.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(safeIp, ctx.DnsEndPoint.Port), token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };

        using var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ReferenceRAG-OCR-Fetcher/1.0");

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!options.AllowPrivateNetworkUrls && IsBlockedHostname(currentUri.Host))
                throw new ExternalFetchDeniedException($"安全策略拒绝访问本地或保留域名: {currentUri.Host}");

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            }
            catch (HttpRequestException ex) when (ex.InnerException is ExternalFetchDeniedException denied)
            {
                throw denied;
            }
            using var ownedResponse = response;

            if ((int)response.StatusCode is >= 300 and <= 399 && response.Headers.Location != null)
            {
                if (hop == MaxRedirects)
                    throw new ExternalFetchDeniedException("外部 URL 重定向次数过多，已阻断。");

                var nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);

                if (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
                    throw new ExternalFetchDeniedException("外部 URL 重定向到了非 HTTP/HTTPS 协议，已阻断。");

                currentUri = nextUri;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new IOException($"外部图片下载失败，远端返回 HTTP {(int)response.StatusCode}。");
            }

            if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
            {
                throw new InvalidDataException($"外部文件大小 ({len} 字节) 超过上限 ({maxBytes} 字节)。");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            return await ReadAndValidateStreamAsync(stream, maxBytes, allowPdf, timeoutCts.Token);
        }

        throw new ExternalFetchDeniedException("外部 URL 解析中止。");
    }

    private static async Task<byte[]> ReadAndValidateStreamAsync(Stream stream, long maxBytes, bool allowPdf, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + read > maxBytes)
                throw new InvalidDataException($"外部文件超过上限 ({maxBytes / (1024 * 1024)} MB)。");
            output.Write(buffer, 0, read);
        }

        var bytes = output.ToArray();
        bool valid = allowPdf
            ? (BinaryMagicGuard.IsImage(bytes) || BinaryMagicGuard.IsPdf(bytes))
            : BinaryMagicGuard.IsImage(bytes);

        if (!valid)
            throw new InvalidDataException(allowPdf
                ? "外部 URL 内容不是有效的图像或 PDF 文档。"
                : "外部 URL 内容不是有效的 PNG、JPEG、BMP、GIF、WebP 或 TIFF 图像。");

        return bytes;
    }

    internal static bool IsBlockedHostname(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        return h == "localhost" || h.EndsWith(".localhost") || h.EndsWith(".local") || h.EndsWith(".internal");
    }

    internal static bool IsBlockedIpAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.Broadcast) || ip.Equals(IPAddress.None) || ip.IsIPv6Multicast)
            return true;

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] switch
            {
                0 => true,                                                     // 0.0.0.0/8
                10 => true,                                                    // 10.0.0.0/8
                127 => true,                                                   // 127.0.0.0/8
                100 => bytes[1] >= 64 && bytes[1] <= 127,                      // 100.64.0.0/10 CGNAT
                169 => bytes[1] == 254,                                        // 169.254.0.0/16 Link-local / Metadata
                172 => bytes[1] >= 16 && bytes[1] <= 31,                       // 172.16.0.0/12
                192 => (bytes[1] == 168) ||                                    // 192.168.0.0/16
                       (bytes[1] == 0 && bytes[2] == 0) ||                     // 192.0.0.0/24
                       (bytes[1] == 0 && bytes[2] == 2),                       // 192.0.2.0/24 TEST-NET-1
                198 => (bytes[1] == 18 || bytes[1] == 19) ||                   // 198.18.0.0/15 Benchmark
                       (bytes[1] == 51 && bytes[2] == 100),                    // 198.51.100.0/24 TEST-NET-2
                203 => bytes[1] == 0 && bytes[2] == 113,                       // 203.0.113.0/24 TEST-NET-3
                >= 224 => true,                                                // Multicast & Reserved
                _ => false
            };
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Teredo)
                return true;

            var bytes = ip.GetAddressBytes();
            // fc00::/7 Unique Local Address (ULA)
            if ((bytes[0] & 0xFE) == 0xFC) return true;
        }

        return false;
    }
}
