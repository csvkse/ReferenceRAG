using System;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Domain;

/// <summary>
/// PDF 整页高保真光栅化渲染服务契约（工业级扫描件与复杂排版兜底设施）
/// </summary>
public interface IPdfPageRasterizer
{
    /// <summary>
    /// 光栅化渲染内核是否可用（如 Chromium PDFium 原生二进制库是否加载成功）
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// 将指定 PDF 字节流的特定页码渲染为标准 PNG 图片字节流
    /// </summary>
    /// <param name="pdfBytes">完整 PDF 文件二进制数据</param>
    /// <param name="pageIndex">从 0 开始的物理页码索引</param>
    /// <param name="maxDimension">渲染长边像素上限（默认 1536，兼顾清晰度与推理速度）</param>
    /// <returns>编码后的 PNG 图片字节，渲染失败时返回 null</returns>
    byte[]? RasterizePageToPng(byte[] pdfBytes, int pageIndex, int maxDimension = 1536);
}
