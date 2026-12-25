namespace PdfCompressor.Services;

/// <summary>
/// Wraps mutool, qpdf, and Ghostscript CLI operations for PDF optimization and rasterization.
/// </summary>
public sealed class PdfToolsService
{
    public string MutoolPath { get; }
    public string QpdfPath { get; }
    public string GhostscriptPath { get; }

    public PdfToolsService(string? baseDirectory = null)
    {
        string root = baseDirectory ?? AppDomain.CurrentDomain.BaseDirectory;
        MutoolPath = Path.Combine(root, "Tools", "mutool.exe");
        QpdfPath = Path.Combine(root, "Tools", "qpdf.exe");
        GhostscriptPath = Path.Combine(root, "Ghostscript", "gswin64c.exe");
    }

    public bool AreExternalToolsAvailable => File.Exists(MutoolPath) && File.Exists(QpdfPath);
    public bool IsGhostscriptAvailable => File.Exists(GhostscriptPath);

    public void RunMutoolClean(
        string inputPdf,
        string outputPdf,
        bool recompressBitonalJbig2 = true,
        bool recompressColorJ2k = false,
        int colorQuality = 75,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        string args = $"clean -gggg -z -i -Z";
        if (recompressBitonalJbig2)
        {
            args += " --bitonal-image-recompress-method=jbig2";
        }
        if (recompressColorJ2k)
        {
            args += $" --color-image-recompress-method=j2k:{Math.Clamp(colorQuality, 10, 95)}";
        }
        args += $" \"{inputPdf}\" \"{outputPdf}\"";

        ProcessRunner.RunOrThrow(MutoolPath, args, "mutool clean", log, cancellationToken);
    }

    public void RunQpdfOptimize(
        string inputPdf,
        string outputPdf,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        string args = $"--object-streams=generate --recompress-flate --compression-level=9 \"{inputPdf}\" \"{outputPdf}\"";
        ProcessRunner.RunOrThrow(QpdfPath, args, "qpdf optimize", log, cancellationToken);
    }

    public List<string> RenderPagesToPng(
        string inputPdf,
        string outputDir,
        int dpi,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDir);
        string pattern = Path.Combine(outputDir, "page_%05d.png");
        string args = $"draw -r {dpi} -F png -o \"{pattern}\" \"{inputPdf}\"";
        ProcessRunner.RunOrThrow(MutoolPath, args, "mutool draw", log, cancellationToken);

        var files = Directory.GetFiles(outputDir, "page_*.png")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (files.Count == 0)
        {
            throw new InvalidOperationException("mutool draw không xuất được trang nào từ PDF.");
        }

        return files;
    }
}
