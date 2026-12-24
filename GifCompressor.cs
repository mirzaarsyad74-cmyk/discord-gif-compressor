using System.Diagnostics;
using System.IO;
using ImageMagick;

namespace DiscordGifCompressor;

public enum DiscordPreset
{
    DiscordFree20MB,
    DiscordFree10MB,
    DiscordSafe8MB,
    DiscordSticker512KB,
    DiscordEmoji256KB
}

public enum GifLoopEffect
{
    Normal,
    Reverse,
    Boomerang
}

public enum GifEngineMode
{
    AutoFast,
    GifsicleOnly,
    MagickOnly
}

public sealed record PresetConfig(
    DiscordPreset Preset,
    string DisplayName,
    long TargetBytes,
    uint MaxDimension,
    string LimitLabel)
{
    public override string ToString() => DisplayName;
}

public sealed record CompressionOptions(
    long TargetBytes,
    uint MaxDimension,
    string LimitLabel,
    double SpeedMultiplier = 1.0,
    int MaxFps = 0,
    GifLoopEffect LoopEffect = GifLoopEffect.Normal,
    bool StripMetadata = true,
    GifEngineMode EngineMode = GifEngineMode.AutoFast);

public sealed record CompressionProgress(
    string Message,
    double Percent,
    double? EstimatedRemainingSeconds = null,
    bool IsCalibrating = false,
    int StepIndex = 0,
    int TotalSteps = 0,
    string? StageLabel = null);

public sealed record CompressionResult(
    bool Success,
    string InputPath,
    string OutputPath,
    long OriginalBytes,
    long CompressedBytes,
    uint OutputWidth,
    uint OutputHeight,
    int OriginalFrames,
    int OutputFrames,
    string Summary,
    string? ErrorMessage = null);

public static class GifCompressor
{
    public static readonly IReadOnlyList<PresetConfig> Presets =
    [
        new(DiscordPreset.DiscordFree20MB, "Discord Free (20 MB limit)", (long)(19.85 * 1024 * 1024), 0, "20 MB"),
        new(DiscordPreset.DiscordFree10MB, "Discord (10 MB limit)", (long)(9.85 * 1024 * 1024), 0, "10 MB"),
        new(DiscordPreset.DiscordSafe8MB, "Discord Safe (8 MB)", (long)(7.85 * 1024 * 1024), 0, "8 MB"),
        new(DiscordPreset.DiscordSticker512KB, "Discord Sticker (512 KB, 320px)", 500 * 1024, 320, "512 KB"),
        new(DiscordPreset.DiscordEmoji256KB, "Discord Emoji (256 KB, 128px)", 250 * 1024, 128, "256 KB")
    ];

    public static PresetConfig GetPresetConfig(DiscordPreset preset) =>
        Presets.First(p => p.Preset == preset);

