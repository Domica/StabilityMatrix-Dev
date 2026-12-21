using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.ViewModels.Inference.Modules;
using StabilityMatrix.Avalonia.Views.Inference;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

[View(typeof(InferenceWan2ImageToVideoView), IsPersistent = true)]
[RegisterScoped<InferenceWan2ImageToVideoViewModel>, ManagedService]
public class InferenceWan2ImageToVideoViewModel : InferenceWanTextToVideoViewModel
{
    public InferenceWan2ImageToVideoViewModel(
        IServiceManager<ViewModelBase> vmFactory,
        IInferenceClientManager inferenceClientManager,
        INotificationService notificationService,
        ISettingsManager settingsManager,
        RunningPackageService runningPackageService
    )
        : base(vmFactory, inferenceClientManager, notificationService, settingsManager, runningPackageService)
    {
        SelectImageCardViewModel = vmFactory.Get<SelectImageCardViewModel>();

        SamplerCardViewModel.IsDenoiseStrengthEnabled = true;
        // 704x1280 is the only bucket verified clean in local Turbo fp8 tests.
        // 512x1024 and 1280x704 drift into colour-blob corruption by frame ~30.
        SamplerCardViewModel.Width = 704;
        SamplerCardViewModel.Height = 1280;

        // Wan 2.2 TI2V 5B (e.g. Wan2.2-TI2V-5B-Q4_K_S) is a WAN22_T2V model: 48-channel
        // latents at 1/16 spatial scale. It must use Wan22ImageToVideoLatent, which encodes the
        // reference image into the first latent frames and emits a noise_mask. Building the Wan
        // 2.1 WanImageToVideo node here makes the model ignore the input image entirely.
        ((WanSamplerCardViewModel)SamplerCardViewModel).UseWan22Ti2V = true;

        // Wan 2.2 GGUF (5B/TI2V) does not need CLIP Vision; enable manually for Wan 2.1 if needed
        ModelCardViewModel.IsClipVisionEnabled = false;

        // A single monolithic VAE decode of a 48-channel 3D latent blows past system RAM
        // on a 6 GB card. Always decode in temporal tiles and offload the diffusion
        // model first. State loading clears the modules card, so this is re-applied
        // in LoadStateFromJsonObject below as well.
        EnsureTiledVae22Module();

        // Warn (but never block) when the sampler resolution leaves the one locally
        // verified-safe bucket. Controlled A/B tests: 704x1280 clean; 512x1024,
        // 1024x1024, 768x1344 and 1280x704 corrupt later frames.
        ApplySafeWan22ResolutionCommand = new RelayCommand<string>(ApplySafeWan22Resolution);
        SamplerCardViewModel.PropertyChanged += OnSamplerCardPropertyChanged;
        UpdateWan22ResolutionWarning();
    }

    private string wan22ResolutionWarning = string.Empty;

    [JsonIgnore]
    public string Wan22ResolutionWarning
    {
        get => wan22ResolutionWarning;
        private set
        {
            if (SetProperty(ref wan22ResolutionWarning, value))
            {
                OnPropertyChanged(nameof(IsWan22ResolutionWarningVisible));
            }
        }
    }

    [JsonIgnore]
    public bool IsWan22ResolutionWarningVisible => !string.IsNullOrEmpty(Wan22ResolutionWarning);

    [JsonIgnore]
    public ICommand ApplySafeWan22ResolutionCommand { get; }

