using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Extensions;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Models.Inference;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.Views.Inference;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api.Comfy;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Models.Api.Comfy.NodeTypes;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

/// <summary>
/// WAN VIDEO TEST 2 - face swap on video with two modes:
///
/// 1) Full mode: same masked-region Wan subflow as WAN VIDEO TEST, then ReActor
///    post-processing on all composited frames before MP4 export. Requires a reference
///    image because the Wan subflow uses it as the identity seed.
///
/// 2) ReActor-only mode (default): skips the Wan subflow completely. Takes the driving
///    video frames directly and applies ReActor before export. No reference image, no
///    mask, no CLIP Vision - ideal when the source video already has good lipsync.
/// </summary>
[View(typeof(InferenceWanVideoTest2View), IsPersistent = true)]
[RegisterScoped<InferenceWanVideoTest2ViewModel>, ManagedService]
public partial class InferenceWanVideoTest2ViewModel : InferenceWanVideoTestViewModel
{
    [ObservableProperty]
    private bool isReActorEnabled = true;

    [ObservableProperty]
    private bool isReActorOnlyMode = true;

    [ObservableProperty]
    private ReActorCardViewModel? reActorCardViewModel;

    /// <summary>
    /// Emit a gallery preview every N swapped frames during ReActor-only runs.
    /// PreviewImage nodes are added to OutputNodes so ComfyUI streams them over the
    /// websocket while the remaining frames are still being processed.
    /// </summary>
    [ObservableProperty]
    [Range(1, 100)]
    private int reActorPreviewEvery = 20;

    /// <summary>
    /// Merge the original driving video's audio track into the exported MP4.
    /// Only reliable when the output has the same duration as the source (i.e. all frames
    /// are processed); ffmpeg -shortest trims the audio to the video length otherwise.
    /// </summary>
    [ObservableProperty]
    private bool isMergeAudio;

    /// <summary>
    /// When a driving video is selected, set Frames to the source's full frame count.
    /// With ORT on GPU there is no longer a VRAM/RAM reason to process only a short slice,
    /// and full length also keeps the optional audio merge in sync.
    /// </summary>
    [ObservableProperty]
    private bool isAutoFullVideoLength = true;

    /// <summary>
    /// Follow one identity across the whole video instead of using a fixed face index.
    /// The node resolves a per-frame ReActor index from face embeddings, so a small
    /// person in the background stays selected even when a different face becomes
    /// dominant in the foreground. No crop is involved, therefore no visible seam.
    /// </summary>
    [ObservableProperty]
    private bool isSmartTargetEnabled = true;

    /// <summary>
    /// Minimum embedding similarity required to accept the tracked identity on a frame.
    /// Measured on the reference clip: the target person scores 0.78-0.96, a
    /// different person in the same shot scores at most 0.42. 0.22 incorrectly
    /// accepted Toshi at the end of the clip, so the default sits in the gap.
    /// Lower = more tolerant of profiles and blur, but will follow bystanders.
    /// </summary>
    [ObservableProperty]
    [Range(0.05d, 0.9d)]
    private double smartTargetSimilarityThreshold = 0.55d;

    /// <summary>
    /// Fallback only: restrict ReActor face detection to one side of the frame.
    /// Disabled by default because the crop/composite can leave a visible edge.
    /// </summary>
    [ObservableProperty]
    private bool isTargetRegionEnabled;

    /// <summary>True = left side, false = right side of the frame.</summary>
    [ObservableProperty]
    private bool isTargetRegionLeft = true;

    [ObservableProperty]
    [Range(20, 90)]
    private int targetRegionWidthPercent = 55;

    private double? cachedSourceVideoFps;
    private string? cachedSourceVideoFpsPath;

