using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using StabilityMatrix.Avalonia.ViewModels.Base;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

/// <summary>
/// One time range in the clip where a speaker talks.
/// </summary>
public partial class DialogSegmentViewModel : ViewModelBase
{
    [ObservableProperty]
    private double start;

    [ObservableProperty]
    private double end;
}

/// <summary>
/// One speaker in Video Dialog Fix: reference face images for identity lock
/// and the parts of the clip where this person speaks.
/// </summary>
public class DialogSpeakerViewModel : ViewModelBase
{
    public DialogSpeakerViewModel(
        SelectImageCardViewModel targetImage,
        SelectImageCardViewModel targetImageProfile,
        int number
    )
    {
        TargetImage = targetImage;
        TargetImageProfile = targetImageProfile;
        Number = number;
    }

    public int Number { get; }

    /// <summary>Frontal reference crop, used for identity lock.</summary>
    public SelectImageCardViewModel TargetImage { get; }

    /// <summary>
    /// Optional profile reference crop. ArcFace is frontal-biased, so a
    /// profile face scores poorly against a frontal reference; supplying a
    /// profile crop lets those frames be recognised too.
    /// </summary>
    public SelectImageCardViewModel TargetImageProfile { get; }

    public ObservableCollection<DialogSegmentViewModel> Segments { get; } = [];
}