    private void OnSamplerCardPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SamplerCardViewModel.Width) or nameof(SamplerCardViewModel.Height))
        {
            UpdateWan22ResolutionWarning();
        }
    }

    private void ApplySafeWan22Resolution(string? preset)
    {
        switch (preset)
        {
            case "portrait":
                SamplerCardViewModel.Width = 704;
                SamplerCardViewModel.Height = 1280;
                break;
            case "landscape":
                // Kept as an explicit opt-in: official docs list 1280x704, but local
                // A/B tests with the Turbo fp8 model corrupted later frames.
                SamplerCardViewModel.Width = 1280;
                SamplerCardViewModel.Height = 704;
                break;
        }
    }

    private void UpdateWan22ResolutionWarning()
    {
        var width = SamplerCardViewModel.Width;
        var height = SamplerCardViewModel.Height;

        if (width == 704 && height == 1280)
        {
            Wan22ResolutionWarning = string.Empty;
            return;
        }

        if (
            width == 512 && height == 1024
            || width == 1024 && height == 1024
            || width == 768 && height == 1344
            || width == 1280 && height == 704
        )
        {
            Wan22ResolutionWarning =
                $"{width}x{height} corrupted later frames in local Wan 2.2 TI2V 5B Turbo fp8 tests "
                + "(colour blobs / melting). Use the verified 704x1280 portrait bucket instead.";
            return;
        }

        if (width == 576 && height == 1024 || width == 640 && height == 1152)
        {
            Wan22ResolutionWarning =
                $"{width}x{height} is close to native but untrained for Wan 2.2 TI2V 5B. "
                + "Tested outputs had visible artefacts; prefer 704x1280 portrait.";
            return;
        }

        Wan22ResolutionWarning =
            $"{width}x{height} is off-native for Wan 2.2 TI2V 5B and may cause smearing "
            + "or colour blobs in later frames. Use 704x1280 portrait.";
    }

    public override void LoadStateFromJsonObject(JsonObject state)
    {
        base.LoadStateFromJsonObject(state);

        // Migrate the broken 512x1024 default that corrupted later frames.
        if (SamplerCardViewModel.Width == 512 && SamplerCardViewModel.Height == 1024)
        {
            SamplerCardViewModel.Width = 704;
            SamplerCardViewModel.Height = 1280;
        }

        EnsureTiledVae22Module();
    }

    private void EnsureTiledVae22Module()
    {
        var modules = SamplerCardViewModel.ModulesCardViewModel;
        var module = modules.Cards.OfType<TiledVAE22Module>().FirstOrDefault();
        if (module is null)
        {
            modules.AddModule<TiledVAE22Module>(m => m.IsEnabled = true);
            return;
        }

        // Old saved state had temporal_size = 16, which corrupts Wan 2.2's causal
        // decoder. Migrate it to the spatial-only-tiling value.
        var card = module.GetCard<TiledVAE22CardViewModel>();
        if (card.TemporalSize < 128)
        {
            card.TemporalSize = 256;
        }
    }

    [JsonPropertyName("ImageLoader")]
    public SelectImageCardViewModel SelectImageCardViewModel { get; }

    /// <inheritdoc />
    protected override void BuildPrompt(BuildPromptEventArgs args)
    {
        var applyArgs = args.ToModuleApplyStepEventArgs();
        var builder = args.Builder;

        builder.Connections.Seed = args.SeedOverride switch
        {
            { } seed => Convert.ToUInt64(seed),
            _ => Convert.ToUInt64(SeedCardViewModel.Seed),
        };

        // Load models
        ModelCardViewModel.ApplyStep(applyArgs);

        // Setup latent from image
        var imageLoad = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadImage
            {
                Name = builder.Nodes.GetUniqueName("ControlNet_LoadImage"),
                Image =
                    SelectImageCardViewModel.ImageSource?.GetHashGuidFileNameCached("Inference")
                    ?? throw new ValidationException(),
            }
        );
        builder.Connections.Primary = imageLoad.Output1;
        builder.Connections.PrimarySize = SelectImageCardViewModel.CurrentBitmapSize;

        BatchSizeCardViewModel.ApplyStep(applyArgs);

        SelectImageCardViewModel.ApplyStep(applyArgs);

        PromptCardViewModel.ApplyStep(applyArgs);

        // Optional Florence2 auto-prompt (shared with Wan 2.1 I2V): when the positive prompt is blank,
        // caption the reference image with Florence2 and feed that caption into the positive
        // CLIPTextEncode. Only the prompt text changes; the Wan 2.2 TI2V latent conditioning from
        // start_image stays intact. Opt-in - requires the Florence2 custom node pack in ComfyUI.
        ApplyFlorence2AutoPromptIfEnabled(builder, imageLoad);

        SamplerCardViewModel.ApplyStep(applyArgs);

        applyArgs.InvokeAllPreOutputActions();

        // Animated webp output
        VideoOutputSettingsCardViewModel.ApplyStep(applyArgs);
    }

    /// <inheritdoc />
    protected override IEnumerable<ImageSource> GetInputImages()
    {
        if (SelectImageCardViewModel.ImageSource is { } image)
        {
            yield return image;
        }
    }
}
