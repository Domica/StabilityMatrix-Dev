using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Extensions;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Models.Inference;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.Views.Inference;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api.Comfy;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Models.Api.Comfy.NodeTypes;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

/// <summary>
/// Video Dialog Fix - replace the spoken dialogue on an existing clip and correct
/// the lip movement without regenerating the video or changing the face identity.
/// The original frames are kept; only the lower-face region of the Wav2Lip output
/// is blended back through a soft mask.
/// </summary>
[View(typeof(InferenceVideoDialogFixView), IsPersistent = true)]
[RegisterScoped<InferenceVideoDialogFixViewModel>, ManagedService]
public partial class InferenceVideoDialogFixViewModel : InferenceWanVideoTest2ViewModel
{
    [ObservableProperty]
    private string? audioInputPath;

    [ObservableProperty]
    private int faceIndex;

    [ObservableProperty]
    [Range(0.15d, 0.75d)]
    private double mouthHeight = 0.40d;

    [ObservableProperty]
    [Range(0.30d, 1.0d)]
    private double mouthWidth = 0.80d;

    [ObservableProperty]
    [Range(0.0d, 1.0d)]
    private double mouthFeather = 0.30d;

    [ObservableProperty]
    [Range(1, 5)]
    private int speakerCount = 1;

    [ObservableProperty]
    private double identitySimilarityThreshold = 0.40d;

    [ObservableProperty]
    private bool mergeNewAudio = true;

    private readonly IServiceManager<ViewModelBase> vmFactory;
    private string? preparedAudioPath;
    private readonly List<string?> speakerAudioPaths = [];

    /// <summary>
    /// Speakers that actually get a Wav2Lip pass, paired with the audio that drives
    /// them. A speaker with no time ranges is skipped in multi-speaker mode: driving
    /// Wav2Lip with silence still repaints the mouth out of nothing, which shows up as
    /// a twitching chin with no lip sync instead of leaving the original footage alone.
    /// </summary>
    private readonly List<(DialogSpeakerViewModel Speaker, string Audio)> activeSpeakerTracks = [];

    public ObservableCollection<DialogSpeakerViewModel> Speakers { get; } = [];

    public IRelayCommand BrowseAudioCommand { get; }
    public IRelayCommand<DialogSpeakerViewModel> AddSegmentCommand { get; }
    public IRelayCommand<DialogSegmentViewModel> RemoveSegmentCommand { get; }

    public InferenceVideoDialogFixViewModel(
        IServiceManager<ViewModelBase> vmFactory,
        IInferenceClientManager inferenceClientManager,
        INotificationService notificationService,
        ISettingsManager settingsManager,
        RunningPackageService runningPackageService
    )
        : base(vmFactory, inferenceClientManager, notificationService, settingsManager, runningPackageService)
    {
        this.vmFactory = vmFactory;
        BrowseAudioCommand = new RelayCommand(BrowseAudio);
        AddSegmentCommand = new RelayCommand<DialogSpeakerViewModel>(AddSegment);
        RemoveSegmentCommand = new RelayCommand<DialogSegmentViewModel>(RemoveSegment);
        IsMergeAudio = false;

        SpeakerCount = 1;
    }

    partial void OnSpeakerCountChanged(int value)
    {
        var target = Math.Clamp(value, 1, 5);
        SpeakerCount = target;
        while (Speakers.Count < target)
        {
            Speakers.Add(
                new DialogSpeakerViewModel(
                    vmFactory.Get<SelectImageCardViewModel>(),
                    vmFactory.Get<SelectImageCardViewModel>(),
                    Speakers.Count + 1
                )
            );
        }
        while (Speakers.Count > target)
            Speakers.RemoveAt(Speakers.Count - 1);

        AppendDebug($"Speakers set to {target}.");
    }

    private void AddSegment(DialogSpeakerViewModel? speaker)
    {
        if (speaker is null)
            return;
        speaker.Segments.Add(new DialogSegmentViewModel { Start = 0, End = 0 });
    }

