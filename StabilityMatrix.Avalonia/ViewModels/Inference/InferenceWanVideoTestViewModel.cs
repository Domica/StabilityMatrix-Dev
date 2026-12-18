using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Avalonia.Controls.Notifications;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Injectio.Attributes;
using NLog;
using SkiaSharp;
using StabilityMatrix.Avalonia.Controls;
using StabilityMatrix.Avalonia.Extensions;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Models.Inference;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.ViewModels.Inference.Video;
using StabilityMatrix.Avalonia.Views.Inference;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api.Comfy;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Models.Api.Comfy.NodeTypes;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

/// <summary>
/// WAN VIDEO TEST - subflow masked-region face swap test screen.
///
/// Architecture:
///   Main flow: Load video -> GetVideoComponents -> [Subflow: crop masked region]
///               -> WanAnimateToVideo on crop -> ImageCompositeMasked back to main flow
///               -> TiledVAEDecode -> SaveAnimatedMP4Advanced
///
/// Every step writes a debug log line and updates OutputProgress so the user can see
/// exactly which stage is running (crop -> subflow -> swap -> return -> blend -> VAE -> save).
/// </summary>
[View(typeof(InferenceWanVideoTestView), IsPersistent = true)]
[RegisterScoped<InferenceWanVideoTestViewModel>, ManagedService]
public partial class InferenceWanVideoTestViewModel : InferenceGenerationViewModelBase
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly INotificationService notifications;
    private readonly ISettingsManager settingsManager;

    [JsonPropertyName("Model")]
    public WanModelCardViewModel ModelCardViewModel { get; }

    [JsonPropertyName("Sampler")]
    public WanSamplerCardViewModel SamplerCardViewModel { get; }

    [JsonPropertyName("BatchSize")]
    public BatchSizeCardViewModel BatchSizeCardViewModel { get; }

    [JsonPropertyName("Seed")]
    public SeedCardViewModel SeedCardViewModel { get; }

    [JsonPropertyName("Prompt")]
    public PromptCardViewModel PromptCardViewModel { get; }

    [JsonPropertyName("VideoOutput")]
    public VideoOutputSettingsCardViewModel VideoOutputSettingsCardViewModel { get; }

    /// <summary>Left Config pane cards (Model, Sampler/CFG, Seed, BatchSize, VideoOutput).</summary>
    public StackCardViewModel StackCardViewModel { get; }

    [JsonPropertyName("ReferenceImage")]
    public SelectImageCardViewModel ReferenceImageCardViewModel { get; }

    /// <summary>1st frame extracted from the reference video, with a mask editor for the face region.</summary>
    [JsonPropertyName("FirstFrame")]
    public SelectImageCardViewModel FirstFrameCardViewModel { get; }

    [ObservableProperty]
    [JsonPropertyName("VideoInput")]
    private string? videoInputPath;

    [ObservableProperty]
    [JsonPropertyName("ReferenceVideoInput")]
    private string? referenceVideoInputPath;

    /// <summary>When enabled, only the white region of the character mask is regenerated.</summary>
    [ObservableProperty]
    [JsonPropertyName("UseCharacterMask")]
    private bool useCharacterMask = true;

    /// <summary>
    /// When enabled, the mask painted on the 1st frame defines the subflow crop region and
    /// character mask (only the painted pixels are processed). When disabled, the numeric
    /// Mask X/Y/W/H rectangle is used.
    /// </summary>
    [ObservableProperty]
    [JsonPropertyName("UsePaintedFrameMask")]
    private bool usePaintedFrameMask = true;

    /// <summary>
    /// Tracked region mode: SAM2 propagates the mask painted on the 1st frame through the
    /// driving video, then only the tracked face-sized crops are processed. Frames where the
    /// face disappears are skipped. Keeps native output resolution and low VRAM usage.
    /// </summary>
    [ObservableProperty]
    [JsonPropertyName("UseTrackedRegion")]
    private bool useTrackedRegion = true;

    /// <summary>
    /// Full-frame tracked mode: the whole driving video is processed at sampler resolution so
    /// Wan2.2 Animate can follow the face across frames and scene cuts. Slower and softer than
    /// the static crop mode, but there is no fixed crop position.
    /// </summary>
    [ObservableProperty]
    [JsonPropertyName("UseFullFrameTracking")]
    private bool useFullFrameTracking = false;

    /// <summary>When enabled, process the video in overlapping chunks instead of one big prompt.</summary>
    [ObservableProperty]
    [JsonPropertyName("EnableChunkedProcessing")]
    private bool enableChunkedProcessing = false;

    [ObservableProperty]
    [JsonPropertyName("ChunkFrames")]
    private int chunkFrames = 25;

    [ObservableProperty]
    [JsonPropertyName("ChunkOverlapFrames")]
    private int chunkOverlapFrames = 4;

    /// <summary>
    /// SAM2 propagation resolution (longest side). Tracking runs on CPU, so smaller values
    /// are much faster. Mask boxes are mapped back to native frame coordinates afterwards.
    /// </summary>
    [ObservableProperty]
    [JsonPropertyName("Sam2TrackingMaxSide")]
    private int sam2TrackingMaxSide = 384;

    [ObservableProperty]
    [JsonPropertyName("Sam2Device")]
    private string sam2Device = "cuda";

    [ObservableProperty]
    [JsonPropertyName("Sam2Precision")]
    private string sam2Precision = "fp16";

    [JsonIgnore]
    public string[] Sam2Devices => ["cuda", "cpu"];

    [JsonIgnore]
    public string[] Sam2Precisions => ["fp16", "bf16", "fp32"];

    /// <summary>
    /// False (Auto, default): the system uses the full reference image and the manual
    /// Full/Left/Right presets and crop controls are hidden.
    /// True (Manual): the user can pick Full/Left/Right and edit crop X/Y/W/H.
    /// </summary>
    [ObservableProperty]
    [JsonPropertyName("IsManualCropMode")]
    private bool isManualCropMode;

    /// <summary>Reference crop preset: 0 = full, 1 = left face, 2 = right face. Only applied when in Manual mode.</summary>
    [ObservableProperty]
    [JsonPropertyName("ReferenceCropPreset")]
    private int referenceCropPreset = 0;

    [ObservableProperty]
    [JsonPropertyName("CropX")]
    private double cropX = 0;

    [ObservableProperty]
    [JsonPropertyName("CropY")]
    private double cropY = 0;

    [ObservableProperty]
    [JsonPropertyName("CropWidth")]
    private double cropWidth = 1;

    [ObservableProperty]
    [JsonPropertyName("CropHeight")]
    private double cropHeight = 1;

    [ObservableProperty]
    [JsonPropertyName("MaskX")]
    private double maskX = 0.0;

    [ObservableProperty]
    [JsonPropertyName("MaskY")]
    private double maskY = 0.0;

    [ObservableProperty]
    [JsonPropertyName("MaskWidth")]
    private double maskWidth = 0.5;

    [ObservableProperty]
    [JsonPropertyName("MaskHeight")]
    private double maskHeight = 1.0;

    [ObservableProperty]
    [JsonPropertyName("MaskFeather")]
    private int maskFeather = 32;

    /// <summary>Accumulated debug log text shown in the UI.</summary>
    [ObservableProperty]
    [JsonIgnore]
    private string debugLog = "";

    /// <summary>Current subflow step description for the progress text.</summary>
    [ObservableProperty]
    [JsonIgnore]
    private string subflowStatus = "Idle";

    /// <summary>Controls whether the reference image preview pane is expanded.</summary>
    [ObservableProperty]
    [JsonIgnore]
    private bool isReferenceImageExpanded;

    /// <summary>ImageSource for the extracted 1st frame (Tab 2 preview).</summary>
    [ObservableProperty]
    [JsonIgnore]
    private ImageSource? extractedReferenceFrameImage;

    /// <summary>Selected reference tab: 0 = Reference Video, 1 = 1st Frame, 2 = Reference Image.</summary>
    [ObservableProperty]
    [JsonIgnore]
    private int selectedReferenceTabIndex;

    /// <summary>True when the Reference Image tab is active; used to scope reference-image-only controls.</summary>
    [ObservableProperty]
    [JsonIgnore]
    private bool isReferenceImageTabSelected;

    /// <summary>True when crop controls should be shown (Reference Image tab + Manual mode).</summary>
    public bool IsReferenceImageCropControlsVisible => IsReferenceImageTabSelected && IsManualCropMode;

    private bool videoUploadedForRun;
    private int currentChunkOffset;
    private int currentChunkLength;
    private string? sam2MaskCachePath;
    private string? extractedReferenceFramePath;
    private string? paintedFrameMaskPath;
    private string? paintedFrameMaskCacheKey;
    private string? paintedReferenceMaskPath;
    private string? paintedReferenceMaskCacheKey;
    private (int Width, int Height)? cachedDrivingVideoFrameSize;
    private string? cachedDrivingVideoFrameSizePath;

    /// <summary>Processing time per chunk in seconds.</summary>
    private readonly List<double> chunkTimesSeconds = new();

    partial void OnSelectedReferenceTabIndexChanged(int value)
    {
        IsReferenceImageTabSelected = value == 2;
        OnPropertyChanged(nameof(IsReferenceImageCropControlsVisible));
    }

    partial void OnIsManualCropModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsReferenceImageCropControlsVisible));
        if (!value)
        {
            // Switching to Auto: force full reference (no crop) so stale manual presets don't carry over
            ReferenceCropPreset = 0;
            CropX = 0;
            CropY = 0;
            CropWidth = 1;
            CropHeight = 1;
        }
    }

    partial void OnReferenceCropPresetChanged(int value)
    {
        // Only apply preset changes in Manual mode; in Auto mode the system uses the full image
        if (!IsManualCropMode)
            return;

        switch (value)
        {
            case 0:
                CropX = 0;
                CropY = 0;
                CropWidth = 1;
                CropHeight = 1;
                break;
            case 1:
                CropX = 0.08;
                CropY = 0.02;
                CropWidth = 0.40;
                CropHeight = 0.75;
                break;
            case 2:
                CropX = 0.52;
                CropY = 0.02;
                CropWidth = 0.40;
                CropHeight = 0.75;
                break;
        }
    }

    protected void AppendDebug(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        DebugLog = string.IsNullOrWhiteSpace(DebugLog) ? line : DebugLog + "\n" + line;
        Logger.Info($"WAN VIDEO TEST: {message}");
        subflowStatus = message;
    }

    public IRelayCommand UseFullReferenceCommand { get; }
    public IRelayCommand UseLeftFaceCommand { get; }
    public IRelayCommand UseRightFaceCommand { get; }
    public IRelayCommand UseMaskLeftCommand { get; }
    public IRelayCommand UseMaskCenterCommand { get; }
    public IRelayCommand UseMaskRightCommand { get; }
    public IRelayCommand UseMaskFullCommand { get; }
    public IRelayCommand BrowseVideoCommand { get; }
    public IRelayCommand BrowseReferenceVideoCommand { get; }
    public IRelayCommand ExtractFrameFromReferenceVideoCommand { get; }
    public IRelayCommand ClearDebugLogCommand { get; }
    public IRelayCommand CopyDebugLogCommand { get; }

    public InferenceWanVideoTestViewModel(
        IServiceManager<ViewModelBase> vmFactory,
        IInferenceClientManager inferenceClientManager,
        INotificationService notificationService,
        ISettingsManager settingsManager,
        RunningPackageService runningPackageService
    )
        : base(vmFactory, inferenceClientManager, notificationService, settingsManager, runningPackageService)
    {
        this.notifications = notificationService;
        this.settingsManager = settingsManager;

        ReferenceImageCardViewModel = vmFactory.Get<SelectImageCardViewModel>();
        ReferenceImageCardViewModel.IsMaskEditorEnabled = true;

        // 1st frame card: displays the extracted frame and lets the user paint the face mask
        // that will drive the subflow crop region and character mask.
        FirstFrameCardViewModel = vmFactory.Get<SelectImageCardViewModel>();
        FirstFrameCardViewModel.IsMaskEditorEnabled = true;
        FirstFrameCardViewModel.IsMaskOverlayEnabled = true;

        SamplerCardViewModel = vmFactory.Get<WanSamplerCardViewModel>(sampler =>
        {
            sampler.IsDimensionsEnabled = true;
            sampler.IsCfgScaleEnabled = true;
            sampler.IsSamplerSelectionEnabled = true;
            sampler.IsSchedulerSelectionEnabled = true;
            sampler.DenoiseStrength = 1.0d;
            sampler.EnableAddons = true;
            sampler.IsLengthEnabled = true;
            sampler.Width = 832;
            sampler.Height = 480;
            sampler.Length = 25;
            sampler.Steps = 10;
        });

        // Ensure defaults after creation (SelectedSampler may be null until UI binds).
        SamplerCardViewModel.Width = 832;
        SamplerCardViewModel.Height = 480;
        SamplerCardViewModel.Length = 25;
        SamplerCardViewModel.Steps = 10;

        ModelCardViewModel = vmFactory.Get<WanModelCardViewModel>();
        ModelCardViewModel.IsClipVisionEnabled = true;

        BatchSizeCardViewModel = vmFactory.Get<BatchSizeCardViewModel>();
        SeedCardViewModel = vmFactory.Get<SeedCardViewModel>();
        SeedCardViewModel.GenerateNewSeed();
        PromptCardViewModel = vmFactory.Get<PromptCardViewModel>();
        VideoOutputSettingsCardViewModel = vmFactory.Get<VideoOutputSettingsCardViewModel>();

        StackCardViewModel = vmFactory.Get<StackCardViewModel>();
        StackCardViewModel.AddCards(
            ModelCardViewModel,
            SamplerCardViewModel,
            SeedCardViewModel,
            BatchSizeCardViewModel,
            VideoOutputSettingsCardViewModel
        );

        UseFullReferenceCommand = new RelayCommand(() => ReferenceCropPreset = 0);
        UseLeftFaceCommand = new RelayCommand(() => ReferenceCropPreset = 1);
        UseRightFaceCommand = new RelayCommand(() => ReferenceCropPreset = 2);
        UseMaskLeftCommand = new RelayCommand(() => SetMaskRegion(0, 0, 0.5, 1));
        UseMaskCenterCommand = new RelayCommand(() => SetMaskRegion(0.25, 0.02, 0.5, 0.92));
        UseMaskRightCommand = new RelayCommand(() => SetMaskRegion(0.5, 0, 0.5, 1));
        UseMaskFullCommand = new RelayCommand(() => SetMaskRegion(0, 0, 1, 1));
        BrowseVideoCommand = new RelayCommand(async () => await BrowseVideoAsync());
        BrowseReferenceVideoCommand = new RelayCommand(async () => await BrowseReferenceVideoAsync());
        ExtractFrameFromReferenceVideoCommand = new RelayCommand(async () =>
            await ExtractFrameFromReferenceVideoAsync()
        );
        ClearDebugLogCommand = new RelayCommand(() =>
        {
            DebugLog = "";
            subflowStatus = "Idle";
        });
        CopyDebugLogCommand = new RelayCommand(async () => await CopyDebugLogToClipboardAsync());
    }

    private async Task CopyDebugLogToClipboardAsync()
    {
        if (string.IsNullOrWhiteSpace(DebugLog))
        {
            AppendDebug("[Copy] Debug log is empty — nothing to copy.");
            return;
        }

        try
        {
            if (App.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(DebugLog);
                AppendDebug("[Copy] Debug log copied to clipboard.");
            }
            else
            {
                AppendDebug("[Copy] Clipboard is not available.");
            }
        }
        catch (Exception ex)
        {
            AppendDebug($"[Copy] Failed to copy debug log: {ex.Message}");
        }
    }

    private static int RoundUpTo16(int value) => (int)Math.Ceiling(value / 16d) * 16;

    private void SetMaskRegion(double x, double y, double w, double h)
    {
        MaskX = x;
        MaskY = y;
        MaskWidth = w;
        MaskHeight = h;
    }

    private async Task BrowseReferenceVideoAsync()
    {
        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
                return;
            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Select Reference Video (face source for motion/lip-sync)",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("Video Files")
                        {
                            Patterns = ["*.mp4", "*.mov", "*.avi", "*.mkv", "*.webm"],
                        },
                    ],
                }
            );
            if (files.Count > 0 && files[0] is { } file)
            {
                ReferenceVideoInputPath = file.Path.LocalPath;
                AppendDebug($"Reference video selected: {file.Path.LocalPath}");
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "WAN VIDEO TEST: failed to select reference video");
        }
    }

    private async Task BrowseVideoAsync()
    {
        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
                return;
            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Select Driving Video",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("Video Files")
                        {
                            Patterns = ["*.mp4", "*.mov", "*.avi", "*.mkv", "*.webm"],
                        },
                    ],
                }
            );
            if (files.Count > 0 && files[0] is { } file)
            {
                VideoInputPath = file.Path.LocalPath;
                AppendDebug($"Driving video selected: {file.Path.LocalPath}");
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "WAN VIDEO TEST: failed to select driving video");
        }
    }

    protected static string GetComfyVideoFileName(string videoPath)
    {
        var info = new FileInfo(videoPath);
        var key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        return $"sm_wanvideotest_{hash}{info.Extension.ToLowerInvariant()}";
    }

    private static string GetComfyReferenceVideoFileName(string videoPath)
    {
        var info = new FileInfo(videoPath);
        var key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        return $"sm_wanvideotest_ref_{hash}{info.Extension.ToLowerInvariant()}";
    }

    /// <summary>Extracts a frame from the reference video and loads it into the reference image card.</summary>
    private async Task ExtractFrameFromReferenceVideoAsync()
    {
        if (string.IsNullOrWhiteSpace(ReferenceVideoInputPath) || !File.Exists(ReferenceVideoInputPath))
        {
            this.notifications.ShowPersistent(
                "No reference video",
                "Please select a reference video first.",
                NotificationType.Warning
            );
            return;
        }

        var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpeg))
        {
            this.notifications.ShowPersistent(
                "ffmpeg not found",
                "ffmpeg is required to extract a frame from the reference video.",
                NotificationType.Error
            );
            return;
        }

        var tempFrame = Path.Combine(Path.GetTempPath(), $"sm_wanvideotest_ref_frame_{Guid.NewGuid():N}.png");

        // Extract a frame at ~1 second into the video (falls back to first frame if shorter)
        var args =
            $"-y -ss 00:00:01 -i \"{ReferenceVideoInputPath}\" -frames:v 1 -update 1 -q:v 2 \"{tempFrame}\"";

        AppendDebug($"Extracting reference video frame at 00:00:01 using ffmpeg...");
        var (code, stderr) = await RunFfmpegAsync(ffmpeg, args, CancellationToken.None);

        if (code != 0 || !File.Exists(tempFrame))
        {
            // Fallback: try extracting the first frame (no -ss)
            AppendDebug($"First-pass frame extraction failed (code={code}), trying first frame...");
            args = $"-y -i \"{ReferenceVideoInputPath}\" -frames:v 1 -update 1 -q:v 2 \"{tempFrame}\"";
            (code, stderr) = await RunFfmpegAsync(ffmpeg, args, CancellationToken.None);
            if (code != 0 || !File.Exists(tempFrame))
            {
                this.notifications.ShowPersistent(
                    "Frame extraction failed",
                    $"Could not extract a frame from the reference video.\n{stderr}",
                    NotificationType.Error
                );
                return;
            }
        }

        AppendDebug($"Reference video frame extracted: {tempFrame}");
        extractedReferenceFramePath = tempFrame;
        ExtractedReferenceFrameImage = new ImageSource(new Uri(tempFrame));

        // Load the frame into the 1st-frame card so its mask editor can be used to paint
        // the face region. Use a file-backed ImageSource (not a bare Uri) so the mask
        // editor can resolve the local bitmap and file path.
        FirstFrameCardViewModel.ImageSource = new ImageSource(tempFrame);
        // A new frame invalidates any mask painted on the previous frame.
        paintedFrameMaskPath = null;
        paintedFrameMaskCacheKey = null;

        this.notifications.Show(
            "Reference frame extracted",
            "Frame extracted. Paint the face to process on the 1st Frame tab (mask editor), or load it as the target face on the Reference Image tab.",
            NotificationType.Success
        );
    }

    protected string ResolveFfmpegTool(string exeName)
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

        // Fall back to ComfyUI's bundled imageio_ffmpeg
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
            try
            {
                var bundled = Directory
                    .GetFiles(binDir, $"{exeName}*".Replace(".exe", ".exe"), SearchOption.TopDirectoryOnly)
                    .FirstOrDefault();
                if (bundled is not null && File.Exists(bundled))
                    return bundled;
            }
            catch { }
        }

        return string.Empty;
    }

    protected static async Task<(int ExitCode, string Stderr)> RunFfmpegAsync(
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

    /// <summary>
    /// Returns the native frame resolution of the driving video (e.g. 2560x1080), which is
    /// the coordinate space used by GetVideoComponents frames and ImageCompositeMasked.
    /// Falls back to the sampler dimensions when the video cannot be probed.
    /// </summary>
    protected (int Width, int Height) GetDrivingVideoFrameSize()
    {
        if (
            cachedDrivingVideoFrameSize is { } cached
            && string.Equals(cachedDrivingVideoFrameSizePath, VideoInputPath, StringComparison.Ordinal)
        )
            return cached;

        var result = (
            Width: Math.Max(64, SamplerCardViewModel.Width),
            Height: Math.Max(64, SamplerCardViewModel.Height)
        );
        var probeSource = "sampler fallback";
        if (!string.IsNullOrWhiteSpace(VideoInputPath) && File.Exists(VideoInputPath))
        {
            // Preferred: ffprobe when it is available on PATH.
            var ffprobe = ResolveFfmpegTool("ffprobe.exe");
            if (!string.IsNullOrEmpty(ffprobe))
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = ffprobe,
                        Arguments =
                            $"-v error -select_streams v:0 -show_entries stream=width,height -of csv=p=0:s=x \"{VideoInputPath}\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    };
                    using var process = Process.Start(psi);
                    if (process is not null)
                    {
                        var stdout = process.StandardOutput.ReadToEnd();
                        process.WaitForExit();
                        var parts = stdout.Trim().Split('x', ',');
                        if (
                            parts.Length == 2
                            && int.TryParse(parts[0].Trim(), out var w)
                            && int.TryParse(parts[1].Trim(), out var h)
                            && w > 0
                            && h > 0
                        )
                        {
                            result = (w, h);
                            probeSource = "ffprobe";
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "WAN VIDEO TEST: ffprobe failed");
                }
            }

            // imageio_ffmpeg normally ships ffmpeg.exe without ffprobe.exe. ffmpeg still
            // prints the native video stream resolution on stderr when probing with -i.
            if (probeSource == "sampler fallback")
            {
                var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
                if (!string.IsNullOrEmpty(ffmpeg))
                {
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = ffmpeg,
                            Arguments = $"-hide_banner -i \"{VideoInputPath}\"",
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
                            var match = Regex.Match(
                                stderr,
                                @"Video:.*?\b(\d{2,5})[xX](\d{2,5})\b",
                                RegexOptions.IgnoreCase
                            );
                            if (
                                match.Success
                                && int.TryParse(match.Groups[1].Value, out var w)
                                && int.TryParse(match.Groups[2].Value, out var h)
                                && w > 0
                                && h > 0
                            )
                            {
                                result = (w, h);
                                probeSource = "ffmpeg";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "WAN VIDEO TEST: ffmpeg probe failed, using sampler dimensions");
                    }
                }
            }
        }
        cachedDrivingVideoFrameSize = result;
        cachedDrivingVideoFrameSizePath = VideoInputPath;
        AppendDebug(
            $"  [BuildPrompt] Driving video native frame size: {result.Width}x{result.Height} (source: {probeSource})"
        );
        return result;
    }

    /// <summary>
    /// Renders the mask painted on a SelectImageCard, computes the normalized bounding box of
    /// the painted (white) pixels and caches a full-size binary mask file. Returns null when
    /// nothing has been painted.
    /// </summary>
    private (string MaskPath, double X, double Y, double Width, double Height)? TryGetPaintedMask(
        SelectImageCardViewModel card,
        string label,
        ref string? cachedPath,
        ref string? cachedKey
    )
    {
        var editor = card.MaskEditorViewModel;
        var canvas = editor?.PaintCanvasViewModel;

        if (editor is null || canvas is null || !canvas.HasDrawnContent)
            return null;

        // Recover the bitmap size from whatever the view/editor has available.
        var size = card.CurrentBitmapSize;
        if (size.IsEmpty && canvas.BackgroundImage is { } background)
            size = new System.Drawing.Size(background.Width, background.Height);
        if (
            size.IsEmpty
            && card.ImageSource?.LocalFile is { Exists: true } local
            && !string.IsNullOrEmpty(local.FullPath)
        )
        {
            using var probe = SKBitmap.Decode(local.FullPath);
            if (probe is not null)
                size = new System.Drawing.Size(probe.Width, probe.Height);
        }
        if (size.IsEmpty)
            return null;

        canvas.CanvasSize = size;

        string stateKey;
        try
        {
            stateKey = canvas.SaveStateToJsonObject().ToJsonString();
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "WAN VIDEO TEST: could not serialize painted-mask state for cache key");
            stateKey = $"{canvas.Paths.Count}|{canvas.TemporaryPaths.Count}";
        }

        var targetW = size.Width;
        var targetH = size.Height;
        // Including the image path prevents a newly selected image from reusing an old render.
        var imageKey = card.ImageSource?.LocalFile?.FullPath ?? string.Empty;
        var cacheKey = $"{imageKey}|{stateKey}|{size.Width}x{size.Height}";

        using var skImage = canvas.RenderToBinaryMaskImage(out var replacePixels);
        if (skImage is null || replacePixels <= 0)
            return null;

        using var maskBitmap = SKBitmap.FromImage(skImage);

        var minX = maskBitmap.Width;
        var minY = maskBitmap.Height;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < maskBitmap.Height; y++)
        {
            for (var x = 0; x < maskBitmap.Width; x++)
            {
                if (maskBitmap.GetPixel(x, y).Red < 128)
                    continue;
                if (x < minX)
                    minX = x;
                if (y < minY)
                    minY = y;
                if (x > maxX)
                    maxX = x;
                if (y > maxY)
                    maxY = y;
            }
        }
        if (maxX < minX || maxY < minY)
            return null;

        var x0 = (double)minX / maskBitmap.Width;
        var y0 = (double)minY / maskBitmap.Height;
        var w0 = (double)(maxX - minX + 1) / maskBitmap.Width;
        var h0 = (double)(maxY - minY + 1) / maskBitmap.Height;

        var maskPath = cachedPath;
        if (maskPath is null || cachedKey != cacheKey || !File.Exists(maskPath))
        {
            var hash = Convert
                .ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(cacheKey)))[..12]
                .ToLowerInvariant();
            maskPath = Path.Combine(Path.GetTempPath(), $"sm_wanvideotest_painted_mask_{hash}.png");
            using var scaled = maskBitmap.Resize(new SKImageInfo(targetW, targetH), SKFilterQuality.High);
            using var image = SKImage.FromBitmap(scaled);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var fs = File.Create(maskPath);
            data.SaveTo(fs);
            cachedPath = maskPath;
            cachedKey = cacheKey;
        }

        AppendDebug(
            $"  [BuildPrompt] Painted {label} mask: bbox=({minX},{minY})-({maxX},{maxY}) "
                + $"normalized=({x0:0.000},{y0:0.000},{w0:0.000},{h0:0.000}), replacePixels={replacePixels}, "
                + $"canvasBitmap={maskBitmap.Width}x{maskBitmap.Height}, target={targetW}x{targetH}"
        );
        return (maskPath, x0, y0, w0, h0);
    }

    private (string MaskPath, double X, double Y, double Width, double Height)? TryGetPaintedFrameMask() =>
        TryGetPaintedMask(
            FirstFrameCardViewModel,
            "1st-frame",
            ref paintedFrameMaskPath,
            ref paintedFrameMaskCacheKey
        );

    private (
        string MaskPath,
        double X,
        double Y,
        double Width,
        double Height
    )? TryGetPaintedReferenceMask() =>
        TryGetPaintedMask(
            ReferenceImageCardViewModel,
            "reference image",
            ref paintedReferenceMaskPath,
            ref paintedReferenceMaskCacheKey
        );

    /// <summary>Adds a small margin around a normalized region and clamps it to 0..1.</summary>
    private static (double X, double Y, double Width, double Height) PadNormalizedRegion(
        double x,
        double y,
        double width,
        double height,
        double pad = 0.10
    )
    {
        var left = Math.Clamp(x - width * pad, 0, 1);
        var top = Math.Clamp(y - height * pad, 0, 1);
        var right = Math.Clamp(x + width * (1 + pad), 0, 1);
        var bottom = Math.Clamp(y + height * (1 + pad), 0, 1);
        return (left, top, Math.Max(0.01, right - left), Math.Max(0.01, bottom - top));
    }

    /// <summary>
    /// Builds a binary mask at the crop's exact pixel size by extracting the CROP REGION from
    /// the full-frame painted mask and scaling it to the crop. The painted shape (not the
    /// bounding-box rectangle) is preserved, so only the painted face is composited and the
    /// surrounding pixels stay untouched. ImageCompositeMasked resizes the mask to the source
    /// (crop) size, so the mask must describe the crop, not the whole frame.
    /// </summary>
    private string BuildCropMaskFromPainted(
        string nativeMaskPath,
        double nx,
        double ny,
        double nw,
        double nh,
        int cropWidth,
        int cropHeight
    )
    {
        var key =
            $"painted|{nativeMaskPath}|{nx:0.####},{ny:0.####},{nw:0.####},{nh:0.####}|{cropWidth}x{cropHeight}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        var path = Path.Combine(Path.GetTempPath(), $"sm_wanvideotest_cropmask_{hash}.png");
        if (File.Exists(path))
            return path;

        using var source = SKBitmap.Decode(nativeMaskPath);
        var targetInfo = new SKImageInfo(cropWidth, cropHeight, SKColorType.Rgb888x, SKAlphaType.Opaque);
        using var target = new SKBitmap(targetInfo);
        using var canvas = new SKCanvas(target);
        canvas.Clear(SKColors.Black);

        if (source is not null)
        {
            var bx = (int)Math.Floor(nx * source.Width);
            var by = (int)Math.Floor(ny * source.Height);
            var bw = Math.Max(1, (int)Math.Ceiling(nw * source.Width));
            var bh = Math.Max(1, (int)Math.Ceiling(nh * source.Height));
            bx = Math.Clamp(bx, 0, source.Width - 1);
            by = Math.Clamp(by, 0, source.Height - 1);
            bw = Math.Clamp(bw, 1, source.Width - bx);
            bh = Math.Clamp(bh, 1, source.Height - by);

            using var subset = new SKBitmap(bw, bh);
            if (source.ExtractSubset(subset, new SKRectI(bx, by, bx + bw, by + bh)))
            {
                using var scaled = subset.Resize(targetInfo, SKFilterQuality.High);
                canvas.DrawBitmap(scaled, 0, 0);
            }
        }

        using var image = SKImage.FromBitmap(target);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
        AppendDebug($"  [BuildPrompt] Crop mask created: {cropWidth}x{cropHeight} at {path}");
        return path;
    }

    /// <summary>
    /// Fallback mask for the numeric rectangle region, generated at the crop's exact size.
    /// </summary>
    private string GetOrCreateCropMask(int cropWidth, int cropHeight)
    {
        var feather = Math.Clamp(MaskFeather, 0, Math.Min(64, Math.Min(cropWidth, cropHeight) / 4));
        var key = $"rect|{cropWidth}x{cropHeight}|{feather}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        var path = Path.Combine(Path.GetTempPath(), $"sm_wanvideotest_cropmask_{hash}.png");
        if (File.Exists(path))
            return path;

        using var bitmap = new SKBitmap(cropWidth, cropHeight, SKColorType.Rgb888x, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);

        // The crop already equals the region, so the mask is white with a soft outer border.
        for (var i = feather; i >= 1; i--)
        {
            var value = (byte)(255d * (feather - i + 1) / (feather + 1d));
            using var band = new SKPaint
            {
                Color = new SKColor(value, value, value, 255),
                Style = SKPaintStyle.Fill,
            };
            canvas.DrawRect(new SKRect(i, i, cropWidth - i, cropHeight - i), band);
        }
        using var core = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        canvas.DrawRect(new SKRect(0, 0, cropWidth, cropHeight), core);

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
        AppendDebug($"  [BuildPrompt] Rect crop mask created: {cropWidth}x{cropHeight} feather={feather}");
        return path;
    }

    /// <summary>
    /// Full-frame character mask at sampler resolution. Uses the painted 1st-frame mask when
    /// available, otherwise the numeric Mask X/Y/W/H rectangle.
    /// </summary>
    private string GetOrCreateFullFrameMask(
        string? sourceMaskPath,
        double maskX,
        double maskY,
        double maskWidth,
        double maskHeight,
        int width,
        int height
    )
    {
        var key =
            $"full|{sourceMaskPath ?? "rect"}|{width}x{height}|"
            + $"{maskX:0.###},{maskY:0.###},{maskWidth:0.###},{maskHeight:0.###}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        var path = Path.Combine(Path.GetTempPath(), $"sm_wanvideotest_fullmask_{hash}.png");
        if (File.Exists(path))
            return path;

        using var bitmap = new SKBitmap(width, height, SKColorType.Rgb888x, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);

        if (!string.IsNullOrEmpty(sourceMaskPath) && File.Exists(sourceMaskPath))
        {
            using var source = SKBitmap.Decode(sourceMaskPath);
            if (source is not null)
            {
                using var scaled = source.Resize(new SKImageInfo(width, height), SKFilterQuality.High);
                canvas.DrawBitmap(scaled, 0, 0);
            }
        }
        else
        {
            using var paint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
            canvas.DrawRect(
                new SKRect(
                    (float)Math.Clamp(maskX, 0, 0.99) * width,
                    (float)Math.Clamp(maskY, 0, 0.99) * height,
                    (float)Math.Clamp(maskX + maskWidth, 0.01, 1) * width,
                    (float)Math.Clamp(maskY + maskHeight, 0.01, 1) * height
                ),
                paint
            );
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
        AppendDebug($"  [BuildPrompt] Full-frame mask created: {width}x{height} at {path}");
        return path;
    }

    private string GetOrCreateCharacterMask()
    {
        var width = Math.Clamp(SamplerCardViewModel.Width, 64, 2048);
        var height = Math.Clamp(SamplerCardViewModel.Height, 64, 2048);
        var feather = Math.Clamp(MaskFeather, 0, 128);
        var key =
            $"{width}x{height}|{MaskX:0.###},{MaskY:0.###},{MaskWidth:0.###},{MaskHeight:0.###}|{feather}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        var path = Path.Combine(Path.GetTempPath(), $"sm_wanvideotest_mask_{hash}.png");
        if (File.Exists(path))
            return path;

        using var bitmap = new SKBitmap(width, height, SKColorType.Rgb888x, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);

        var left = (float)Math.Clamp(MaskX, 0, 0.99) * width;
        var top = (float)Math.Clamp(MaskY, 0, 0.99) * height;
        var right = (float)Math.Clamp(MaskX + MaskWidth, 0.01f, 1) * width;
        var bottom = (float)Math.Clamp(MaskY + MaskHeight, 0.01f, 1) * height;

        // Opaque grayscale feather bands (LoadImageMask reads red channel, ignores alpha).
        for (var i = feather; i >= 1; i--)
        {
            var value = (byte)(255d * (feather - i + 1) / (feather + 1d));
            using var band = new SKPaint
            {
                Color = new SKColor(value, value, value, 255),
                Style = SKPaintStyle.Fill,
            };
            canvas.DrawRect(new SKRect(left - i, top - i, right + i, bottom + i), band);
        }
        using var core = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        canvas.DrawRect(new SKRect(left, top, right, bottom), core);

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        data.SaveTo(stream);
        AppendDebug(
            $"Character mask created: {path} region=({left:0},{top:0})-({right:0},{bottom:0}), feather={feather}"
        );
        return path;
    }

    protected override async Task GenerateImageImpl(
        GenerateOverrides overrides,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(VideoInputPath) || !File.Exists(VideoInputPath))
        {
            await DialogHelper
                .CreateMarkdownDialog("Select a driving video first.", "No Driving Video")
                .ShowAsync();
            return;
        }
        if (ReferenceImageCardViewModel.ImageSource is null)
        {
            await DialogHelper
                .CreateMarkdownDialog("Select a reference image (the new face) first.", "No Reference Image")
                .ShowAsync();
            return;
        }

        DebugLog = "";
        videoUploadedForRun = false;
        currentChunkOffset = 0;
        currentChunkLength = 0;
        sam2MaskCachePath = null;
        chunkTimesSeconds.Clear();
        subflowStatus = "Starting WAN VIDEO TEST flow...";
        AppendDebug("=== WAN VIDEO TEST flow started ===");

        await GenerateSingleImageImpl(overrides, cancellationToken);

        AppendDebug("=== WAN VIDEO TEST flow completed ===");
        subflowStatus = "Done";
    }

    /// <summary>
    /// Auto-scales the reference image to match the driving video frame dimensions.
    /// This ensures painted masks align correctly with video coordinates.
    /// </summary>
    private void AutoScaleReferenceImageToVideo()
    {
        if (string.IsNullOrWhiteSpace(VideoInputPath) || !File.Exists(VideoInputPath))
            return;

        var (nativeW, nativeH) = GetDrivingVideoFrameSize();
        if (ReferenceImageCardViewModel.ImageSource is not { } refImage)
            return;

        var currentSize = ReferenceImageCardViewModel.CurrentBitmapSize;
        var currentW = currentSize.Width;
        var currentH = currentSize.Height;
        if (currentW == nativeW && currentH == nativeH)
            return; // Already at video dimensions

        AppendDebug($"  [AutoScale] Reference image {currentW}x{currentH} -> video {nativeW}x{nativeH}");
        ReferenceImageCardViewModel.ScaleToFit(nativeW, nativeH);
    }

    /// <summary>
    /// Builds a minimal prompt that only runs SAM2 tracking and saves the resulting masks.
    /// Running this as its own ComfyUI prompt lets the model be released before Wan generation,
    /// so SAM2 can safely use the GPU without competing for VRAM with the Wan model.
    /// </summary>
    private void BuildSam2TrackingPrompt(BuildPromptEventArgs args)
    {
        // Auto-scale reference image to video dimensions BEFORE anything else
        AutoScaleReferenceImageToVideo();

        if (string.IsNullOrWhiteSpace(VideoInputPath) || !File.Exists(VideoInputPath))
            throw new ValidationException("Driving video is required for SAM2 tracking");

        var builder = args.Builder;
        builder.Connections.Seed = args.SeedOverride switch
        {
            { } seed => Convert.ToUInt64(seed),
            _ => Convert.ToUInt64(SeedCardViewModel.Seed),
        };

        var sanitizedVideoName = GetComfyVideoFileName(VideoInputPath);
        if (!args.FilesToTransfer.Any(x => x.SourcePath == VideoInputPath))
            args.FilesToTransfer.Add((VideoInputPath, $"input/{sanitizedVideoName}"));

        var loadVideo = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadVideo
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.LoadVideo)),
                Video = sanitizedVideoName,
            }
        );
        var videoComponents = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.GetVideoComponents
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.GetVideoComponents)),
                Video = loadVideo.Output,
            }
        );

        var (nativeW, nativeH) = GetDrivingVideoFrameSize();
        var paintedMask = UsePaintedFrameMask ? TryGetPaintedFrameMask() : null;
        var regionX = paintedMask?.X ?? MaskX;
        var regionY = paintedMask?.Y ?? MaskY;
        var regionW = paintedMask?.Width ?? MaskWidth;
        var regionH = paintedMask?.Height ?? MaskHeight;

        var device = string.IsNullOrWhiteSpace(Sam2Device) ? "cuda" : Sam2Device;
        var precision = string.IsNullOrWhiteSpace(Sam2Precision) ? "fp16" : Sam2Precision;
        if (device == "cpu" && precision != "fp32")
        {
            AppendDebug("  [SAM2] CPU does not support fp16/bf16; forcing fp32");
            precision = "fp32";
        }

        var sam2MaxSide = Math.Clamp(Sam2TrackingMaxSide, 192, 640);
        var sam2Scale = Math.Min(1d, sam2MaxSide / (double)Math.Max(nativeW, nativeH));
        var sam2W = Math.Clamp(RoundUpTo16((int)Math.Floor(nativeW * sam2Scale)), 64, sam2MaxSide);
        var sam2H = Math.Clamp(RoundUpTo16((int)Math.Floor(nativeH * sam2Scale)), 64, sam2MaxSide);

        var sam2Frames = ComfyNodeBuilder.ImageScale(
            builder.Nodes.GetUniqueName("TestSam2Downscale"),
            videoComponents.Output,
            "bilinear",
            sam2H,
            sam2W,
            false
        );
        builder.Nodes.Add(sam2Frames.Name, sam2Frames);

        var centerX = (regionX + regionW / 2d) * sam2W;
        var centerY = (regionY + regionH / 2d) * sam2H;
        var sam2Model = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.DownloadAndLoadSam2Model
            {
                Name = builder.Nodes.GetUniqueName("TestSam2Loader"),
                Model = "sam2.1_hiera_small.safetensors",
                Segmentor = "video",
                Device = device,
                Precision = precision,
            }
        );
        var sam2Points = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.Sam2VideoSegmentationAddPoints
            {
                Name = builder.Nodes.GetUniqueName("TestSam2AddPoints"),
                Sam2Model = sam2Model.Output,
                CoordinatesPositive = $"[{{\"x\":{centerX:0.0},\"y\":{centerY:0.0}}}]",
                FrameIndex = 0,
                ObjectIndex = 0,
                Image = sam2Frames.Output,
            }
        );
        var sam2Propagate = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.Sam2VideoSegmentation
            {
                Name = builder.Nodes.GetUniqueName("TestSam2Propagate"),
                Sam2Model = sam2Model.Output,
                InferenceState = sam2Points.Output2,
                KeepModelLoaded = false,
            }
        );

        var cacheSave = new NamedComfyNode(builder.Nodes.GetUniqueName("TestSam2MaskCacheSave"))
        {
            ClassType = "WANMaskCacheSave",
            Inputs = new Dictionary<string, object?>
            {
                ["masks"] = sam2Propagate.Output.Data,
                ["path"] = sam2MaskCachePath,
            },
        };
        builder.Nodes.Add(cacheSave.Name, cacheSave);
        builder.Connections.OutputNodes.Add(cacheSave);

        AppendDebug(
            $"  [SAM2] Standalone tracking prompt: {device}/{precision}, "
                + $"tracking {sam2W}x{sam2H} (native {nativeW}x{nativeH}), "
                + $"prompt point ({centerX:0},{centerY:0}), cache={sam2MaskCachePath}"
        );
    }

    private List<(int Offset, int Length)> BuildChunkPasses(int requestedLength, bool useChunked)
    {
        var passes = new List<(int Offset, int Length)>();
        if (useChunked)
        {
            var chunkSize = Math.Clamp(ChunkFrames, 4, Math.Max(4, requestedLength));
            for (var offset = 0; offset < requestedLength; offset += chunkSize)
                passes.Add((offset, Math.Min(chunkSize, requestedLength - offset)));
        }
        else
        {
            // Without chunking, tracked-region mode is capped to a safe VRAM length.
            var passLength = UseTrackedRegion ? Math.Min(requestedLength, 25) : requestedLength;
            passes.Add((0, passLength));
        }
        return passes;
    }

    private (int Offset, int Length) ResolveCurrentPass(int requestedLength, bool trackedRegionMode)
    {
        var offset = Math.Clamp(currentChunkOffset, 0, Math.Max(0, requestedLength - 1));
        var available = requestedLength - offset;
        var length =
            currentChunkLength > 0 ? Math.Clamp(currentChunkLength, 1, available)
            : trackedRegionMode ? Math.Min(available, 25)
            : available;
        return (offset, length);
    }

    private async Task GenerateSingleImageImpl(
        GenerateOverrides overrides,
        CancellationToken cancellationToken
    )
    {
        if (!await CheckClientConnectedWithPrompt() || ClientManager.Client is not { } client)
            return;
        if (!await ModelCardViewModel.ValidateModel())
            return;

        var seedCard = SeedCardViewModel;
        if (overrides is not { UseCurrentSeed: true } && seedCard.IsRandomizeEnabled)
            seedCard.GenerateNewSeed();
        var seed = seedCard.Seed;

        OutputProgress.ClearProgress();
        OutputProgress.Maximum = 100;
        OutputProgress.Value = 0;
        OutputProgress.Text = "Initializing flow...";

        var totalSw = System.Diagnostics.Stopwatch.StartNew();
        var requestedLength = Math.Max(1, SamplerCardViewModel.Length);
        var useStandaloneTracking = UseTrackedRegion;
        var useChunked = UseTrackedRegion && EnableChunkedProcessing;
        var passes = BuildChunkPasses(requestedLength, useChunked);

        if (useStandaloneTracking)
        {
            sam2MaskCachePath = Path.Combine(
                Path.GetTempPath(),
                $"sm_wanvideotest_sam2_{Guid.NewGuid():N}.pt"
            );
            AppendDebug($"SAM2 mask cache will be written once to {sam2MaskCachePath}");
        }

        AppendDebug(
            useChunked
                ? $"CHUNKED MODE: {passes.Count} separate ComfyUI prompts, "
                    + $"up to {Math.Clamp(ChunkFrames, 4, Math.Max(4, requestedLength))} frames per prompt"
                : $"SINGLE PROMPT MODE: {passes[0].Length} frame(s)"
        );

        var sanitizedVideoName = GetComfyVideoFileName(VideoInputPath ?? string.Empty);
        AppendDebug($"Step 1/9: Driving video input: {sanitizedVideoName}");
        AppendDebug("Step 2/9: Loading reference image (target face)");
        AppendDebug("Step 3/9: Setting up model card (UNET, CLIP, VAE, CLIP Vision)");

        OutputProgress.Maximum = passes.Count + 2;
        var chunkFiles = new List<string>();
        var comfyOutputDir = client.OutputImagesDir?.FullPath;
        var passLabel = useChunked ? "chunk" : "pass";

        if (useStandaloneTracking)
        {
            // Run SAM2 once as its own prompt. ComfyUI releases the model between prompts,
            // so the GPU is free for the Wan generation chunks that follow.
            cancellationToken.ThrowIfCancellationRequested();
            AppendDebug("Step 4/9: Running SAM2 tracking prompt separately from generation");
            OutputProgress.Value = 1;
            OutputProgress.Text = "SAM2 tracking (one-time)...";

            var trackingBuild = new BuildPromptEventArgs { Overrides = overrides, SeedOverride = seed };
            BuildSam2TrackingPrompt(trackingBuild);

            var trackingArgs = new ImageGenerationEventArgs
            {
                Client = client,
                Nodes = trackingBuild.Builder.ToNodeDictionary(),
                OutputNodeNames = trackingBuild.Builder.Connections.OutputNodeNames.ToArray(),
                Parameters = SaveStateToParameters(new GenerationParameters()),
                Project = InferenceProjectDocument.FromLoadable(this),
                FilesToTransfer = trackingBuild.FilesToTransfer,
                BatchIndex = 0,
                ClearOutputImages = false,
            };

            await RunGeneration(trackingArgs, cancellationToken);
            if (!File.Exists(sam2MaskCachePath))
                throw new ValidationException("SAM2 tracking prompt did not produce the mask cache.");

            // The video file is already in ComfyUI input from the tracking prompt.
            videoUploadedForRun = true;
            AppendDebug("SAM2 tracking prompt completed; mask cache is ready");
            OutputProgress.Value = 2;
        }

        for (var chunkIndex = 0; chunkIndex < passes.Count; chunkIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (offset, passLength) = passes[chunkIndex];
            currentChunkOffset = offset;
            currentChunkLength = passLength;

            var progressBase = useStandaloneTracking ? 2 : 1;
            OutputProgress.Value = chunkIndex + progressBase;
            OutputProgress.Text =
                $"{char.ToUpperInvariant(passLabel[0])}{passLabel[1..]} {chunkIndex + 1}/{passes.Count} - frames {offset}..{offset + passLength - 1}";

            AppendDebug(
                $"Step 4/9: Building ComfyUI graph for {passLabel} {chunkIndex + 1}/{passes.Count} "
                    + $"(offset={offset}, length={passLength})"
            );

            // Same seed for every chunk: with only 10 sampling steps a per-chunk seed
            // offset produced visibly different faces/expressions from chunk to chunk.
            // VideoFrameOffset already gives each chunk its own temporal position, so
            // keeping one noise seed is what keeps identity consistent across the clip.
            var chunkSeed = seed;
            var buildArgs = new BuildPromptEventArgs { Overrides = overrides, SeedOverride = chunkSeed };

            BuildPrompt(buildArgs);

            var project = InferenceProjectDocument.FromLoadable(this);
            if (project.State?["Seed"]?["Seed"] is not null)
                project = project.WithState(x => x["Seed"]["Seed"] = chunkSeed);

            AppendDebug($"Step 5/9: Queuing {passLabel} {chunkIndex + 1}/{passes.Count} to ComfyUI");

            var generationArgs = new ImageGenerationEventArgs
            {
                Client = client,
                Nodes = buildArgs.Builder.ToNodeDictionary(),
                OutputNodeNames = buildArgs.Builder.Connections.OutputNodeNames.ToArray(),
                Parameters = SaveStateToParameters(new GenerationParameters()) with
                {
                    Seed = Convert.ToUInt64(chunkSeed),
                },
                Project = project,
                FilesToTransfer = buildArgs.FilesToTransfer,
                BatchIndex = 0,
                ClearOutputImages = chunkIndex == 0,
            };

            AppendDebug($"Step 6/9: Running {passLabel} {chunkIndex + 1}/{passes.Count}");
            var before = SnapshotComfyOutputVideos(comfyOutputDir);
            var started = DateTime.UtcNow.AddSeconds(-2);
            var chunkSw = System.Diagnostics.Stopwatch.StartNew();

            await RunGeneration(generationArgs, cancellationToken);

            var produced = await DiscoverChunkVideoAsync(comfyOutputDir, before, started, cancellationToken);
            chunkSw.Stop();
            chunkTimesSeconds.Add(chunkSw.Elapsed.TotalSeconds);

            if (!string.IsNullOrEmpty(produced))
            {
                chunkFiles.Add(produced);
                AppendDebug(
                    $"Step 7/9: {char.ToUpperInvariant(passLabel[0])}{passLabel[1..]} {chunkIndex + 1}/{passes.Count} video: {produced} "
                        + $"({chunkSw.Elapsed.TotalSeconds:F1}s)"
                );
            }
            else
            {
                AppendDebug(
                    $"Step 7/9: {char.ToUpperInvariant(passLabel[0])}{passLabel[1..]} {chunkIndex + 1}/{passes.Count} produced no MP4 - stopping before join."
                );
                break;
            }

            OutputProgress.Value = chunkIndex + progressBase + 1;
        }

        string? result;
        if (useChunked && passes.Count > 1)
        {
            if (chunkFiles.Count == passes.Count)
            {
                AppendDebug($"Step 8/9: Joining {chunkFiles.Count} chunk videos into the final MP4");
                result = await JoinChunkVideosAsync(chunkFiles, comfyOutputDir, cancellationToken);
            }
            else
            {
                AppendDebug($"Step 8/9: Join skipped - found {chunkFiles.Count}/{passes.Count} chunk videos");
                result = chunkFiles.LastOrDefault();
            }
        }
        else
        {
            result = chunkFiles.FirstOrDefault();
        }

        totalSw.Stop();
        var elapsedSec = totalSw.Elapsed.TotalSeconds;
        var avgSecPerChunk = chunkTimesSeconds.Count > 0 ? chunkTimesSeconds.Average() : elapsedSec;
        AppendDebug(
            $"  [Timing] Total: {elapsedSec:F1}s, {(useChunked ? "chunks" : "passes")} completed: {chunkTimesSeconds.Count}/{passes.Count}, "
                + $"average {avgSecPerChunk:F1}s per chunk."
        );

        if (!string.IsNullOrEmpty(sam2MaskCachePath))
        {
            try
            {
                File.Delete(sam2MaskCachePath);
            }
            catch { }
            sam2MaskCachePath = null;
        }

        OutputProgress.Value = OutputProgress.Maximum;
        if (!string.IsNullOrEmpty(result))
        {
            AppendDebug($"Step 9/9: Output video ready: {result}");
            OutputProgress.Text = $"Done - output video ready. ({elapsedSec:F1}s)";
        }
        else
        {
            AppendDebug("Step 9/9: No output video produced - check ComfyUI errors.");
            OutputProgress.Text = $"Generation finished (no output detected). ({elapsedSec:F1}s)";
        }
    }

    protected static Dictionary<string, (long Ticks, long Length)> SnapshotComfyOutputVideos(
        string? outputDir
    )
    {
        var snapshot = new Dictionary<string, (long Ticks, long Length)>(StringComparer.OrdinalIgnoreCase);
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
        catch { }
        return snapshot;
    }

    protected static async Task<string?> DiscoverChunkVideoAsync(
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
                    return file;
                }
            }
            catch { }
            await Task.Delay(250, cancellationToken);
        }
        return null;
    }

    private async Task<string?> JoinChunkVideosAsync(
        IReadOnlyList<string> chunkFiles,
        string? outputDir,
        CancellationToken cancellationToken
    )
    {
        if (chunkFiles.Count == 0)
            return null;
        if (chunkFiles.Count == 1)
            return chunkFiles[0];

        var directory = string.IsNullOrEmpty(outputDir)
            ? settingsManager.ImagesInferenceDirectory.FullPath
            : outputDir;
        Directory.CreateDirectory(directory);

        var runId = Guid.NewGuid().ToString("N")[..8];
        var finalPath = Path.Combine(directory, $"wan_videotest_joined_{runId}.mp4");
        var concatList = Path.Combine(Path.GetTempPath(), $"sm_wan_videotest_chunks_{runId}.txt");

        try
        {
            await File.WriteAllLinesAsync(
                concatList,
                chunkFiles.Select(f => $"file '{f.Replace("\\", "/").Replace("'", "'\\''")}'"),
                cancellationToken
            );

            var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
            if (string.IsNullOrEmpty(ffmpeg))
                throw new InvalidOperationException("ffmpeg.exe was not found");

            var arguments =
                $"-hide_banner -loglevel error -y -f concat -safe 0 "
                + $"-i \"{concatList.Replace("\\", "/")}\" -c copy -an \"{finalPath.Replace("\\", "/")}\"";
            var (exitCode, stderr) = await RunFfmpegAsync(ffmpeg, arguments, cancellationToken);
            if (exitCode != 0)
                throw new InvalidOperationException($"ffmpeg exited with {exitCode}: {stderr}");

            var filePath = new FilePath(finalPath);
            ImageGalleryCardViewModel.ImageSources.Add(
                new ImageSource(filePath) { Label = "WAN Video Test joined" }
            );
            EventManager.Instance.OnImageFileAdded(filePath);
            notifications.Show(
                "WAN Video Test chunks joined",
                $"{chunkFiles.Count} separate ComfyUI prompts -> one MP4.",
                NotificationType.Success
            );
            AppendDebug($"Joined {chunkFiles.Count} chunk videos: {finalPath}");
            return finalPath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "WAN Video Test: ffmpeg chunk join failed");
            notifications.Show("Chunk join failed", ex.Message, NotificationType.Warning);
            AppendDebug($"Chunk join failed: {ex.Message}");
            return null;
        }
        finally
        {
            try
            {
                File.Delete(concatList);
            }
            catch { }
        }
    }

    protected override void BuildPrompt(BuildPromptEventArgs args)
    {
        // Do NOT call base.BuildPrompt: it adds a "Sampler" node and an empty latent,
        // which collides with the explicit KSampler below.
        var applyArgs = args.ToModuleApplyStepEventArgs();
        var builder = args.Builder;

        builder.Connections.Seed = args.SeedOverride switch
        {
            { } seed => Convert.ToUInt64(seed),
            _ => Convert.ToUInt64(SeedCardViewModel.Seed),
        };

        AppendDebug("  [BuildPrompt] Applying model card step (UNET/CLIP/VAE/CLIPVision)");
        ModelCardViewModel.ApplyStep(applyArgs);
        BatchSizeCardViewModel.ApplyStep(applyArgs);
        PromptCardViewModel.ApplyStep(applyArgs);

        var positive = builder.Connections.GetRefinerOrBaseConditioning().Positive;
        var negative = builder.Connections.GetRefinerOrBaseConditioning().Negative;
        var vae = builder.Connections.GetDefaultVAE();

        if (ReferenceImageCardViewModel.ImageSource is not { } refImage)
            throw new ValidationException("Reference image (new face) is required for WAN VIDEO TEST");

        // Transfer the reference image to ComfyUI input folder before building the prompt
        // GetHashGuidFileNameCached("Inference") returns "Inference\<hash>.png",
        // so the destination must be "input/Inference/<hash>.png" to match.
        var refImageLocalPath = refImage.LocalFile?.FullPath ?? extractedReferenceFramePath;
        if (string.IsNullOrEmpty(refImageLocalPath) || !File.Exists(refImageLocalPath))
        {
            throw new ValidationException(
                "Reference image file is not available. Please re-select the reference image or re-extract the frame from the reference video before generating."
            );
        }

        // Resolve painted masks once, up front: the reference-image crop uses them too.
        var paintedMask = UsePaintedFrameMask ? TryGetPaintedFrameMask() : null;
        var paintedReferenceMask = TryGetPaintedReferenceMask();

        var refComfyPath = refImage.GetHashGuidFileNameCached("Inference");
        var refDestinationPath = $"input/{refComfyPath}";
        if (!args.FilesToTransfer.Any(x => x.SourcePath == refImageLocalPath))
        {
            args.FilesToTransfer.Add((refImageLocalPath, refDestinationPath));
            AppendDebug($"  [BuildPrompt] Queued reference image for transfer: {refComfyPath}");
        }

        AppendDebug("  [BuildPrompt] Loading reference image node");
        var refImageLoad = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadImage
            {
                Name = builder.Nodes.GetUniqueName("TestReferenceImage"),
                Image = refImage.GetHashGuidFileNameCached("Inference"),
            }
        );

        var refForIdentity = refImageLoad.Output1;
        // Only apply the manual reference crop when Manual mode is active. In Auto mode the
        // full reference image is used, even if a stale preset is still in the saved state.
        if (IsManualCropMode && ReferenceCropPreset != 0 && CropWidth > 0.05 && CropHeight > 0.05)
        {
            var path = refImage.LocalFile?.FullPath ?? extractedReferenceFramePath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    using var bitmap = SKBitmap.Decode(path);
                    if (bitmap is not null)
                    {
                        var x = (int)Math.Clamp(Math.Round(CropX * bitmap.Width), 0, bitmap.Width - 2);
                        var y = (int)Math.Clamp(Math.Round(CropY * bitmap.Height), 0, bitmap.Height - 2);
                        var w = (int)Math.Clamp(Math.Round(CropWidth * bitmap.Width), 1, bitmap.Width - x);
                        var h = (int)Math.Clamp(Math.Round(CropHeight * bitmap.Height), 1, bitmap.Height - y);
                        var crop = new NamedComfyNode(builder.Nodes.GetUniqueName("TestReferenceCrop"))
                        {
                            ClassType = "ImageCrop",
                            Inputs = new Dictionary<string, object?>
                            {
                                ["image"] = refImageLoad.Output1.Data,
                                ["x"] = x,
                                ["y"] = y,
                                ["width"] = w,
                                ["height"] = h,
                            },
                        };
                        builder.Nodes.Add(crop.Name, crop);
                        refForIdentity = new ImageNodeConnection { Data = new object[] { crop.Name, 0 } };
                        AppendDebug($"  [BuildPrompt] Reference crop applied: x={x}, y={y}, w={w}, h={h}");
                    }
                }
                catch (Exception ex)
                {
                    AppendDebug($"  [BuildPrompt] Reference crop failed, using full image: {ex.Message}");
                }
            }
        }
        else if (!UseFullFrameTracking)
        {
            // Auto crop mode still needs a face-sized reference: WanAnimateToVideo upscales the whole
            // reference image to the crop size and uses it as its first latent. Only a mask painted
            // on the Reference Image tab can describe the face position IN THAT IMAGE. The 1st-frame
            // mask belongs to a different photo and produced a thin wrong crop (e.g. 38x163), so it
            // must never be reused here. Without a reference mask, keep the full image.
            var autoRegion = paintedReferenceMask is { } rp
                ? ((double X, double Y, double Width, double Height)?)(rp.X, rp.Y, rp.Width, rp.Height)
                : null;
            if (autoRegion is { } ar && ar.Width > 0.05 && ar.Height > 0.05)
            {
                var padded = PadNormalizedRegion(ar.X, ar.Y, ar.Width, ar.Height);
                try
                {
                    using var bitmap = SKBitmap.Decode(refImageLocalPath);
                    if (bitmap is not null)
                    {
                        // Mask canvas is video-sized (nativeW x nativeH), not the reference image's
                        // native pixel size. Use the canvas dims so auto face crop covers the whole face.
                        var nativeFrameSize = GetDrivingVideoFrameSize();
                        var x = (int)
                            Math.Clamp(Math.Round(padded.X * nativeFrameSize.Width), 0, bitmap.Width - 2);
                        var y = (int)
                            Math.Clamp(Math.Round(padded.Y * nativeFrameSize.Height), 0, bitmap.Height - 2);
                        var w = (int)
                            Math.Clamp(Math.Round(padded.Width * nativeFrameSize.Width), 1, bitmap.Width - x);
                        var h = (int)
                            Math.Clamp(
                                Math.Round(padded.Height * nativeFrameSize.Height),
                                1,
                                bitmap.Height - y
                            );
                        var autoCrop = new NamedComfyNode(
                            builder.Nodes.GetUniqueName("TestAutoReferenceFaceCrop")
                        )
                        {
                            ClassType = "ImageCrop",
                            Inputs = new Dictionary<string, object?>
                            {
                                ["image"] = refImageLoad.Output1.Data,
                                ["x"] = x,
                                ["y"] = y,
                                ["width"] = w,
                                ["height"] = h,
                            },
                        };
                        builder.Nodes.Add(autoCrop.Name, autoCrop);
                        refForIdentity = new ImageNodeConnection { Data = new object[] { autoCrop.Name, 0 } };
                        AppendDebug(
                            $"  [BuildPrompt] Reference face auto-crop: x={x}, y={y}, w={w}, h={h} (source: reference-image mask)"
                        );
                    }
                }
                catch (Exception ex)
                {
                    AppendDebug(
                        $"  [BuildPrompt] Reference face auto-crop failed, using full image: {ex.Message}"
                    );
                }
            }
            else
            {
                AppendDebug(
                    "  [BuildPrompt] No painted face mask on Reference Image tab - using full reference image. "
                        + "Paint the new face on that tab for a tighter identity crop."
                );
            }
        }
        else
        {
            AppendDebug("  [BuildPrompt] Full-frame tracked mode: using full reference image");
        }

        // CLIP Vision model reference is captured here; the actual encode node is created
        // AFTER the tracked-region block resolves the final refForIdentity. Previously the
        // encode happened here with an early 37x160 strip crop, while WanAnimateToVideo
        // later received a different 128x160 crop — identity embedding did not match the
        // reference image, producing faces with no relation to the reference person.
        var clipVisionModel =
            builder.Connections.BaseClipVision
            ?? throw new ValidationException(
                "CLIP Vision is required for WAN VIDEO TEST. Enable it in the model card and select clip_vision_h.safetensors."
            );

        if (string.IsNullOrWhiteSpace(VideoInputPath))
            throw new ValidationException("Driving video is required for WAN VIDEO TEST");

        AppendDebug("  [BuildPrompt] Loading driving video node");
        var sanitizedVideoName = GetComfyVideoFileName(VideoInputPath ?? string.Empty);
        var destinationPath = $"input/{sanitizedVideoName}";
        if (!videoUploadedForRun && !args.FilesToTransfer.Any(x => x.SourcePath == VideoInputPath))
        {
            args.FilesToTransfer.Add((VideoInputPath, destinationPath));
            videoUploadedForRun = true;
        }

        var loadVideo = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadVideo
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.LoadVideo)),
                Video = sanitizedVideoName,
            }
        );

        AppendDebug("  [BuildPrompt] Getting video components (extract frames from driving video)");
        var videoComponents = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.GetVideoComponents
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.GetVideoComponents)),
                Video = loadVideo.Output,
            }
        );

        // ---- Resolve the coordinate space / working resolution ----
        // GetVideoComponents emits frames at the video's native resolution (e.g. 2560x1080),
        // NOT at the sampler's 832x480. Static crop mode must use native coordinates.
        // Full-frame tracked mode instead scales the whole video to sampler resolution and
        // lets Wan2.2 Animate follow the face per frame.
        var (nativeW, nativeH) = GetDrivingVideoFrameSize();
        var regionX = paintedMask?.X ?? MaskX;
        var regionY = paintedMask?.Y ?? MaskY;
        var regionW = paintedMask?.Width ?? MaskWidth;
        var regionH = paintedMask?.Height ?? MaskHeight;
        AppendDebug(
            paintedMask is not null
                ? "  [BuildPrompt] Region source: painted mask on 1st frame"
                : "  [BuildPrompt] Region source: numeric Mask X/Y/W/H rectangle"
        );
        var trackedRegionMode = UseTrackedRegion;
        var fullFrameMode = !trackedRegionMode && UseFullFrameTracking;
        const int trackedCropSize = 256;
        var fixedCropSide = 0;
        var workingW = 0;
        var workingH = 0;
        if (trackedRegionMode)
        {
            workingW = trackedCropSize;
            workingH = trackedCropSize;
            // A tight crop makes the generated face fill the latent (the wide SAM2 box
            // produced a flat grey background instead). SAM2 still supplies the moving
            // centre; the crop side comes from the mask painted on the 1st frame.
            var paintedSidePx = Math.Max(regionW * nativeW, regionH * nativeH);
            // Dynamic crop side based on the actual painted mask size, clamped to
            // reasonable face bounds. A fixed 256×256 "plate" is too big for most
            // faces (e.g. 151×201 px here) and creates a glued-on-plate effect.
            // Generation still runs at trackedCropSize (256) for VRAM savings; the
            // composite step rescales 256→~208 which is a minor, acceptable change.
            fixedCropSide = Math.Clamp(RoundUpTo16((int)Math.Ceiling(paintedSidePx)), 128, 384);
            AppendDebug(
                $"  [BuildPrompt] TRACKED REGION: SAM2 follows the painted mask; "
                    + $"fixed crop side={fixedCropSide}px, centre smoothing=0.6, "
                    + $"full-crop composite mask; processing {workingW}x{workingH} crops per frame"
            );
        }
        else if (fullFrameMode)
        {
            // Full-frame WanAnimate attention cost grows with (frames x width x height).
            // A 832x480 x 25-frame full-frame run OOMs on a 6 GB card with the Q2_K model,
            // while the old 304x432 crop worked. Cap the sampled size to a similar token
            // count and upscale the decoded video afterwards (no extra model attention).
            const int maxWorkW = 512;
            const int maxWorkH = 288;
            var samplerW = Math.Max(64, SamplerCardViewModel.Width);
            var samplerH = Math.Max(64, SamplerCardViewModel.Height);
            var fit = Math.Min(1d, Math.Min(maxWorkW / (double)samplerW, maxWorkH / (double)samplerH));
            workingW = Math.Clamp(RoundUpTo16((int)Math.Floor(samplerW * fit)), 64, maxWorkW);
            workingH = Math.Clamp(RoundUpTo16((int)Math.Floor(samplerH * fit)), 64, maxWorkH);
            AppendDebug(
                $"  [BuildPrompt] TRACKED MODE VRAM cap: sampling at {workingW}x{workingH} "
                    + $"(sampler setting {samplerW}x{samplerH}); output will be upscaled after decode"
            );
        }

        ImageNodeConnection faceVideoForSubflow;
        ImageNodeConnection? backgroundVideoForSubflow = null;
        ImageMaskConnection? trackedCropMasks = null;
        object[]? trackedBoxes = null;
        var cropX = 0;
        var cropY = 0;
        var cropWidthPx = 0;
        var cropHeightPx = 0;
        ImageMaskConnection? characterMaskFromShape = null;
        // Rectangle (x,y,w,h in reference-image pixels) used for the identity crop. The Python
        // tracked-region node uses the SAME rect to cut the reference shape mask, so the mask
        // precisely follows the painted face outline instead of a stretched full-frame oval.
        string? referenceCropRect = null;

        if (trackedRegionMode)
        {
            // Prompt SAM2 with the centre of the painted region on frame 0, then propagate
            // that exact object through the whole driving video.
            // Chunked runs save these masks once and reuse them in later chunk prompts;
            // re-propagating 147 frames per chunk was the main source of slowness.

            var reuseCachedMasks = !string.IsNullOrEmpty(sam2MaskCachePath) && File.Exists(sam2MaskCachePath);

            ImageMaskConnection masksForCrops;
            if (reuseCachedMasks)
            {
                var cacheLoad = new NamedComfyNode(builder.Nodes.GetUniqueName("TestSam2MaskCacheLoad"))
                {
                    ClassType = "WANMaskCacheLoad",
                    Inputs = new Dictionary<string, object?> { ["path"] = sam2MaskCachePath },
                };
                builder.Nodes.Add(cacheLoad.Name, cacheLoad);
                masksForCrops = new ImageMaskConnection { Data = new object[] { cacheLoad.Name, 0 } };
                AppendDebug(
                    $"  [BuildPrompt] Reusing cached SAM2 masks for chunk offset {currentChunkOffset}; "
                        + "SAM2 propagation skipped"
                );
            }
            else
            {
                // SAM2 propagation is very slow on CPU. Track on a downscaled copy;
                // WANTrackedRegionCrops maps mask boxes back to native coordinates.
                var sam2MaxSide = Math.Clamp(Sam2TrackingMaxSide, 192, 640);
                var sam2Scale = Math.Min(1d, sam2MaxSide / (double)Math.Max(nativeW, nativeH));
                var sam2W = Math.Clamp(RoundUpTo16((int)Math.Floor(nativeW * sam2Scale)), 64, sam2MaxSide);
                var sam2H = Math.Clamp(RoundUpTo16((int)Math.Floor(nativeH * sam2Scale)), 64, sam2MaxSide);
                var sam2Frames = ComfyNodeBuilder.ImageScale(
                    builder.Nodes.GetUniqueName("TestSam2Downscale"),
                    videoComponents.Output,
                    "bilinear",
                    sam2H,
                    sam2W,
                    false
                );
                builder.Nodes.Add(sam2Frames.Name, sam2Frames);
                var centerX = (regionX + regionW / 2d) * sam2W;
                var centerY = (regionY + regionH / 2d) * sam2H;
                var sam2Device = string.IsNullOrWhiteSpace(Sam2Device) ? "cuda" : Sam2Device;
                var sam2Precision = string.IsNullOrWhiteSpace(Sam2Precision) ? "fp16" : Sam2Precision;
                if (sam2Device == "cpu" && sam2Precision != "fp32")
                {
                    AppendDebug("  [SAM2] CPU does not support fp16/bf16; forcing fp32");
                    sam2Precision = "fp32";
                }

                var sam2Model = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.DownloadAndLoadSam2Model
                    {
                        Name = builder.Nodes.GetUniqueName("TestSam2Loader"),
                        Model = "sam2.1_hiera_small.safetensors",
                        Segmentor = "video",
                        Device = sam2Device,
                        Precision = sam2Precision,
                    }
                );
                var sam2Points = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.Sam2VideoSegmentationAddPoints
                    {
                        Name = builder.Nodes.GetUniqueName("TestSam2AddPoints"),
                        Sam2Model = sam2Model.Output,
                        CoordinatesPositive = $"[{{\"x\":{centerX:0.0},\"y\":{centerY:0.0}}}]",
                        FrameIndex = 0,
                        ObjectIndex = 0,
                        Image = sam2Frames.Output,
                    }
                );
                var sam2Propagate = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.Sam2VideoSegmentation
                    {
                        Name = builder.Nodes.GetUniqueName("TestSam2Propagate"),
                        Sam2Model = sam2Model.Output,
                        InferenceState = sam2Points.Output2,
                        KeepModelLoaded = false,
                    }
                );
                AppendDebug(
                    $"  [BuildPrompt] SAM2 prompt point = ({centerX:0},{centerY:0}) in tracking space {sam2W}x{sam2H} (native {nativeW}x{nativeH})"
                );

                if (!string.IsNullOrEmpty(sam2MaskCachePath))
                {
                    // Connect the save node into the crop node so ComfyUI executes it.
                    var cacheSave = new NamedComfyNode(builder.Nodes.GetUniqueName("TestSam2MaskCacheSave"))
                    {
                        ClassType = "WANMaskCacheSave",
                        Inputs = new Dictionary<string, object?>
                        {
                            ["masks"] = sam2Propagate.Output.Data,
                            ["path"] = sam2MaskCachePath,
                        },
                    };
                    builder.Nodes.Add(cacheSave.Name, cacheSave);
                    masksForCrops = new ImageMaskConnection { Data = new object[] { cacheSave.Name, 0 } };
                    AppendDebug($"  [BuildPrompt] SAM2 masks will be cached once: {sam2MaskCachePath}");
                }
                else
                {
                    masksForCrops = new ImageMaskConnection { Data = sam2Propagate.Output.Data };
                }
            }

            // For tracked region mode: determine which mask to use for shape extraction.
            // Priority: reference image mask (for face identity) > 1st-frame mask (for tracking).
            // The 1st-frame mask is used for tracking, but the reference image crop
            // must come from the Reference Image tab paint (paintedReferenceMask).
            refForIdentity = refImageLoad.Output1;
            AppendDebug(
                $"  [BuildPrompt] TRACKED REGION: paintedReferenceMask="
                    + (
                        paintedReferenceMask is null
                            ? "null"
                            : $"{paintedReferenceMask.Value.Width:F2}x{paintedReferenceMask.Value.Height:F2}"
                    )
                    + ", refImageLocalPath={refImageLocalPath}"
            );
            if (paintedReferenceMask is { } prM && prM.Width > 0.05 && prM.Height > 0.05)
            {
                var paddedRef = PadNormalizedRegion(prM.X, prM.Y, prM.Width, prM.Height);
                try
                {
                    using var bitmap = SKBitmap.Decode(refImageLocalPath);
                    if (bitmap is not null)
                    {
                        // CRITICAL: paintedReferenceMask normalized coords are relative to the MASK CANVAS,
                        // which was auto-scaled to the VIDEO frame size (1280x540). Convert via nativeW/nativeH
                        // to get canvas pixels; because the image is displayed 1:1 in the canvas, these are
                        // also the reference-image pixel coordinates.
                        // Use a SQUARE crop: WanAnimateToVideo upscales the reference to cropSize x cropSize
                        // with crop="center", which silently cuts equal strips off a rectangular crop. With
                        // the previous 175x301 portrait crop it cut 63px from top AND bottom of the face —
                        // causing the low face, shrinking and deformation the user reported.
                        var bboxX = prM.X * nativeW;
                        var bboxY = prM.Y * nativeH;
                        var bboxW = prM.Width * nativeW;
                        var bboxH = prM.Height * nativeH;
                        var faceCx = bboxX + bboxW / 2.0;
                        var faceCy = bboxY + bboxH / 2.0;
                        var refSide = (int)
                            Math.Clamp(
                                Math.Round(Math.Max(bboxW, bboxH) * 1.12),
                                128,
                                Math.Min(bitmap.Width, bitmap.Height)
                            );
                        var refX = (int)
                            Math.Clamp(Math.Round(faceCx - refSide / 2.0), 0, bitmap.Width - refSide);
                        var refY = (int)
                            Math.Clamp(Math.Round(faceCy - refSide / 2.0), 0, bitmap.Height - refSide);
                        var refW = refSide;
                        var refH = refSide;
                        // Shape mask must be cut from the SAME rectangle as the identity image so it
                        // follows the painted mask's exact dimensions and outline (passed to the node below).
                        referenceCropRect = $"{refX},{refY},{refW},{refH}";
                        var refCrop = new NamedComfyNode(builder.Nodes.GetUniqueName("TestTrackedRefCrop"))
                        {
                            ClassType = "ImageCrop",
                            Inputs = new Dictionary<string, object?>
                            {
                                ["image"] = refImageLoad.Output1.Data,
                                ["x"] = refX,
                                ["y"] = refY,
                                ["width"] = refW,
                                ["height"] = refH,
                            },
                        };
                        builder.Nodes.Add(refCrop.Name, refCrop);
                        refForIdentity = new ImageNodeConnection { Data = new object[] { refCrop.Name, 0 } };
                        AppendDebug(
                            $"  [BuildPrompt] TRACKED REGION: Reference face auto-crop: "
                                + $"x={refX}, y={refY}, w={refW}, h={refH} "
                                + $"(source: reference-image mask; canvas={nativeW}x{nativeH}, "
                                + $"image={bitmap.Width}x{bitmap.Height})"
                        );
                    }
                }
                catch (Exception ex)
                {
                    AppendDebug($"  [BuildPrompt] Reference crop failed: {ex.Message}");
                }
            }
            else
            {
                // No reference-image face mask painted. The full reference image (e.g. 704x200)
                // is too wide/short to serve as a face identity reference for WanAnimateToVideo.
                // Create a centered square crop so the model gets a face-shaped latent instead of
                // a stretched wide image that decodes to grey.
                AppendDebug(
                    "  [BuildPrompt] TRACKED REGION: No reference-image face mask - "
                        + "creating center crop of reference image for identity"
                );
                try
                {
                    using var bitmap = SKBitmap.Decode(refImageLocalPath);
                    if (bitmap is not null)
                    {
                        var refW = bitmap.Width;
                        var refH = bitmap.Height;
                        var side = Math.Min(refW, refH);
                        var refCropX = (refW - side) / 2;
                        var refCropY = (refH - side) / 2;
                        var refCenterCrop = new NamedComfyNode(
                            builder.Nodes.GetUniqueName("TestTrackedRefCenterCrop")
                        )
                        {
                            ClassType = "ImageCrop",
                            Inputs = new Dictionary<string, object?>
                            {
                                ["image"] = refImageLoad.Output1.Data,
                                ["x"] = refCropX,
                                ["y"] = refCropY,
                                ["width"] = side,
                                ["height"] = side,
                            },
                        };
                        builder.Nodes.Add(refCenterCrop.Name, refCenterCrop);
                        refForIdentity = new ImageNodeConnection
                        {
                            Data = new object[] { refCenterCrop.Name, 0 },
                        };
                        AppendDebug(
                            $"  [BuildPrompt] TRACKED REGION: Reference center crop: "
                                + $"x={refCropX}, y={refCropY}, w={side}, h={side} (source: reference image center)"
                        );
                    }
                }
                catch (Exception ex)
                {
                    AppendDebug(
                        $"  [BuildPrompt] Reference center crop failed, using full image: {ex.Message}"
                    );
                }
            }

            // Load reference mask for shape extraction (identity from Reference Image tab)
            ImageMaskConnection? referenceMaskForCrop = null;
            if (paintedReferenceMask is { } refImageMaskData)
            {
                try
                {
                    if (refImageMaskData.Width > 0.05 && refImageMaskData.Height > 0.05)
                    {
                        var refMaskPath = refImageMaskData.MaskPath;
                        if (!string.IsNullOrEmpty(refMaskPath) && File.Exists(refMaskPath))
                        {
                            var refMaskName = Path.GetFileName(refMaskPath);
                            if (!args.FilesToTransfer.Any(x => x.SourcePath == refMaskPath))
                                args.FilesToTransfer.Add((refMaskPath, $"input/{refMaskName}"));
                            var refMaskLoad = builder.Nodes.AddTypedNode(
                                new ComfyNodeBuilder.LoadImageMask
                                {
                                    Name = builder.Nodes.GetUniqueName("TestTrackedRefMask"),
                                    Image = refMaskName,
                                    Channel = "red",
                                }
                            );
                            referenceMaskForCrop = refMaskLoad.Output;
                            AppendDebug(
                                $"  [BuildPrompt] TRACKED REGION: Reference mask loaded for shape: {refMaskName}"
                            );
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppendDebug($"  [BuildPrompt] Failed to load reference mask: {ex.Message}");
                }
            }

            // Load the painted mask for shape extraction (fallback to 1st-frame mask)
            ImageMaskConnection? paintedMaskForShape = null;
            string? paintedMaskPath = paintedMask?.Item1;
            if (!string.IsNullOrEmpty(paintedMaskPath) && File.Exists(paintedMaskPath))
            {
                var paintedMaskName = Path.GetFileName(paintedMaskPath);
                if (!args.FilesToTransfer.Any(x => x.SourcePath == paintedMaskPath))
                    args.FilesToTransfer.Add((paintedMaskPath, $"input/{paintedMaskName}"));
                var paintedMaskLoad = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.LoadImageMask
                    {
                        Name = builder.Nodes.GetUniqueName("TestTrackedPaintedMask"),
                        Image = paintedMaskName,
                        Channel = "red",
                    }
                );
                paintedMaskForShape = paintedMaskLoad.Output;
            }

            var trackedCrops = new NamedComfyNode(builder.Nodes.GetUniqueName("TestTrackedRegionCrops"))
            {
                ClassType = "WANTrackedRegionCrops",
                Inputs = new Dictionary<string, object?>
                {
                    ["frames"] = videoComponents.Output.Data,
                    ["masks"] = masksForCrops.Data,
                    ["crop_size"] = trackedCropSize,
                    ["padding"] = 0.35,
                    ["min_area_ratio"] = 0.0005,
                    ["fixed_side"] = fixedCropSide,
                    // Lower smoothing so the crop actually follows left/right head turns
                    // instead of lagging behind and leaving the pasted face centred.
                    ["center_smoothing"] = 0.3,
                    ["side_smoothing"] = 0.1,
                    ["painted_mask"] = paintedMaskForShape?.Data,
                    ["reference_mask"] = referenceMaskForCrop?.Data,
                    ["reference_crop_rect"] = referenceCropRect ?? "",
                    ["reference_image"] = refForIdentity?.Data,
                    // Wide absolute bound so the crop can follow the head across the frame.
                    ["max_center_drift"] = 0.25,
                },
            };
            builder.Nodes.Add(trackedCrops.Name, trackedCrops);
            faceVideoForSubflow = new ImageNodeConnection { Data = new object[] { trackedCrops.Name, 0 } };
            // WanAnimateToVideo keeps its per-frame context in `image`, which is flat grey
            // unless background_video is supplied. Feeding untouched driving crops makes the
            // model copy the SOURCE identity; blanking the face made a bright smudge because
            // 10 steps cannot synthesise a face from nothing. Output 5 instead carries the
            // SAME tracked crops with the reference face pasted at the tracked position:
            // the new identity is present in context, while face_video still drives motion.
            backgroundVideoForSubflow = new ImageNodeConnection
            {
                Data = new object[] { trackedCrops.Name, 5 },
            };
            AppendDebug(
                "  [BuildPrompt] SUBFLOW: background video = tracked crops with reference face seeded (identity isolation)"
            );
            // Output 6 = reference-face outline only (tighter than SAM2's full head/hair mask).
            // The generated pixels fill this outline; output 1 pasted a wider area and left a
            // visible ring of wrong-coloured pixels around the new face.
            trackedCropMasks = new ImageMaskConnection { Data = new object[] { trackedCrops.Name, 6 } };
            // Output 4 = painted-shape mask (clean face outline from reference image) — used as
            // CharacterMask for WanAnimateToVideo so the model knows which region to regenerate.
            characterMaskFromShape = new ImageMaskConnection { Data = new object[] { trackedCrops.Name, 4 } };
            trackedBoxes = new object[] { trackedCrops.Name, 2 };
            var fixedSideStr = fixedCropSide > 0 ? $"{fixedCropSide}px fixed" : "dynamic";
            AppendDebug(
                $"  [BuildPrompt] TRACKED REGION: crops + reference-image shape ({fixedSideStr}); "
                    + "horizontal tracking free (25% frame bound); vertical drift clamped; face validation enabled; side smoothing=0.1; centre smoothing=0.3"
            );
        }
        else if (fullFrameMode)
        {
            AppendDebug(
                "  [BuildPrompt] TRACKED MODE: whole frames at reduced resolution, no static crop. "
                    + "Wan2.2 Animate follows the face per frame."
            );
            var scaledFrames = ComfyNodeBuilder.ImageScale(
                builder.Nodes.GetUniqueName("TestFullFrameScale"),
                videoComponents.Output,
                "bilinear",
                workingH,
                workingW,
                false
            );
            builder.Nodes.Add(scaledFrames.Name, scaledFrames);
            faceVideoForSubflow = scaledFrames.Output;
            backgroundVideoForSubflow = scaledFrames.Output;
            AppendDebug(
                $"  [BuildPrompt] TRACKED MODE: driving frames scaled to {workingW}x{workingH}; driving video also used as background"
            );
        }
        else
        {
            cropX = Math.Clamp((int)Math.Round(regionX * nativeW), 0, Math.Max(0, nativeW - 16));
            cropY = Math.Clamp((int)Math.Round(regionY * nativeH), 0, Math.Max(0, nativeH - 16));
            cropWidthPx = Math.Clamp(RoundUpTo16((int)Math.Ceiling(regionW * nativeW)), 16, nativeW - cropX);
            cropHeightPx = Math.Clamp(RoundUpTo16((int)Math.Ceiling(regionH * nativeH)), 16, nativeH - cropY);
            workingW = cropWidthPx;
            workingH = cropHeightPx;
            AppendDebug(
                $"  [BuildPrompt] SUBFLOW: Cropping masked region from driving video frames ({cropWidthPx}x{cropHeightPx}) in native {nativeW}x{nativeH} space"
            );
            var maskRegion = new NamedComfyNode(builder.Nodes.GetUniqueName("TestMaskedRegionCrop"))
            {
                ClassType = "ImageCrop",
                Inputs = new Dictionary<string, object?>
                {
                    ["image"] = videoComponents.Output.Data,
                    ["x"] = cropX,
                    ["y"] = cropY,
                    ["width"] = cropWidthPx,
                    ["height"] = cropHeightPx,
                },
            };
            builder.Nodes.Add(maskRegion.Name, maskRegion);
            faceVideoForSubflow = new ImageNodeConnection { Data = new object[] { maskRegion.Name, 0 } };
            AppendDebug(
                $"  [BuildPrompt] SUBFLOW: Crop region = ({(int)maskRegion.Inputs["x"]!},{(int)maskRegion.Inputs["y"]!}) {(int)maskRegion.Inputs["width"]!}x{(int)maskRegion.Inputs["height"]!}"
            );

            var fullPx = nativeW * nativeH;
            var subPx = cropWidthPx * cropHeightPx;
            var subPct = fullPx > 0 ? 100.0 * subPx / fullPx : 0;
            AppendDebug(
                $"  [BuildPrompt] WORKING AREA: full frame {nativeW}x{nativeH} ({fullPx} px) → subflow only {cropWidthPx}x{cropHeightPx} ({subPx} px) = {subPct:F1}% of frame. Everything outside the mask is untouched passthrough via ImageCompositeMasked."
            );
        }

        ImageMaskConnection? characterMask = null;
        if (trackedRegionMode)
        {
            characterMask = characterMaskFromShape;
            AppendDebug(
                "  [BuildPrompt] SUBFLOW: character mask = reference-image face shape (clean outline for WanAnimateToVideo)"
            );
        }
        else if (UseCharacterMask)
        {
            AppendDebug("  [BuildPrompt] SUBFLOW: Loading character mask");
            string maskFile;
            if (fullFrameMode)
            {
                maskFile = GetOrCreateFullFrameMask(
                    paintedMask?.MaskPath,
                    MaskX,
                    MaskY,
                    MaskWidth,
                    MaskHeight,
                    workingW,
                    workingH
                );
            }
            else
            {
                // ImageCompositeMasked resizes the mask to the source (crop) size, so the mask
                // must describe the CROP, not the painted bbox. Otherwise the whole rectangle is
                // white and the generated surroundings get pasted over the original video.
                var cropNx = nativeW > 0 ? (double)cropX / nativeW : 0;
                var cropNy = nativeH > 0 ? (double)cropY / nativeH : 0;
                var cropNw = nativeW > 0 ? (double)cropWidthPx / nativeW : 1;
                var cropNh = nativeH > 0 ? (double)cropHeightPx / nativeH : 1;
                maskFile = paintedMask is { } pm
                    ? BuildCropMaskFromPainted(
                        pm.MaskPath,
                        cropNx,
                        cropNy,
                        cropNw,
                        cropNh,
                        cropWidthPx,
                        cropHeightPx
                    )
                    : GetOrCreateCropMask(cropWidthPx, cropHeightPx);
            }
            var maskName = Path.GetFileName(maskFile);
            if (!args.FilesToTransfer.Any(x => x.SourcePath == maskFile))
            {
                args.FilesToTransfer.Add((maskFile, $"input/{maskName}"));
            }
            var maskLoad = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.LoadImageMask
                {
                    Name = builder.Nodes.GetUniqueName("TestCharacterMask"),
                    Image = maskName,
                    Channel = "red",
                }
            );
            characterMask = maskLoad.Output;
            AppendDebug(
                $"  [BuildPrompt] SUBFLOW: Character mask loaded: {maskName} ({(fullFrameMode ? "full-frame" : "crop-sized")} {(paintedMask is not null ? "painted 1st-frame mask" : "rectangle")})"
            );
        }

        // ---- SUBFLOW: one WanAnimate pass per ComfyUI prompt ----
        // Chunked runs call BuildPrompt once per chunk with currentChunkOffset/Length set.
        // Building several passes into one graph kept every latent/conditioning tensor alive
        // until the prompt finished and caused a CUDA OOM on later chunks.
        var requestedLength = Math.Max(1, SamplerCardViewModel.Length);
        var useChunked = trackedRegionMode && EnableChunkedProcessing;
        var (offset, passLength) = ResolveCurrentPass(requestedLength, trackedRegionMode);
        var sliceOutput = useChunked && (offset > 0 || passLength < requestedLength);

        AppendDebug(
            $"  [BuildPrompt] {(useChunked ? "CHUNK" : "SINGLE PASS")}: "
                + $"offset={offset}, length={passLength}, total={requestedLength}"
        );
        if (!useChunked && passLength < requestedLength)
        {
            AppendDebug(
                $"  [BuildPrompt] VRAM guard: Length {requestedLength} -> {passLength} for this pass. "
                    + "Enable chunked processing to cover the whole video."
            );
        }

        // Encode the FINAL reference crop for CLIP Vision. Both ClipVisionOutput and
        // ReferenceImage must come from the exact same image, otherwise the identity
        // embedding (from CLIP) does not describe the pixels fed to the model, and the
        // generated face has no resemblance to the reference person.
        var refDebug =
            refForIdentity?.Data is object[] refData && refData.Length >= 2
                ? $"node={refData[0]}"
                : refImageLocalPath;
        AppendDebug($"  [BuildPrompt] CLIP Vision encode of final reference crop ({refDebug})");
        var clipVisionEncode = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.CLIPVisionEncode
            {
                Name = builder.Nodes.GetUniqueName("TestClipVisionEncode"),
                ClipVision = clipVisionModel,
                Image = refForIdentity,
                Crop = "center",
            }
        );

        ImageNodeConnection? lastDecoded = null;
        ImageNodeConnection? trackedOutput = null;

        var animate = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.WanAnimateToVideo
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.WanAnimateToVideo)),
                Positive = positive,
                Negative = negative,
                Vae = vae,
                Width = workingW,
                Height = workingH,
                Length = passLength,
                BatchSize = BatchSizeCardViewModel.BatchSize,
                ClipVisionOutput = clipVisionEncode.Output,
                ReferenceImage = refForIdentity,
                FaceVideo = faceVideoForSubflow,
                BackgroundVideo = backgroundVideoForSubflow,
                PoseVideo = null,
                VideoFrameOffset = offset,
                CharacterMask = characterMask,
            }
        );
        var refInfo = "null";
        if (refForIdentity?.Data is object[] data && data.Length >= 2)
            refInfo = $"node={data[0]},output={data[1]}";
        AppendDebug($"  [BuildPrompt] WanAnimateToVideo ReferenceImage: {refInfo}");

        var kSampler = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.KSampler
            {
                Name = builder.Nodes.GetUniqueName("TestSubflowSampler"),
                Model = builder.Connections.Base.Model,
                Seed = builder.Connections.Seed,
                SamplerName = SamplerCardViewModel.SelectedSampler?.Name ?? "euler",
                Scheduler = SamplerCardViewModel.SelectedScheduler?.Name ?? "simple",
                Steps = SamplerCardViewModel.Steps,
                Cfg = SamplerCardViewModel.CfgScale,
                Positive = animate.Output1,
                Negative = animate.Output2,
                LatentImage = animate.Output3,
                Denoise = SamplerCardViewModel.DenoiseStrength,
            }
        );

        // WanAnimateToVideo prepends reference-image latent frame(s) (trim_latent, output 4).
        // Those frames are masked out of sampling and decode to flat grey/black. They MUST be
        // trimmed before VAE decode, like the working InferenceWanAnimate screen does,
        // otherwise the first composited frames show a grey silhouette instead of a face.
        var trimLatent = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.TrimVideoLatent
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.TrimVideoLatent)),
                Samples = kSampler.Output,
                TrimAmount = animate.Output4,
            }
        );
        AppendDebug("  [BuildPrompt] Trimming reference-image latent frame(s) before VAE decode");

        var decoded = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.TiledVAEDecode
            {
                Name = builder.Nodes.GetUniqueName("TestSubflowVAEDecode"),
                Samples = trimLatent.Output,
                Vae = vae,
                TileSize = 256,
                Overlap = 64,
                TemporalSize = 32,
                TemporalOverlap = 8,
            }
        );
        lastDecoded = decoded.Output;

        if (trackedRegionMode)
        {
            var compositeInputs = new Dictionary<string, object?>
            {
                ["destination"] = videoComponents.Output.Data,
                ["source"] = decoded.Output.Data,
                ["masks"] = (
                    trackedCropMasks ?? throw new ValidationException("Tracked crop masks are missing")
                ).Data,
                ["boxes"] = trackedBoxes,
                ["feather"] = 6,
                ["color_match"] = 0.85,
                // Paste the ANIMATED generated pixels, not the frozen reference photo.
                // A static reference paste kept the face centred and killed all head/mouth
                // motion. Identity now comes from CLIP Vision + the seeded background video.
                ["reference_outer"] = 0.0,
                ["generated_core"] = 1.0,
                // Local eye-expression transfer: generated eye regions are warped
                // toward the driving expression. Identity texture stays generated.
                ["eye_warp"] = 0.5,
                ["frame_offset"] = offset,
            };
            if (sliceOutput)
            {
                // Each chunk prompt saves only the segment it generated, so the ffmpeg
                // join receives one short MP4 per prompt instead of N full-length copies.
                compositeInputs["output_start_frame"] = offset;
                compositeInputs["output_length"] = passLength;
            }

            var trackedComposite = new NamedComfyNode(builder.Nodes.GetUniqueName("TestTrackedComposite"))
            {
                ClassType = "WANTrackedComposite",
                Inputs = compositeInputs,
            };
            builder.Nodes.Add(trackedComposite.Name, trackedComposite);
            trackedOutput = new ImageNodeConnection { Data = new object[] { trackedComposite.Name, 0 } };
            AppendDebug(
                (
                    sliceOutput
                        ? $"  [BuildPrompt] Tracked composite sliced to frames {offset}..{offset + passLength - 1}"
                        : "  [BuildPrompt] Tracked composite keeps full video length"
                )
                    + "; colour match 0.85; animated generated paste (no static reference); eye-expression warp 0.5 (stabilised)"
            );
        }

        ImageNodeConnection finalFrames;
        if (trackedRegionMode)
        {
            finalFrames =
                trackedOutput ?? throw new ValidationException("Tracked composite produced no output");
            AppendDebug(
                "  [BuildPrompt] MAIN FLOW: tracked per-frame composite at native resolution; skipped frames keep original pixels"
            );
        }
        else if (fullFrameMode)
        {
            // The subflow already produced whole frames that follow the driving video, so no
            // static-position composite is needed (that was the source of the "repeat" artifact).
            var upscaleW = Math.Clamp(RoundUpTo16(Math.Min(nativeW, 1280)), 64, 1280);
            var upscaleH = Math.Clamp(
                RoundUpTo16((int)Math.Round(upscaleW * (double)nativeH / nativeW)),
                64,
                720
            );
            var upscaledFrames = ComfyNodeBuilder.ImageScale(
                builder.Nodes.GetUniqueName("TestTrackedOutputUpscale"),
                lastDecoded ?? throw new ValidationException("Full-frame decode produced no output"),
                "bilinear",
                upscaleH,
                upscaleW,
                false
            );
            builder.Nodes.Add(upscaledFrames.Name, upscaledFrames);
            finalFrames = upscaledFrames.Output;
            AppendDebug(
                $"  [BuildPrompt] MAIN FLOW: full-frame output used directly - no static composite, "
                    + $"face tracked per frame; decoded {workingW}x{workingH} upscaled to {upscaleW}x{upscaleH} "
                    + $"(native {nativeW}x{nativeH})"
            );
        }
        else
        {
            AppendDebug(
                "  [BuildPrompt] MAIN FLOW: Compositing processed region back onto original video frames"
            );
            var composite = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ImageCompositeMasked
                {
                    Name = builder.Nodes.GetUniqueName("TestCompositeMasked"),
                    Destination = videoComponents.Output,
                    Source =
                        lastDecoded ?? throw new ValidationException("Subflow decode produced no output"),
                    X = cropX,
                    Y = cropY,
                    // The subflow output is already cropped to the region size. Resizing it to
                    // the full frame makes ImageCompositeMasked upscale + repeat a full-resolution
                    // tensor across every video frame (multi-GB CPU allocation -> OOM), and would
                    // also paste a full-frame image at the region offset. Keep the native crop size.
                    ResizeSource = false,
                    Mask = characterMask,
                }
            );
            AppendDebug(
                $"  [BuildPrompt] MAIN FLOW: Composite at X={composite.X}, Y={composite.Y}, ResizeSource={composite.ResizeSource}"
            );
            finalFrames = composite.Output;
        }

        // ---- MAIN FLOW: Save output ----
        AppendDebug("  [BuildPrompt] MAIN FLOW: SaveAnimatedMP4Advanced output node");
        var outputFps = VideoOutputSettingsCardViewModel.Fps;
        var saveVideo = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.SaveAnimatedMP4Advanced
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.SaveAnimatedMP4Advanced)),
                Images = finalFrames,
                FilenamePrefix = "wan_videotest",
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
        applyArgs.InvokeAllPreOutputActions();

        AppendDebug("  [BuildPrompt] Graph built - output node registered");
        OutputProgress.Value = 30;
        OutputProgress.Text = "Graph built, ready for generation.";
    }

    public GenerationParameters SaveStateToParameters(GenerationParameters parameters)
    {
        parameters = SamplerCardViewModel.SaveStateToParameters(parameters);
        parameters = ModelCardViewModel.SaveStateToParameters(parameters);
        parameters = PromptCardViewModel.SaveStateToParameters(parameters);
        parameters = VideoOutputSettingsCardViewModel.SaveStateToParameters(parameters);
        parameters.Seed = (ulong)SeedCardViewModel.Seed;
        return parameters;
    }
}