    /// <summary>
    /// Reads the native FPS of the driving video. In ReActor-only mode we feed the original
    /// frames straight into the MP4 encoder, so exporting at the UI's generation FPS (usually
    /// 6) stretches e.g. 25 source frames from ~1 s into ~4 s - a visible 4x slow-motion.
    /// Falls back to the UI FPS when the source cannot be probed.
    /// </summary>
    protected double GetSourceVideoFps()
    {
        if (cachedSourceVideoFps is { } cached && cachedSourceVideoFpsPath == VideoInputPath)
            return cached;

        var fallback = VideoOutputSettingsCardViewModel.Fps;
        var result = fallback;
        var probeSource = "UI fallback";

        if (!string.IsNullOrWhiteSpace(VideoInputPath) && File.Exists(VideoInputPath))
        {
            var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
            if (!string.IsNullOrEmpty(ffmpeg))
            {
                try
                {
                    var psi = new ProcessStartInfo(ffmpeg, $"-hide_banner -i \"{VideoInputPath}\"")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    };
                    using var process = Process.Start(psi);
                    if (process is not null)
                    {
                        var stderr = process.StandardError.ReadToEnd();
                        process.WaitForExit();
                        // ffmpeg prints e.g. "24 fps, 24 tbr" on the video stream line.
                        var match = Regex.Match(stderr, @"([\d.]+)\s*fps", RegexOptions.IgnoreCase);
                        if (match.Success && double.TryParse(match.Groups[1].Value, out var fps) && fps > 0)
                        {
                            result = fps;
                            probeSource = "source video";
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppendDebug($"  FPS probe failed ({ex.Message}); using UI fallback {fallback:0.##}.");
                }
            }
        }

        cachedSourceVideoFps = result;
        cachedSourceVideoFpsPath = VideoInputPath;
        AppendDebug($"  Driving video FPS: {result:0.##} ({probeSource}); MP4 will use this rate.");
        return result;
    }

    private void OnVideoInputPathChangedAutoFrames(string? path)
    {
        // Only for ReActor-only: the full Wan subflow would be impractically slow at 147 frames.
        if (
            !IsAutoFullVideoLength
            || !IsReActorOnlyMode
            || string.IsNullOrWhiteSpace(path)
            || !File.Exists(path)
        )
            return;

        var count = GetSourceVideoFrameCount(path);
        if (count is > 0)
        {
            SamplerCardViewModel.Length = count.Value;
            AppendDebug($"Auto Frames: set to full source video length ({count} frames).");
        }
    }

    /// <summary>
    /// Returns the exact frame count of a video via ffmpeg -i (nb_frames) or, when that is
    /// unavailable, duration * fps rounded to the nearest whole frame.
    /// </summary>
    protected int? GetSourceVideoFrameCount(string path)
    {
        var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpeg))
            return null;
        try
        {
            var psi = new ProcessStartInfo(ffmpeg, $"-hide_banner -i \"{path}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
                return null;
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();

            var nbMatch = Regex.Match(stderr, @"nb_frames\s*:\s*(\d+)", RegexOptions.IgnoreCase);
            if (nbMatch.Success && int.TryParse(nbMatch.Groups[1].Value, out var nb) && nb > 0)
                return nb;

            var durMatch = Regex.Match(stderr, @"Duration:\s*(\d+):(\d+):([\d.]+)", RegexOptions.IgnoreCase);
            var fpsMatch = Regex.Match(stderr, @"([\d.]+)\s*fps", RegexOptions.IgnoreCase);
            if (
                durMatch.Success
                && fpsMatch.Success
                && int.TryParse(durMatch.Groups[1].Value, out var h)
                && int.TryParse(durMatch.Groups[2].Value, out var m)
                && double.TryParse(durMatch.Groups[3].Value, out var s)
                && double.TryParse(fpsMatch.Groups[1].Value, out var fps)
                && fps > 0
            )
                return Math.Max(1, (int)Math.Round((h * 3600d + m * 60d + s) * fps));
        }
        catch (Exception ex)
        {
            AppendDebug($"  Frame count probe failed ({ex.Message}); keeping current Frames.");
        }
        return null;
    }

