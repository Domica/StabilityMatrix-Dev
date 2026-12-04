using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NLog;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Models.Inference;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api.Comfy;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

/// <summary>
/// Temporal chunking for Wan Animate. The driving video is split into short overlapping
/// segments; each segment is one ComfyUI prompt (low peak VRAM, full 832x480 resolution),
/// then the resulting MP4s are joined with an ffmpeg crossfade + luma/saturation match so the
/// seams are invisible and the final clip has exactly the source frame count / FPS.
/// </summary>
public partial class InferenceWanAnimateViewModel
{
    private sealed record VideoChunk(int StartFrame, int Length);

    private sealed class ChunkPlan
    {
        public List<VideoChunk> Chunks { get; } = new();
        public int TotalFrames { get; set; }
        public double Fps { get; set; }
        public int Overlap { get; set; }
        public string Summary { get; set; } = "";
    }

    [ObservableProperty]
    [JsonPropertyName("EnableChunkedProcessing")]
    private bool enableChunkedProcessing = true;

    [ObservableProperty]
    [JsonPropertyName("AutoChunkSize")]
    private bool autoChunkSize = true;

    [ObservableProperty]
    [JsonPropertyName("ChunkFrames")]
    private int chunkFrames = 25;

    [ObservableProperty]
    [JsonPropertyName("ChunkOverlapFrames")]
    private int chunkOverlapFrames = 4;

    [ObservableProperty]
    [JsonPropertyName("EnableColorMatching")]
    private bool enableColorMatching = true;

    [ObservableProperty]
    [JsonPropertyName("ChunkPlanSummary")]
    private string? chunkPlanSummary;

    private string currentRunId = "";
    private int currentChunkIndex;
    private int currentChunkCount;
    private int currentChunkStartFrame;
    private int currentChunkLength;
    private double effectiveFps;
    private int totalInputFrames;
    private bool videoUploadedForRun;
    private bool maskUploadedForRun;

    [RelayCommand]
    private async Task PreviewChunkPlan()
    {
        try
        {
            var plan = await BuildChunkPlanAsync(CancellationToken.None);
            ChunkPlanSummary = plan.Summary;
            notifications.Show("Split base plan", plan.Summary, NotificationType.Information);
        }
        catch (Exception ex)
        {
            notifications.Show("Split base plan", ex.Message, NotificationType.Warning);
        }
    }

    private static int SnapChunkLength(int frames)
    {
        if (frames <= 5)
            return 5;
        return ((frames - 1) / 4) * 4 + 1;
    }

