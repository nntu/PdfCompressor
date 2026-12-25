namespace PdfCompressor.Services;

public sealed record ScanPipelineOptions(
    int RenderDpi,
    bool ForceMonochrome,
    bool WhitenBackground,
    int BackgroundDpi,
    int BackgroundJpegQuality,
    bool UseJpeg2000ForColor
);

/// <summary>
/// Compresses scanned PDFs using adaptive preprocessing, MRC layer separation,
/// mutool JBIG2/J2K recompression, and qpdf object stream optimization.
/// </summary>
public sealed class ScanCompressionEngine
{
    private readonly PdfToolsService _tools;

    public ScanCompressionEngine(PdfToolsService tools)
    {
        _tools = tools;
    }

    public void CompressScannedPdf(
        string inputPath,
        string outputPath,
        ScanPipelineOptions options,
        Action<int>? updateProgress,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"pdfmrc_{Guid.NewGuid():N}");
        string pagesDir = Path.Combine(workDir, "pages");
        string rawMrcPdf = Path.Combine(workDir, "raw_mrc.pdf");
        string mutoolOutPdf = Path.Combine(workDir, "mutool_jbig2.pdf");

        try
        {
            Directory.CreateDirectory(pagesDir);

            string modeDesc = options.ForceMonochrome
                ? "JBIG2 Đen trắng (1-bit)"
                : $"MRC Tách lớp (Mask {options.RenderDpi} DPI + Nền {options.BackgroundDpi} DPI, {(options.UseJpeg2000ForColor ? "JPEG2000" : $"JPEG-Q {options.BackgroundJpegQuality}%")})";

            log?.Invoke($"Bước 1/4: Xuất ảnh trang PDF ({options.RenderDpi} DPI) cho chế độ {modeDesc}...");
            updateProgress?.Invoke(20);

            List<string> pagePngs = _tools.RenderPagesToPng(inputPath, pagesDir, options.RenderDpi, log, cancellationToken);
            log?.Invoke($"Đã xuất {pagePngs.Count} trang. Bắt đầu xử lý ảnh & tách lớp...");
            updateProgress?.Invoke(35);

            var processedPages = new ProcessedPageResult[pagePngs.Count];
            int completed = 0;

            var parallelOptions = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4)
            };

            Parallel.For(0, pagePngs.Count, parallelOptions, i =>
            {
                processedPages[i] = ImagePreprocessor.ProcessPage(
                    pagePngs[i],
                    options.RenderDpi,
                    options.ForceMonochrome,
                    options.WhitenBackground,
                    options.BackgroundDpi,
                    options.BackgroundJpegQuality);

                // Delete source PNG immediately after processing to keep disk usage low
                try { File.Delete(pagePngs[i]); } catch { }

                int done = Interlocked.Increment(ref completed);
                int pct = 35 + (int)(35.0 * done / pagePngs.Count);
                updateProgress?.Invoke(pct);
            });

            int monoCount = processedPages.Count(p => p.IsMonochrome);
            int mrcCount = processedPages.Length - monoCount;
            log?.Invoke($"Bước 2/4: Đóng gói PDF ({monoCount} trang đen trắng 1-bit, {mrcCount} trang tách lớp MRC)...");
            updateProgress?.Invoke(72);

            MrcPdfWriter.WritePdf(rawMrcPdf, processedPages);

            cancellationToken.ThrowIfCancellationRequested();

            log?.Invoke("Bước 3/4: mutool nén JBIG2 cho lớp chữ 1-bit" + (options.UseJpeg2000ForColor ? " & JPEG2000 cho lớp màu..." : "..."));
            updateProgress?.Invoke(82);

            _tools.RunMutoolClean(
                rawMrcPdf,
                mutoolOutPdf,
                recompressBitonalJbig2: true,
                recompressColorJ2k: options.UseJpeg2000ForColor,
                colorQuality: options.BackgroundJpegQuality,
                log: log,
                cancellationToken: cancellationToken);

            log?.Invoke("Bước 4/4: qpdf tối ưu hóa cấu trúc Object Streams...");
            updateProgress?.Invoke(92);

            _tools.RunQpdfOptimize(mutoolOutPdf, outputPath, log, cancellationToken);
            updateProgress?.Invoke(97);
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
            catch { }
        }
    }
}
