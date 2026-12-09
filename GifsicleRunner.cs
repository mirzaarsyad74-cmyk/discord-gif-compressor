using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace DiscordGifCompressor;

public static class GifsicleRunner
{
    private static readonly object ExtractLock = new();
    private static string? _cachedExePath;

    public static string? EnsureExtracted()
    {
        if (_cachedExePath != null && File.Exists(_cachedExePath))
            return _cachedExePath;

        lock (ExtractLock)
        {
            if (_cachedExePath != null && File.Exists(_cachedExePath))
                return _cachedExePath;

            string dir = Path.Combine(Path.GetTempPath(), "DiscordGifCompressor");
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, "gifsicle.exe");

            var asm = Assembly.GetExecutingAssembly();
            string? resourceName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("gifsicle.exe", StringComparison.OrdinalIgnoreCase));

            if (resourceName == null)
                return null;

            using var stream = asm.GetManifestResourceStream(resourceName);
            if (stream == null)
                return null;

            // Only write if missing or size differs
            if (!File.Exists(target) || new FileInfo(target).Length != stream.Length)
            {
                using var fs = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.Read);
                stream.CopyTo(fs);
            }

            _cachedExePath = target;
            return _cachedExePath;
        }
    }

    public static bool Run(
        string inputPath,
        string outputPath,
        int optimizeLevel = 3,
        int? lossy = null,
        double? scale = null,
        uint? maxDimension = null,
        int? colors = null,
        bool noDither = false,
        CancellationToken cancellationToken = default)
    {
        string? exe = EnsureExtracted();
        if (exe == null) return false;

        var args = new List<string>
        {
            $"--optimize={optimizeLevel}",
            "--no-warnings"
        };

        if (lossy is > 0)
            args.Add($"--lossy={lossy.Value}");

        if (maxDimension is > 0)
        {
            args.Add($"--resize-fit={maxDimension.Value}x{maxDimension.Value}");
            args.Add("--resize-method=lanczos3");
        }
        else if (scale is > 0 and < 0.999)
        {
            args.Add(string.Format(CultureInfo.InvariantCulture, "--scale={0:F3}", scale.Value));
            args.Add("--resize-method=lanczos3");
        }

        if (colors is >= 2 and <= 256)
            args.Add($"--colors={colors.Value}");

        if (noDither)
            args.Add("--no-dither");

        args.Add("-o");
        args.Add($"\"{outputPath}\"");
        args.Add($"\"{inputPath}\"");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = string.Join(" ", args),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        using var proc = Process.Start(psi);
        if (proc == null) return false;

        using var reg = cancellationToken.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        proc.WaitForExit();
        cancellationToken.ThrowIfCancellationRequested();

        return proc.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
    }
}
