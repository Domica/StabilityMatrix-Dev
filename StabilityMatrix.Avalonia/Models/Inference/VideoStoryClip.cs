using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace StabilityMatrix.Avalonia.Models.Inference;

/// <summary>
/// A single beat within a clip's prompt. Each beat maps to one chunk during Wan 2.2 generation.
/// The prompt text is editable by the user, and an optional per-beat start image can be set.
/// </summary>
public partial class VideoStoryBeat : ObservableObject
{
    [ObservableProperty]
    [property: JsonPropertyName("prompt")]
    private string prompt = "";

    [ObservableProperty]
    [property: JsonPropertyName("imagePath")]
    private string? imagePath;

    /// <summary>UI-only edit mode flag; not persisted.</summary>
    [ObservableProperty]
    [property: JsonIgnore]
    private bool isEditing;

    [RelayCommand]
    private void ToggleEdit() => IsEditing = !IsEditing;
}

/// <summary>
/// A single clip in a Video Story session. Each clip has its own prompt, duration, seed and
/// optional overrides. Character sheets (1-4) and an environment/scene image are shared at the
/// session level, while per-clip reference images feed the last-frame continuity chain.
/// </summary>
public partial class VideoStoryClip : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTitle))]
    private string prompt = "";

    /// <summary>
    /// Free-form scene description used when the prompt is left blank (manual image + description
    /// option). For Wan 2.2 this becomes a descriptive prompt; for Minimax H3 it is folded into the
    /// structured prompt fields.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTitle))]
    private string description = "";

    [ObservableProperty]
    private double seconds = 6;

    /// <summary>-1 means "derive a random seed from the session seed".</summary>
    [ObservableProperty]
    private long seed = -1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTitle))]
    private string label = "";

    [ObservableProperty]
    private int? widthOverride;

    [ObservableProperty]
    private int? heightOverride;

    [ObservableProperty]
    private int? fpsOverride;

    [ObservableProperty]
    private int? stepsOverride;

    /// <summary>
    /// Optional per-chunk prompts produced by the local beat splitter. When populated,
    /// BuildWan22Prompt() uses ChunkBeats[chunkIndex].Prompt instead of repeating one prompt for
    /// every chunk. Empty = legacy behaviour (single prompt reused for all chunks).
    /// </summary>
    [ObservableProperty]
    [property: JsonPropertyName("ChunkBeats")]
    private ObservableCollection<VideoStoryBeat> chunkBeats = new();

    /// <summary>inherit | last_frame | none | manual</summary>
    [ObservableProperty]
    private string continuityMode = "last_frame";

    /// <summary>
    /// Per-clip reference images fed into the workflow (character / scene references). With
    /// ContinuityMode "last_frame" they are combined with the previous clip's last frame; with
    /// "manual" they are the only conditioning; with "none" they are ignored.
    /// </summary>
    [ObservableProperty]
    private ObservableCollection<string> referenceImagePaths = new();

    [ObservableProperty]
    [property: JsonIgnore]
    private string status = "Queued";

    [ObservableProperty]
    [property: JsonIgnore]
    private bool isRunning;

    [JsonIgnore]
    public string DisplayTitle =>
        string.IsNullOrWhiteSpace(Label)
            ? (string.IsNullOrWhiteSpace(Prompt) ? "(empty prompt)" : Prompt.Trim().Replace('\n', ' '))
            : Label;

    public VideoStoryClip Clone() =>
        new()
        {
            Prompt = Prompt,
            Description = Description,
            Seconds = Seconds,
            Seed = Seed,
            Label = Label,
            WidthOverride = WidthOverride,
            HeightOverride = HeightOverride,
            FpsOverride = FpsOverride,
            StepsOverride = StepsOverride,
            ChunkBeats = new ObservableCollection<VideoStoryBeat>(
                ChunkBeats.Select(b => new VideoStoryBeat { Prompt = b.Prompt, ImagePath = b.ImagePath })
            ),
            ContinuityMode = ContinuityMode,
            ReferenceImagePaths = new ObservableCollection<string>(ReferenceImagePaths),
        };
}