    private void RemoveSegment(DialogSegmentViewModel? segment)
    {
        if (segment is null)
            return;
        foreach (var speaker in Speakers)
        {
            if (speaker.Segments.Remove(segment))
                break;
        }
    }

    private async void BrowseAudio()
    {
        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
                return;

            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Select new dialogue audio",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("Audio Files")
                        {
                            Patterns = ["*.wav", "*.mp3", "*.flac", "*.ogg", "*.m4a", "*.aac"],
                        },
                    ],
                }
            );

            if (files.Count > 0 && files[0] is { } file)
            {
                AudioInputPath = file.Path.LocalPath;
                AppendDebug($"Dialogue audio selected: {AudioInputPath}");
            }
        }
        catch (Exception ex)
        {
            AppendDebug($"Audio selection failed: {ex.Message}");
        }
    }

    protected override async Task GenerateImageImpl(
        GenerateOverrides overrides,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(VideoInputPath) || !File.Exists(VideoInputPath))
        {
            await DialogHelper
                .CreateMarkdownDialog("Select a driving video first.", "No Driving Video")
                .ShowAsync();
            return;
        }

        if (string.IsNullOrWhiteSpace(AudioInputPath) || !File.Exists(AudioInputPath))
        {
            await DialogHelper
                .CreateMarkdownDialog("Select the new dialogue audio first.", "No Dialogue Audio")
                .ShowAsync();
            return;
        }

        if (!await CheckClientConnectedWithPrompt() || ClientManager.Client is not { } client)
            return;

        var comfyOutputDir = ClientManager.Client?.OutputImagesDir?.FullPath;
        var beforeVideos = SnapshotComfyOutputVideos(comfyOutputDir);
        var startedUtc = DateTime.UtcNow.AddSeconds(-2);

        OutputProgress.ClearProgress();
        OutputProgress.Maximum = 100;
        OutputProgress.Value = 0;
        OutputProgress.Text = "Preparing dialogue audio...";
        preparedAudioPath = await PrepareDialogAudioAsync(cancellationToken);

        // Each speaker gets a track containing only their own time segments.
        // The full combined WAV stays in the final MP4; these solos only drive
        // Wav2Lip so the right person's mouth moves.
        speakerAudioPaths.Clear();
        activeSpeakerTracks.Clear();
        var duration = GetVideoDuration(VideoInputPath!) ?? 0d;
        var multiSpeaker = SpeakerCount > 1;

        for (var i = 0; i < SpeakerCount; i++)
        {
            var speaker = Speakers[i];
            var hasSegments = speaker.Segments.Count > 0;

            if (!multiSpeaker)
            {
                // One speaker means "this face says the whole dialogue". Time ranges are
                // optional here - without them the full prepared track drives the mouth.
                // Building a solo track with no segments produced digital silence, so
                // Wav2Lip animated against -91 dB and only the chin twitched.
                if (hasSegments)
                {
                    OutputProgress.Text = "Preparing audio for speaker 1...";
                    activeSpeakerTracks.Add(
                        (
                            speaker,
                            await BuildSpeakerSoloAudioAsync(
                                preparedAudioPath ?? AudioInputPath!,
                                duration,
                                speaker,
                                cancellationToken
                            )
                        )
                    );
                }
                else
                {
                    AppendDebug("Speaker 1: no time segments - the whole dialogue track drives this face.");
                    activeSpeakerTracks.Add((speaker, preparedAudioPath ?? AudioInputPath ?? string.Empty));
                }
                continue;
            }

            if (speaker.TargetImage.ImageSource is null)
            {
                await DialogHelper
                    .CreateMarkdownDialog(
                        $"Select a reference face image for speaker {speaker.Number}.",
                        "Missing speaker face"
                    )
                    .ShowAsync();
                return;
            }

            if (!hasSegments)
            {
                AppendDebug($"Speaker {speaker.Number}: no time segments - skipped, mouth left untouched.");
                continue;
            }

            OutputProgress.Text = $"Preparing audio for speaker {speaker.Number}/{SpeakerCount}...";
            activeSpeakerTracks.Add(
                (
                    speaker,
                    await BuildSpeakerSoloAudioAsync(
                        preparedAudioPath ?? AudioInputPath!,
                        duration,
                        speaker,
                        cancellationToken
                    )
                )
            );
        }

        if (activeSpeakerTracks.Count == 0)
        {
            await DialogHelper
                .CreateMarkdownDialog(
                    "No speaker has a time range, so there is nothing to animate.\n\n"
                        + "Add at least one 'from/to' range for the person who speaks. "
                        + "Without a range Wav2Lip would be driven by silence and would "
                        + "only repaint the mouth with no lip sync.",
                    "Nothing to animate"
                )
                .ShowAsync();
            return;
        }

        OutputProgress.Text = "Building Video Dialog Fix flow...";
        var buildArgs = new BuildPromptEventArgs
        {
            Overrides = overrides,
            SeedOverride = SeedCardViewModel.Seed,
        };
        BuildPrompt(buildArgs);

        AppendDebug(
            $"Video Dialog Fix: {Math.Max(1, SamplerCardViewModel.Length)} frames, "
                + $"{SpeakerCount} speaker(s), mouth {MouthWidth:0.##}x{MouthHeight:0.##} "
                + $"feather {MouthFeather:0.##}, audio '{Path.GetFileName(AudioInputPath)}'."
        );

        var generationArgs = new ImageGenerationEventArgs
        {
            Client = client,
            Nodes = buildArgs.Builder.ToNodeDictionary(),
            OutputNodeNames = buildArgs.Builder.Connections.OutputNodeNames.ToArray(),
            Parameters = SaveStateToParameters(new GenerationParameters()) with
            {
                Seed = Convert.ToUInt64(SeedCardViewModel.Seed),
            },
            Project = InferenceProjectDocument.FromLoadable(this),
            FilesToTransfer = buildArgs.FilesToTransfer,
            BatchIndex = 0,
            ClearOutputImages = true,
        };

        await RunGeneration(generationArgs, cancellationToken);

        if (MergeNewAudio)
            await MergeDialogAudioAsync(comfyOutputDir, beforeVideos, startedUtc, cancellationToken);
    }

    /// <summary>
    /// Trim or pad the dialogue audio to the exact video duration. Wav2Lip
    /// produces roughly 30 frames/s from the audio, so a 19 s WAV on a 14 s
    /// clip made the generated mouth frames map to the wrong timeline points.
    /// </summary>
    private async Task<string?> PrepareDialogAudioAsync(CancellationToken cancellationToken)
    {
        // Prefer frame count / fps so the audio timeline matches the frames the
        // encoder will write (container duration can differ by a few frames).
        var fps = GetSourceVideoFps();
        var frameCount = GetSourceVideoFrameCount(VideoInputPath!);
        var duration =
            frameCount is > 0 && fps > 0 ? frameCount.Value / fps : GetVideoDuration(VideoInputPath!);
        var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
        if (duration is not (> 0) || string.IsNullOrEmpty(ffmpeg))
        {
            AppendDebug("Dialog audio: duration probe failed; using source audio unchanged.");
            return AudioInputPath;
        }

        var prepared = Path.Combine(Path.GetTempPath(), $"sm_dialog_{Guid.NewGuid():N}.wav");
        var arguments =
            $"-hide_banner -loglevel error -y -i \"{AudioInputPath}\" "
            + $"-af apad=whole_dur={duration.Value:F3} -t {duration.Value:F3} "
            + $"-c:a pcm_s16le -ar 44100 \"{prepared}\"";
        var (exitCode, stderr) = await RunFfmpegAsync(ffmpeg, arguments, cancellationToken);
        if (exitCode != 0)
        {
            AppendDebug($"Dialog audio prepare FAILED ({exitCode}): {stderr}; using source unchanged.");
            return AudioInputPath;
        }

        AppendDebug(
            $"Dialog audio prepared: {duration.Value:F2}s " + "(trimmed/padded to match the video exactly)."
        );
        return prepared;
    }

    /// <summary>
    /// Builds a full-length WAV where only this speaker's selected time ranges
    /// contain audio. Everything else is silence, so the other people's mouths
    /// stay neutral while this speaker is processed.
    /// </summary>
    private async Task<string> BuildSpeakerSoloAudioAsync(
        string sourceAudio,
        double duration,
        DialogSpeakerViewModel speaker,
        CancellationToken cancellationToken
    )
    {
        var outputPath = Path.Combine(
            Path.GetTempPath(),
            $"sm_dialog_spk{speaker.Number}_{Guid.NewGuid():N}.wav"
        );
        var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpeg))
            throw new InvalidOperationException("ffmpeg.exe not found");

        var parts = new List<string>();
        var index = 0;
        foreach (var segment in speaker.Segments)
        {
            var start = Math.Max(0d, segment.Start);
            var end = Math.Min(duration, segment.End);
            if (end <= start)
                continue;
            var delayMs = (int)Math.Round(start * 1000d);
            parts.Add(
                $"[0:a]atrim=start={start:F3}:end={end:F3},asetpts=PTS-STARTPTS,"
                    + $"adelay={delayMs}|{delayMs}[s{index}]"
            );
            index++;
        }

        string filter;
        if (parts.Count == 0)
        {
            filter = $"[0:a]atrim=end=0,asetpts=PTS-STARTPTS,apad=whole_dur={duration:F3}[aout]";
        }
        else
        {
            var labels = string.Concat(parts.Select((_, i) => $"[s{i}]"));
            filter =
                string.Join(";", parts)
                + $";{labels}amix=inputs={parts.Count}:duration=longest,"
                + $"apad=whole_dur={duration:F3}[aout]";
        }

        var arguments =
            $"-hide_banner -loglevel error -y -i \"{sourceAudio}\" "
            + $"-filter_complex \"{filter}\" -map \"[aout]\" -t {duration:F3} "
            + $"-c:a pcm_s16le -ar 44100 \"{outputPath}\"";
        var (exitCode, stderr) = await RunFfmpegAsync(ffmpeg, arguments, cancellationToken);
        if (exitCode != 0)
            throw new InvalidOperationException($"Speaker {speaker.Number} audio failed: {stderr}");

        AppendDebug(
            $"Speaker {speaker.Number}: {index} segment(s), "
                + $"solo audio '{Path.GetFileName(outputPath)}'."
        );
        return outputPath;
    }

    /// <summary>
    /// Writes the muxed MP4 to a NEW file instead of overwriting the generated
    /// one. Overwriting failed in testing because the video player still held
    /// the generated file open, leaving the export silent.
    /// </summary>
    private async Task MergeDialogAudioAsync(
        string? comfyOutputDir,
        IReadOnlyDictionary<string, (long Ticks, long Length)> beforeVideos,
        DateTime startedUtc,
        CancellationToken cancellationToken
    )
    {
        var produced = await DiscoverChunkVideoAsync(
            comfyOutputDir,
            beforeVideos,
            startedUtc,
            cancellationToken
        );
        if (string.IsNullOrEmpty(produced) || !File.Exists(produced))
        {
            AppendDebug("Merge audio skipped - no new MP4 detected.");
            return;
        }

        var ffmpeg = ResolveFfmpegTool("ffmpeg.exe");
        if (string.IsNullOrEmpty(ffmpeg))
        {
            AppendDebug("Merge audio skipped - ffmpeg.exe not found.");
            return;
        }

        var muxedPath = Path.Combine(
            Path.GetDirectoryName(produced) ?? Path.GetTempPath(),
            Path.GetFileNameWithoutExtension(produced) + "_dialog_audio.mp4"
        );
        var audioPath = preparedAudioPath ?? AudioInputPath!;
        var arguments =
            $"-hide_banner -loglevel error -y -i \"{produced}\" -i \"{audioPath}\" "
            + $"-map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a 192k -shortest \"{muxedPath}\"";
        var (exitCode, stderr) = await RunFfmpegAsync(ffmpeg, arguments, cancellationToken);
        if (exitCode != 0 || !File.Exists(muxedPath) || new FileInfo(muxedPath).Length < 1024)
        {
            AppendDebug($"Merge audio FAILED ({exitCode}): {stderr}");
            return;
        }

        // Best effort: also replace the original and the gallery copy when they
        // are not locked. When the original is replaced, remove the extra
        // _dialog_audio.mp4 so the output folder does not keep two copies.
        var replacedOriginal = false;
        foreach (
            var target in new[] { produced }.Concat(
                ImageGalleryCardViewModel
                    .ImageSources.Where(x =>
                        x.LocalFile is { } f
                        && f.FullPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                    )
                    .Select(x => x.LocalFile!.FullPath)
                    .Where(p => File.Exists(p) && new FileInfo(p).LastWriteTimeUtc >= startedUtc)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
            )
        )
        {
            try
            {
                File.Copy(muxedPath, target, overwrite: true);
                AppendDebug($"  Audio muxed copy: {target}");
                if (string.Equals(target, produced, StringComparison.OrdinalIgnoreCase))
                    replacedOriginal = true;
            }
            catch (Exception ex)
            {
                AppendDebug($"  Copy to {Path.GetFileName(target)} skipped ({ex.Message})");
            }
        }

        if (replacedOriginal)
        {
            try
            {
                File.Delete(muxedPath);
                AppendDebug("Merge audio OK (single output file, no duplicate).");
                return;
            }
            catch
            {
                // Keep the extra file if it cannot be removed.
            }
        }

        AppendDebug($"Merge audio OK: {muxedPath}");
    }

    protected override void BuildPrompt(BuildPromptEventArgs args)
    {
        var builder = args.Builder;
        var videoPath = VideoInputPath!;

        // A fresh project has Length = 0. Use the full source clip so the new
        // dialogue covers the whole video instead of a single frame.
        var frameCount = Math.Max(1, SamplerCardViewModel.Length);
        if (frameCount <= 1 && GetSourceVideoFrameCount(videoPath) is { } fullCount and > 1)
        {
            frameCount = fullCount;
            SamplerCardViewModel.Length = fullCount;
            AppendDebug($"Auto Frames: using full source video length ({fullCount} frames).");
        }

        var videoName = GetComfyVideoFileName(videoPath);
        if (!args.FilesToTransfer.Any(x => x.SourcePath == videoPath))
            args.FilesToTransfer.Add((videoPath, $"input/{videoName}"));

        var loadVideo = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadVideo
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.LoadVideo)),
                Video = videoName,
            }
        );

        var components = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.GetVideoComponents
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.GetVideoComponents)),
                Video = loadVideo.Output,
            }
        );

        var frames = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.ImageFromBatch
            {
                Name = builder.Nodes.GetUniqueName("DialogFrameLimit"),
                Image = components.Output,
                BatchIndex = 0,
                Length = frameCount,
            }
        );

        ImageNodeConnection currentFrames = frames.Output;

        if (activeSpeakerTracks.Count == 0)
        {
            // BuildPrompt can be reached outside a generation run (previews), where the
            // audio prep above never ran. Fall back to the single prepared track so the
            // graph stays valid.
            activeSpeakerTracks.Add((Speakers[0], preparedAudioPath ?? AudioInputPath ?? string.Empty));
        }

        foreach (var (speaker, soloPath) in activeSpeakerTracks)
        {
            var audioName = $"dialog_spk{speaker.Number}_{Guid.NewGuid():N}.wav";
            args.FilesToTransfer.Add((soloPath, $"input/{audioName}"));

            var loadAudio = builder.Nodes.AddNamedNode(
                new ComfyNode
                {
                    ClassType = "LoadAudio",
                    Inputs = new Dictionary<string, object?> { ["audio"] = audioName },
                }.ToNamedNode(builder.Nodes.GetUniqueName($"LoadDialogAudioSpk{speaker.Number}"))
            );

            var wav2LipInputs = new Dictionary<string, object?>
            {
                ["images"] = currentFrames,
                ["audio"] = new AudioNodeConnection { Data = new object[] { loadAudio.Name, 0 } },
                ["mode"] = "sequential",
                ["face_detect_batch"] = 2,
                ["face_index"] = FaceIndex,
                ["similarity_threshold"] = IdentitySimilarityThreshold,
            };

            var targetImage = speaker.TargetImage.ImageSource;
            if (targetImage is not null)
            {
                QueueReActorImageTransfer(args, targetImage, $"speaker {speaker.Number} face");
                var loadTarget = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.LoadImage
                    {
                        Name = builder.Nodes.GetUniqueName($"LoadSpeakerFace{speaker.Number}"),
                        Image = targetImage.GetHashGuidFileNameCached("Inference"),
                    }
                );
                wav2LipInputs["target_image"] = loadTarget.Output1;
            }

            // Optional second reference (usually a profile crop). Wav2Lip
            // matches every detected face against the best of both, which is
            // what keeps the speaker recognised after they turn away.
            var targetImageProfile = speaker.TargetImageProfile.ImageSource;
            if (targetImageProfile is not null)
            {
                QueueReActorImageTransfer(args, targetImageProfile, $"speaker {speaker.Number} profile face");
                var loadProfile = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.LoadImage
                    {
                        Name = builder.Nodes.GetUniqueName($"LoadSpeakerFaceProfile{speaker.Number}"),
                        Image = targetImageProfile.GetHashGuidFileNameCached("Inference"),
                    }
                );
                wav2LipInputs["target_image2"] = loadProfile.Output1;
            }

            var wav2Lip = builder.Nodes.AddNamedNode(
                new ComfyNode { ClassType = "Wav2Lip", Inputs = wav2LipInputs }.ToNamedNode(
                    builder.Nodes.GetUniqueName($"Wav2LipSpk{speaker.Number}")
                )
            );

            var composite = builder.Nodes.AddNamedNode(
                new ComfyNode
                {
                    ClassType = "VideoDialogMouthComposite",
                    Inputs = new Dictionary<string, object?>
                    {
                        ["original_image"] = currentFrames,
                        ["generated_image"] = new ImageNodeConnection
                        {
                            Data = new object[] { wav2Lip.Name, 0 },
                        },
                        ["face_index"] = FaceIndex,
                        ["mouth_height"] = MouthHeight,
                        ["mouth_width"] = MouthWidth,
                        ["feather"] = MouthFeather,
                    },
                }.ToNamedNode(builder.Nodes.GetUniqueName($"VideoDialogMouthCompositeSpk{speaker.Number}"))
            );

            currentFrames = new ImageNodeConnection { Data = new object[] { composite.Name, 0 } };
        }

        var finalFrames = currentFrames;

        // Preview a single frame. Feeding all ~350 full-resolution frames into
        // PreviewImage kept them in VRAM/RAM and exhausted system memory.
        var previewFrame = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.ImageFromBatch
            {
                Name = builder.Nodes.GetUniqueName("DialogPreviewFrame"),
                Image = finalFrames,
                BatchIndex = 0,
                Length = 1,
            }
        );

        var preview = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.PreviewImage
            {
                Name = builder.Nodes.GetUniqueName("DialogPreview"),
                Images = previewFrame.Output,
            }
        );
        builder.Connections.OutputNodes.Add(preview);

        var save = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.SaveAnimatedMP4Advanced
            {
                Name = builder.Nodes.GetUniqueName(nameof(ComfyNodeBuilder.SaveAnimatedMP4Advanced)),
                Images = finalFrames,
                FilenamePrefix = "video_dialog_fix",
                Fps = GetSourceVideoFps(),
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
        builder.Connections.OutputNodes.Add(save);
    }
}