    /// <summary>
    /// Reads video duration (seconds) from ffmpeg -i stderr, or null when unavailable.
    /// </summary>
    protected double? GetVideoDuration(string path)
    {
        var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpeg) || !File.Exists(path))
            return null;
        try
        {
            var psi = new ProcessStartInfo(ffmpeg, $"-hide_banner -i \"{path}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
                return null;
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            var match = Regex.Match(stderr, @"Duration:\s*(\d+):(\d+):([\d.]+)", RegexOptions.IgnoreCase);
            if (
                match.Success
                && int.TryParse(match.Groups[1].Value, out var hours)
                && int.TryParse(match.Groups[2].Value, out var minutes)
                && double.TryParse(match.Groups[3].Value, out var seconds)
            )
                return hours * 3600d + minutes * 60d + seconds;
        }
        catch (Exception ex)
        {
            AppendDebug($"  Duration probe failed ({ex.Message}); skipping duration warning.");
        }
        return null;
    }

    /// <summary>
    /// After generation, locates the newly created MP4 and muxes in the source video's
    /// audio track. -shortest keeps A/V in sync when the output is shorter than the source.
    /// </summary>
    protected async Task TryMergeAudioAsync(
        string? comfyOutputDir,
        IReadOnlyDictionary<string, (long Ticks, long Length)>? beforeVideos,
        DateTime startedUtc,
        CancellationToken cancellationToken,
        string? audioOverridePath = null
    )
    {
        if (!IsMergeAudio || beforeVideos is null)
            return;

        if (string.IsNullOrWhiteSpace(VideoInputPath) || !File.Exists(VideoInputPath))
        {
            AppendDebug("Merge audio skipped - no source video.");
            return;
        }

        var produced = await DiscoverChunkVideoAsync(
            comfyOutputDir,
            beforeVideos,
            startedUtc,
            cancellationToken
        );
        if (string.IsNullOrEmpty(produced) || !File.Exists(produced))
        {
            AppendDebug("Merge audio skipped - no new MP4 detected.");
            return;
        }

        var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpeg))
        {
            AppendDebug("Merge audio skipped - ffmpeg.exe not found.");
            return;
        }

        var sourceDuration = GetVideoDuration(VideoInputPath);
        var outputDuration = GetVideoDuration(produced);
        if (sourceDuration is { } src && outputDuration is { } dst && Math.Abs(src - dst) > 0.15d)
        {
            AppendDebug(
                $"Merge audio WARNING: output {dst:F2}s differs from source {src:F2}s. "
                    + "Audio will be trimmed to the video length (-shortest); use all frames for full audio."
            );
        }

        var tempPath = Path.Combine(
            Path.GetDirectoryName(produced) ?? Path.GetTempPath(),
            $"sm_audio_mux_{Guid.NewGuid():N}.mp4"
        );
        try
        {
            var audioPath = string.IsNullOrWhiteSpace(audioOverridePath)
                ? VideoInputPath!
                : audioOverridePath;
            // -map 1:a:0? makes the audio input optional (source may have no audio track).
            var arguments =
                $"-hide_banner -loglevel error -y -i \"{produced}\" -i \"{audioPath}\" "
                + $"-map 0:v:0 -map 1:a:0? -c:v copy -c:a aac -b:a 192k -shortest \"{tempPath}\"";
            var (exitCode, stderr) = await RunFfmpegAsync(ffmpeg, arguments, cancellationToken);
            if (exitCode != 0)
                throw new InvalidOperationException($"ffmpeg exited with {exitCode}: {stderr}");

            if (new FileInfo(tempPath).Length < 1024)
                throw new InvalidOperationException("Muxed output is empty");

            File.Copy(tempPath, produced, overwrite: true);

            // RunGeneration also copies the MP4 into the app's inference output folder and
            // shows that copy in the gallery. Overwrite those copies too, otherwise the
            // user would still hear no audio in the video player.
            var galleryCopies = ImageGalleryCardViewModel
                .ImageSources.Where(x =>
                    x.LocalFile is { } f && f.FullPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                )
                .Select(x => x.LocalFile!.FullPath)
                .Where(path => File.Exists(path) && new FileInfo(path).LastWriteTimeUtc >= startedUtc)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var galleryPath in galleryCopies)
            {
                try
                {
                    File.Copy(tempPath, galleryPath, overwrite: true);
                    AppendDebug($"  Gallery copy updated: {galleryPath}");
                }
                catch (Exception ex)
                {
                    AppendDebug($"  Gallery copy update failed: {ex.Message}");
                }
            }

            AppendDebug($"Merge audio OK: {produced}");
        }
        catch (Exception ex)
        {
            AppendDebug($"Merge audio FAILED: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
        }
    }

    public InferenceWanVideoTest2ViewModel(
        IServiceManager<ViewModelBase> vmFactory,
        IInferenceClientManager inferenceClientManager,
        INotificationService notificationService,
        ISettingsManager settingsManager,
        RunningPackageService runningPackageService
    )
        : base(vmFactory, inferenceClientManager, notificationService, settingsManager, runningPackageService)
    {
        ReActorCardViewModel = vmFactory.Get<ReActorCardViewModel>();

        // Video is more stable with restore enabled at moderate visibility.
        ReActorCardViewModel.FaceRestoreModel = "codeformer-v0.1.0.pth";
        ReActorCardViewModel.FaceRestoreVisibility = 0.75d;
        // Johnny is the LEFT person in the driving video (Nyla is on the right, and Toshi
        // only appears near the end). "left-right" keeps Johnny as face index 0 even when
        // another face becomes larger or enters the frame.
        ReActorCardViewModel.InputFacesOrder = "left-right";
        ReActorCardViewModel.InputFacesIndex = "0";
        ReActorCardViewModel.DetectGenderInput = "no";

        // VideoInputPath is declared in the base class, so hook via PropertyChanged.
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VideoInputPath))
                OnVideoInputPathChangedAutoFrames(VideoInputPath);
        };
    }

    /// <summary>
    /// Ensures the donor face image is uploaded to the ComfyUI input directory.
    /// </summary>
    protected override IEnumerable<ImageSource> GetInputImages()
    {
        foreach (var image in base.GetInputImages())
        {
            yield return image;
        }

        if (
            IsReActorEnabled
            && ReActorCardViewModel?.SelectImageCardViewModel
                is { ImageSource: { } imageSource, IsImageFileNotFound: false }
        )
        {
            yield return imageSource;
        }
    }

    /// <summary>
    /// In ReActor-only mode the reference image is not required at all, so bypass the
    /// base validation that otherwise blocks generation with a "No Reference Image" dialog.
    /// </summary>
    protected override async Task GenerateImageImpl(
        GenerateOverrides overrides,
        CancellationToken cancellationToken
    )
    {
        // Snapshot the ComfyUI output folder so the merge step can identify the MP4 from
        // this run (applies to both full and ReActor-only modes).
        var comfyOutputDir = ClientManager.Client?.OutputImagesDir?.FullPath;
        var beforeVideos = IsMergeAudio ? SnapshotComfyOutputVideos(comfyOutputDir) : null;
        var startedUtc = DateTime.UtcNow.AddSeconds(-2);

        if (!IsReActorOnlyMode)
        {
            await base.GenerateImageImpl(overrides, cancellationToken);
            await TryMergeAudioAsync(comfyOutputDir, beforeVideos, startedUtc, cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(VideoInputPath) || !File.Exists(VideoInputPath))
        {
            await DialogHelper
                .CreateMarkdownDialog("Select a driving video first.", "No Driving Video")
                .ShowAsync();
            return;
        }

        if (ReActorCardViewModel?.SelectImageCardViewModel.ImageSource is null)
        {
            await DialogHelper
                .CreateMarkdownDialog("Select a donor face image in the ReActor tab first.", "No Source Face")
                .ShowAsync();
            return;
        }

        if (!await CheckClientConnectedWithPrompt() || ClientManager.Client is not { } client)
            return;

        OutputProgress.ClearProgress();
        OutputProgress.Maximum = 100;
        OutputProgress.Value = 0;
        OutputProgress.Text = "Building ReActor-only video flow...";

        var buildArgs = new BuildPromptEventArgs
        {
            Overrides = overrides,
            SeedOverride = SeedCardViewModel.Seed,
        };
        BuildPrompt(buildArgs);

        AppendDebug(
            $"ReActor-only: {Math.Max(1, SamplerCardViewModel.Length)} frames "
                + $"(Frames setting), face order '{ReActorCardViewModel?.InputFacesOrder}', "
                + $"index {ReActorCardViewModel?.InputFacesIndex}, "
                + $"{(IsSmartTargetEnabled ? "smart identity lock" : "fixed index / region fallback")}, "
                + $"preview every {Math.Max(1, ReActorPreviewEvery)} frames."
        );

        var project = InferenceProjectDocument.FromLoadable(this);
        var generationArgs = new ImageGenerationEventArgs
        {
            Client = client,
            Nodes = buildArgs.Builder.ToNodeDictionary(),
            OutputNodeNames = buildArgs.Builder.Connections.OutputNodeNames.ToArray(),
            Parameters = SaveStateToParameters(new GenerationParameters()) with
            {
                Seed = Convert.ToUInt64(SeedCardViewModel.Seed),
            },
            Project = project,
            FilesToTransfer = buildArgs.FilesToTransfer,
            BatchIndex = 0,
            ClearOutputImages = true,
        };

        await RunGeneration(generationArgs, cancellationToken);
        await TryMergeAudioAsync(comfyOutputDir, beforeVideos, startedUtc, cancellationToken);
    }

    /// <summary>
    /// Builds either the minimal ReActor-only flow or the full flow + ReActor insertion.
    /// </summary>
    protected override void BuildPrompt(BuildPromptEventArgs args)
    {
        if (IsReActorOnlyMode)
        {
            BuildReActorOnlyFlow(args);
            return;
        }

        BuildFullFlowWithReActor(args);
    }

    /// <summary>
    /// LoadImage resolves "Inference\\&lt;hash&gt;.png" inside ComfyUI's input folder.
    /// GetHashGuidFileNameCached only computes the name - it does not copy the file,
    /// so every image node needs an explicit FilesToTransfer entry.
    /// </summary>
    protected void QueueReActorImageTransfer(BuildPromptEventArgs args, ImageSource image, string role)
    {
        var localPath = image.LocalFile?.FullPath;
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            throw new ValidationException(
                $"{role} image is not available as a local file. Re-select it from disk before generating."
            );
        }

        var destination = $"input/{image.GetHashGuidFileNameCached("Inference")}";
        if (args.FilesToTransfer.Any(x => x.SourcePath == localPath))
            return;

        args.FilesToTransfer.Add((localPath, destination));
        AppendDebug($"  Queued {role} image for transfer: {destination}");
    }

    private void BuildReActorOnlyFlow(BuildPromptEventArgs args)
    {
        var card = ReActorCardViewModel ?? throw new ValidationException("ReActor card is not initialized");
        var donor =
            card.SelectImageCardViewModel.ImageSource
            ?? throw new ValidationException("No source face image selected for ReActor");

        var builder = args.Builder;
        QueueReActorImageTransfer(args, donor, "ReActor donor");

        // Upload the driving video under a hashed name (same convention as the base flow).
        var sanitizedVideoName = GetComfyReActorVideoFileName(VideoInputPath!);
        if (!args.FilesToTransfer.Any(x => x.SourcePath == VideoInputPath))
        {
            args.FilesToTransfer.Add((VideoInputPath!, $"input/{sanitizedVideoName}"));
        }

        var loadVideo = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadVideo
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.LoadVideo)),
                Video = sanitizedVideoName,
            }
        );

        // GetVideoComponents yields the whole frame batch as an IMAGE connection.
        var videoComponents = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.GetVideoComponents
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.GetVideoComponents)),
                Video = loadVideo.Output,
            }
        );

        // Honour the "Frames" sampler setting. Without this slice ReActor processes every
        // frame in the source video (147 here even though the UI says 25), which is the
        // reason the run took ~5 minutes. BatchIndex 0 keeps the opening segment.
        var requestedFrames = Math.Max(1, SamplerCardViewModel.Length);
        var videoFrames = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.ImageFromBatch
            {
                Name = builder.Nodes.GetUniqueName("ReActorFrameLimit"),
                Image = videoComponents.Output,
                BatchIndex = 0,
                Length = requestedFrames,
            }
        );

        var donorImage = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadImage
            {
                Name = builder.Nodes.GetUniqueName("ReActor_SourceFace"),
                Image = donor.GetHashGuidFileNameCached("Inference"),
            }
        );

        ImageNodeConnection finalFrames;

        if (IsSmartTargetEnabled)
        {
            // Optional reference of the person to follow (e.g. a crop of Johnny).
            // Without it the node locks onto the configured face on the first frame.
            ImageNodeConnection? targetImage = null;
            var targetRef = card.SelectTargetImageCardViewModel.ImageSource;
            if (targetRef is not null)
            {
                QueueReActorImageTransfer(args, targetRef, "ReActor target person");
                var targetImageNode = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.LoadImage
                    {
                        Name = builder.Nodes.GetUniqueName("ReActor_TargetPerson"),
                        Image = targetRef.GetHashGuidFileNameCached("Inference"),
                    }
                );
                targetImage = targetImageNode.Output1;
            }

            var smart = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ReActorSmartVideoSwap
                {
                    Name = builder.Nodes.GetUniqueName("ReActorSmartVideoSwap"),
                    Enabled = true,
                    InputImage = videoFrames.Output,
                    SourceImage = donorImage.Output1,
                    TargetImage = targetImage,
                    SwapModel = card.SwapModel,
                    Facedetection = card.Facedetection,
                    FaceRestoreModel = card.FaceRestoreModel,
                    FaceRestoreVisibility = card.FaceRestoreVisibility,
                    CodeformerWeight = card.CodeformerWeight,
                    DetectGenderInput = card.DetectGenderInput,
                    DetectGenderSource = card.DetectGenderSource,
                    SourceFacesIndex = card.SourceFacesIndex,
                    SourceFacesOrder = card.SourceFacesOrder,
                    InputFacesOrder = card.InputFacesOrder,
                    InputFacesIndex = card.InputFacesIndex,
                    SimilarityThreshold = SmartTargetSimilarityThreshold,
                    ConsoleLogLevel = card.ConsoleLogLevel,
                }
            );
            finalFrames = smart.Output1;
            AppendDebug(
                $"  Smart target lock ON: reference={(targetImage is null ? "first usable frame" : "uploaded target image")}, "
                    + $"threshold {SmartTargetSimilarityThreshold:0.##}, order '{card.InputFacesOrder}', "
                    + $"initial index {card.InputFacesIndex}. No crop/composite is used."
            );
        }
        else
        {
            // Legacy fallback: crop one side of the frame. Kept for comparison only;
            // the crop/composite edge can be visible, so smart lock is the default.
            ImageNodeConnection reactorInput = videoFrames.Output;
            var cropX = 0;
            if (IsTargetRegionEnabled)
            {
                var (nativeWidth, nativeHeight) = GetDrivingVideoFrameSize();
                var regionWidth = Math.Clamp(
                    (int)Math.Round(nativeWidth * Math.Clamp(TargetRegionWidthPercent, 20, 90) / 100d),
                    64,
                    nativeWidth
                );
                cropX = IsTargetRegionLeft ? 0 : nativeWidth - regionWidth;
                var crop = ComfyNodeBuilder.ImageCrop(
                    builder.Nodes.GetUniqueName("ReActorTargetRegion"),
                    videoFrames.Output,
                    regionWidth,
                    nativeHeight,
                    cropX,
                    0
                );
                builder.Nodes.Add(crop.Name, crop);
                reactorInput = crop.Output;
                AppendDebug(
                    $"  ReActor target region: {(IsTargetRegionLeft ? "LEFT" : "RIGHT")} "
                        + $"{TargetRegionWidthPercent}% ({regionWidth}x{nativeHeight} at x={cropX}); "
                        + "faces outside are ignored."
                );
            }

            var reactorOptions = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ReActorOptions
                {
                    Name = builder.Nodes.GetUniqueName("ReActorOptions"),
                    InputFacesOrder = card.InputFacesOrder,
                    InputFacesIndex = card.InputFacesIndex,
                    DetectGenderInput = card.DetectGenderInput,
                    SourceFacesOrder = card.SourceFacesOrder,
                    SourceFacesIndex = card.SourceFacesIndex,
                    DetectGenderSource = card.DetectGenderSource,
                    ConsoleLogLevel = card.ConsoleLogLevel,
                    RestoreSwappedOnly = true,
                }
            );

            var reactor = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ReActorFaceSwapOpt
                {
                    Name = builder.Nodes.GetUniqueName("ReActorFaceSwap"),
                    Enabled = true,
                    InputImage = reactorInput,
                    SourceImage = donorImage.Output1,
                    SwapModel = card.SwapModel,
                    Facedetection = card.Facedetection,
                    FaceRestoreModel = card.FaceRestoreModel,
                    FaceRestoreVisibility = card.FaceRestoreVisibility,
                    CodeformerWeight = card.CodeformerWeight,
                    Options = reactorOptions.Output,
                }
            );

            finalFrames = reactor.Output1;
            if (IsTargetRegionEnabled)
            {
                var composited = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.ImageCompositeMasked
                    {
                        Name = builder.Nodes.GetUniqueName("ReActorRegionComposite"),
                        Destination = videoFrames.Output,
                        Source = reactor.Output1,
                        X = cropX,
                        Y = 0,
                        ResizeSource = false,
                    }
                );
                finalFrames = composited.Output;
            }
        }

        // Optional second pass: inswapper only replaces the aligned face patch, so the
        // hairstyle is still the original one. This node copies the donor hair over.
        if (card.TransferHair)
        {
            var hair = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ReActorHairTransfer
                {
                    Name = builder.Nodes.GetUniqueName("ReActorHairTransfer"),
                    InputImage = finalFrames,
                    SourceImage = donorImage.Output1,
                    HairStrength = card.HairStrength,
                    HairExpand = card.HairExpand,
                    MaxFitError = card.HairMaxFitError,
                    ColorMatch = card.HairColorMatch,
                    AutoSkip = card.HairAutoSkip,
                    SkipThreshold = card.HairSkipThreshold,
                    InputFacesOrder = card.InputFacesOrder,
                    InputFacesIndex = card.InputFacesIndex,
                    ConsoleLogLevel = card.ConsoleLogLevel,
                }
            );
            finalFrames = hair.Output1;
            AppendDebug(
                $"  Hair transfer ON: strength {card.HairStrength:0.##}, expand {card.HairExpand}px, "
                    + $"colour match {card.HairColorMatch:0.##}, "
                    + (
                        card.HairAutoSkip
                            ? $"auto-skip when similarity >= {card.HairSkipThreshold:0.##}."
                            : "auto-skip OFF (always applies)."
                    )
            );
        }

        // Sample frame 0 and then every Nth swapped frame into the gallery. PreviewImage
        // is added to OutputNodes so ComfyUI pushes each one over the websocket as soon
        // as that node runs, instead of only exposing the finished MP4 at the very end.
        var previewEvery = Math.Max(1, ReActorPreviewEvery);
        for (var frame = 0; frame < requestedFrames; frame += previewEvery)
        {
            var sampled = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ImageFromBatch
                {
                    Name = builder.Nodes.GetUniqueName($"ReActorPreviewFrame_{frame}"),
                    Image = finalFrames,
                    BatchIndex = frame,
                    Length = 1,
                }
            );
            var preview = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.PreviewImage
                {
                    Name = builder.Nodes.GetUniqueName($"ReActorPreview_{frame}"),
                    Images = sampled.Output,
                }
            );
            builder.Connections.OutputNodes.Add(preview);
        }

        // Preserve real-time playback: these frames come straight from the source video,
        // so exporting at the UI generation FPS would stretch the clip (25 frames at 6 fps
        // = 4.17 s instead of ~1 s at the native 24 fps).
        var outputFps = GetSourceVideoFps();
        var saveVideo = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.SaveAnimatedMP4Advanced
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.SaveAnimatedMP4Advanced)),
                Images = finalFrames,
                FilenamePrefix = "wan_reactor",
                Fps = outputFps,
                Crf = 18,
                Codec = "libx264",
                Container = "mp4",
                Bitrate = VideoOutputSettingsCardViewModel.Bitrate,
                Cfg = SamplerCardViewModel.CfgScale,
                Steps = SamplerCardViewModel.Steps,
                SamplerName = SamplerCardViewModel.SelectedSampler?.Name ?? "euler",
                SchedulerName = SamplerCardViewModel.SelectedScheduler?.Name ?? "simple",
                ModelName = ModelCardViewModel.SelectedModel?.FileName,
                VaeName = ModelCardViewModel.SelectedVae?.FileName,
            }
        );

        builder.Connections.OutputNodes.Add(saveVideo);
    }

    private void BuildFullFlowWithReActor(BuildPromptEventArgs args)
    {
        // Build the entire original graph (including SaveAnimatedMP4Advanced)
        base.BuildPrompt(args);

        if (!IsReActorEnabled || ReActorCardViewModel is null)
            return;

        var card = ReActorCardViewModel;
        var donor =
            card.SelectImageCardViewModel.ImageSource
            ?? throw new ValidationException("No source face image selected for ReActor");
        QueueReActorImageTransfer(args, donor, "ReActor donor");

        // Locate the MP4 export node created by the base flow and read its incoming frames.
        var saveNode =
            args.Builder.Nodes.Values.FirstOrDefault(n => n.ClassType == "SaveAnimatedMP4Advanced")
            ?? throw new ValidationException("Base flow did not create a SaveAnimatedMP4Advanced node");

        if (
            !saveNode.Inputs.TryGetValue("images", out var imagesInput)
            || imagesInput is not object[] frameConnectionData
        )
            throw new ValidationException("SaveAnimatedMP4Advanced has no valid images input");

        var sourceImageNode = args.Builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadImage
            {
                Name = args.Builder.Nodes.GetUniqueName("ReActor_SourceFace"),
                Image = donor.GetHashGuidFileNameCached("Inference"),
            }
        );

        var reactor = args.Builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.ReActorFaceSwap
            {
                Name = args.Builder.Nodes.GetUniqueName("ReActorFaceSwap"),
                Enabled = true,
                InputImage = new ImageNodeConnection { Data = frameConnectionData },
                SourceImage = sourceImageNode.Output1,
                SwapModel = card.SwapModel,
                Facedetection = card.Facedetection,
                FaceRestoreModel = card.FaceRestoreModel,
                FaceRestoreVisibility = card.FaceRestoreVisibility,
                CodeformerWeight = card.CodeformerWeight,
                DetectGenderInput = card.DetectGenderInput,
                DetectGenderSource = card.DetectGenderSource,
                InputFacesIndex = card.InputFacesIndex,
                SourceFacesIndex = card.SourceFacesIndex,
                ConsoleLogLevel = card.ConsoleLogLevel,
            }
        );

        // Redirect the export to the swapped batch.
        ImageNodeConnection swapped = reactor.Output1;

        if (card.TransferHair)
        {
            var hair = args.Builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ReActorHairTransfer
                {
                    Name = args.Builder.Nodes.GetUniqueName("ReActorHairTransfer"),
                    InputImage = swapped,
                    SourceImage = sourceImageNode.Output1,
                    HairStrength = card.HairStrength,
                    HairExpand = card.HairExpand,
                    MaxFitError = card.HairMaxFitError,
                    ColorMatch = card.HairColorMatch,
                    AutoSkip = card.HairAutoSkip,
                    SkipThreshold = card.HairSkipThreshold,
                    InputFacesOrder = card.InputFacesOrder,
                    InputFacesIndex = card.InputFacesIndex,
                    ConsoleLogLevel = card.ConsoleLogLevel,
                }
            );
            swapped = hair.Output1;
            AppendDebug(
                $"  Hair transfer ON: strength {card.HairStrength:0.##}, expand {card.HairExpand}px, "
                    + (
                        card.HairAutoSkip
                            ? $"auto-skip when similarity >= {card.HairSkipThreshold:0.##}."
                            : "auto-skip OFF (always applies)."
                    )
            );
        }

        saveNode.Inputs["images"] = swapped.Data;
    }

    private static string GetComfyReActorVideoFileName(string videoPath)
    {
        var info = new FileInfo(videoPath);
        var key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        return $"sm_wanvideotest_reactor_{hash}{info.Extension.ToLowerInvariant()}";
    }
}
