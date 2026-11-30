using System;
using System.Security.Cryptography;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Core.Features.Ocr.Domain;
using SkiaSharp;

namespace ReferenceRAG.Core.Features.Ocr.Services;

/// <summary>
/// 基于 SkiaSharp 3.x 的零新增依赖图像预处理管道 (Pipes and Filters / Strategy Pattern)
/// 支持：子采样降维解码 (防大图 OOM)、EXIF 自动纠偏、ROI 裁剪、角度旋转、灰度/对比度/亮度/二值化/锐化，
/// 以及在无变换且尺寸合规时的零拷贝快速旁路 (Fast-Path Bypass)。
/// </summary>
public sealed class SkiaOcrImagePreprocessor
{
    public const long MaxPixelCount = 40_000_000;

    public OcrImageFrame Preprocess(ReadOnlyMemory<byte> rawBytes, OcrEffectiveOptions options)
    {
        if (rawBytes.IsEmpty)
            throw new ArgumentException("图像字节数据不能为空。");

        string contentSha256 = Convert.ToHexString(SHA256.HashData(rawBytes.Span));
        string mime = BinaryMagicGuard.DetectImageMimeType(rawBytes.Span);

        using var data = SKData.CreateCopy(rawBytes.Span);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("无法解码图像流，请确认格式为 PNG/JPEG/WEBP/BMP/GIF/TIFF。");

        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0)
            throw new InvalidDataException("图像尺寸无效。");
        if ((long)info.Width * info.Height > MaxPixelCount)
            throw new InvalidDataException($"图像像素总数 ({(long)info.Width * info.Height}) 超过上限 ({MaxPixelCount})。");

        bool hasRoi = options.Roi != null;
        bool hasExplicitRotate = options.RotateAngle is 90 or 180 or 270;
        bool hasExifRotate = codec.EncodedOrigin is SKEncodedOrigin.RightTop or SKEncodedOrigin.BottomRight or SKEncodedOrigin.LeftBottom;
        bool hasColorEnhance = options.Grayscale || Math.Abs(options.Contrast - 1.0f) > 0.01f || Math.Abs(options.Brightness) > 0.01f || options.BinarizeThreshold.HasValue || options.Sharpen;
        int maxSide = Math.Clamp(options.MaxSideLen, 256, 4096);
        int currentMaxSide = Math.Max(info.Width, info.Height);
        bool needsResize = currentMaxSide > maxSide;

        // 零变换快速旁路：若已经是常规 PNG/JPEG/WEBP/BMP 且无需任何缩放/旋转/裁剪/色彩增强，直接透传原字节
        if (!hasRoi && !hasExplicitRotate && !hasExifRotate && !hasColorEnhance && !needsResize && mime != "image/tiff" && mime != "image/gif")
        {
            return new OcrImageFrame(rawBytes, mime, info.Width, info.Height, contentSha256);
        }

        // 1. 子采样解码（当无 ROI 且需要大幅缩小时，直接让 SKCodec 按比例降采样解码，减少 75% 内存峰值）
        SKBitmap decoded;
        if (!hasRoi && needsResize)
        {
            float scale = (float)maxSide / currentMaxSide;
            var scaledDims = codec.GetScaledDimensions(scale);
            var targetInfo = new SKImageInfo(scaledDims.Width, scaledDims.Height, info.ColorType, info.AlphaType);
            decoded = SKBitmap.Decode(codec, targetInfo) ?? SKBitmap.Decode(codec) ?? throw new InvalidDataException("无法读取图像像素。");
        }
        else
        {
            decoded = SKBitmap.Decode(codec) ?? throw new InvalidDataException("无法读取图像像素。");
        }

