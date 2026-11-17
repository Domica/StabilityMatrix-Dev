namespace StabilityMatrix.Avalonia.Models.Inference;

/// <summary>
/// A single preflight check result for a Video Story session.
/// </summary>
public sealed class VideoStoryPreflightCheck
{
    public string Label { get; init; } = "";
    public string Detail { get; init; } = "";
    public PreflightSeverity Severity { get; init; } = PreflightSeverity.Ok;
}
