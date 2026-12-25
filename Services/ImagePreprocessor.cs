using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace PdfCompressor.Services;

public sealed record ProcessedPageResult(
    int WidthPx,
    int HeightPx,
    double WidthPt,
    double HeightPt,
    bool IsMonochrome,
    byte[] Mask1BitFlate,
    int BgWidthPx,
    int BgHeightPx,
    byte[]? BgJpegBytes
);

/// <summary>
/// Provides fast, pure-.NET document image preprocessing: adaptive background whitening,
/// despeckling, MRC (text mask vs color stamp/signature) separation, and PDF stream encoding.
/// </summary>
public static class ImagePreprocessor
{
    private static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo.GetImageEncoders()
        .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public static ProcessedPageResult ProcessPage(
        string pngPath,
        int renderDpi,
        bool forceMonochrome,
        bool whitenBackground,
        int bgDpi,
        int bgJpegQuality)
    {
        using var srcBitmap = new Bitmap(pngPath);
        int width = srcBitmap.Width;
        int height = srcBitmap.Height;

        double widthPt = width * 72.0 / renderDpi;
        double heightPt = height * 72.0 / renderDpi;

        byte[] bgr = ExtractBgr24Bytes(srcBitmap, out int stride);
        int pixelCount = width * height;

        // Compute luminance & chroma
        byte[] lum = new byte[pixelCount];
        byte[] chroma = new byte[pixelCount];
        int coloredPixelCount = 0;

        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * stride;
            int outRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int idx = rowOffset + x * 3;
                byte b = bgr[idx];
                byte g = bgr[idx + 1];
                byte r = bgr[idx + 2];

                int yVal = (299 * r + 587 * g + 114 * b) / 1000;
                lum[outRow + x] = (byte)yVal;

                byte maxC = Math.Max(r, Math.Max(g, b));
                byte minC = Math.Min(r, Math.Min(g, b));
                byte c = (byte)(maxC - minC);
                chroma[outRow + x] = c;

                // Count visibly colored pixels (e.g., red stamps, blue ink) that are not near-white noise
                if (c >= 40 && yVal < 235)
                {
                    coloredPixelCount++;
                }
            }
        }

        // Consider page monochrome if forced or < 0.05% of pixels have meaningful color
        bool isMonochrome = forceMonochrome || coloredPixelCount < Math.Max(50, pixelCount / 2000);

        // Build 1-bit text mask (1 = foreground black text, 0 = background)
        byte[] mask = BuildTextMask(lum, chroma, width, height, whitenBackground, isMonochrome);
        DespeckleIsolatedDots(mask, width, height);

        if (isMonochrome)
        {
            // For pure monochrome PDF page: DeviceGray 1-bit where 0=black, 1=white
            byte[] flateMask = Pack1BitToFlate(mask, width, height, invertOneToBlack: true);
            return new ProcessedPageResult(width, height, widthPt, heightPt, true, flateMask, 0, 0, null);
        }

        // MRC Mode:
        // 1. Mask is /ImageMask true with /Decode [1 0] -> 1=painted black, 0=transparent
        byte[] mrcFlateMask = Pack1BitToFlate(mask, width, height, invertOneToBlack: false);

        // 2. Inpaint masked text pixels in BGR buffer so low-res JPEG background has no dark text halos
        InpaintMaskedPixels(bgr, stride, mask, width, height);

        // 3. Downsample background to bgDpi and encode as JPEG
        double scale = Math.Clamp((double)bgDpi / renderDpi, 0.2, 1.0);
        int bgW = Math.Max(1, (int)Math.Round(width * scale));
        int bgH = Math.Max(1, (int)Math.Round(height * scale));
        byte[] bgJpeg = EncodeDownsampledJpeg(bgr, stride, width, height, bgW, bgH, bgJpegQuality);

        return new ProcessedPageResult(width, height, widthPt, heightPt, false, mrcFlateMask, bgW, bgH, bgJpeg);
    }

    private static byte[] ExtractBgr24Bytes(Bitmap bitmap, out int stride)
    {
        if (bitmap.PixelFormat == PixelFormat.Format24bppRgb)
        {
            return Copy24BppBytes(bitmap, out stride);
        }

        using var converted = new Bitmap(bitmap.Width, bitmap.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(converted))
        {
            g.DrawImage(bitmap, 0, 0, bitmap.Width, bitmap.Height);
        }
        return Copy24BppBytes(converted, out stride);
    }

    private static byte[] Copy24BppBytes(Bitmap bmp, out int stride)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            stride = data.Stride;
            byte[] bytes = new byte[stride * bmp.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static byte[] BuildTextMask(
        byte[] lum,
        byte[] chroma,
        int width,
        int height,
        bool whitenBackground,
        bool isMonochrome)
    {
        byte[] mask = new byte[width * height];

        if (!whitenBackground)
        {
            // Global threshold fallback
            for (int i = 0; i < lum.Length; i++)
            {
                bool isDark = lum[i] < 165;
                bool isNeutral = isMonochrome || chroma[i] < 45;
                mask[i] = (byte)(isDark && isNeutral ? 1 : 0);
            }
            return mask;
        }

        // Fast Integral Image for Bradley-Roth adaptive thresholding
        long[] integral = new long[(width + 1) * (height + 1)];
        int iw = width + 1;

        for (int y = 0; y < height; y++)
        {
            long rowSum = 0;
            int lumRow = y * width;
            int intRow = (y + 1) * iw;
            int prevRow = y * iw;
            for (int x = 0; x < width; x++)
            {
                rowSum += lum[lumRow + x];
                integral[intRow + x + 1] = integral[prevRow + x + 1] + rowSum;
            }
        }

        int radius = Math.Clamp(width / 55, 10, 40);
        const double t = 0.14; // 14% darker than local neighborhood

        for (int y = 0; y < height; y++)
        {
            int y1 = Math.Max(0, y - radius);
            int y2 = Math.Min(height - 1, y + radius);
            int rowOff = y * width;

            for (int x = 0; x < width; x++)
            {
                int idx = rowOff + x;
                byte yVal = lum[idx];

                // Fast skip for clearly bright paper pixels
                if (yVal >= 225)
                {
                    continue;
                }

                // In MRC mode, keep saturated colored pixels (red stamps, blue ink) in background layer
                if (!isMonochrome && chroma[idx] >= 42)
                {
                    continue;
                }

                int x1 = Math.Max(0, x - radius);
                int x2 = Math.Min(width - 1, x + radius);

                int count = (x2 - x1 + 1) * (y2 - y1 + 1);
                long sum = integral[(y2 + 1) * iw + (x2 + 1)]
                         - integral[y1 * iw + (x2 + 1)]
                         - integral[(y2 + 1) * iw + x1]
                         + integral[y1 * iw + x1];

                double localMean = (double)sum / count;
                if (yVal < localMean * (1.0 - t) || yVal < 65)
                {
                    mask[idx] = 1;
                }
            }
        }

        return mask;
    }

    private static void DespeckleIsolatedDots(byte[] mask, int width, int height)
    {
        if (width < 3 || height < 3) return;

        for (int y = 1; y < height - 1; y++)
        {
            int row = y * width;
            for (int x = 1; x < width - 1; x++)
            {
                int idx = row + x;
                if (mask[idx] == 0) continue;

                int neighbors =
                    mask[idx - width - 1] + mask[idx - width] + mask[idx - width + 1] +
                    mask[idx - 1] + mask[idx + 1] +
                    mask[idx + width - 1] + mask[idx + width] + mask[idx + width + 1];

                if (neighbors == 0)
                {
                    mask[idx] = 0;
                }
            }
        }
    }

    private static void InpaintMaskedPixels(byte[] bgr, int stride, byte[] mask, int width, int height)
    {
        // Compute average background color per 16x16 block from non-masked pixels
        const int blockSize = 16;
        int blocksX = (width + blockSize - 1) / blockSize;
        int blocksY = (height + blockSize - 1) / blockSize;

        byte[] blockB = new byte[blocksX * blocksY];
        byte[] blockG = new byte[blocksX * blocksY];
        byte[] blockR = new byte[blocksX * blocksY];

        for (int by = 0; by < blocksY; by++)
        {
            int yStart = by * blockSize;
            int yEnd = Math.Min(height, yStart + blockSize);
            for (int bx = 0; bx < blocksX; bx++)
            {
                int xStart = bx * blockSize;
                int xEnd = Math.Min(width, xStart + blockSize);

                long sumB = 0, sumG = 0, sumR = 0;
                int count = 0;

                for (int y = yStart; y < yEnd; y++)
                {
                    int mRow = y * width;
                    int bRow = y * stride;
                    for (int x = xStart; x < xEnd; x++)
                    {
                        if (mask[mRow + x] == 0)
                        {
                            int idx = bRow + x * 3;
                            sumB += bgr[idx];
                            sumG += bgr[idx + 1];
                            sumR += bgr[idx + 2];
                            count++;
                        }
                    }
                }

                int bIdx = by * blocksX + bx;
                if (count > 0)
                {
                    blockB[bIdx] = (byte)(sumB / count);
                    blockG[bIdx] = (byte)(sumG / count);
                    blockR[bIdx] = (byte)(sumR / count);
                }
                else
                {
                    blockB[bIdx] = 255;
                    blockG[bIdx] = 255;
                    blockR[bIdx] = 255;
                }
            }
        }

        // Replace masked pixels with local block background color
        for (int y = 0; y < height; y++)
        {
            int by = y / blockSize;
            int mRow = y * width;
            int bRow = y * stride;
            for (int x = 0; x < width; x++)
            {
                if (mask[mRow + x] == 1)
                {
                    int bIdx = by * blocksX + (x / blockSize);
                    int idx = bRow + x * 3;
                    bgr[idx] = blockB[bIdx];
                    bgr[idx + 1] = blockG[bIdx];
                    bgr[idx + 2] = blockR[bIdx];
                }
            }
        }
    }

    private static byte[] EncodeDownsampledJpeg(
        byte[] bgr,
        int stride,
        int srcW,
        int srcH,
        int dstW,
        int dstH,
        int quality)
    {
        using var srcBmp = new Bitmap(srcW, srcH, PixelFormat.Format24bppRgb);
        var rect = new Rectangle(0, 0, srcW, srcH);
        BitmapData data = srcBmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            Marshal.Copy(bgr, 0, data.Scan0, bgr.Length);
        }
        finally
        {
            srcBmp.UnlockBits(data);
        }

        using var dstBmp = new Bitmap(dstW, dstH, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(dstBmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(srcBmp, 0, 0, dstW, dstH);
        }

        using var ms = new MemoryStream();
        if (JpegCodec != null)
        {
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 15, 95));
            dstBmp.Save(ms, JpegCodec, encParams);
        }
        else
        {
            dstBmp.Save(ms, ImageFormat.Jpeg);
        }

        return ms.ToArray();
    }

    private static byte[] Pack1BitToFlate(byte[] mask, int width, int height, bool invertOneToBlack)
    {
        int rowBytes = (width + 7) / 8;
        byte[] packed = new byte[rowBytes * height];

        for (int y = 0; y < height; y++)
        {
            int srcRow = y * width;
            int dstRow = y * rowBytes;

            for (int x = 0; x < width; x++)
            {
                bool isText = mask[srcRow + x] == 1;
                bool bit = invertOneToBlack ? !isText : isText;
                if (bit)
                {
                    packed[dstRow + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                }
            }
        }

        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(packed, 0, packed.Length);
        }
        return ms.ToArray();
    }
}