        SKBitmap current = decoded;
        try
        {
            // 2. EXIF 方向自动修正
            if (hasExifRotate)
            {
                int exifDeg = codec.EncodedOrigin switch
                {
                    SKEncodedOrigin.RightTop => 90,
                    SKEncodedOrigin.BottomRight => 180,
                    SKEncodedOrigin.LeftBottom => 270,
                    _ => 0
                };
                if (exifDeg != 0)
                {
                    var rotated = RotateBitmap(current, exifDeg);
                    current.Dispose();
                    current = rotated;
                }
            }

            // 3. ROI 区域裁剪
            if (options.Roi != null)
            {
                var rect = ResolveRoiRect(options.Roi, current.Width, current.Height);
                var cropped = new SKBitmap(rect.Width, rect.Height, current.ColorType, current.AlphaType);
                if (!current.ExtractSubset(cropped, rect))
                {
                    cropped.Dispose();
                    throw new InvalidOperationException("ROI 区域裁剪失败。");
                }
                current.Dispose();
                current = cropped;
            }

            // 4. 显式旋转
            if (options.RotateAngle is 90 or 180 or 270)
            {
                var rotated = RotateBitmap(current, options.RotateAngle.Value);
                current.Dispose();
                current = rotated;
            }

            // 5. 缩放至 maxSideLen（若 ROI 后或精确尺寸仍超限）
            int maxDim = Math.Max(current.Width, current.Height);
            if (maxDim > maxSide)
            {
                float ratio = (float)maxSide / maxDim;
                int dstW = Math.Max(1, (int)Math.Round(current.Width * ratio));
                int dstH = Math.Max(1, (int)Math.Round(current.Height * ratio));
                var resized = new SKBitmap(dstW, dstH, current.ColorType, current.AlphaType);
                if (!current.ScalePixels(resized, SKSamplingOptions.Default))
                {
                    resized.Dispose();
                }
                else
                {
                    current.Dispose();
                    current = resized;
                }
            }

            // 6. 视觉增强滤镜（灰度、对比度/亮度、锐化、二值化）
            if (hasColorEnhance)
            {
                var enhanced = ApplyColorAndFilterEnhancements(current, options);
                current.Dispose();
                current = enhanced;
            }

            using var encoded = current.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("预处理图像编码为 PNG 失败。");
            var bytes = encoded.ToArray();
            return new OcrImageFrame(bytes, "image/png", current.Width, current.Height, contentSha256);
        }
        finally
        {
            current.Dispose();
        }
    }

    private static SKRectI ResolveRoiRect(OcrRoi roi, int width, int height)
    {
        bool isNormalized = string.Equals(roi.Unit, "normalized", StringComparison.OrdinalIgnoreCase);
        int x = isNormalized ? (int)Math.Floor(roi.X * width) : (int)Math.Floor(roi.X);
        int y = isNormalized ? (int)Math.Floor(roi.Y * height) : (int)Math.Floor(roi.Y);
        int w = isNormalized ? (int)Math.Ceiling(roi.Width * width) : (int)Math.Ceiling(roi.Width);
        int h = isNormalized ? (int)Math.Ceiling(roi.Height * height) : (int)Math.Ceiling(roi.Height);

        x = Math.Clamp(x, 0, Math.Max(0, width - 1));
        y = Math.Clamp(y, 0, Math.Max(0, height - 1));
        w = Math.Clamp(w, 1, width - x);
        h = Math.Clamp(h, 1, height - y);
        return SKRectI.Create(x, y, w, h);
    }

    private static SKBitmap RotateBitmap(SKBitmap source, int degrees)
    {
        bool swap = degrees is 90 or 270;
        int w = swap ? source.Height : source.Width;
        int h = swap ? source.Width : source.Height;
        var rotated = new SKBitmap(w, h, source.ColorType, source.AlphaType);
        using var canvas = new SKCanvas(rotated);
        canvas.Clear(SKColors.White);
        canvas.Translate(w / 2f, h / 2f);
        canvas.RotateDegrees(degrees);
        canvas.Translate(-source.Width / 2f, -source.Height / 2f);
        canvas.DrawBitmap(source, 0, 0);
        return rotated;
    }

    private static SKBitmap ApplyColorAndFilterEnhancements(SKBitmap source, OcrEffectiveOptions options)
    {
        var info = new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var result = new SKBitmap(info);
        using var canvas = new SKCanvas(result);
        canvas.Clear(SKColors.White);

        using var paint = new SKPaint();

        // 构造组合颜色矩阵：灰度 -> 对比度 -> 亮度
        float c = options.Contrast;
        float b = options.Brightness;
        float t = 0.5f * (1.0f - c) + b;

        float[] matrix;
        if (options.Grayscale || options.BinarizeThreshold.HasValue)
        {
            const float rw = 0.299f, gw = 0.587f, bw = 0.114f;
            matrix =
            [
                rw * c, gw * c, bw * c, 0, t,
                rw * c, gw * c, bw * c, 0, t,
                rw * c, gw * c, bw * c, 0, t,
                0,      0,      0,      1, 0
            ];
        }
        else
        {
            matrix =
            [
                c, 0, 0, 0, t,
                0, c, 0, 0, t,
                0, 0, c, 0, t,
                0, 0, 0, 1, 0
            ];
        }

        paint.ColorFilter = SKColorFilter.CreateColorMatrix(matrix);

        if (options.Sharpen)
        {
            ReadOnlySpan<float> kernel =
            [
                 0f, -1f,  0f,
                -1f,  5f, -1f,
                 0f, -1f,  0f
            ];
            paint.ImageFilter = SKImageFilter.CreateMatrixConvolution(
                new SKSizeI(3, 3),
                kernel,
                1f,
                0f,
                new SKPointI(1, 1),
                SKShaderTileMode.Clamp,
                true);
        }

        canvas.DrawBitmap(source, 0, 0, paint);

        if (options.BinarizeThreshold is { } thresh)
        {
            var span = result.GetPixelSpan();
            byte threshold = (byte)Math.Clamp(thresh, 0, 255);
            for (int i = 0; i + 3 < span.Length; i += 4)
            {
                byte lum = span[i];
                byte val = lum >= threshold ? (byte)255 : (byte)0;
                span[i] = val;
                span[i + 1] = val;
                span[i + 2] = val;
                span[i + 3] = 255;
            }
        }

        return result;
    }
}
