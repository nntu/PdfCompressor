using System.Diagnostics;
using System.Text;

namespace PdfCompressor.Services;

/// <summary>
/// Executes external CLI tools with cancellation, output capture, and logging support.
/// </summary>
public static class ProcessRunner
{
    public static void RunOrThrow(
        string exePath,
        string arguments,
        string label,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Không tìm thấy công cụ {label}: {exePath}", exePath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppDomain.CurrentDomain.BaseDirectory
        };

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null) stdoutBuilder.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null) stderrBuilder.AppendLine(e.Data);
        };

        if (!process.Start())
        {
            throw new InvalidOperationException($"Không thể khởi chạy tiến trình {label}.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        while (!process.WaitForExit(150))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        // Ensure async output streams are flushed
        process.WaitForExit();

        string stdout = stdoutBuilder.ToString().Trim();
        string stderr = stderrBuilder.ToString().Trim();

        if (!string.IsNullOrWhiteSpace(stdout))
        {
            log?.Invoke($"[{label}] {stdout}");
        }

        if (process.ExitCode != 0)
        {
            string details = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException($"{label} thoát với mã lỗi {process.ExitCode}: {details}");
        }
    }
}
