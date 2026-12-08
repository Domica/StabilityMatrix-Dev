using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls;
using StabilityMatrix.Avalonia.Languages;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Models.Inference;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.ViewModels.Inference.Modules;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Models.Api.Comfy.NodeTypes;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Inference;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

[View(typeof(ModelCard))]
[ManagedService]
[RegisterTransient<ModelCardViewModel>]
public partial class ModelCardViewModel(
    IInferenceClientManager clientManager,
    IServiceManager<ViewModelBase> vmFactory,
    TabContext tabContext
) : LoadableViewModelBase, IParametersLoadableState, IComfyStep
{
    [ObservableProperty]
    private HybridModelFile? selectedModel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGguf), nameof(ShowPrecisionSelection))]
    private HybridModelFile? selectedUnetModel;

    [ObservableProperty]
    private bool isRefinerSelectionEnabled;

    [ObservableProperty]
    private bool showRefinerOption = true;

    [ObservableProperty]
    private HybridModelFile? selectedRefiner = HybridModelFile.None;

    [ObservableProperty]
    private HybridModelFile? selectedVae = HybridModelFile.Default;

    [ObservableProperty]
    private bool isVaeSelectionEnabled;

    [ObservableProperty]
    private bool disableSettings;

    [ObservableProperty]
    private bool isClipSkipEnabled;

    [NotifyDataErrorInfo]
    [ObservableProperty]
    [Range(1, 24)]
    private int clipSkip = 1;

    [ObservableProperty]
    private bool isExtraNetworksEnabled;

    [ObservableProperty]
    private bool isModelLoaderSelectionEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStandaloneModelLoader))]
    private ModelLoader selectedModelLoader;

    [ObservableProperty]
    private HybridModelFile? selectedClip1;

    [ObservableProperty]
    private HybridModelFile? selectedClip2;

    [ObservableProperty]
    private HybridModelFile? selectedClip3;

    [ObservableProperty]
    private HybridModelFile? selectedClip4;

    [ObservableProperty]
    private HybridModelFile? autoSuggestedOutpaintModel;

    [ObservableProperty]
    private bool showModelSwitchHint;

    public bool ModelNotRecommendedForOutpaint =>
        SelectedModel is not null && HasPoseCompletionBias(SelectedModel);

    public string AutoSuggestedModelHint =>
        AutoSuggestedOutpaintModel is null
            ? string.Empty
            : $"Recommended alternative for outpaint: {AutoSuggestedOutpaintModel.ShortDisplayName}";

    public string ModelPickerTooltip =>
        $"""
            ⭐ Recommended Models for Outpaint
            • Realistic Vision 5.1 (best SD 1.5)
            • RealVis XL 3.0 (best SDXL)
            • AbsoluteReality v1.8 (best for people)

            🌄 Landscapes: RV 5.1, RealVis XL 3.0
            👤 People: AbsoluteReality v1.8, RV 5.1
            🏙️ Architecture: RV 5.1, RealVis XL 3.0

            ✔ Outpaint Models: RV 5.1, RealVis XL 3.0, AbsoluteReality
            ✔ Inpaint Models: RV 6.0 Hyper-Inpaint, RV 5.1 Inpainting

            ⭐ Prompt Injection Strength:
            • Landscapes: 0.80–1.00
            • People: 0.50–0.70
            • Creative: 0.90–1.00
            • Small outpaints: 0.40–0.60
            • Recommended default: 0.85

            🔥 Recommended for this image:
            {AutoSuggestedModelLabel}
            """;

    public string AutoSuggestedModelLabel =>
        AutoSuggestedOutpaintModel?.ShortDisplayName ?? "Realistic Vision V5.1";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSd3Clip), nameof(IsHiDreamClip))]
    private string? selectedClipType;

    [ObservableProperty]
    private string? selectedDType;

    [ObservableProperty]
    private bool enableModelLoaderSelection = true;

    [ObservableProperty]
    private bool isClipModelSelectionEnabled;

    [ObservableProperty]
    private double shift = 3.0d;

    public List<string> WeightDTypes { get; set; } = ["default", "fp8_e4m3fn", "fp8_e5m2"];
    public List<string> ClipTypes { get; set; } = ["flux", "sd3", "HiDream", "moss_image", "krea2"];

    public StackEditableCardViewModel ExtraNetworksStackCardViewModel { get; } =
        new(vmFactory) { Title = Resources.Label_ExtraNetworks, AvailableModules = [typeof(LoraModule)] };

    public IInferenceClientManager ClientManager { get; } = clientManager;

    public List<ModelLoader> ModelLoaders { get; } =
        Enum.GetValues<ModelLoader>().Except([ModelLoader.Gguf]).ToList();

    public bool IsStandaloneModelLoader => SelectedModelLoader is ModelLoader.Unet;
    public bool ShowPrecisionSelection => SelectedModelLoader is ModelLoader.Unet && !IsGguf;
    public bool IsSd3Clip => SelectedClipType == "sd3";
    public bool IsHiDreamClip => SelectedClipType == "HiDream";
    public bool IsGguf => SelectedUnetModel?.RelativePath.EndsWith("gguf") ?? false;

    protected override void OnInitialLoaded()
    {
        base.OnInitialLoaded();
        ExtraNetworksStackCardViewModel.CardAdded += ExtraNetworksStackCardViewModelOnCardAdded;
    }

    public override void OnUnloaded()
    {
        base.OnUnloaded();
        ExtraNetworksStackCardViewModel.CardAdded -= ExtraNetworksStackCardViewModelOnCardAdded;
    }

    private void ExtraNetworksStackCardViewModelOnCardAdded(object? sender, LoadableViewModelBase e)
    {
        OnSelectedModelChanged(SelectedModel);
    }

    [RelayCommand]
    private static async Task OnConfigClickAsync()
    {
        await DialogHelper
            .CreateMarkdownDialog(
                """
                You can use a config (.yaml) file to load a model with specific settings.

                Place the config file next to the model file with the same name:
                ```md
                Models/
                    StableDiffusion/
                        my_model.safetensors
                        my_model.yaml <-
                ```
                """,
                "Using Model Configs",
                TextEditorPreset.Console
            )
            .ShowAsync();
    }

    public async Task<bool> ValidateModel()
    {
        if (IsStandaloneModelLoader && SelectedUnetModel != null)
            return true;

        if (!IsStandaloneModelLoader && SelectedModel != null)
            return true;

        var dialog = DialogHelper.CreateMarkdownDialog(
            "Please select a model to continue.",
            "No Model Selected"
        );
        await dialog.ShowAsync();
        return false;
    }

    private static ComfyTypedNodeBase<
        ModelNodeConnection,
        ClipNodeConnection,
        VAENodeConnection
    > GetDefaultModelLoader(ModuleApplyStepEventArgs e, string nodeName, HybridModelFile model)
    {
        // Check if config
        if (model.Local?.ConfigFullPath is { } configPath)
        {
            // We'll need to upload the config file to `models/configs` later
            var uploadConfigPath = e.AddFileTransferToConfigs(configPath);

            return new ComfyNodeBuilder.CheckpointLoader
            {
                Name = nodeName,
                // Only the file name is needed
                ConfigName = Path.GetFileName(uploadConfigPath),
                CkptName = model.RelativePath,
            };
        }

        // Simple loader if no config
        return new ComfyNodeBuilder.CheckpointLoaderSimple { Name = nodeName, CkptName = model.RelativePath };
    }

    /// <inheritdoc />
    public virtual void ApplyStep(ModuleApplyStepEventArgs e)
    {
        // Auto-detect Z-Image and switch to Unet loader
        if (
            SelectedModel?.Local?.SharedFolderType is SharedFolderType.DiffusionModels
            && (SelectedModel.Local.IsZImageArchitecture || SelectedModel.RelativePath.IsZImageModel())
        )
        {
            SelectedModelLoader = ModelLoader.Unet;
            SelectedUnetModel = SelectedModel;
            SelectedModel = null;

            // Enable required settings for Z-Image
            if (!IsVaeSelectionEnabled)
                IsVaeSelectionEnabled = true;

            if (!IsClipModelSelectionEnabled)
                IsClipModelSelectionEnabled = true;

            // Set CLIP type to sd3 (works with single CLIP)
            if (string.IsNullOrEmpty(SelectedClipType))
                SelectedClipType = "sd3";

            // Auto-select Qwen CLIP if available and not already selected
            if (SelectedClip1 == null || SelectedClip1.IsNone)
            {
                var qwenClip = ClientManager.ClipModels.FirstOrDefault(c =>
                    c.RelativePath.Contains("qwen", StringComparison.OrdinalIgnoreCase)
                    || c.RelativePath.Contains("Qwen", StringComparison.Ordinal)
                );

                if (qwenClip != null)
                    SelectedClip1 = qwenClip;
            }

            // Auto-select Z-Image VAE if available and not already selected
            if (SelectedVae == null || SelectedVae.IsDefault)
            {
                var zimageVae = ClientManager.VaeModels.FirstOrDefault(v =>
                    v.RelativePath.Contains("z_ae", StringComparison.OrdinalIgnoreCase)
                    || v.RelativePath.Contains("ae.safetensors", StringComparison.OrdinalIgnoreCase)
                );

                if (zimageVae != null)
                    SelectedVae = zimageVae;
            }
        }

        // Auto-detect Flux 2 VAE and switch to Unet loader
        if (
            SelectedModel?.Local?.SharedFolderType is SharedFolderType.DiffusionModels
            && SelectedModel.Local.IsFlux2VaeArchitecture
        )
        {
            SelectedModelLoader = ModelLoader.Unet;
            SelectedUnetModel = SelectedModel;
            SelectedModel = null;

            // Enable required settings for Flux 2 VAE
            if (!IsVaeSelectionEnabled)
                IsVaeSelectionEnabled = true;

            if (!IsClipModelSelectionEnabled)
                IsClipModelSelectionEnabled = true;

            // Set CLIP type to moss_image (MOSS-Image uses Qwen3.5 via single CLIPLoader)
            if (string.IsNullOrEmpty(SelectedClipType))
                SelectedClipType = "moss_image";

            // Auto-select Flux VAE if available and not already selected
            if (SelectedVae == null || SelectedVae.IsDefault)
            {
                var fluxVae = ClientManager.VaeModels.FirstOrDefault(v =>
                    v.RelativePath.Contains("ae.safetensors", StringComparison.OrdinalIgnoreCase)
                    || v.RelativePath.Contains("flux", StringComparison.OrdinalIgnoreCase)
                );

                if (fluxVae != null)
                    SelectedVae = fluxVae;
            }

            // Always switch to the official Qwen3.5 safetensors encoder for MOSS-Image
            // when the current one is not a Qwen3.5. A previously selected encoder
            // (e.g. Qwen3-VL from Krea 2, hidden size 2560) has the wrong hidden size
            // and crashes the MOSS text_embedder projection which expects 4096.
            // Prefer the official MOSS safetensors TE; a generic Qwen3.5 GGUF is not a
            // valid MOSS encoder and yields unprompted collage images.
            if (SelectedClip1 is null or { IsNone: true } || !IsQwen35Clip(SelectedClip1))
            {
                var qwenClip = GetMossQwen35Clip();
                if (qwenClip != null)
                    SelectedClip1 = qwenClip;
            }
        }

        // Auto-detect Krea 2 (K2) and switch to the UNET loader. Krea 2 is a
        // diffusion model + Qwen3-VL text encoder + Qwen Image VAE setup, not a
        // regular checkpoint.
        var isKrea2 =
            SelectedModel?.Local?.IsKrea2Architecture == true
            || SelectedModel?.RelativePath.IsKrea2Model() == true
            || SelectedModel?.Local?.ConnectedModelInfo?.BaseModel?.Contains(
                "Krea 2",
                StringComparison.OrdinalIgnoreCase
            ) == true;

        if (SelectedModel?.Local?.SharedFolderType is SharedFolderType.DiffusionModels && isKrea2)
        {
            SelectedModelLoader = ModelLoader.Unet;
            SelectedUnetModel = SelectedModel;
            SelectedModel = null;

            if (!IsVaeSelectionEnabled)
                IsVaeSelectionEnabled = true;

            if (!IsClipModelSelectionEnabled)
                IsClipModelSelectionEnabled = true;

            // Krea 2 always uses the dedicated CLIP type; the generic sd3 type
            // produces conditioning with the wrong dimensions.
            SelectedClipType = "krea2";

            // Krea 2 needs Qwen3-VL-4B, not the plain Qwen3-4B used by other nodes.
            // Always switch to a matching encoder when one exists, otherwise a
            // previously selected Z-Image/MOSS encoder would silently be reused.
            var kreaClips = ClientManager
                .ClipModels.Where(c =>
                {
                    var name = Path.GetFileName(c.RelativePath);
                    return name.Contains("qwen3vl", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("qwen3-vl", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("qwen3_vl", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

            var qwenClip =
                kreaClips.FirstOrDefault(c =>
                    !c.RelativePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                ) ?? kreaClips.FirstOrDefault();

            if (qwenClip != null)
                SelectedClip1 = qwenClip;

            // Krea 2 uses the Qwen Image VAE.
            var kreaVae =
                ClientManager.VaeModels.FirstOrDefault(v =>
                    v.RelativePath.Contains("qwen_image_vae", StringComparison.OrdinalIgnoreCase)
                )
                ?? ClientManager.VaeModels.FirstOrDefault(v =>
                    v.RelativePath.Contains("qwen", StringComparison.OrdinalIgnoreCase)
                    && v.RelativePath.Contains("vae", StringComparison.OrdinalIgnoreCase)
                );

            if (kreaVae != null)
                SelectedVae = kreaVae;
        }

        // Auto-detect MOSS-Image and switch to the UNET loader. MOSS-Image is a
        // diffusion model + Qwen3.5 text encoder + Flux 2 VAE setup, not a regular
        // checkpoint, so it has to be reachable from the main model list too.
        var isMossImage =
            SelectedModel?.Local?.IsMossImageArchitecture == true
            || SelectedModel?.RelativePath.IsMossImageModel() == true;

        if (SelectedModel?.Local?.SharedFolderType is SharedFolderType.DiffusionModels && isMossImage)
        {
            SelectedModelLoader = ModelLoader.Unet;
            SelectedUnetModel = SelectedModel;
            SelectedModel = null;

            if (!IsVaeSelectionEnabled)
                IsVaeSelectionEnabled = true;

            if (!IsClipModelSelectionEnabled)
                IsClipModelSelectionEnabled = true;

            // MOSS-Image uses the Qwen3.5 encoder through a single CLIPLoader.
            SelectedClipType = "moss_image";

            // Always switch to the official Qwen3.5 safetensors encoder when one
            // exists. A previously selected encoder (e.g. Qwen3-VL from Krea 2,
            // hidden size 2560) has the wrong hidden size and crashes the MOSS
            // text_embedder projection which expects 4096.
            var mossClip = GetMossQwen35Clip();
            if (mossClip != null)
                SelectedClip1 = mossClip;

            // MOSS-Image uses the Flux 2 VAE.
            var mossVae =
                ClientManager.VaeModels.FirstOrDefault(v =>
                    v.RelativePath.Contains("flux2-vae", StringComparison.OrdinalIgnoreCase)
                )
                ?? ClientManager.VaeModels.FirstOrDefault(v =>
                    v.RelativePath.Contains("ae.safetensors", StringComparison.OrdinalIgnoreCase)
                )
                ?? ClientManager.VaeModels.FirstOrDefault(v =>
                    v.RelativePath.Contains("flux", StringComparison.OrdinalIgnoreCase)
                );

            if (mossVae != null)
                SelectedVae = mossVae;
        }

        if (SelectedModelLoader is ModelLoader.Default or ModelLoader.Nf4)
        {
            SetupDefaultModelLoader(e);
        }
        else // UNET/GGUF UNET workflow
        {
            SetupStandaloneModelLoader(e);
        }

        // ... rest of the method stays the same
        // Clip skip all models if enabled
        if (IsClipSkipEnabled)
        {
            foreach (var (modelName, model) in e.Builder.Connections.Models)
            {
                if (model.Clip is not { } modelClip)
                    continue;

                var clipSetLastLayer = e.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.CLIPSetLastLayer
                    {
                        Name = $"CLIP_Skip_{modelName}",
                        Clip = modelClip,
                        // Need to convert to negative indexing from (1 to 24) to (-1 to -24)
                        StopAtClipLayer = -ClipSkip,
                    }
                );

                model.Clip = clipSetLastLayer.Output;
            }
        }

        // Load extra networks if enabled
        if (IsExtraNetworksEnabled)
        {
            ExtraNetworksStackCardViewModel.ApplyStep(e);
        }
    }

    /// <inheritdoc />
    public override JsonObject SaveStateToJsonObject()
    {
        return SerializeModel(
            new ModelCardModel
            {
                SelectedModelName = IsStandaloneModelLoader
                    ? SelectedUnetModel?.RelativePath
                    : SelectedModel?.RelativePath,
                SelectedVaeName = SelectedVae?.RelativePath,
                SelectedRefinerName = SelectedRefiner?.RelativePath,
                ClipSkip = ClipSkip,
                IsVaeSelectionEnabled = IsVaeSelectionEnabled,
                IsRefinerSelectionEnabled = IsRefinerSelectionEnabled,
                IsClipSkipEnabled = IsClipSkipEnabled,
                IsExtraNetworksEnabled = IsExtraNetworksEnabled,
                IsModelLoaderSelectionEnabled = IsModelLoaderSelectionEnabled,
                SelectedClip1Name = SelectedClip1?.RelativePath,
                SelectedClip2Name = SelectedClip2?.RelativePath,
                SelectedClip3Name = SelectedClip3?.RelativePath,
                SelectedClip4Name = SelectedClip4?.RelativePath,
                SelectedClipType = SelectedClipType,
                IsClipModelSelectionEnabled = IsClipModelSelectionEnabled,
                ModelLoader = SelectedModelLoader,
                ShowRefinerOption = ShowRefinerOption,
                ExtraNetworks = ExtraNetworksStackCardViewModel.SaveStateToJsonObject(),
            }
        );
    }

    /// <inheritdoc />
    public override void LoadStateFromJsonObject(JsonObject state)
    {
        var model = DeserializeModel<ModelCardModel>(state);

        // uwu 123
        // :thinknom:
        // :thinkcode:
        SelectedModelLoader = model.ModelLoader is ModelLoader.Gguf ? ModelLoader.Unet : model.ModelLoader;

        if (SelectedModelLoader is ModelLoader.Unet)
        {
            SelectedUnetModel = model.SelectedModelName is null
                ? null
                : ClientManager.UnetModels.FirstOrDefault(x => x.RelativePath == model.SelectedModelName);
        }
        else
        {
            SelectedModel = model.SelectedModelName is null
                ? null
                : ClientManager.Models.FirstOrDefault(x => x.RelativePath == model.SelectedModelName);
        }

        SelectedVae = model.SelectedVaeName is null
            ? HybridModelFile.Default
            : ClientManager.VaeModels.FirstOrDefault(x => x.RelativePath == model.SelectedVaeName);

        SelectedRefiner = model.SelectedRefinerName is null
            ? HybridModelFile.None
            : ClientManager.Models.FirstOrDefault(x => x.RelativePath == model.SelectedRefinerName);

        SelectedClip1 = model.SelectedClip1Name is null
            ? HybridModelFile.None
            : ClientManager.ClipModels.FirstOrDefault(x => x.RelativePath == model.SelectedClip1Name);

        SelectedClip2 = model.SelectedClip2Name is null
            ? HybridModelFile.None
            : ClientManager.ClipModels.FirstOrDefault(x => x.RelativePath == model.SelectedClip2Name);

        SelectedClip3 = model.SelectedClip3Name is null
            ? HybridModelFile.None
            : ClientManager.ClipModels.FirstOrDefault(x => x.RelativePath == model.SelectedClip3Name);

        SelectedClip4 = model.SelectedClip4Name is null
            ? HybridModelFile.None
            : ClientManager.ClipModels.FirstOrDefault(x => x.RelativePath == model.SelectedClip4Name);

        SelectedClipType = model.SelectedClipType;

        ClipSkip = model.ClipSkip;

        IsVaeSelectionEnabled = model.IsVaeSelectionEnabled;
        IsRefinerSelectionEnabled = model.IsRefinerSelectionEnabled;
        ShowRefinerOption = model.ShowRefinerOption;
        IsClipSkipEnabled = model.IsClipSkipEnabled;
        IsExtraNetworksEnabled = model.IsExtraNetworksEnabled;
        IsModelLoaderSelectionEnabled = model.IsModelLoaderSelectionEnabled;
        IsClipModelSelectionEnabled = model.IsClipModelSelectionEnabled;

        if (model.ExtraNetworks is not null)
        {
            ExtraNetworksStackCardViewModel.LoadStateFromJsonObject(model.ExtraNetworks);
        }
    }

    /// <inheritdoc />
    public void LoadStateFromParameters(GenerationParameters parameters)
    {
        if (parameters.ModelName is not { } paramsModelName)
            return;

        var currentModels = ClientManager.Models.Concat(ClientManager.UnetModels).ToList();
        var currentExtraNetworks = ClientManager.LoraModels.ToList();

        HybridModelFile? model;

        // First try hash match
        if (parameters.ModelHash is not null)
        {
            model = currentModels.FirstOrDefault(m =>
                m.Local?.ConnectedModelInfo?.Hashes.SHA256 is { } sha256
                && sha256.StartsWith(parameters.ModelHash, StringComparison.InvariantCultureIgnoreCase)
            );
        }
        else if (parameters.ModelVersionId is not null)
        {
            model = currentModels.FirstOrDefault(m =>
                m.Local?.ConnectedModelInfo?.VersionId == parameters.ModelVersionId
            );
        }
        else
        {
            // Name matches
            model = currentModels.FirstOrDefault(m => m.RelativePath.EndsWith(paramsModelName));
            model ??= currentModels.FirstOrDefault(m => m.ShortDisplayName.StartsWith(paramsModelName));
        }

        ExtraNetworksStackCardViewModel.Clear();

        if (parameters.ExtraNetworkModelVersionIds is not null)
        {
            IsExtraNetworksEnabled = true;

            foreach (var versionId in parameters.ExtraNetworkModelVersionIds)
            {
                var module = ExtraNetworksStackCardViewModel.AddModule<LoraModule>();
                module.GetCard<ExtraNetworkCardViewModel>().SelectedModel =
                    currentExtraNetworks.FirstOrDefault(m =>
                        m.Local?.ConnectedModelInfo?.VersionId == versionId
                    );
                module.IsEnabled = true;
            }
        }

        if (model is null)
            return;

        if (model.Local?.SharedFolderType is SharedFolderType.DiffusionModels)
        {
            SelectedUnetModel = model;
        }
        else
        {
            SelectedModel = model;
        }
    }

    /// <inheritdoc />
    public GenerationParameters SaveStateToParameters(GenerationParameters parameters)
    {
        if (IsStandaloneModelLoader)
        {
            return parameters with
            {
                ModelName = SelectedUnetModel?.FileName,
                ModelHash = SelectedUnetModel?.Local?.ConnectedModelInfo?.Hashes.SHA256,
            };
        }

        return parameters with
        {
            ModelName = SelectedModel?.FileName,
            ModelHash = SelectedModel?.Local?.ConnectedModelInfo?.Hashes.SHA256,
        };
    }

    partial void OnSelectedModelLoaderChanged(ModelLoader value)
    {
        if (value is ModelLoader.Unet)
        {
            if (!IsVaeSelectionEnabled)
                IsVaeSelectionEnabled = true;

            if (!IsClipModelSelectionEnabled)
                IsClipModelSelectionEnabled = true;
        }
    }

    partial void OnSelectedModelChanged(HybridModelFile? value)
    {
        tabContext.SelectedModel = value;

        if (IsExtraNetworksEnabled)
        {
            foreach (var card in ExtraNetworksStackCardViewModel.Cards)
            {
                if (card is not LoraModule loraModule)
                    continue;

                if (loraModule.GetCard<ExtraNetworkCardViewModel>() is not { } cardViewModel)
                    continue;

                cardViewModel.SelectedBaseModel = value;
            }
        }

        if (value is null)
        {
            ShowModelSwitchHint = false;
            AutoSuggestedOutpaintModel = null;
            return;
        }

        if (HasPoseCompletionBias(value))
        {
            AutoSuggestedOutpaintModel = FindRecommendedOutpaintModel();
            ShowModelSwitchHint = AutoSuggestedOutpaintModel is not null;
        }
        else
        {
            ShowModelSwitchHint = false;
            AutoSuggestedOutpaintModel = null;
        }
    }

    partial void OnSelectedUnetModelChanged(HybridModelFile? value) => OnSelectedModelChanged(value);

    // ------------------------------------------------------------
    //  Outpaint Model Recommendation Helpers
    // ------------------------------------------------------------
    private bool HasPoseCompletionBias(HybridModelFile model)
    {
        var name = (model.ShortDisplayName ?? model.RelativePath ?? string.Empty).ToLowerInvariant();

        string[] risky = ["realistic vision v6", "rv6", "v6.0", "hyper-inpaint", "inpainting", "b1"];

        return risky.Any(name.Contains);
    }

    private HybridModelFile? FindRecommendedOutpaintModel()
    {
        var rv51 = ClientManager.Models.FirstOrDefault(m =>
            (m.ShortDisplayName ?? m.RelativePath ?? string.Empty).Contains(
                "Realistic Vision V5.1",
                StringComparison.InvariantCultureIgnoreCase
            )
        );

        if (rv51 is not null)
            return rv51;

        var rv5 = ClientManager.Models.FirstOrDefault(m =>
            (m.ShortDisplayName ?? m.RelativePath ?? string.Empty).Contains(
                "Realistic Vision V5",
                StringComparison.InvariantCultureIgnoreCase
            )
        );

        return rv5;
    }

    /// <summary>
    /// Picks the best Qwen3.5 text encoder for MOSS-Image. The official safetensors
    /// TE is preferred; a GGUF is only a last resort because a generic Qwen3.5 GGUF
    /// is not a valid MOSS encoder and yields unprompted collage images.
    /// </summary>
    private HybridModelFile? GetMossQwen35Clip()
    {
        var mossQwenClips = ClientManager
            .ClipModels.Where(c =>
                c.RelativePath.Contains("qwen", StringComparison.OrdinalIgnoreCase)
                && c.RelativePath.Contains("3.5", StringComparison.Ordinal)
            )
            .ToList();

        return mossQwenClips.FirstOrDefault(c =>
                !c.RelativePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            )
            ?? mossQwenClips.FirstOrDefault()
            ?? ClientManager.ClipModels.FirstOrDefault(c =>
                c.RelativePath.Contains("qwen", StringComparison.OrdinalIgnoreCase)
            );
    }

    /// <summary>
    /// True when the given clip is a Qwen3.5 encoder (MOSS-Image requires Qwen3.5,
    /// hidden size 4096 - e.g. Qwen3-VL 4B with hidden size 2560 crashes the
    /// text_embedder projection).
    /// </summary>
    private static bool IsQwen35Clip(HybridModelFile? clip) =>
        clip is { IsNone: false }
        && clip.RelativePath.Contains("qwen", StringComparison.OrdinalIgnoreCase)
        && clip.RelativePath.Contains("3.5", StringComparison.Ordinal);

    private void SetupStandaloneModelLoader(ModuleApplyStepEventArgs e)
    {
        if (SelectedModelLoader is ModelLoader.Unet && IsGguf)
        {
            var checkpointLoader = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.UnetLoaderGGUF
                {
                    Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.UNETLoader)),
                    UnetName =
                        SelectedUnetModel?.RelativePath
                        ?? throw new ValidationException("Model not selected"),
                }
            );
            e.Builder.Connections.Base.Model = checkpointLoader.Output;
        }
        else
        {
            var checkpointLoader = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.UNETLoader
                {
                    Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.UNETLoader)),
                    UnetName =
                        SelectedUnetModel?.RelativePath
                        ?? throw new ValidationException("Model not selected"),
                    WeightDtype = SelectedDType ?? "default",
                }
            );
            e.Builder.Connections.Base.Model = checkpointLoader.Output;
        }

        if (SelectedModelLoader is ModelLoader.Unet && IsHiDreamClip)
        {
            var modelSamplingSd3 = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ModelSamplingSD3
                {
                    Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.ModelSamplingSD3)),
                    Model = e.Builder.Connections.Base.Model,
                    Shift = Shift,
                }
            );

            e.Builder.Connections.Base.Model = modelSamplingSd3.Output;
        }

        var vaeLoader = e.Nodes.AddTypedNode(
            new ComfyNodeBuilder.VAELoader
            {
                Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.VAELoader)),
                VaeName = SelectedVae?.RelativePath ?? throw new ValidationException("No VAE Selected"),
            }
        );
        e.Builder.Connections.Base.VAE = vaeLoader.Output;

        if (SelectedClipType == "flux")
        {
            // DualCLIPLoader
            var clipLoader = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.DualCLIPLoader
                {
                    Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.DualCLIPLoader)),
                    ClipName1 =
                        SelectedClip1?.RelativePath ?? throw new ValidationException("No Clip1 Selected"),
                    ClipName2 =
                        SelectedClip2?.RelativePath ?? throw new ValidationException("No Clip2 Selected"),
                    Type = SelectedClipType ?? throw new ValidationException("No Clip Type Selected"),
                }
            );
            e.Builder.Connections.Base.Clip = clipLoader.Output;
        }
        else if (SelectedClipType == "moss_image")
        {
            // MOSS-Image uses a single Qwen3.5 text encoder.
            // - safetensors -> stock CLIPLoader (natively supported by ComfyUI core)
            // - gguf        -> CLIPLoaderGGUF (requires ComfyUI-GGUF with qwen35 support)
            if (SelectedClip1 is { IsNone: false })
            {
                var isGgufClip = SelectedClip1.RelativePath.EndsWith(
                    ".gguf",
                    StringComparison.OrdinalIgnoreCase
                );

                ClipNodeConnection clipConnection;

                if (isGgufClip)
                {
                    var clipLoader = e.Nodes.AddTypedNode(
                        new ComfyNodeBuilder.CLIPLoaderGGUF
                        {
                            Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.CLIPLoaderGGUF)),
                            ClipName = SelectedClip1.RelativePath,
                            Type = "moss_image",
                        }
                    );
                    clipConnection = clipLoader.Output;
                }
                else
                {
                    var clipLoader = e.Nodes.AddTypedNode(
                        new ComfyNodeBuilder.CLIPLoader
                        {
                            Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.CLIPLoader)),
                            ClipName = SelectedClip1.RelativePath,
                            Type = "moss_image",
                        }
                    );
                    clipConnection = clipLoader.Output;
                }

                e.Builder.Connections.Base.Clip = clipConnection;
            }
            else
            {
                throw new ValidationException("No Clip1 Selected");
            }
        }
        else if (SelectedClipType == "krea2")
        {
            if (SelectedClip1 is not { IsNone: false })
            {
                throw new ValidationException("Krea 2 requires a Qwen3-VL text encoder");
            }

            SetupClipLoadersGGUF(e);
        }
        else
        {
            SetupClipLoadersGGUF(e); //Z-image and HiDream
        }
    }

    private void SetupDefaultModelLoader(ModuleApplyStepEventArgs e)
    {
        // Load base checkpoint
        var loaderNode =
            SelectedModelLoader is ModelLoader.Default
                ? GetDefaultModelLoader(
                    e,
                    "CheckpointLoader_Base",
                    SelectedModel ?? throw new ValidationException("Model not selected")
                )
                : new ComfyNodeBuilder.CheckpointLoaderNF4
                {
                    Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.CheckpointLoaderNF4)),
                    CkptName =
                        SelectedModel?.RelativePath ?? throw new ValidationException("Model not selected"),
                };

        var baseLoader = e.Nodes.AddTypedNode(loaderNode);

        e.Builder.Connections.Base.Model = baseLoader.Output1;
        e.Builder.Connections.Base.VAE = baseLoader.Output3;

        if (IsClipModelSelectionEnabled)
        {
            SetupClipLoaders(e);
        }
        else
        {
            e.Builder.Connections.Base.Clip = baseLoader.Output2;
        }

        // Load refiner if enabled
        if (IsRefinerSelectionEnabled && SelectedRefiner is { IsNone: false })
        {
            var refinerLoader = e.Nodes.AddTypedNode(
                GetDefaultModelLoader(
                    e,
                    "CheckpointLoader_Refiner",
                    SelectedRefiner ?? throw new ValidationException("Refiner Model enabled but not selected")
                )
            );

            e.Builder.Connections.Refiner.Model = refinerLoader.Output1;
            e.Builder.Connections.Refiner.Clip = refinerLoader.Output2;
            e.Builder.Connections.Refiner.VAE = refinerLoader.Output3;
        }

        // Load VAE override if enabled
        if (IsVaeSelectionEnabled && SelectedVae is { IsNone: false, IsDefault: false })
        {
            var vaeLoader = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.VAELoader
                {
                    Name = "VAELoader",
                    VaeName =
                        SelectedVae?.RelativePath
                        ?? throw new ValidationException("VAE enabled but not selected"),
                }
            );

            e.Builder.Connections.PrimaryVAE = vaeLoader.Output;
        }
    }

    private void SetupClipLoaders(ModuleApplyStepEventArgs e)
    {
        if (
            SelectedClip4 is { IsNone: false }
            && SelectedClip3 is { IsNone: false }
            && SelectedClip2 is { IsNone: false }
            && SelectedClip1 is { IsNone: false }
        )
        {
            var clipLoader = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.QuadrupleCLIPLoader
                {
                    Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.QuadrupleCLIPLoader)),
                    ClipName1 =
                        SelectedClip1?.RelativePath ?? throw new ValidationException("No Clip1 Selected"),
                    ClipName2 =
                        SelectedClip2?.RelativePath ?? throw new ValidationException("No Clip2 Selected"),
                    ClipName3 =
                        SelectedClip3?.RelativePath ?? throw new ValidationException("No Clip3 Selected"),
                    ClipName4 =
                        SelectedClip4?.RelativePath ?? throw new ValidationException("No Clip4 Selected"),
                }
            );
            e.Builder.Connections.Base.Clip = clipLoader.Output;
        }
        else if (
            SelectedClip3 is { IsNone: false }
            && SelectedClip2 is { IsNone: false }
            && SelectedClip1 is { IsNone: false }
        )
        {
            var clipLoader = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.TripleCLIPLoader
                {
                    Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.TripleCLIPLoader)),
                    ClipName1 =
                        SelectedClip1?.RelativePath ?? throw new ValidationException("No Clip1 Selected"),
                    ClipName2 =
                        SelectedClip2?.RelativePath ?? throw new ValidationException("No Clip2 Selected"),
                    ClipName3 =
                        SelectedClip3?.RelativePath ?? throw new ValidationException("No Clip3 Selected"),
                }
            );
            e.Builder.Connections.Base.Clip = clipLoader.Output;
        }
        else if (SelectedClip2 is { IsNone: false } && SelectedClip1 is { IsNone: false })
        {
            var clipLoader = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.DualCLIPLoader
                {
                    Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.DualCLIPLoader)),
                    ClipName1 =
                        SelectedClip1?.RelativePath ?? throw new ValidationException("No Clip1 Selected"),
                    ClipName2 =
                        SelectedClip2?.RelativePath ?? throw new ValidationException("No Clip2 Selected"),
                    Type = SelectedClipType ?? throw new ValidationException("No Clip Type Selected"),
                }
            );
            e.Builder.Connections.Base.Clip = clipLoader.Output;
        }
        else if (SelectedClip1 is { IsNone: false })
        {
            var clipLoader = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.CLIPLoader()
                {
                    Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.CLIPLoader)),
                    ClipName =
                        SelectedClip1?.RelativePath ?? throw new ValidationException("No Clip1 Selected"),
                    Type = SelectedClipType ?? throw new ValidationException("No Clip Type Selected"),
                }
            );
            e.Builder.Connections.Base.Clip = clipLoader.Output;
        }
    }

    private void SetupClipLoadersGGUF(ModuleApplyStepEventArgs e)
    {
        var isGgufClip =
            SelectedClip1?.RelativePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ?? false;

        if (SelectedClip1 is { IsNone: false })
        {
            if (isGgufClip)
            {
                var clipLoader = e.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.CLIPLoaderGGUF
                    {
                        Name = e.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.CLIPLoaderGGUF)),
                        ClipName = SelectedClip1.RelativePath,
                        Type = SelectedClipType ?? "sd3",
                    }
                );
                e.Builder.Connections.Base.Clip = clipLoader.Output;
            }
            else
            {
                SetupClipLoaders(e);
            }
        }
    }

    internal class ModelCardModel
    {
        public string? SelectedModelName { get; init; }
        public string? SelectedRefinerName { get; init; }
        public string? SelectedVaeName { get; init; }
        public string? SelectedClip1Name { get; init; }
        public string? SelectedClip2Name { get; init; }
        public string? SelectedClip3Name { get; init; }
        public string? SelectedClip4Name { get; init; }
        public string? SelectedClipType { get; init; }
        public ModelLoader ModelLoader { get; init; }
        public int ClipSkip { get; init; } = 1;

        public bool IsVaeSelectionEnabled { get; init; }
        public bool IsRefinerSelectionEnabled { get; init; }
        public bool IsClipSkipEnabled { get; init; }
        public bool IsExtraNetworksEnabled { get; init; }
        public bool IsModelLoaderSelectionEnabled { get; init; }
        public bool IsClipModelSelectionEnabled { get; init; }
        public bool ShowRefinerOption { get; init; }

        public JsonObject? ExtraNetworks { get; init; }
    }
}
