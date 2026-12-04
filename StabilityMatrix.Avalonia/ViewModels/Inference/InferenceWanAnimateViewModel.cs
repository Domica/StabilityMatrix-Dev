using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Injectio.Attributes;
using NLog;
using SkiaSharp;
using StabilityMatrix.Avalonia.Extensions;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Models.Inference;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.Views.Inference;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api.Comfy;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Models.Api.Comfy.NodeTypes;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

/// <summary>
/// Wan 2.2 Animate (14B) face-swap / character-replacement screen.
/// Takes a driving video plus a target identity image and uses WanAnimateToVideo to transfer
/// the target face onto the driving video while preserving facial motion and lip-sync.
/// IMPORTANT: uses the 16-channel Wan 2.1 VAE, NOT the 48-channel Wan 2.2 VAE.
/// </summary>
[View(typeof(InferenceWanAnimateView), IsPersistent = true)]
[RegisterScoped<InferenceWanAnimateViewModel>, ManagedService]
public partial class InferenceWanAnimateViewModel : InferenceWanTextToVideoViewModel
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly INotificationService notifications;
    private readonly ISettingsManager settingsManager;

    [JsonPropertyName("ReferenceImage")]
    public SelectImageCardViewModel ReferenceImageCardViewModel { get; }

    [ObservableProperty]
    [JsonPropertyName("VideoInput")]
    private string? videoInputPath;

    [ObservableProperty]
    [JsonPropertyName("UsePoseTracking")]
    private bool usePoseTracking = true;

    /// <summary>With chunked processing each prompt sees only 25 frames, so 832x480 fits 6 GB.</summary>
    [ObservableProperty]
    [JsonPropertyName("LowVramMode")]
    private bool lowVramMode = true;

    private bool lowVramModeSetFromState;

    partial void OnLowVramModeChanged(bool value) => ApplyMemoryProfile(value);

    private void ApplyMemoryProfile(bool lowVram)
    {
        SamplerCardViewModel.Width = 832;
        SamplerCardViewModel.Height = 480;
        BatchSizeCardViewModel.BatchSize = 1;

        if (lowVram)
        {
            SamplerCardViewModel.Length = 25;
            SamplerCardViewModel.Steps = 10;
            SamplerCardViewModel.SelectedSampler = ComfySampler.Euler;
            SamplerCardViewModel.SelectedScheduler = ComfyScheduler.Simple;
            if (!lowVramModeSetFromState)
            {
                EnableChunkedProcessing = true;
                ChunkFrames = 25;
                ChunkOverlapFrames = 4;
            }
        }
        else
        {
            SamplerCardViewModel.Length = 77;
            SamplerCardViewModel.Steps = 20;
            SamplerCardViewModel.SelectedSampler = ComfySampler.UniPC;
            SamplerCardViewModel.SelectedScheduler = ComfyScheduler.Simple;
        }
    }

    public override void LoadStateFromJsonObject(JsonObject state)
    {
        lowVramModeSetFromState = true;
        base.LoadStateFromJsonObject(state);
        lowVramModeSetFromState = false;
        ApplyMemoryProfile(LowVramMode);
    }

    public override void LoadStateFromJsonObject(JsonObject state, int version)
    {
        lowVramModeSetFromState = true;
        base.LoadStateFromJsonObject(state, version);
        lowVramModeSetFromState = false;
        ApplyMemoryProfile(LowVramMode);
    }

    // Wan Animate CLIP-encodes the WHOLE reference image. With two people in it, both
    // identities blend and every face melts. Crop to the single target face first.
    [ObservableProperty]
    [JsonPropertyName("ReferenceCropPreset")]
    private int referenceCropPreset = 1; // 0 = full, 1 = left face, 2 = right face

    [ObservableProperty]
    [JsonPropertyName("CropX")]
    private double cropX = 0.08;

    [ObservableProperty]
    [JsonPropertyName("CropY")]
    private double cropY = 0.02;

    [ObservableProperty]
    [JsonPropertyName("CropWidth")]
    private double cropWidth = 0.40;

    [ObservableProperty]
    [JsonPropertyName("CropHeight")]
    private double cropHeight = 0.75;

    partial void OnReferenceCropPresetChanged(int value)
    {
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

    /// <summary>
    /// Restrict regeneration to one person in the driving video. White in the mask = regenerate
    /// from the reference identity, black = keep the original driving-video pixels untouched.
    /// Without this, every face in the driving video gets rewritten.
    /// </summary>
    [ObservableProperty]
    [JsonPropertyName("UseCharacterMask")]
    private bool useCharacterMask = true;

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

    private void SetMaskRegion(double x, double y, double w, double h)
    {
        MaskX = x;
        MaskY = y;
        MaskWidth = w;
        MaskHeight = h;
    }

    /// <summary>
    /// Creates a black PNG with a white rectangle over the region to regenerate. Edges are
    /// feathered with nested translucent rectangles so the seam is not visible in the output.
    /// The file name is stable for a given region, so it can be uploaded once per run.
    /// </summary>
    private string GetOrCreateCharacterMask()
    {
        var width = Math.Clamp(SamplerCardViewModel.Width, 64, 2048);
        var height = Math.Clamp(SamplerCardViewModel.Height, 64, 2048);
        var feather = Math.Clamp(MaskFeather, 0, 128);
        var key =
            $"{width}x{height}|{MaskX:0.###},{MaskY:0.###},{MaskWidth:0.###},{MaskHeight:0.###}|{feather}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        var path = Path.Combine(Path.GetTempPath(), $"sm_animate_mask_{hash}.png");
        if (File.Exists(path))
            return path;

        using var bitmap = new SKBitmap(width, height, SKColorType.Rgb888x, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);

        var left = (float)Math.Clamp(MaskX, 0, 0.99) * width;
        var top = (float)Math.Clamp(MaskY, 0, 0.99) * height;
        var right = (float)Math.Clamp(MaskX + MaskWidth, 0.01f, 1) * width;
        var bottom = (float)Math.Clamp(MaskY + MaskHeight, 0.01f, 1) * height;

        // LoadImageMask reads the red channel and the bitmap is opaque RGB, so alpha
        // would be ignored. Use grayscale values instead - the feather then survives.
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
        using (var core = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill })
            canvas.DrawRect(new SKRect(left, top, right, bottom), core);

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        data.SaveTo(stream);
        Logger.Info(
            $"WanAnimate: character mask {path} ({left:0},{top:0})-({right:0},{bottom:0}), feather {feather}"
        );
        return path;
    }

    public IRelayCommand UseFullReferenceCommand { get; }
    public IRelayCommand UseLeftFaceCommand { get; }
    public IRelayCommand UseRightFaceCommand { get; }
    public IRelayCommand UseMaskLeftCommand { get; }
    public IRelayCommand UseMaskCenterCommand { get; }
    public IRelayCommand UseMaskRightCommand { get; }
    public IRelayCommand UseMaskFullCommand { get; }
    public IRelayCommand BrowseVideoCommand { get; }

    public InferenceWanAnimateViewModel(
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
        ReferenceImageCardViewModel.IsMaskEditorEnabled = false;

        SamplerCardViewModel.Width = 832;
        SamplerCardViewModel.Height = 480;
        SamplerCardViewModel.Length = 25;
        SamplerCardViewModel.Steps = 10;
        SamplerCardViewModel.SelectedSampler = ComfySampler.Euler;
        SamplerCardViewModel.SelectedScheduler = ComfyScheduler.Simple;

        ModelCardViewModel.IsClipVisionEnabled = true;
        ApplyMemoryProfile(LowVramMode);

        UseFullReferenceCommand = new RelayCommand(() => ReferenceCropPreset = 0);
        UseLeftFaceCommand = new RelayCommand(() => ReferenceCropPreset = 1);
        UseRightFaceCommand = new RelayCommand(() => ReferenceCropPreset = 2);
        UseMaskLeftCommand = new RelayCommand(() => SetMaskRegion(0, 0, 0.5, 1));
        UseMaskCenterCommand = new RelayCommand(() => SetMaskRegion(0.25, 0.02, 0.5, 0.92));
        UseMaskRightCommand = new RelayCommand(() => SetMaskRegion(0.5, 0, 0.5, 1));
        UseMaskFullCommand = new RelayCommand(() => SetMaskRegion(0, 0, 1, 1));
        BrowseVideoCommand = new RelayCommand(async () => await BrowseVideoAsync());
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
                Logger.Info($"WanAnimate: driving video selected: {VideoInputPath}");
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "WanAnimate: failed to select driving video");
        }
    }

    private static string GetComfyVideoFileName(string videoPath)
    {
        var info = new System.IO.FileInfo(videoPath);
        var key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        return $"sm_animate_{hash}{info.Extension.ToLowerInvariant()}";
    }

    protected override async Task GenerateImageImpl(
        GenerateOverrides overrides,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(VideoInputPath) || !System.IO.File.Exists(VideoInputPath))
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
        await GenerateChunkedImageImpl(overrides, cancellationToken);
    }

    protected override IEnumerable<ImageSource> GetInputImages()
    {
        foreach (var image in base.GetInputImages())
            yield return image;
        if (ReferenceImageCardViewModel.ImageSource is { } reference)
            yield return reference;
    }

    protected override void BuildPrompt(BuildPromptEventArgs args)
    {
        // Do NOT call base.BuildPrompt: it adds a "Sampler" node and an empty latent,
        // which collides with the explicit Animate sampler below.
        var applyArgs = args.ToModuleApplyStepEventArgs();
        var builder = args.Builder;

        builder.Connections.Seed = args.SeedOverride switch
        {
            { } seed => Convert.ToUInt64(seed),
            _ => Convert.ToUInt64(SeedCardViewModel.Seed),
        };

        ModelCardViewModel.ApplyStep(applyArgs);
        BatchSizeCardViewModel.ApplyStep(applyArgs);
        PromptCardViewModel.ApplyStep(applyArgs);

        var positive = builder.Connections.GetRefinerOrBaseConditioning().Positive;
        var negative = builder.Connections.GetRefinerOrBaseConditioning().Negative;
        var vae = builder.Connections.GetDefaultVAE();

        if (ReferenceImageCardViewModel.ImageSource is not { } refImage)
            throw new ValidationException("Reference image (new face) is required for Wan Animate");

        var refImageLoad = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadImage
            {
                Name = builder.Nodes.GetUniqueName("AnimateReferenceImage"),
                Image = refImage.GetHashGuidFileNameCached("Inference"),
            }
        );

        var refForIdentity = refImageLoad.Output1;
        if (ReferenceCropPreset != 0 && CropWidth > 0.05 && CropHeight > 0.05)
        {
            var path = refImage.LocalFile?.FullPath;
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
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
                        var crop = new NamedComfyNode(builder.Nodes.GetUniqueName("AnimateReferenceCrop"))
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
                        Logger.Info(
                            $"WanAnimate: reference crop {x},{y},{w},{h} (preset {ReferenceCropPreset})"
                        );
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "WanAnimate: reference crop failed, using full image");
                }
            }
        }

        var clipVisionModel =
            builder.Connections.BaseClipVision
            ?? throw new ValidationException(
                "CLIP Vision is required for Wan Animate. Enable it in the model card and select clip_vision_h.safetensors."
            );
        var clipVisionEncode = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.CLIPVisionEncode
            {
                Name = builder.Nodes.GetUniqueName("AnimateClipVisionEncode"),
                ClipVision = clipVisionModel,
                Image = refForIdentity,
                Crop = "center",
            }
        );

        if (string.IsNullOrWhiteSpace(VideoInputPath))
            throw new ValidationException("Driving video is required for Wan Animate");

        var sanitizedVideoName = GetComfyVideoFileName(VideoInputPath);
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

        ImageMaskConnection? characterMask = null;
        if (UseCharacterMask)
        {
            var maskFile = GetOrCreateCharacterMask();
            var maskName = Path.GetFileName(maskFile);
            if (!maskUploadedForRun && !args.FilesToTransfer.Any(x => x.SourcePath == maskFile))
            {
                args.FilesToTransfer.Add((maskFile, $"input/{maskName}"));
                maskUploadedForRun = true;
            }
            var maskLoad = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.LoadImageMask
                {
                    Name = builder.Nodes.GetUniqueName("AnimateCharacterMask"),
                    Image = maskName,
                    Channel = "red",
                }
            );
            characterMask = maskLoad.Output;
        }
        var videoComponents = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.GetVideoComponents
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.GetVideoComponents)),
                Video = loadVideo.Output,
            }
        );

        var clipOffset = currentChunkStartFrame;
        var clipLength = currentChunkLength > 0 ? currentChunkLength : SamplerCardViewModel.Length;
        var clippedFrames = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.ImageFromBatch
            {
                Name = builder.Nodes.GetUniqueName("AnimateClipFrames"),
                Image = videoComponents.Output,
                BatchIndex = clipOffset,
                Length = clipLength,
            }
        );

        ImageNodeConnection? poseVideo = null;
        if (UsePoseTracking)
        {
            var dwPose = new NamedComfyNode(builder.Nodes.GetUniqueName("AnimateDWPose"))
            {
                ClassType = "DWPreprocessor",
                Inputs = new Dictionary<string, object?>
                {
                    ["image"] = clippedFrames.Output.Data,
                    ["detect_hand"] = "disable",
                    ["detect_body"] = "enable",
                    ["detect_face"] = "enable",
                    ["resolution"] = 512,
                    ["bbox_detector"] = "yolox_l.onnx",
                    ["pose_estimator"] = "dw-ll_ucoco_384.onnx",
                    ["scale_stick_for_xinsr_cn"] = "disable",
                },
            };
            builder.Nodes.Add(dwPose.Name, dwPose);
            poseVideo = new ImageNodeConnection { Data = new object[] { dwPose.Name, 0 } };
        }

        var animate = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.WanAnimateToVideo
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.WanAnimateToVideo)),
                Positive = positive,
                Negative = negative,
                Vae = vae,
                Width = SamplerCardViewModel.Width,
                Height = SamplerCardViewModel.Height,
                Length = clipLength,
                BatchSize = BatchSizeCardViewModel.BatchSize,
                ClipVisionOutput = clipVisionEncode.Output,
                ReferenceImage = refForIdentity,
                FaceVideo = clippedFrames.Output,
                PoseVideo = poseVideo,
                // Without background_video the node fills everything outside the character
                // mask with neutral gray (0.5) instead of the driving video frames.
                BackgroundVideo = clippedFrames.Output,
                VideoFrameOffset = 0,
                CharacterMask = characterMask,
            }
        );

        var outputFps = effectiveFps > 0 ? effectiveFps : VideoOutputSettingsCardViewModel.Fps;
        var kSampler = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.KSampler
            {
                Name = "Sampler",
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

        var trimLatent = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.TrimVideoLatent
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.TrimVideoLatent)),
                Samples = kSampler.Output,
                TrimAmount = animate.Output4,
            }
        );

        var tiledVaeDecode = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.TiledVAEDecode
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.TiledVAEDecode)),
                Samples = trimLatent.Output,
                Vae = vae,
                TileSize = 256,
                Overlap = 64,
                TemporalSize = 32,
                TemporalOverlap = 8,
            }
        );

        var saveVideo = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.SaveAnimatedMP4Advanced
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.SaveAnimatedMP4Advanced)),
                Images = tiledVaeDecode.Output,
                FilenamePrefix = "wan_animate",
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

        Logger.Info(
            $"WanAnimate: graph built - offset={clipOffset}, length={clipLength}, "
                + $"{SamplerCardViewModel.Width}x{SamplerCardViewModel.Height}, fps={outputFps}, "
                + $"ref crop preset={ReferenceCropPreset}"
        );
    }
}