    public static Task<CompressionResult> CompressAsync(
        string inputPath,
        CompressionOptions options,
        IProgress<CompressionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => CompressCore(inputPath, options, progress, cancellationToken), cancellationToken);
    }

    private static CompressionResult CompressCore(
        string inputPath,
        CompressionOptions options,
        IProgress<CompressionProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(inputPath))
            return new CompressionResult(false, inputPath, "", 0, 0, 0, 0, 0, 0, "File not found", "Input file does not exist.");

        var sw = Stopwatch.StartNew();
        long originalBytes = new FileInfo(inputPath).Length;
        string outputPath = BuildOutputPath(inputPath);
        string workDir = Path.Combine(Path.GetTempPath(), "DiscordGifCompressor", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            progress?.Report(new("Inspecting GIF...", 5));
            var info = new MagickImageCollection();
            info.Ping(inputPath);
            int originalFrames = info.Count;
            if (originalFrames == 0)
                return new CompressionResult(false, inputPath, "", originalBytes, 0, 0, 0, 0, 0, "Empty GIF", "No frames found in GIF.");

            uint origW = info[0].Width;
            uint origH = info[0].Height;
            info.Dispose();

            bool hasTransforms =
                Math.Abs(options.SpeedMultiplier - 1.0) > 0.01 ||
                options.MaxFps > 0 ||
                options.LoopEffect != GifLoopEffect.Normal;

            bool withinDim = options.MaxDimension == 0 || (origW <= options.MaxDimension && origH <= options.MaxDimension);
            if (!hasTransforms && originalBytes <= options.TargetBytes && withinDim)
            {
                File.Copy(inputPath, outputPath, overwrite: true);
                progress?.Report(new("Already within limit (copied)", 100));
                return new CompressionResult(
                    true, inputPath, outputPath, originalBytes, originalBytes,
                    origW, origH, originalFrames, originalFrames,
                    $"Already within {options.LimitLabel} (copied)");
            }

            string workingInput = inputPath;
            if (hasTransforms)
            {
                progress?.Report(new("Applying GIF tools (speed/FPS/loop)...", 12));
                workingInput = Path.Combine(workDir, "transformed.gif");
                ApplyTransforms(inputPath, workingInput, options, cancellationToken);
            }

            // Try ultra-fast Gifsicle 1.97 engine first (unless MagickOnly is explicitly chosen)
            if (options.EngineMode != GifEngineMode.MagickOnly && GifsicleRunner.EnsureExtracted() != null)
            {
                var gifsicleResult = TryCompressWithGifsicle(
                    workingInput, inputPath, outputPath, workDir, originalBytes, originalFrames, origW, origH,
                    options, progress, sw, cancellationToken);

                if (gifsicleResult != null)
                    return gifsicleResult;
            }

            if (options.EngineMode == GifEngineMode.GifsicleOnly)
            {
                return new CompressionResult(false, inputPath, "", originalBytes, 0, 0, 0, originalFrames, 0,
                    "Gifsicle failed", "Gifsicle could not process this GIF.");
            }

            // Fallback: Parallelized ImageMagick engine
            return CompressWithMagick(
                workingInput, inputPath, outputPath, originalBytes, originalFrames,
                options, progress, sw, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new CompressionResult(false, inputPath, "", originalBytes, 0, 0, 0, 0, 0, "Cancelled", "Operation was cancelled.");
        }
        catch (Exception ex)
        {
            return new CompressionResult(false, inputPath, "", originalBytes, 0, 0, 0, 0, 0, "Failed", ex.Message);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static void ApplyTransforms(string inputPath, string outputPath, CompressionOptions options, CancellationToken ct)
    {
        using var col = new MagickImageCollection(inputPath);
        col.Coalesce();

        if (options.LoopEffect == GifLoopEffect.Reverse)
        {
            col.Reverse();
        }
        else if (options.LoopEffect == GifLoopEffect.Boomerang && col.Count > 2)
        {
            var tail = new List<IMagickImage<byte>>();
            for (int i = col.Count - 2; i >= 1; i--)
                tail.Add(col[i].Clone());
            foreach (var f in tail) col.Add(f);
        }

        // Apply MaxFps decimation while preserving total playback duration
        if (options.MaxFps > 0 && col.Count > 2)
        {
            uint minTicks = Math.Max(2u, (uint)Math.Round(100.0 / options.MaxFps));
            var kept = new List<IMagickImage<byte>>();
            uint accumulated = 0;

            for (int i = 0; i < col.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                uint d = col[i].AnimationDelay == 0 ? 10u : col[i].AnimationDelay;
                accumulated += d;
                if (kept.Count == 0 || accumulated >= minTicks || i == col.Count - 1)
                {
                    var clone = col[i].Clone();
                    clone.AnimationDelay = Math.Max(2u, accumulated);
                    kept.Add(clone);
                    accumulated = 0;
                }
            }

            if (kept.Count >= 2)
            {
                col.Clear();
                foreach (var k in kept) col.Add(k);
            }
        }

        // Apply speed multiplier
        if (Math.Abs(options.SpeedMultiplier - 1.0) > 0.01)
        {
            foreach (var f in col)
            {
                uint d = f.AnimationDelay == 0 ? 10u : f.AnimationDelay;
                uint scaled = (uint)Math.Max(2, Math.Round(d / options.SpeedMultiplier));
                f.AnimationDelay = scaled;
            }
        }

        if (options.StripMetadata)
        {
            foreach (var f in col) f.Strip();
        }

        col.OptimizeTransparency();
        col.Write(outputPath, MagickFormat.Gif);
    }

    private static CompressionResult? TryCompressWithGifsicle(
        string workingInput,
        string originalInputPath,
        string outputPath,
        string workDir,
        long originalBytes,
        int originalFrames,
        uint origW,
        uint origH,
        CompressionOptions options,
        IProgress<CompressionProgress>? progress,
        Stopwatch sw,
        CancellationToken ct)
    {
        long targetBytes = options.TargetBytes;
        string? bestUnderPath = null;
        long bestUnderLen = -1;
        int attemptIdx = 0;

        double completedWeight = 0.0;
        double secPerCost = -1.0; // measured real seconds per normalized work unit
        int stepIdx = 0;

        // Estimate normalized work cost of a single Gifsicle pass
        static double EstimatePassCost(int? lossy, double? scale, uint? maxDim, uint ow, uint oh)
        {
            double s = 1.0;
            if (maxDim is > 0 && Math.Max(ow, oh) > maxDim.Value)
                s = (double)maxDim.Value / Math.Max(ow, oh);
            else if (scale is > 0 and < 0.999)
                s = scale.Value;

            double areaFactor = Math.Max(0.12, s * s);
            double lossyFactor = lossy is > 0 ? 1.85 : 1.0;
            return areaFactor * lossyFactor;
        }

        // Dynamic remaining passes estimate based on what we already know
        int plannedTotalSteps = (originalBytes <= targetBytes * 1.35) ? 4 : 5;
        double expectedRemainingCost = Math.Max(2.0, plannedTotalSteps * 1.4);

        bool RunAttempt(int? lossy, double? scale, uint? maxDim, int? colors, string label, double remainingPassesCostAfter)
        {
            ct.ThrowIfCancellationRequested();
            stepIdx++;
            plannedTotalSteps = Math.Max(plannedTotalSteps, stepIdx + (remainingPassesCostAfter > 0.1 ? 1 : 0));

            double passCost = EstimatePassCost(lossy, scale, maxDim, origW, origH);
            double expectedPassSec = secPerCost > 0 ? Math.Max(0.4, passCost * secPerCost) : -1.0;
            double totalEstCost = Math.Max(completedWeight + passCost + remainingPassesCostAfter, 0.01);

            var passSw = Stopwatch.StartNew();

            void EmitTick()
            {
                double elapsed = passSw.Elapsed.TotalSeconds;
                double frac;
                double? etaRem;
                bool calibrating = secPerCost <= 0;

                if (expectedPassSec > 0)
                {
                    // Smooth honest fraction within this pass (capped at 94% until the process actually exits)
                    frac = Math.Min(0.94, elapsed / expectedPassSec);
                    double passRem = Math.Max(0.2, expectedPassSec - elapsed);
                    etaRem = passRem + remainingPassesCostAfter * secPerCost;
                }
                else
                {
                    // First pass: keep modest asymptotic progress without claiming a fake ETA
                    frac = Math.Min(0.75, 1.0 - Math.Exp(-elapsed / 12.0));
                    etaRem = null;
                }

                // Map overall weight strictly into [6%, 98%] so 100% only fires when output is saved
                double pct = 6.0 + 92.0 * ((completedWeight + passCost * frac) / totalEstCost);
                progress?.Report(new CompressionProgress(
                    label,
                    Math.Clamp(pct, 6.0, 98.0),
                    etaRem,
                    calibrating,
                    stepIdx,
                    plannedTotalSteps,
                    $"Pass {stepIdx}/{plannedTotalSteps}"));
            }

            EmitTick();
            using var tickTimer = new Timer(_ => EmitTick(), null, TimeSpan.FromMilliseconds(220), TimeSpan.FromMilliseconds(220));

            string candidate = Path.Combine(workDir, $"g_{attemptIdx++}.gif");
            bool ok;
            try
            {
                ok = GifsicleRunner.Run(workingInput, candidate, optimizeLevel: 3, lossy: lossy, scale: scale, maxDimension: maxDim, colors: colors, cancellationToken: ct);
            }
            finally
            {
                tickTimer.Change(Timeout.Infinite, Timeout.Infinite);
                passSw.Stop();
            }

            double actualSec = Math.Max(0.15, passSw.Elapsed.TotalSeconds);
            double sampleRate = actualSec / Math.Max(0.08, passCost);
            secPerCost = secPerCost <= 0 ? sampleRate : (secPerCost * 0.35 + sampleRate * 0.65);
            completedWeight += passCost;

            double postTotalCost = Math.Max(completedWeight + remainingPassesCostAfter, 0.01);
            double postPct = 6.0 + 92.0 * (completedWeight / postTotalCost);
            double postEta = Math.Max(0.0, remainingPassesCostAfter * secPerCost);
            progress?.Report(new CompressionProgress(
                label,
                Math.Clamp(postPct, 6.0, 98.0),
                remainingPassesCostAfter > 0.05 ? postEta : 0.2,
                false,
                stepIdx,
                plannedTotalSteps,
                $"Pass {stepIdx}/{plannedTotalSteps}"));

            if (!ok) return false;

            long len = new FileInfo(candidate).Length;
            if (len <= targetBytes)
            {
                if (len > bestUnderLen)
                {
                    bestUnderLen = len;
                    bestUnderPath = candidate;
                }
                return true;
            }
            return false;
        }

        uint? capDim = options.MaxDimension > 0 ? options.MaxDimension : null;
        bool tryLosslessFirst = originalBytes <= targetBytes * 1.35;

        // 1. Lossless -O3 (only when reasonably close to target size to avoid wasting time on huge GIFs)
        if (tryLosslessFirst)
        {
            expectedRemainingCost = EstimatePassCost(25, null, capDim, origW, origH) * 2.0;
            if (RunAttempt(null, null, capDim, null, "Gifsicle: Lossless -O3 optimization...", expectedRemainingCost))
                return FinalizeGifsicle(originalInputPath, outputPath, bestUnderPath!, originalBytes, originalFrames, sw, progress);
        }

        // 2. Full resolution, all frames, try lossy=25
        double lossyCost = EstimatePassCost(25, null, capDim, origW, origH);
        if (RunAttempt(25, null, capDim, null, "Gifsicle: Light lossy (full res)...", lossyCost * 2.0))
        {
            plannedTotalSteps = stepIdx + 1;
            RunAttempt(10, null, capDim, null, "Gifsicle: Refining quality (lossy=10)...", 0.0);
            return FinalizeGifsicle(originalInputPath, outputPath, bestUnderPath!, originalBytes, originalFrames, sw, progress);
        }

        // 3. Probe lossy=100 at full resolution to see if scaling is required
        string lossyMaxProbe = Path.Combine(workDir, $"g_{attemptIdx++}.gif");
        stepIdx++;
        double probeCost = EstimatePassCost(100, null, capDim, origW, origH);
        double probeRemainingAfter = probeCost * 2.5;
        double probeExpectedSec = secPerCost > 0 ? Math.Max(0.4, probeCost * secPerCost) : -1.0;
        var probeSw = Stopwatch.StartNew();

        void EmitProbeTick()
        {
            double elapsed = probeSw.Elapsed.TotalSeconds;
            double frac = probeExpectedSec > 0 ? Math.Min(0.94, elapsed / probeExpectedSec) : Math.Min(0.75, 1.0 - Math.Exp(-elapsed / 12.0));
            double? eta = probeExpectedSec > 0 ? Math.Max(0.2, probeExpectedSec - elapsed) + probeRemainingAfter * secPerCost : null;
            double totalEst = Math.Max(completedWeight + probeCost + probeRemainingAfter, 0.01);
            double pct = 6.0 + 92.0 * ((completedWeight + probeCost * frac) / totalEst);
            progress?.Report(new CompressionProgress("Gifsicle: Probing lossy range (100)...", Math.Clamp(pct, 6.0, 98.0), eta, secPerCost <= 0, stepIdx, plannedTotalSteps, $"Pass {stepIdx}/{plannedTotalSteps}"));
        }

        EmitProbeTick();
        using var probeTimer = new Timer(_ => EmitProbeTick(), null, TimeSpan.FromMilliseconds(220), TimeSpan.FromMilliseconds(220));
        bool probeOk;
        try
        {
            probeOk = GifsicleRunner.Run(workingInput, lossyMaxProbe, optimizeLevel: 3, lossy: 100, maxDimension: capDim, cancellationToken: ct);
        }
        finally
        {
            probeTimer.Change(Timeout.Infinite, Timeout.Infinite);
            probeSw.Stop();
        }

        double probeSec = Math.Max(0.15, probeSw.Elapsed.TotalSeconds);
        double probeRate = probeSec / Math.Max(0.08, probeCost);
        secPerCost = secPerCost <= 0 ? probeRate : (secPerCost * 0.35 + probeRate * 0.65);
        completedWeight += probeCost;

        if (probeOk)
        {
            long probeLen = new FileInfo(lossyMaxProbe).Length;
            if (probeLen <= targetBytes)
            {
                bestUnderLen = probeLen;
                bestUnderPath = lossyMaxProbe;

                // Binary search lossy in [25, 100] at full resolution to land closest to targetBytes
                int lo = 25, hi = 100;
                const int maxLossySteps = 3;
                plannedTotalSteps = stepIdx + maxLossySteps;
                for (int i = 0; i < maxLossySteps; i++)
                {
                    int mid = (lo + hi) / 2;
                    double remCost = (maxLossySteps - 1 - i) * probeCost;
                    bool fits = RunAttempt(mid, null, capDim, null, $"Gifsicle: Matching target (lossy={mid})...", remCost);
                    if (fits)
                    {
                        hi = mid;
                        if (bestUnderLen >= targetBytes * 0.96) break;
                    }
                    else
                    {
                        lo = mid;
                    }
                }
                return FinalizeGifsicle(originalInputPath, outputPath, bestUnderPath!, originalBytes, originalFrames, sw, progress);
            }

            // 4. Still > targetBytes even at lossy=100 -> binary search scale using sqrt estimate
            double estScale = Math.Clamp(Math.Sqrt((double)targetBytes / probeLen) * 1.05, 0.25, 0.96);
            double loS = Math.Max(0.20, estScale * 0.55);
            double hiS = Math.Min(0.99, estScale * 1.35);

            const int maxScaleIters = 4;
            double avgScaleCost = EstimatePassCost(35, estScale, null, origW, origH);
            plannedTotalSteps = stepIdx + 1 + maxScaleIters;

            if (RunAttempt(35, loS, null, null, $"Gifsicle: Scaling to {(int)(loS * 100)}%...", maxScaleIters * avgScaleCost))
            {
                for (int i = 0; i < maxScaleIters; i++)
                {
                    double midS = (loS + hiS) * 0.5;
                    if (Math.Abs(hiS - loS) < 0.015) break;

                    double remCost = (maxScaleIters - 1 - i) * EstimatePassCost(35, midS, null, origW, origH);
                    bool fits = RunAttempt(35, midS, null, null, $"Gifsicle: Auto-matching {options.LimitLabel} ({(int)(midS * 100)}%)...", remCost);
                    if (fits)
                    {
                        loS = midS;
                        if (bestUnderLen >= targetBytes * 0.96) break;
                    }
                    else
                    {
                        hiS = midS;
                    }
                }

                // If we have >5% headroom, try lighter lossy=15 at winning scale to get even closer to target
                if (bestUnderLen < targetBytes * 0.95)
                {
                    plannedTotalSteps = stepIdx + 1;
                    RunAttempt(15, loS, null, null, "Gifsicle: Maximizing quality...", 0.0);
                }

                return FinalizeGifsicle(originalInputPath, outputPath, bestUnderPath!, originalBytes, originalFrames, sw, progress);
            }
        }

        // Fallback to Magick if Gifsicle couldn't fit even at low scale
        return null;
    }

    private static CompressionResult FinalizeGifsicle(
        string originalInputPath,
        string outputPath,
        string winningTempPath,
        long originalBytes,
        int originalFrames,
        Stopwatch sw,
        IProgress<CompressionProgress>? progress)
    {
        File.Copy(winningTempPath, outputPath, overwrite: true);
        sw.Stop();
        progress?.Report(new("Saved!", 100));

        using var outInfo = new MagickImageCollection();
        outInfo.Ping(outputPath);
        uint w = outInfo.Count > 0 ? outInfo[0].Width : 0;
        uint h = outInfo.Count > 0 ? outInfo[0].Height : 0;
        int outFrames = outInfo.Count;
        long outBytes = new FileInfo(outputPath).Length;

        double savedPct = originalBytes > 0 ? (1.0 - (double)outBytes / originalBytes) * 100.0 : 0;
        string summary = $"Saved {savedPct:F0}% ({FormatBytes(originalBytes)} → {FormatBytes(outBytes)}) in {sw.Elapsed.TotalSeconds:F1}s";
        return new CompressionResult(true, originalInputPath, outputPath, originalBytes, outBytes, w, h, originalFrames, outFrames, summary);
    }

    private static CompressionResult CompressWithMagick(
        string workingInput,
        string originalInputPath,
        string outputPath,
        long originalBytes,
        int originalFrames,
        CompressionOptions options,
        IProgress<CompressionProgress>? progress,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        progress?.Report(new("Compositing frames (ImageMagick)...", 15));
        using var source = new MagickImageCollection(workingInput);
        source.Coalesce();

        uint origW = source[0].Width;
        uint origH = source[0].Height;
        long targetBytes = options.TargetBytes;

        byte[]? bestUnderTargetBytes = null;
        uint bestUnderW = origW, bestUnderH = origH;
        int bestUnderFrames = source.Count;

        byte[]? smallestOverTargetBytes = null;
        uint smallestOverW = origW, smallestOverH = origH;
        int smallestOverFrames = source.Count;

        double currentProgress = 20;

        bool TryCandidate(double scale, int frameStep, int colors, bool dither, string label, double targetEndProgress)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double startPct = currentProgress;
            double endPct = Math.Max(startPct + 0.5, Math.Min(96, targetEndProgress));
            progress?.Report(new(label, startPct));

            var (bytes, w, h, frames) = RenderMagickAttempt(
                source, origW, origH, scale, frameStep, colors, dither, options.MaxDimension,
                framePct => progress?.Report(new(label, startPct + (endPct - startPct) * framePct)),
                cancellationToken);

            currentProgress = endPct;
            if (bytes.Length <= targetBytes)
            {
                if (bestUnderTargetBytes == null || bytes.Length > bestUnderTargetBytes.Length)
                {
                    bestUnderTargetBytes = bytes;
                    bestUnderW = w;
                    bestUnderH = h;
                    bestUnderFrames = frames;
                }
                return true;
            }
            else
            {
                if (smallestOverTargetBytes == null || bytes.Length < smallestOverTargetBytes.Length)
                {
                    smallestOverTargetBytes = bytes;
                    smallestOverW = w;
                    smallestOverH = h;
                    smallestOverFrames = frames;
                }
                return false;
            }
        }

        bool BinarySearchScale(double minScale, double maxScale, int frameStep, int colors, bool dither, double endProgressBudget)
        {
            double stepBudget = (endProgressBudget - currentProgress) / 6.0;
            if (!TryCandidate(minScale, frameStep, colors, dither, $"Testing {(int)(minScale * 100)}% scale...", currentProgress + stepBudget))
                return false;

            double lo = minScale, hi = maxScale;
            for (int iter = 0; iter < 4; iter++)
            {
                double mid = (lo + hi) * 0.5;
                if (Math.Abs(hi - lo) < 0.02) break;
                bool fits = TryCandidate(mid, frameStep, colors, dither, $"Auto-adjusting ({(int)(mid * 100)}%)...", currentProgress + stepBudget);
                if (fits)
                {
                    lo = mid;
                    if (bestUnderTargetBytes != null && bestUnderTargetBytes.Length >= targetBytes * 0.96) break;
                }
                else
                {
                    hi = mid;
                }
            }
            return bestUnderTargetBytes != null;
        }

        if (TryCandidate(1.0, 1, 256, false, "Optimizing transparency & palette...", 35))
            return SaveMagick(originalInputPath, outputPath, originalBytes, originalFrames, bestUnderTargetBytes!, bestUnderW, bestUnderH, bestUnderFrames, sw, progress);

        if (BinarySearchScale(0.45, 0.98, 1, 256, false, 65))
            return SaveMagick(originalInputPath, outputPath, originalBytes, originalFrames, bestUnderTargetBytes!, bestUnderW, bestUnderH, bestUnderFrames, sw, progress);

        if (source.Count > 10 && BinarySearchScale(0.30, 1.00, 2, 128, false, 85))
            return SaveMagick(originalInputPath, outputPath, originalBytes, originalFrames, bestUnderTargetBytes!, bestUnderW, bestUnderH, bestUnderFrames, sw, progress);

        int[] extraSteps = [3, 4, 6, 8];
        int[] extraColors = [64, 32];
        foreach (int step in extraSteps)
        {
            if (source.Count / step < 4 && source.Count >= 4) continue;
            foreach (int colors in extraColors)
            {
                if (BinarySearchScale(0.12, 0.65, step, colors, false, 96))
                    return SaveMagick(originalInputPath, outputPath, originalBytes, originalFrames, bestUnderTargetBytes!, bestUnderW, bestUnderH, bestUnderFrames, sw, progress);
            }
        }

        byte[] finalBytes = bestUnderTargetBytes ?? smallestOverTargetBytes!;
        uint finalW = bestUnderTargetBytes != null ? bestUnderW : smallestOverW;
        uint finalH = bestUnderTargetBytes != null ? bestUnderH : smallestOverH;
        int finalFrames = bestUnderTargetBytes != null ? bestUnderFrames : smallestOverFrames;

        File.WriteAllBytes(outputPath, finalBytes);
        sw.Stop();
        progress?.Report(new("Finished", 100));
        bool met = finalBytes.Length <= targetBytes;
        return new CompressionResult(
            met, originalInputPath, outputPath, originalBytes, finalBytes.Length, finalW, finalH, originalFrames, finalFrames,
            met ? $"Compressed in {sw.Elapsed.TotalSeconds:F1}s" : $"Smallest possible ({FormatBytes(finalBytes.Length)}) above {options.LimitLabel}",
            met ? null : $"Could not compress below {options.LimitLabel}.");
    }

    private static CompressionResult SaveMagick(
        string inputPath, string outputPath, long originalBytes, int originalFrames,
        byte[] bytes, uint w, uint h, int frames, Stopwatch sw, IProgress<CompressionProgress>? progress)
    {
        File.WriteAllBytes(outputPath, bytes);
        sw.Stop();
        progress?.Report(new("Saved!", 100));
        double savedPct = originalBytes > 0 ? (1.0 - (double)bytes.Length / originalBytes) * 100.0 : 0;
        string summary = $"Saved {savedPct:F0}% ({FormatBytes(originalBytes)} → {FormatBytes(bytes.Length)}) in {sw.Elapsed.TotalSeconds:F1}s";
        return new CompressionResult(true, inputPath, outputPath, originalBytes, bytes.Length, w, h, originalFrames, frames, summary);
    }

    private static (byte[] Bytes, uint Width, uint Height, int Frames) RenderMagickAttempt(
        MagickImageCollection coalesced,
        uint origW,
        uint origH,
        double scale,
        int frameStep,
        int colors,
        bool dither,
        uint maxDimension,
        Action<double> onSubProgress,
        CancellationToken cancellationToken)
    {
        double effectiveScale = scale;
        if (maxDimension > 0)
        {
            uint maxOrig = Math.Max(origW, origH);
            if (maxOrig * effectiveScale > maxDimension)
                effectiveScale = (double)maxDimension / maxOrig;
        }

        uint targetW = Math.Max(16u, (uint)Math.Round(origW * effectiveScale));
        uint targetH = Math.Max(16u, (uint)Math.Round(origH * effectiveScale));
        if (origW < 16) targetW = origW;
        if (origH < 16) targetH = origH;
        bool needsResize = targetW != origW || targetH != origH;

        var indices = new List<int>();
        for (int i = 0; i < coalesced.Count; i += frameStep)
            indices.Add(i);

        var resizedFrames = new IMagickImage<byte>[indices.Count];
        int done = 0;

        // Parallelize frame cloning & Lanczos resizing across CPU cores for speed
        Parallel.For(0, indices.Count, new ParallelOptions { CancellationToken = cancellationToken }, idx =>
        {
            int i = indices[idx];
            var cloned = coalesced[i].Clone();

            uint totalDelay = 0;
            int end = Math.Min(i + frameStep, coalesced.Count);
            for (int j = i; j < end; j++)
            {
                uint d = coalesced[j].AnimationDelay;
                totalDelay += d == 0 ? 10u : d;
            }

            if (cloned.AnimationTicksPerSecond == 100 && totalDelay < 2)
                totalDelay = 2;

            cloned.AnimationDelay = totalDelay;
            cloned.GifDisposeMethod = GifDisposeMethod.Background;

            if (needsResize)
            {
                var geo = new MagickGeometry(targetW, targetH) { IgnoreAspectRatio = false };
                cloned.Resize(geo);
            }

            resizedFrames[idx] = cloned;
            int current = Interlocked.Increment(ref done);
            if (current % 4 == 0 || current == indices.Count)
                onSubProgress(0.55 * current / Math.Max(1, indices.Count));
        });

        using var attempt = new MagickImageCollection();
        foreach (var f in resizedFrames)
            attempt.Add(f);

        if (attempt.Count > 0)
            attempt[0].AnimationIterations = coalesced[0].AnimationIterations;

        onSubProgress(0.65);
        attempt.Quantize(new QuantizeSettings
        {
            Colors = (uint)colors,
            DitherMethod = dither ? DitherMethod.FloydSteinberg : DitherMethod.No
        });

        onSubProgress(0.82);
        attempt.OptimizeTransparency();

        onSubProgress(0.92);
        using var ms = new MemoryStream();
        attempt.Write(ms, MagickFormat.Gif);
        onSubProgress(1.0);

        uint actualW = attempt.Count > 0 ? attempt[0].Width : targetW;
        uint actualH = attempt.Count > 0 ? attempt[0].Height : targetH;
        return (ms.ToArray(), actualW, actualH, attempt.Count);
    }

    public static string BuildOutputPath(string inputPath)
    {
        string dir = Path.GetDirectoryName(inputPath) ?? "";
        string name = Path.GetFileNameWithoutExtension(inputPath);
        string candidate = Path.Combine(dir, $"{name}_discord.gif");
        if (string.Equals(candidate, inputPath, StringComparison.OrdinalIgnoreCase))
            candidate = Path.Combine(dir, $"{name}_compressed.gif");
        return candidate;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
