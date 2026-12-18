using System;
using StabilityMatrix.Avalonia.ViewModels.Inference;
using StabilityMatrix.Core.Models.Inference;

namespace StabilityMatrix.Avalonia.Extensions;

public static class InferenceProjectTypeExtensions
{
    public static Type? ToViewModelType(this InferenceProjectType type)
    {
        return type switch
        {
            InferenceProjectType.TextToImage => typeof(InferenceTextToImageViewModel),
            InferenceProjectType.ImageToImage => typeof(InferenceImageToImageViewModel),
            InferenceProjectType.Inpainting => null,
            InferenceProjectType.Upscale => typeof(InferenceImageUpscaleViewModel),
            InferenceProjectType.ImageToVideo => typeof(InferenceImageToVideoViewModel),
            InferenceProjectType.FluxTextToImage => typeof(InferenceFluxTextToImageViewModel),
            InferenceProjectType.Outpaint => typeof(InferenceImageOutpaintViewModel),
            InferenceProjectType.WanTextToVideo => typeof(InferenceWanTextToVideoViewModel),
            InferenceProjectType.WanImageToVideo => typeof(InferenceWanImageToVideoViewModel),
            InferenceProjectType.Wan2ImageToVideo => typeof(InferenceWan2ImageToVideoViewModel),
            InferenceProjectType.WanVideoInpaint => typeof(InferenceWanVideoInpaintViewModel),
            InferenceProjectType.WanAnimate => typeof(InferenceWanAnimateViewModel),
            InferenceProjectType.WanVideoTest => typeof(InferenceWanVideoTestViewModel),
            InferenceProjectType.WanVideoTest2 => typeof(InferenceWanVideoTest2ViewModel),
            InferenceProjectType.MinimaxDirector => typeof(InferenceMinimaxDirectorViewModel),
            InferenceProjectType.VideoUpscale => typeof(InferenceVideoUpscaleViewModel),
            InferenceProjectType.MultiImageToImage => typeof(InferenceMultiImageToImageViewModel),
            InferenceProjectType.VideoStory => typeof(InferenceVideoStoryViewModel),
            InferenceProjectType.VideoDialogFix => typeof(InferenceVideoDialogFixViewModel),
            InferenceProjectType.Unknown => null,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };
    }
}
