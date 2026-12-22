using System.Collections.Specialized;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.Views.Inference;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

[View(typeof(InferenceWanImageToVideoView), IsPersistent = true)]
[RegisterScoped<InferenceWanImageToVideoViewModel>, ManagedService]
public class InferenceWanImageToVideoViewModel : InferenceWanTextToVideoViewModel
{
    public InferenceWanImageToVideoViewModel(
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
        SamplerCardViewModel.Width = 512;
        SamplerCardViewModel.Height = 512;

        // Wan 2.1 I2V relies on CLIP Vision to actually follow the reference image.
        // Without clip_vision_output, WanImageToVideo only passes concat_latent_image
        // and the model mostly follows the prompt. Enable it and auto-select the
        // standard clip_vision_h encoder as soon as the model list is populated.
        ModelCardViewModel.IsClipVisionEnabled = true;
        ModelCardViewModel.ClientManager.ClipVisionModels.CollectionChanged += OnClipVisionModelsChanged;
        TrySelectClipVisionModel();
    }

    private void OnClipVisionModelsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        TrySelectClipVisionModel();
    }

    private void TrySelectClipVisionModel()
    {
        if (ModelCardViewModel.SelectedClipVisionModel is not null)
            return;

        var clipVision = ModelCardViewModel.ClientManager.ClipVisionModels.FirstOrDefault(m =>
            m.FileName.Contains("clip_vision_h", StringComparison.OrdinalIgnoreCase)
        );
        if (clipVision is not null)
        {
            ModelCardViewModel.SelectedClipVisionModel = clipVision;
        }
    }

    public override void LoadStateFromJsonObject(JsonObject state)
    {
        base.LoadStateFromJsonObject(state);

        // Re-assert CLIP Vision for Wan 2.1 I2V: saved state from older builds may
        // have IsClipVisionEnabled = false or no selected encoder.
        ModelCardViewModel.IsClipVisionEnabled = true;
        TrySelectClipVisionModel();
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

        // Optional Florence2 auto-prompt: when the positive prompt is blank, caption the reference
        // image with Florence2 and feed that caption into the positive CLIPTextEncode. Only the
        // prompt text changes; the Wan 2.1 I2V latent conditioning from start_image stays intact.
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
