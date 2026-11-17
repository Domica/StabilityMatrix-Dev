namespace StabilityMatrix.Avalonia.Models.Inference;

/// <summary>
/// A single segment in the proportional visual timeline, mirroring the Director's timeline.
/// </summary>
public sealed class VideoStoryTimelineSegment
{
    public int Index { get; init; }
    public string Title { get; init; } = "";
    public double Seconds { get; init; }
    public int ChunkCount { get; init; }
    public string Status { get; init; } = "Queued";
    public double Width { get; init; }
    public bool IsResumeStart { get; init; }
    public bool IsSkipped { get; init; }
}
