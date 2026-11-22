using System;
using Docnet.Core;
using Docnet.Core.Models;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Services;

/// <summary>
/// 基于 Google Chromium PDFium 原生引擎的工业级 PDF 整页光栅化渲染器（适配器模式）
/// 跨平台（Windows/Linux/macOS）原生支持，单页渲染仅 10~30ms，所见即所得。
/// </summary>
public sealed class PdfiumPageRasterizer : IPdfPageRasterizer
{
    private readonly ILogger<PdfiumPageRasterizer>? _logger;
    private readonly bool _isAvailable;

    public PdfiumPageRasterizer(ILogger<PdfiumPageRasterizer>? logger = null)
    {
        _logger = logger;
        try
        {
            // 探测 DocLib 原生库加载状态
            var instance = DocLib.Instance;
            _isAvailable = instance != null;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[PdfiumPageRasterizer] PDFium 原生运行时加载失败，整页光栅化渲染能力不可用");
            _isAvailable = false;
        }
    }

    public bool IsAvailable => _isAvailable;

    public byte[]? RasterizePageToPng(byte[] pdfBytes, int pageIndex, int maxDimension = 1536)
    {
        if (!_isAvailable || pdfBytes == null || pdfBytes.Length == 0 || pageIndex < 0)
        {
            return null;
        }

        try
        {
            int clampDimension = Math.Clamp(maxDimension, 512, 3840);
            var dimensions = new PageDimensions(clampDimension, clampDimension);

            // PDFium 会在渲染时等比缩放至包含于 dimensions 边界内
            using var docReader = DocLib.Instance.GetDocReader(pdfBytes, dimensions);
            int pageCount = docReader.GetPageCount();
            if (pageIndex >= pageCount)
            {
                _logger?.LogWarning("[PdfiumPageRasterizer] 目标页码 {Page} 超出总页数 {Total}", pageIndex, pageCount);
                return null;
            }

            using var pageReader = docReader.GetPageReader(pageIndex);
            int width = pageReader.GetPageWidth();
            int height = pageReader.GetPageHeight();
            var bgraBytes = pageReader.GetImage();

            if (bgraBytes == null || bgraBytes.Length == 0 || width <= 0 || height <= 0)
            {
                _logger?.LogWarning("[PdfiumPageRasterizer] 渲染页码 {Page} 未获得有效点阵数据", pageIndex);
                return null;
            }

            var pngBytes = RawImageEncoder.EncodeBgraToPng(bgraBytes, width, height);
            _logger?.LogDebug("[PdfiumPageRasterizer] 成功渲染第 {Page} 页: {W}x{H}, PNG 体积: {Size} 字节",
                pageIndex + 1, width, height, pngBytes.Length);

            return pngBytes;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[PdfiumPageRasterizer] 渲染第 {Page} 页异常", pageIndex + 1);
            return null;
        }
    }
}
