using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Core.Attributes;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

/// <summary>
/// Settings card for the ReActor face swap module.
/// </summary>
[View(typeof(ReActorCard))]
[ManagedService]
[RegisterTransient<ReActorCardViewModel>]
public partial class ReActorCardViewModel : LoadableViewModelBase
{
    public const string ModuleKey = "ReActor";

    /// <summary>
    /// Source (donor) face image selector.
    /// </summary>
    [JsonPropertyName("SourceImage")]
    public SelectImageCardViewModel SelectImageCardViewModel { get; }

    /// <summary>
    /// Optional image of the person that must be followed in the video. When set,
    /// smart tracking locks onto this identity; otherwise it locks onto the
    /// configured Input Face on the first frame where a face is detected.
    /// </summary>
    [JsonPropertyName("TargetImage")]
    public SelectImageCardViewModel SelectTargetImageCardViewModel { get; }

    /// <summary>
    /// inswapper model file name from ComfyUI/models/insightface.
    /// </summary>
    [ObservableProperty]
    private string swapModel = "inswapper_128.onnx";

    [ObservableProperty]
    private string facedetection = "retinaface_resnet50";

    [ObservableProperty]
    private string faceRestoreModel = "none";

    [ObservableProperty]
    [Range(0.1d, 1.0d)]
    private double faceRestoreVisibility = 1.0d;

    [ObservableProperty]
    [Range(0.0d, 1.0d)]
    private double codeformerWeight = 0.5d;

    [ObservableProperty]
    private string detectGenderInput = "no";

    [ObservableProperty]
    private string detectGenderSource = "no";

    [ObservableProperty]
    private string inputFacesIndex = "0";

    /// <summary>
    /// Order used to sort detected target faces before applying InputFacesIndex.
    /// "right-left" keeps the right-side person as index 0 even if another face
    /// becomes larger as it moves closer to the camera (default "large-small" swaps
    /// whichever face is biggest, which changes identity mid-video).
    /// </summary>
    [ObservableProperty]
    private string inputFacesOrder = "large-small";

    [ObservableProperty]
    private string sourceFacesOrder = "large-small";

    [ObservableProperty]
    private string sourceFacesIndex = "0";

    [ObservableProperty]
    [Range(0, 2)]
    private int consoleLogLevel = 1;

    /// <summary>
    /// Second pass after the swap: copies the donor hairstyle onto the frames.
    /// inswapper only replaces the aligned face patch, so hair always stays the
    /// original one without this.
    /// </summary>
    [ObservableProperty]
    private bool transferHair;

    /// <summary>
    /// Compare donor and target hair once per clip and skip the pass entirely
    /// when they already look the same, so a close donor gets no synthetic hair.
    /// </summary>
    [ObservableProperty]
    private bool hairAutoSkip = true;

    [ObservableProperty]
    [Range(0.0d, 1.0d)]
    private double hairStrength = 0.85d;

    [ObservableProperty]
    [Range(0, 48)]
    private int hairExpand = 8;

    /// <summary>
    /// Frames where the 5 keypoints no longer fit a similarity within this error
    /// (canvas px) are returned untouched. Lower = stricter, keeps the original
    /// hair on turned heads instead of letting it drift off the skull.
    /// </summary>
    [ObservableProperty]
    [Range(4, 80)]
    private int hairMaxFitError = 18;

    /// <summary>
    /// How far the donor hair colour is pulled toward the lighting of the hair
    /// already in the frame. 0 keeps the donor exactly as shot.
    /// </summary>
    [ObservableProperty]
    [Range(0.0d, 1.0d)]
    private double hairColorMatch = 0.4d;

    /// <summary>
    /// Similarity above which the clip is left untouched (0.72 default: same
    /// silhouette and nearly the same colour).
    /// </summary>
    [ObservableProperty]
    [Range(0.0d, 1.0d)]
    private double hairSkipThreshold = 0.72d;

    public ObservableCollection<string> AvailableFaceDetections { get; } =
        ["retinaface_resnet50", "retinaface_mobile0.25", "YOLOv5l", "YOLOv5n"];

    public ObservableCollection<string> AvailableFaceRestoreModels { get; } =
        ["none", "GFPGANv1.4.pth", "GFPGANv1.3.pth", "codeformer-v0.1.0.pth", "GPEN-BFR-512.onnx"];

    public ObservableCollection<string> AvailableGenderOptions { get; } = ["no", "female", "male"];

    public ObservableCollection<string> AvailableFacesOrders { get; } =
        ["large-small", "small-large", "left-right", "right-left", "top-bottom", "bottom-top"];

    public ObservableCollection<string> AvailableLogLevels { get; } = ["0", "1", "2"];

    public ReActorCardViewModel(IServiceManager<ViewModelBase> vmFactory)
    {
        SelectImageCardViewModel = vmFactory.Get<SelectImageCardViewModel>();
        SelectTargetImageCardViewModel = vmFactory.Get<SelectImageCardViewModel>();
    }
}