    private static string? JsonText(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : element.ToString();

    private static double ParseFrameRate(JsonElement stream, string property)
    {
        if (!stream.TryGetProperty(property, out var value))
            return 0;
        var text = JsonText(value);
        if (string.IsNullOrEmpty(text))
            return 0;
        var parts = text.Split('/');
        if (
            parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den)
            && den > 0
        )
            return num / den;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var direct)
            ? direct
            : 0;
    }

    private string ResolveFfmpegTool(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException) { }
        }

        if (string.Equals(exeName, "ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
        {
            var comfyRoot = ClientManager.Client?.LocalServerPath?.FullPath;
            if (!string.IsNullOrEmpty(comfyRoot))
            {
                var binDir = Path.Combine(
                    comfyRoot,
                    "venv",
                    "Lib",
                    "site-packages",
                    "imageio_ffmpeg",
                    "binaries"
                );
                if (Directory.Exists(binDir))
                {
                    var bundled = Directory.GetFiles(binDir, "ffmpeg*.exe").FirstOrDefault();
                    if (bundled is not null)
                        return bundled;
                }
            }
        }

        return exeName;
    }

    private async Task<(int FrameCount, double Fps)> ProbeVideoAsync(string videoPath)
    {
        if (string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
            return (0, 0);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ResolveFfmpegTool("ffprobe.exe"),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (
                var arg in new[]
                {
                    "-v",
                    "error",
                    "-select_streams",
                    "v:0",
                    "-show_entries",
                    "stream=nb_frames,r_frame_rate,avg_frame_rate,duration",
                    "-show_entries",
                    "format=duration",
                    "-of",
                    "json",
                    videoPath,
                }
            )
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process is null)
                return (0, 0);
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
            {
                Logger.Warn($"WanAnimate: ffprobe failed ({process.ExitCode}): {stderr}");
                return (0, 0);
            }

            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            var fps = 0d;
            var frames = 0;
            var duration = 0d;
            if (root.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
            {
                var stream = streams[0];
                fps = ParseFrameRate(stream, "r_frame_rate");
                if (fps <= 0)
                    fps = ParseFrameRate(stream, "avg_frame_rate");
                if (
                    stream.TryGetProperty("nb_frames", out var nbFrames)
                    && int.TryParse(
                        JsonText(nbFrames),
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var n
                    )
                )
                    frames = n;
                if (
                    duration <= 0
                    && stream.TryGetProperty("duration", out var sd)
                    && double.TryParse(
                        JsonText(sd),
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var sdv
                    )
                )
                    duration = sdv;
            }
            if (
                duration <= 0
                && root.TryGetProperty("format", out var format)
                && format.TryGetProperty("duration", out var fd)
                && double.TryParse(
                    JsonText(fd),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var fdv
                )
            )
                duration = fdv;
            if (frames <= 0 && duration > 0 && fps > 0)
                frames = (int)Math.Round(duration * fps);

            Logger.Info($"WanAnimate: probed video frames={frames}, fps={fps:0.###}");
            return (frames, fps);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "WanAnimate: ffprobe unavailable, using sampler length");
            return (0, 0);
        }
    }

    private async Task<int> DetectAutoChunkFramesAsync()
    {
        try
        {
            var client = ClientManager.Client;
            if (client is not null)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
                var baseUri = new Uri(client.BaseAddress.ToString().TrimEnd('/') + "/");
                using var response = await http.GetAsync(new Uri(baseUri, "system_stats"));
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                if (
                    doc.RootElement.TryGetProperty("devices", out var devices)
                    && devices.ValueKind == JsonValueKind.Array
                    && devices.GetArrayLength() > 0
                    && devices[0].TryGetProperty("vram_free", out var free)
                    && free.TryGetDouble(out var freeBytes)
                )
                {
                    var gb = freeBytes / (1024d * 1024d * 1024d);
                    var snapped = SnapChunkLength(Math.Clamp((int)Math.Round(gb * 3.0d), 9, 81));
                    Logger.Info(
                        $"WanAnimate: auto chunk size from {gb:0.0} GB free VRAM -> {snapped} frames"
                    );
                    return snapped;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "WanAnimate: /system_stats unavailable, using manual chunk size");
        }
        return SnapChunkLength(Math.Clamp(ChunkFrames, 5, 161));
    }

    private async Task<ChunkPlan> BuildChunkPlanAsync(CancellationToken cancellationToken)
    {
        var plan = new ChunkPlan();
        var samplerLength = Math.Clamp(
            currentChunkLength > 0 ? currentChunkLength : SamplerCardViewModel.Length,
            5,
            161
        );

        if (!EnableChunkedProcessing)
        {
            plan.Chunks.Add(new VideoChunk(0, samplerLength));
            plan.TotalFrames = samplerLength;
            plan.Fps = 0;
            plan.Summary = "Split base OFF - one prompt for the whole clip.";
            return plan;
        }

        var probe = await ProbeVideoAsync(VideoInputPath ?? string.Empty);
        var totalFrames = probe.FrameCount > 0 ? probe.FrameCount : samplerLength;
        var fps = probe.Fps > 0 ? probe.Fps : VideoOutputSettingsCardViewModel.Fps;
        var maxFrames = AutoChunkSize
            ? await DetectAutoChunkFramesAsync()
            : SnapChunkLength(Math.Clamp(ChunkFrames, 5, 161));

        if (totalFrames <= maxFrames)
        {
            plan.Chunks.Add(new VideoChunk(0, samplerLength));
            plan.TotalFrames = samplerLength;
            plan.Fps = 0;
            plan.Summary = $"Split base not needed: {totalFrames} frames <= {maxFrames}. One prompt.";
            return plan;
        }

        var overlap = Math.Clamp(ChunkOverlapFrames, 0, maxFrames - 8);
        var step = maxFrames - overlap;
        if (step <= 0)
        {
            overlap = 0;
            step = maxFrames;
        }

        for (var start = 0; start < totalFrames; start += step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            plan.Chunks.Add(new VideoChunk(start, maxFrames));
            if (plan.Chunks.Count >= 256)
                break;
        }

        plan.TotalFrames = totalFrames;
        plan.Fps = fps;
        plan.Overlap = overlap;
        plan.Summary =
            $"Split base: {plan.Chunks.Count} chunks x {maxFrames} frames (overlap {overlap}), "
            + $"input {totalFrames} frames @ {fps:0.###} fps -> joined output {totalFrames} frames, "
            + "same duration as the input.";
        return plan;
    }

    private static async Task<(int ExitCode, string Stderr)> RunFfmpegAsync(
        string ffmpeg,
        string arguments,
        CancellationToken cancellationToken
    )
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi);
        if (process is null)
            throw new InvalidOperationException("Could not start ffmpeg");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(cancellationToken);
        var stderr = await stderrTask;
        await stdoutTask;
        return (process.ExitCode, stderr);
    }

    /// <summary>First/last frame brightness+saturation, used to match chunk colours at the seam.</summary>
    private async Task<(double Bri, double Sat)?> GetChunkStatsAsync(
        string ffmpeg,
        string file,
        bool lastFrame,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (
                var arg in new[]
                {
                    "-hide_banner",
                    "-nostats",
                    "-v",
                    "info",
                    "-i",
                    file,
                    "-vf",
                    "signalstats=stat=tout+verbose",
                    "-an",
                    "-f",
                    "null",
                    "-",
                }
            )
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process is null)
                return null;
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(cancellationToken);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var all = stdout + "\n" + stderr;

            var bri = Regex.Matches(all, @"bri_avg:\s*([\d.]+)");
            var sat = Regex.Matches(all, @"sat_avg:\s*([\d.]+)");
            if (bri.Count == 0 || sat.Count == 0)
                return null;

            var index = lastFrame ? bri.Count - 1 : 0;
            var b = double.Parse(bri[index].Groups[1].Value, CultureInfo.InvariantCulture);
            var s = double.Parse(
                sat[Math.Min(index, sat.Count - 1)].Groups[1].Value,
                CultureInfo.InvariantCulture
            );
            return (b, s);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "WanAnimate: chunk signalstats failed, colour match skipped");
            return null;
        }
    }

    private static Dictionary<string, (long Ticks, long Length)> SnapshotComfyOutputVideos(string? outputDir)
    {
        var snapshot = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(outputDir) || !Directory.Exists(outputDir))
            return snapshot;
        try
        {
            foreach (var file in Directory.EnumerateFiles(outputDir, "*.mp4", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(file);
                    snapshot[file] = (info.LastWriteTimeUtc.Ticks, info.Length);
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "WanAnimate: could not snapshot ComfyUI output folder");
        }
        return snapshot;
    }

    private static async Task<string?> DiscoverChunkVideoAsync(
        string? outputDir,
        IReadOnlyDictionary<string, (long Ticks, long Length)> before,
        DateTime startedUtc,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(outputDir) || !Directory.Exists(outputDir))
            return null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = new List<(string Path, DateTime Modified)>();
            try
            {
                foreach (
                    var file in Directory.EnumerateFiles(outputDir, "*.mp4", SearchOption.TopDirectoryOnly)
                )
                {
                    FileInfo info;
                    try
                    {
                        info = new FileInfo(file);
                    }
                    catch
                    {
                        continue;
                    }
                    if (!info.Exists || info.Length < 1024 || info.LastWriteTimeUtc < startedUtc)
                        continue;
                    if (
                        before.TryGetValue(file, out var old)
                        && old.Ticks == info.LastWriteTimeUtc.Ticks
                        && old.Length == info.Length
                    )
                        continue;
                    found.Add((file, info.LastWriteTimeUtc));
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "WanAnimate: output folder scan failed");
            }
            if (found.Count > 0)
                return found.OrderByDescending(x => x.Modified).First().Path;
            await Task.Delay(250, cancellationToken);
        }
        return null;
    }

    private async Task JoinChunksAsync(
        IReadOnlyList<string> chunkFiles,
        ChunkPlan plan,
        string runId,
        int batchIndex,
        string outputDirPath,
        CancellationToken cancellationToken
    )
    {
        var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
        var outputDir = string.IsNullOrEmpty(outputDirPath)
            ? settingsManager.ImagesInferenceDirectory.FullPath
            : outputDirPath;
        Directory.CreateDirectory(outputDir);
        var finalPath = Path.Combine(outputDir, $"wan_animate_joined_{runId}_b{batchIndex}.mp4");
        var fps = plan.Fps > 0 ? plan.Fps : VideoOutputSettingsCardViewModel.Fps;
        var fpsText = fps.ToString("0.######", CultureInfo.InvariantCulture);
        var overlap = plan.Overlap;

        string arguments;
        string? concatList = null;

        if (overlap < 2)
        {
            concatList = Path.Combine(Path.GetTempPath(), $"sm_animate_chunks_{runId}_{batchIndex}.txt");
            await File.WriteAllLinesAsync(
                concatList,
                chunkFiles.Select(f => $"file '{f.Replace("\\", "/").Replace("'", "'\\''")}'"),
                cancellationToken
            );
            arguments =
                $"-hide_banner -loglevel error -y -f concat -safe 0 "
                + $"-i \"{concatList.Replace("\\", "/")}\" -c:v copy -an -frames:v {plan.TotalFrames} "
                + $"\"{finalPath.Replace("\\", "/")}\"";
        }
        else
        {
            // Colour matching: accumulate brightness/saturation deltas so each chunk starts at
            // the same colour as the previous chunk ended. xfade then hides the last 4 frames.
            var brightness = new double[chunkFiles.Count];
            var saturation = new double[chunkFiles.Count];
            for (var i = 0; i < chunkFiles.Count; i++)
                saturation[i] = 1.0;

            if (EnableColorMatching)
            {
                var prevLast = await GetChunkStatsAsync(ffmpeg, chunkFiles[0], true, cancellationToken);
                var accBri = 0d;
                var accSat = 1d;
                for (var i = 1; i < chunkFiles.Count; i++)
                {
                    var first = await GetChunkStatsAsync(ffmpeg, chunkFiles[i], false, cancellationToken);
                    if (prevLast.HasValue && first.HasValue)
                    {
                        accBri = Math.Clamp(accBri + (prevLast.Value.Bri - first.Value.Bri), -0.25, 0.25);
                        var ratio = first.Value.Sat > 0.02 ? prevLast.Value.Sat / first.Value.Sat : 1.0;
                        accSat = Math.Clamp(accSat * ratio, 0.6, 1.6);
                    }
                    brightness[i] = accBri;
                    saturation[i] = accSat;
                    prevLast = await GetChunkStatsAsync(ffmpeg, chunkFiles[i], true, cancellationToken);
                }
            }

            var filter = new StringBuilder();
            var inputs = string.Join(" ", chunkFiles.Select(f => $"-i \"{f.Replace("\\", "/")}\""));
            for (var i = 0; i < chunkFiles.Count; i++)
            {
                var eq =
                    i == 0
                        ? ""
                        : $",eq=brightness={brightness[i].ToString("0.####", CultureInfo.InvariantCulture)}"
                            + $":saturation={saturation[i].ToString("0.####", CultureInfo.InvariantCulture)}";
                filter.Append($"[{i}:v]settb=AVTB,fps={fpsText},format=yuv420p,setsar=1{eq}[v{i}];");
            }

            var duration = (overlap / fps).ToString("0.######", CultureInfo.InvariantCulture);
            // Each generated chunk has the same length; the offset is the timeline position of
            // the next chunk's first frame, i.e. accumulated frames minus the overlap.
            var accumulated = (double)(plan.Chunks.Count > 0 ? plan.Chunks[0].Length : 25);
            var label = "v0";
            for (var i = 1; i < chunkFiles.Count; i++)
            {
                var outLabel = $"x{i}";
                var offsetFrames = accumulated - overlap;
                var offset = (offsetFrames / fps).ToString("0.######", CultureInfo.InvariantCulture);
                filter.Append(
                    $"[{label}][v{i}]xfade=transition=fade:duration={duration}:offset={offset}[{outLabel}];"
                );
                accumulated += i < plan.Chunks.Count ? plan.Chunks[i].Length : plan.Chunks[0].Length;
                accumulated -= overlap;
                label = outLabel;
            }
            filter.Append($"[{label}]trim=end_frame={plan.TotalFrames},setpts=PTS-STARTPTS[outv]");

            arguments =
                $"-hide_banner -loglevel error -y {inputs} -filter_complex \"{filter}\" "
                + $"-map \"[outv]\" -c:v libx264 -crf 18 -pix_fmt yuv420p -r {fpsText} "
                + $"-frames:v {plan.TotalFrames} -an \"{finalPath.Replace("\\", "/")}\"";
        }

        try
        {
            var (exitCode, stderr) = await RunFfmpegAsync(ffmpeg, arguments, cancellationToken);
            if (exitCode != 0)
                throw new InvalidOperationException($"ffmpeg exited with {exitCode}: {stderr}");

            var filePath = new FilePath(finalPath);
            ImageGalleryCardViewModel.ImageSources.Add(new ImageSource(filePath) { Label = "Joined video" });
            EventManager.Instance.OnImageFileAdded(filePath);
            notifications.Show(
                "Chunks joined",
                $"{chunkFiles.Count} chunks -> {plan.TotalFrames} frames, same duration as input.",
                NotificationType.Success
            );
            Logger.Info($"WanAnimate: joined {chunkFiles.Count} chunks -> {finalPath}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "WanAnimate: ffmpeg join failed");
            notifications.Show("Chunk join failed", ex.Message, NotificationType.Warning);
        }
        finally
        {
            if (concatList is not null)
            {
                try
                {
                    File.Delete(concatList);
                }
                catch { }
            }
        }
    }

    protected async Task GenerateChunkedImageImpl(
        GenerateOverrides overrides,
        CancellationToken cancellationToken
    )
    {
        if (!await CheckClientConnectedWithPrompt() || !ClientManager.IsConnected)
            return;
        if (!await ModelCardViewModel.ValidateModel())
            return;

        var seedCard = SeedCardViewModel;
        if (overrides is not { UseCurrentSeed: true } && seedCard.IsRandomizeEnabled)
            seedCard.GenerateNewSeed();

        var client = ClientManager.Client;
        if (client is null)
            return;

        var plan = await BuildChunkPlanAsync(cancellationToken);
        ChunkPlanSummary = plan.Summary;
        Logger.Info($"WanAnimate: {plan.Summary}");

        var vaeName = ModelCardViewModel.SelectedVae?.FileName ?? "";
        if (
            vaeName.Contains("light", StringComparison.OrdinalIgnoreCase)
            || vaeName.Contains("test", StringComparison.OrdinalIgnoreCase)
        )
        {
            Logger.Warn(
                $"WanAnimate: '{vaeName}' is a lightweight/test VAE. Use wan_2.1_vae.safetensors "
                    + "for correct Wan Animate colors and detail."
            );
        }
        var modelName = ModelCardViewModel.SelectedModel?.FileName ?? "";
        if (modelName.Contains("Q2_K", StringComparison.OrdinalIgnoreCase))
        {
            Logger.Warn(
                "WanAnimate: Q2_K is a very aggressive 2-bit quantization; a melted or "
                    + "muddy face is expected. Q4_K_M or better is strongly recommended."
            );
        }

        currentRunId = Guid.NewGuid().ToString("N")[..8];
        currentChunkCount = plan.Chunks.Count;
        effectiveFps = plan.Fps;
        totalInputFrames = plan.TotalFrames;
        videoUploadedForRun = false;
        maskUploadedForRun = false;

        var batches = BatchSizeCardViewModel.BatchCount;
        var comfyOutputDir = client.OutputImagesDir?.FullPath;

        OutputProgress.ClearProgress();
        OutputProgress.Maximum = plan.Chunks.Count * batches;
        OutputProgress.Text = $"Preparing {plan.Chunks.Count} chunks x {batches} batch(es)...";

        var globalChunk = 0;
        for (var batchIndex = 0; batchIndex < batches; batchIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seed = seedCard.Seed + batchIndex;
            var chunkFiles = new List<string>();

            for (var chunkIndex = 0; chunkIndex < plan.Chunks.Count; chunkIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = plan.Chunks[chunkIndex];
                currentChunkIndex = chunkIndex;
                currentChunkStartFrame = chunk.StartFrame;
                currentChunkLength = chunk.Length;
                globalChunk++;

                OutputProgress.Value = globalChunk - 1;
                OutputProgress.Text =
                    $"Chunk {globalChunk}/{plan.Chunks.Count * batches} "
                    + $"(batch {batchIndex + 1}/{batches}, frames {chunk.StartFrame}..{chunk.StartFrame + chunk.Length - 1})";

                Logger.Info(
                    $"WanAnimate: chunk {chunkIndex + 1}/{plan.Chunks.Count} "
                        + $"(frames {chunk.StartFrame}..{chunk.StartFrame + chunk.Length - 1})"
                );

                var buildArgs = new BuildPromptEventArgs { Overrides = overrides, SeedOverride = seed };
                BuildPrompt(buildArgs);
                var project = InferenceProjectDocument.FromLoadable(this);
                if (project.State?["Seed"]?["Seed"] is not null)
                    project = project.WithState(x => x["Seed"]["Seed"] = seed);

                var generationArgs = new ImageGenerationEventArgs
                {
                    Client = client,
                    Nodes = buildArgs.Builder.ToNodeDictionary(),
                    OutputNodeNames = buildArgs.Builder.Connections.OutputNodeNames.ToArray(),
                    Parameters = SaveStateToParameters(new GenerationParameters()) with
                    {
                        Seed = Convert.ToUInt64(seed),
                    },
                    Project = project,
                    FilesToTransfer = buildArgs.FilesToTransfer,
                    BatchIndex = batchIndex,
                    ClearOutputImages = batchIndex == 0 && chunkIndex == 0,
                };

                var before = SnapshotComfyOutputVideos(comfyOutputDir);
                var started = DateTime.UtcNow.AddSeconds(-2);
                await RunGeneration(generationArgs, cancellationToken);
                var produced = await DiscoverChunkVideoAsync(
                    comfyOutputDir,
                    before,
                    started,
                    cancellationToken
                );
                if (!string.IsNullOrEmpty(produced))
                {
                    chunkFiles.Add(produced);
                    Logger.Info($"WanAnimate: chunk {chunkIndex + 1} -> {produced}");
                }
                else
                {
                    Logger.Warn($"WanAnimate: chunk {chunkIndex + 1} produced no MP4 in {comfyOutputDir}");
                }

                OutputProgress.Value = globalChunk;
            }

            if (plan.Chunks.Count <= 1 || chunkFiles.Count != plan.Chunks.Count)
            {
                if (plan.Chunks.Count > 1)
                    Logger.Warn(
                        $"WanAnimate: found {chunkFiles.Count}/{plan.Chunks.Count} chunk videos; "
                            + "skipping join"
                    );
                continue;
            }

            await JoinChunksAsync(
                chunkFiles,
                plan,
                currentRunId,
                batchIndex,
                comfyOutputDir,
                cancellationToken
            );
        }

        OutputProgress.Value = OutputProgress.Maximum;
        OutputProgress.Text = $"Done - all {globalChunk} chunks processed.";
    }
}
