using System.Collections.ObjectModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AsyncAwaitBestPractices;
using Avalonia.Controls.Notifications;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Injectio.Attributes;
using NLog;
using StabilityMatrix.Avalonia.Extensions;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Models.Inference;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.Views.Inference;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Inference;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Models.Api.Comfy.NodeTypes;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

/// <summary>
/// Video Story - a combined story-telling screen for Wan 2.2 and MiniMax H3.
///
//// A session is a queue of clips. Each clip has its own prompt (or description), duration,
/// seed, and optional per-clip overrides. A session-wide environment/scene image and up to 4
/// character sheets are shared across all clips.
///
/// Continuity between clips is achieved by extracting the last frame of the previous clip's
/// video and feeding it as the start image of the next clip (last_frame = first_frame chaining).
/// Long clips are automatically split into chunks (max 5 minutes / 30 seconds per Wan2gp queue)
/// and re-joined with ffmpeg after generation.
///
/// Wan 2.2 uses descriptive prompts; MiniMax H3 uses structured prompts.
/// </summary>
[View(typeof(InferenceVideoStoryView), IsPersistent = true)]
[RegisterScoped<InferenceVideoStoryViewModel>, ManagedService]
public partial class InferenceVideoStoryViewModel : InferenceGenerationViewModelBase
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private const string BuiltInMinimaxWorkflowUri =
        "avares://StabilityMatrix.Avalonia/Assets/Workflows/minimax_h3_director_api.json";

    private static readonly JsonSerializerOptions ClipSerializerOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        WriteIndented = true,
    };

    /// <summary>Sentinel value shown at the top of LoRA dropdowns meaning "no LoRA".</summary>
    private const string NoneLoraOption = "(none)";

    private readonly INotificationService notifications;

    private MinimaxDirectorWorkflow? minimaxWorkflow;

    // ------------------------------------------------------------------ persisted settings

    /// <summary>Wan 2.2 or MiniMax H3.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("StoryModel")]
    private string storyModel = "Wan22";

    [ObservableProperty]
    [property: JsonPropertyName("EnvironmentImagePath")]
    private string environmentImagePath = "";

    /// <summary>Up to 4 character sheet image paths.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("CharacterSheetPaths")]
    private ObservableCollection<string> characterSheetPaths = new();

    [ObservableProperty]
    [property: JsonPropertyName("GlobalFps")]
    private int globalFps = 16;

    [ObservableProperty]
    [property: JsonPropertyName("GlobalWidth")]
    private int globalWidth = 832;

    [ObservableProperty]
    [property: JsonPropertyName("GlobalHeight")]
    private int globalHeight = 480;

    [ObservableProperty]
    [property: JsonPropertyName("GlobalSteps")]
    private int globalSteps = 4;

    // Wan 2.2 TI2V 5B Turbo is CFG-distilled and flow-shift tuned. The published
    // operating point is 4 steps, CFG 1.0, flow shift 5.0 (Euler/UniPC, simple).
    // Using the old hardcoded CFG 6.0 / shift 8.0 over-guides the model and produces
    // distorted faces and muddy first frames even when the VAE is correct.
    [ObservableProperty]
    [property: JsonPropertyName("WanCfg")]
    private double wanCfg = 1.0;

    [ObservableProperty]
    [property: JsonPropertyName("WanFlowShift")]
    private double wanFlowShift = 5.0;

    [ObservableProperty]
    [property: JsonPropertyName("WanSampler")]
    private string wanSampler = "euler";

    [ObservableProperty]
    [property: JsonPropertyName("WanScheduler")]
    private string wanScheduler = "simple";

    /// <summary>-1 = pick a new random session seed on every run.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("GlobalSeed")]
    private long globalSeed = -1;

    /// <summary>Maximum seconds per chunk before splitting (Wan2gp-style). 0 = no splitting.</summary>
    /// <summary>
    /// Upper bound for a Wan chunk. Wan chunks are additionally hard-capped at 81 frames
    /// because longer clips cause attention OOM on 6 GB cards.
    /// </summary>
    [ObservableProperty]
    [property: JsonPropertyName("MaxChunkSeconds")]
    private int maxChunkSeconds = 5;

    /// <summary>inherit | last_frame | none | manual</summary>
    [ObservableProperty]
    [property: JsonPropertyName("DefaultContinuityMode")]
    private string defaultContinuityMode = "last_frame";

    [ObservableProperty]
    [property: JsonPropertyName("FfmpegPath")]
    private string ffmpegPath = "";

    [ObservableProperty]
    [property: JsonPropertyName("OutputPrefix")]
    private string outputPrefix = "video/VideoStory";

    [ObservableProperty]
    [property: JsonPropertyName("DisableAudio")]
    private bool disableAudio = true;

    [ObservableProperty]
    [property: JsonPropertyName("AggressiveMemoryCleanup")]
    private bool aggressiveMemoryCleanup = true;

    /// <summary>Offload WAN transformer blocks to CPU during KSampler (ComfyUI-wanBlockSwap).</summary>
    [ObservableProperty]
    [property: JsonPropertyName("UseBlockSwap")]
    private bool useBlockSwap = true;

    [ObservableProperty]
    [property: JsonPropertyName("BlockSwapBlocks")]
    private int blockSwapBlocks = 20;

    /// <summary>Use core VAEDecodeTiled instead of a single monolithic VAE decode.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("UseTiledVaeDecode")]
    private bool useTiledVaeDecode = true;

    /// <summary>Chain WANMemoryCleanupNode immediately before the tiled decode.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("OffloadModelBeforeDecode")]
    private bool offloadModelBeforeDecode = true;

    // ------------------------------------------------------------------ model overrides (Minimax H3)

    /// <summary>Override the UNETLoader checkpoint (Minimax H3). Blank = workflow default.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ModelOverride")]
    private string modelOverride = "";

    /// <summary>Override the VAELoader (Minimax H3). Blank = workflow default.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("VaeOverride")]
    private string vaeOverride = "";

    /// <summary>Override the CLIPLoader / text encoder (Minimax H3). Blank = workflow default.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ClipOverride")]
    private string clipOverride = "";

    /// <summary>MiniMax H3 LoRA filename ("(none)" = no LoRA).</summary>
    [JsonPropertyName("LoraName")]
    private string loraName = "";
    public string LoraName
    {
        get => loraName;
        set
        {
            var normalized = NormalizeLora(value);
            if (loraName != normalized)
            {
                loraName = normalized;
                OnPropertyChanged();
            }
        }
    }

    [ObservableProperty]
    [property: JsonPropertyName("LoraStrength")]
    private double loraStrength = 1.0;

    // ------------------------------------------------------------------ Wan 2.2 model overrides

    /// <summary>Wan 2.2 diffusion model (UNETLoader). Comes from the connected ComfyUI unet folder.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("WanModelOverride")]
    private string wanModelOverride = "";

    /// <summary>Wan 2.2 VAE (VAELoader).</summary>
    [ObservableProperty]
    [property: JsonPropertyName("WanVaeOverride")]
    private string wanVaeOverride = "";

    /// <summary>Wan text encoder (CLIPLoader type=wan).</summary>
    [ObservableProperty]
    [property: JsonPropertyName("WanClipOverride")]
    private string wanClipOverride = "";

    /// <summary>Wan 2.2 LoRA filename (blank = none).</summary>
    /// <summary>Wan 2.2 LoRA filename ("(none)" = no LoRA).</summary>
    [JsonPropertyName("WanLoraName")]
    private string wanLoraName = "";
    public string WanLoraName
    {
        get => wanLoraName;
        set
        {
            var normalized = NormalizeLora(value);
            if (wanLoraName != normalized)
            {
                wanLoraName = normalized;
                OnPropertyChanged();
            }
        }
    }

    [ObservableProperty]
    [property: JsonPropertyName("WanLoraStrength")]
    private double wanLoraStrength = 1.0;

    // ------------------------------------------------------------------ runtime state

    [JsonIgnore]
    public ObservableCollection<VideoStoryClip> Clips { get; } = new();

    [ObservableProperty]
    [property: JsonIgnore]
    private VideoStoryClip? selectedClip;

    [ObservableProperty]
    [property: JsonIgnore]
    private string statusText = "Ready.";

    /// <summary>Human-readable "Chunk N/M" status shown while a clip's chunks are being generated.</summary>
    [ObservableProperty]
    [property: JsonIgnore]
    private string currentChunkStatus = "";

    [ObservableProperty]
    [property: JsonIgnore]
    private string planSummary = "";

    [ObservableProperty]
    [property: JsonIgnore]
    private string mappingSummary = "";

    [ObservableProperty]
    [property: JsonIgnore]
    private string workflowInfo = "Loading template...";

    [ObservableProperty]
    [property: JsonIgnore]
    private bool isScanningModels;

    [JsonIgnore]
    public ObservableCollection<VideoStoryTimelineSegment> TimelineSegments { get; } = new();

    [ObservableProperty]
    [property: JsonIgnore]
    private string timelineSummary = "";

    [ObservableProperty]
    [property: JsonIgnore]
    private string resumeSummary = "";

    [ObservableProperty]
    [property: JsonIgnore]
    private int maxStartClip = 1;

    /// <summary>Clip videos produced by the most recent run, keyed by 0-based clip index.</summary>
    private readonly Dictionary<int, string> lastRunClipVideos = new();

    /// <summary>Last extracted continuity frame from the most recent run (used on resume).</summary>
    private string? lastContinuityFramePath;

    public override string TabTitle => ProjectFile?.NameWithoutExtension ?? "Video Story";

    /// <summary>Available story models.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> StoryModels { get; } = new[] { "Wan22", "MinimaxH3" };

    /// <summary>Choices for continuity mode.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> ContinuityModes { get; } =
        new[] { "inherit", "last_frame", "none", "manual" };

    [JsonIgnore]
    public ObservableCollection<string> AvailableModels { get; } = new();

    [JsonIgnore]
    public ObservableCollection<string> AvailableVaes { get; } = new();

    [JsonIgnore]
    public ObservableCollection<string> AvailableClips { get; } = new();

    /// <summary>Wan 2.2 compatible diffusion models discovered on the connected ComfyUI.</summary>
    [JsonIgnore]
    public ObservableCollection<string> AvailableWanModels { get; } = new();

    [JsonIgnore]
    public ObservableCollection<string> AvailableWanVaes { get; } = new();

    [JsonIgnore]
    public ObservableCollection<string> AvailableWanClips { get; } = new();

    [JsonIgnore]
    public ObservableCollection<string> AvailableWanLoras { get; } = new();

    [JsonIgnore]
    public ObservableCollection<string> AvailableWanSamplers { get; } =
        new() { "euler", "uni_pc", "dpmpp_2m" };

    [JsonIgnore]
    public ObservableCollection<string> AvailableWanSchedulers { get; } =
        new() { "simple", "normal", "beta" };

    /// <summary>SD/SDXL checkpoints discovered on ComfyUI for reference frame generation.</summary>
    [JsonIgnore]
    public ObservableCollection<string> AvailableReferenceFrameModels { get; } =
        new() { "SD 1.5", "SDXL Turbo", "Wan 2.2 TI2V 5B Turbo" };

    /// <summary>LoRAs discovered on ComfyUI for optional use during reference frame generation.</summary>
    [JsonIgnore]
    public ObservableCollection<string> AvailableReferenceFrameLoras { get; } = new();

    public InferenceVideoStoryViewModel(
        IServiceManager<ViewModelBase> vmFactory,
        IInferenceClientManager inferenceClientManager,
        INotificationService notificationService,
        ISettingsManager settingsManager,
        RunningPackageService runningPackageService
    )
        : base(vmFactory, inferenceClientManager, notificationService, settingsManager, runningPackageService)
    {
        notifications = notificationService;

        if (!string.IsNullOrWhiteSpace(Environment.Version.ToString()))
        {
            // placeholder to keep compiler happy - no-op
        }

        LoadBuiltInMinimaxWorkflow();

        // Start with one editable clip.
        AddClip();
        UpdatePlanSummary();
    }

    // ------------------------------------------------------------------ model scanning

    /// <summary>
    /// Scans the connected ComfyUI for model / VAE / text-encoder / LoRA files. Queries each
    /// loader node's option list, then filters Wan 2.2 compatible files for the Wan panels.
    /// </summary>
    [RelayCommand]
    private async Task ScanModelsAsync()
    {
        try
        {
            if (!ClientManager.IsConnected || ClientManager.Client is not { } client)
            {
                StatusText = "Connect to ComfyUI first, then scan models.";
                return;
            }

            IsScanningModels = true;
            StatusText = "Scanning ComfyUI model folders...";

            // Normalize persisted "(none)" selections so re-scanning never duplicates them
            // and a previously cleared LoRA stays cleared.
            if (WanLoraName == NoneLoraOption)
                WanLoraName = "";
            if (ReferenceFrameLoraName == NoneLoraOption)
                ReferenceFrameLoraName = "";
            if (LoraName == NoneLoraOption)
                LoraName = "";

            // Full lists (used by the MiniMax H3 panel).
            await PopulateModelListAsync(client, "UNETLoader", "unet_name", AvailableModels, ModelOverride);
            await PopulateModelListAsync(client, "VAELoader", "vae_name", AvailableVaes, VaeOverride);
            await PopulateModelListAsync(client, "CLIPLoader", "clip_name", AvailableClips, ClipOverride);
            await PopulateModelListAsync(client, "LoraLoader", "lora_name", AvailableWanLoras, WanLoraName);

            // Wan 2.2 lists - reuse the unet/vae/clip lists but keep an unfiltered copy too so
            // users can pick any model installed (Wan 2.2 naming varies across packs).
            PopulateWanList(AvailableModels, AvailableWanModels, WanModelOverride);
            PopulateWanList(AvailableVaes, AvailableWanVaes, WanVaeOverride);
            PopulateWanList(AvailableClips, AvailableWanClips, WanClipOverride);

            // Reference frame (txt2img) models + optional LoRAs for Generate Frame.
            // SD/SDXL checkpoints come from CheckpointLoaderSimple's ckpt_name input.
            await PopulateModelListAsync(
                client,
                "CheckpointLoaderSimple",
                "ckpt_name",
                AvailableReferenceFrameModels,
                ReferenceFrameModel
            );

            // Ensure preset model names are available even if not scanned from ComfyUI.
            foreach (var preset in new[] { "SD 1.5", "SDXL Turbo", "Wan 2.2 TI2V 5B Turbo" })
            {
                if (!AvailableReferenceFrameModels.Contains(preset, StringComparer.OrdinalIgnoreCase))
                {
                    AvailableReferenceFrameModels.Add(preset);
                }
            }

            await PopulateModelListAsync(
                client,
                "LoraLoader",
                "lora_name",
                AvailableReferenceFrameLoras,
                ReferenceFrameLoraName
            );

            // "(none)" is always selectable so users can deselect a LoRA in either panel.
            EnsureNoneOption(AvailableWanLoras);
            EnsureNoneOption(AvailableReferenceFrameLoras);

            StatusText =
                $"Scanned: {AvailableWanModels.Count} Wan model(s), {AvailableWanVaes.Count} VAE, "
                + $"{AvailableWanClips.Count} text encoder(s), {AvailableWanLoras.Count} Wan LoRA(s), "
                + $"{AvailableReferenceFrameModels.Count} SD/SDXL checkpoint(s), {AvailableReferenceFrameLoras.Count} reference LoRA(s).";
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to scan ComfyUI models");
            notifications.Show("Scan error", ex.Message, NotificationType.Error);
        }
        finally
        {
            IsScanningModels = false;
        }
    }

    private static async Task PopulateModelListAsync(
        ComfyClient client,
        string node,
        string input,
        ObservableCollection<string> target,
        string current
    )
    {
        var names = await client.GetNodeOptionNamesAsync(node, input, CancellationToken.None);
        target.Clear();

        if (names is not null)
        {
            foreach (
                var name in names
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            )
            {
                target.Add(name);
            }
        }

        if (
            !string.IsNullOrWhiteSpace(current) && !target.Contains(current, StringComparer.OrdinalIgnoreCase)
        )
        {
            target.Insert(0, current);
        }
    }

    /// <summary>
    /// Prefer Wan 2.2 models but keep other models as well, since Wan 2.2 GGUF / fp8 packs use
    /// varied filenames. Matching names are sorted to the top.
    /// </summary>
    private static void PopulateWanList(
        IEnumerable<string> source,
        ObservableCollection<string> target,
        string current
    )
    {
        var all = source.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        target.Clear();

        foreach (
            var name in all.Where(n =>
                n.Contains("wan2.2", StringComparison.OrdinalIgnoreCase)
                || n.Contains("wan_2.2", StringComparison.OrdinalIgnoreCase)
                || n.Contains("wan22", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            target.Add(name);
        }
        foreach (var name in all.Where(n => !target.Contains(n, StringComparer.OrdinalIgnoreCase)))
        {
            target.Add(name);
        }

        if (
            !string.IsNullOrWhiteSpace(current) && !target.Contains(current, StringComparer.OrdinalIgnoreCase)
        )
        {
            target.Insert(0, current);
        }
    }

    /// <summary>Ensures the "(none)" option is present at the top of a LoRA list.</summary>
    private static void EnsureNoneOption(ObservableCollection<string> collection)
    {
        if (!collection.Contains(NoneLoraOption, StringComparer.OrdinalIgnoreCase))
        {
            collection.Insert(0, NoneLoraOption);
        }
    }

    /// <summary>Maps the "(none)" dropdown sentinel to an empty (no-LoRA) value.</summary>
    private static string NormalizeLora(string? value) =>
        string.Equals(value, NoneLoraOption, StringComparison.Ordinal) ? "" : (value ?? "");

    // ------------------------------------------------------------------ state persistence

    public override JsonObject SaveStateToJsonObject()
    {
        var state = base.SaveStateToJsonObject();
        state["Clips"] = JsonSerializer.SerializeToNode(Clips.ToList(), ClipSerializerOptions);
        state["EnvironmentImagePath"] = EnvironmentImagePath;
        var characterArray = new JsonArray();
        foreach (var path in CharacterSheetPaths)
        {
            characterArray.Add(path);
        }
        state["CharacterSheetPaths"] = characterArray;
        return state;
    }

    public override void LoadStateFromJsonObject(JsonObject state)
    {
        base.LoadStateFromJsonObject(state);

        Clips.Clear();
        if (state["Clips"] is JsonArray clipsArray)
        {
            foreach (var node in clipsArray)
            {
                var clip = node.Deserialize<VideoStoryClip>(ClipSerializerOptions);
                if (clip is not null)
                {
                    Clips.Add(clip);
                }
            }
        }

        if (Clips.Count == 0)
        {
            AddClip();
        }

        SelectedClip = Clips.FirstOrDefault();

        if (state["EnvironmentImagePath"] is JsonValue { } envPath && envPath.TryGetValue(out string? envStr))
        {
            EnvironmentImagePath = envStr ?? "";
        }

        CharacterSheetPaths.Clear();
        if (state["CharacterSheetPaths"] is JsonArray charArray)
        {
            foreach (var node in charArray)
            {
                if (node is JsonValue { } jv && jv.TryGetValue(out string? p))
                {
                    var path = p;
                    if (!string.IsNullOrWhiteSpace(p))
                    {
                        CharacterSheetPaths.Add(p);
                    }
                }
            }
        }

        RebuildMinimaxWorkflowFromState();
        UpdatePlanSummary();
    }

    private void RebuildMinimaxWorkflowFromState()
    {
        try
        {
            // Minimax workflow JSON is stored in the base class via the Director's pattern.
            // For Video Story we keep a minimal built-in workflow for H3.
            minimaxWorkflow = MinimaxDirectorWorkflow.FromJson(
                LoadBuiltInMinimaxWorkflowJson(),
                "Built-in MiniMax H3 template"
            );
            RefreshWorkflowInfo();
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not restore Video Story Minimax workflow");
            workflowInfo = "Minimax workflow failed to load: " + ex.Message;
        }
    }

    private string LoadBuiltInMinimaxWorkflowJson()
    {
        using var stream = AssetLoader.Open(new Uri(BuiltInMinimaxWorkflowUri));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void LoadBuiltInMinimaxWorkflow()
    {
        try
        {
            var json = LoadBuiltInMinimaxWorkflowJson();
            minimaxWorkflow = MinimaxDirectorWorkflow.FromJson(json, "Built-in MiniMax H3 template");
            RefreshWorkflowInfo();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Could not load built-in MiniMax H3 workflow");
            workflowInfo = "Built-in workflow failed to load: " + ex.Message;
        }
    }

    private void RefreshWorkflowInfo()
    {
        if (minimaxWorkflow is null)
        {
            WorkflowInfo = "No workflow loaded";
            MappingSummary = "";
            return;
        }

        WorkflowInfo =
            $"{minimaxWorkflow.SourceLabel} - {minimaxWorkflow.Nodes.Count} nodes, "
            + $"{minimaxWorkflow.OutputNodeNames.Count} output node(s)";
        MappingSummary = minimaxWorkflow.MappingSummary;
    }

    // ------------------------------------------------------------------ commands: clip queue

    [RelayCommand]
    private void AddClip()
    {
        var clip = new VideoStoryClip
        {
            Seconds = 6,
            Seed = -1,
            ContinuityMode = DefaultContinuityMode,
        };
        Clips.Add(clip);
        SelectedClip = clip;
        UpdatePlanSummary();
    }

    [RelayCommand]
    private void RemoveClip()
    {
        if (SelectedClip is null)
        {
            return;
        }

        var index = Clips.IndexOf(SelectedClip);
        Clips.Remove(SelectedClip);
        SelectedClip = Clips.Count > 0 ? Clips[Math.Min(index, Clips.Count - 1)] : null;
        UpdatePlanSummary();
    }

    [RelayCommand]
    private void MoveClipUp() => MoveClip(-1);

    [RelayCommand]
    private void MoveClipDown() => MoveClip(1);

    private void MoveClip(int direction)
    {
        if (SelectedClip is null)
        {
            return;
        }

        var index = Clips.IndexOf(SelectedClip);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= Clips.Count)
        {
            return;
        }

        Clips.Move(index, target);
        SelectedClip = Clips[target];
        UpdatePlanSummary();
    }

    [RelayCommand]
    private void ClearClips()
    {
        Clips.Clear();
        SelectedClip = null;
        UpdatePlanSummary();
    }

    /// <summary>
    /// Splits the selected clip's prompt (or description) into per-chunk beats so a long
    /// prompt does not repeat identically for every chunk. Beats are mapped 1:1 to the
    /// Wan 2.2 chunk count derived from clip seconds / MaxChunkSeconds.
    /// </summary>
    [RelayCommand]
    private void SplitPromptIntoBeats()
    {
        var clip = SelectedClip;
        if (clip is null)
            return;

        var source = !string.IsNullOrWhiteSpace(clip.Prompt)
            ? clip.Prompt.Trim()
            : (!string.IsNullOrWhiteSpace(clip.Description) ? clip.Description.Trim() : "");

        if (string.IsNullOrWhiteSpace(source))
        {
            StatusText = "Nothing to split - enter a Prompt or Description first.";
            return;
        }

        var fps = Math.Clamp(clip.FpsOverride ?? GlobalFps, 1, 60);
        var totalSeconds = Math.Max(0.1, clip.Seconds);
        var chunkCount =
            MaxChunkSeconds > 0 ? Math.Max(1, (int)Math.Ceiling(totalSeconds / MaxChunkSeconds)) : 1;

        // Always split into content-based beats, then map to the available chunks.
        var allBeats = SplitIntoBeats(source, Math.Max(chunkCount, 1));

        clip.ChunkBeats.Clear();
        foreach (var b in allBeats)
        {
            clip.ChunkBeats.Add(b);
        }

        var used = Math.Min(allBeats.Count, chunkCount);
        UpdatePlanSummary();
        if (allBeats.Count > chunkCount)
        {
            StatusText =
                $"Split into {allBeats.Count} beat(s); only {used} fit {chunkCount} chunk(s). Add more clips or raise Max chunk seconds to use the rest.";
        }
        else
        {
            StatusText = $"Split prompt into {allBeats.Count} beat(s) for {chunkCount} chunk(s).";
        }
    }

    // Split a free-text prompt into semantic beats.
    // Priority: sentence boundaries (. ! ?), then connective words (" then ", " and ", ","),
    // then commas. Falls back to the whole prompt if splitting yields nothing.
    // <count> is a soft target - the method returns all beats found, never just one.
    private static List<VideoStoryBeat> SplitIntoBeats(string source, int count)
    {
        var candidates = new List<string>();

        // 1. Sentence boundaries keep beats coherent.
        var sentenceParts = Regex.Split(source, @"(?<=[.!?])\s+");
        foreach (var s in sentenceParts)
        {
            var t = s.Trim();
            if (t.Length > 0)
                candidates.Add(t);
        }

        // 2. If not enough beats, break on connective phrases.
        if (candidates.Count < Math.Max(1, count))
        {
            candidates = Regex
                .Split(source, @"\s+(?:then|and then|,)\s+", RegexOptions.IgnoreCase)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();
        }

        // 3. Last resort: commas.
        if (candidates.Count < Math.Max(1, count))
        {
            candidates = source.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        }

        var beats = new List<VideoStoryBeat>();
        if (candidates.Count == 0)
        {
            beats.Add(new VideoStoryBeat { Prompt = source });
        }
        else
        {
            foreach (var c in candidates)
            {
                beats.Add(new VideoStoryBeat { Prompt = c });
            }
        }

        return beats;
    }

    // ------------------------------------------------------------------ commands: environment + character sheets

    [RelayCommand]
    private async Task AddEnvironmentImageAsync()
    {
        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
            {
                return;
            }

            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Select environment / scene image",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Image files")
                        {
                            Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" },
                        },
                    },
                }
            );

            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            {
                EnvironmentImagePath = path;
                StatusText = $"Environment image set: {Path.GetFileName(path)}";
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to pick environment image");
            notifications.Show("Image error", ex.Message, NotificationType.Error);
        }
    }

    [RelayCommand]
    private void ClearEnvironmentImage()
    {
        EnvironmentImagePath = "";
        StatusText = "Environment image cleared.";
    }

    [RelayCommand]
    private async Task AddCharacterSheetAsync()
    {
        if (CharacterSheetPaths.Count >= 4)
        {
            notifications.Show(
                "Limit reached",
                "Up to 4 character sheets are allowed.",
                NotificationType.Warning
            );
            return;
        }

        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
            {
                return;
            }

            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Add character sheet image(s)",
                    AllowMultiple = true,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Image files")
                        {
                            Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" },
                        },
                    },
                }
            );

            var added = 0;
            foreach (var file in files)
            {
                if (CharacterSheetPaths.Count >= 4)
                {
                    break;
                }

                if (file.TryGetLocalPath() is { } path)
                {
                    CharacterSheetPaths.Add(path);
                    added++;
                }
            }

            if (added > 0)
            {
                StatusText = $"Added {added} character sheet(s).";
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to pick character sheet");
            notifications.Show("Image error", ex.Message, NotificationType.Error);
        }
    }

    [RelayCommand]
    private void RemoveCharacterSheet(string? path)
    {
        if (path is not null)
        {
            CharacterSheetPaths.Remove(path);
        }
    }

    [RelayCommand]
    private void ClearCharacterSheets()
    {
        CharacterSheetPaths.Clear();
    }

    // ------------------------------------------------------------------ commands: import / export queue

    /// <summary>Imports a Wan2gp-style queue.json (array of clip objects).</summary>
    [RelayCommand]
    private async Task ImportQueueAsync()
    {
        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
            {
                return;
            }

            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Import clip queue (Wan2gp queue.json)",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } },
                    },
                }
            );

            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path)
            {
                return;
            }

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ValidationException("Queue file must be a JSON array of clips.");
            }

            var imported = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var clip = new VideoStoryClip
                {
                    Prompt = GetString(item, "prompt"),
                    Description = GetString(item, "description"),
                    Seconds = GetDouble(item, "seconds", 6),
                    Seed = GetLong(item, "seed", -1),
                    Label = GetString(item, "label"),
                    ContinuityMode = "inherit",
                };

                if (GetNullableInt(item, "width") is { } w)
                    clip.WidthOverride = w;
                if (GetNullableInt(item, "height") is { } h)
                    clip.HeightOverride = h;
                if (GetNullableInt(item, "fps") is { } fps)
                    clip.FpsOverride = fps;
                if (GetNullableInt(item, "steps") is { } steps)
                    clip.StepsOverride = steps;

                if (
                    item.TryGetProperty("continuity_mode", out var cm)
                    && cm.ValueKind == JsonValueKind.String
                )
                {
                    clip.ContinuityMode = cm.GetString() ?? "inherit";
                }

                if (item.TryGetProperty("ref_images", out var refs) && refs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in refs.EnumerateArray())
                    {
                        if (r.ValueKind == JsonValueKind.String)
                        {
                            var p = r.GetString();
                            if (!string.IsNullOrWhiteSpace(p))
                            {
                                clip.ReferenceImagePaths.Add(p);
                            }
                        }
                    }
                }

                Clips.Add(clip);
                imported++;
            }

            SelectedClip = Clips.LastOrDefault();
            UpdatePlanSummary();
            StatusText = $"Imported {imported} clip(s) from {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to import Video Story queue");
            notifications.Show("Import error", ex.Message, NotificationType.Error);
        }
    }

    [RelayCommand]
    private async Task ExportQueueAsync()
    {
        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
            {
                return;
            }

            var file = await provider.SaveFilePickerAsync(
                new FilePickerSaveOptions
                {
                    Title = "Export clip queue",
                    SuggestedFileName = "queue.json",
                    DefaultExtension = "json",
                    ShowOverwritePrompt = true,
                    FileTypeChoices = new[]
                    {
                        new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } },
                    },
                }
            );

            if (file?.TryGetLocalPath() is not { } path)
            {
                return;
            }

            var payload = Clips.Select(clip => new Dictionary<string, object?>
            {
                ["prompt"] = clip.Prompt,
                ["description"] = string.IsNullOrWhiteSpace(clip.Description) ? null : clip.Description,
                ["seconds"] = clip.Seconds,
                ["seed"] = clip.Seed,
                ["label"] = string.IsNullOrWhiteSpace(clip.Label) ? null : clip.Label,
                ["width"] = clip.WidthOverride,
                ["height"] = clip.HeightOverride,
                ["fps"] = clip.FpsOverride,
                ["steps"] = clip.StepsOverride,
                ["continuity_mode"] = clip.ContinuityMode,
                ["ref_images"] =
                    clip.ReferenceImagePaths.Count == 0
                        ? Array.Empty<string>()
                        : clip.ReferenceImagePaths.ToArray(),
            });

            await File.WriteAllTextAsync(
                path,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true })
            );
            StatusText = $"Exported {Clips.Count} clip(s).";
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to export Video Story queue");
            notifications.Show("Export error", ex.Message, NotificationType.Error);
        }
    }

    // ------------------------------------------------------------------ generation

    protected override async Task GenerateImageImpl(
        GenerateOverrides overrides,
        CancellationToken cancellationToken
    )
    {
        if (!await CheckClientConnectedWithPrompt() || !ClientManager.IsConnected)
        {
            return;
        }

        var client = ClientManager.Client;
        if (client?.OutputImagesDir?.FullPath is not { } outputRoot)
        {
            notifications.Show(
                "Not connected",
                "ComfyUI output directory is unavailable.",
                NotificationType.Error
            );
            return;
        }

        if (Clips.Count == 0)
        {
            notifications.Show(
                "Empty queue",
                "Add at least one clip before generating.",
                NotificationType.Warning
            );
            return;
        }

        var isMinimax = StoryModel == "MinimaxH3";
        if (isMinimax && (minimaxWorkflow is null || minimaxWorkflow.OutputNodeNames.Count == 0))
        {
            notifications.Show("Workflow problem", "No Minimax H3 workflow loaded.", NotificationType.Error);
            return;
        }

        // Preflight
        if (!await RunPreflightCoreAsync(client, outputRoot))
        {
            notifications.Show("Preflight failed", PreflightSummary, NotificationType.Error);
            StatusText = PreflightSummary;
            return;
        }

        var ffmpeg = ResolveFfmpeg(client);
        var runId =
            DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)
            + "_"
            + Guid.NewGuid().ToString("N")[..6];
        var workDir = Path.Combine(Path.GetTempPath(), "StabilityMatrix_VideoStory", runId);
        Directory.CreateDirectory(workDir);

        var sessionSeed = GlobalSeed >= 0 ? GlobalSeed : Random.Shared.NextInt64(0, int.MaxValue);

        var startIndex = Math.Clamp(ResumeFromClip - 1, 0, Math.Max(0, Clips.Count - 1));
        var plannedClips = Enumerable.Range(0, Clips.Count).Where(i => !ShouldSkipClip(i, Clips[i])).ToList();

        var continuityFrame =
            startIndex > 0
            && ReuseContinuityFrame
            && !string.IsNullOrEmpty(lastContinuityFramePath)
            && File.Exists(lastContinuityFramePath)
                ? lastContinuityFramePath
                : null;

        try
        {
            UpdatePlanSummary();

            for (var clipIndex = 0; clipIndex < Clips.Count; clipIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var clip = Clips[clipIndex];

                if (ShouldSkipClip(clipIndex, clip))
                {
                    if (lastRunClipVideos.TryGetValue(clipIndex, out var keptVideo) && File.Exists(keptVideo))
                    {
                        sessionVideos.Add(keptVideo);
                        clip.Status = "Kept (reused)";
                    }
                    else
                    {
                        clip.Status = "Kept (skipped)";
                    }

                    clip.IsRunning = false;
                    previousClipPrompt = clip.Prompt;
                    previousClipDescription = clip.Description;
                    RefreshTimeline();
                    continue;
                }

                clip.IsRunning = true;
                clip.Status = "Running";
                OnPropertyChanged(nameof(Clips));
                RefreshTimeline();

                if (isMinimax)
                {
                    await RunMinimaxClipAsync(
                        client,
                        outputRoot,
                        workDir,
                        runId,
                        clipIndex,
                        clip,
                        sessionSeed,
                        continuityFrame,
                        ffmpeg,
                        cancellationToken
                    );
                }
                else
                {
                    await RunWan22ClipAsync(
                        client,
                        outputRoot,
                        workDir,
                        runId,
                        clipIndex,
                        clip,
                        sessionSeed,
                        continuityFrame,
                        ffmpeg,
                        cancellationToken
                    );
                }

                previousClipPrompt = clip.Prompt;
                previousClipDescription = clip.Description;
            }

            if (ChainSession && sessionVideos.Count >= 2 && !string.IsNullOrEmpty(ffmpeg))
            {
                var sessionPath = Path.Combine(outputRoot, $"VideoStory_{runId}_SESSION.mp4");
                if (await ConcatVideosAsync(ffmpeg, sessionVideos, sessionPath, cancellationToken))
                {
                    AddToGallery(sessionPath, "Session (all clips)");
                    StatusText = $"Session complete: {sessionPath}";
                    notifications.Show(
                        "Video Story complete",
                        $"Session video: {sessionPath}",
                        NotificationType.Success
                    );
                }
            }
            else if (StatusText.StartsWith("Clip", StringComparison.Ordinal))
            {
                StatusText = $"Session complete. {sessionVideos.Count} clip video(s) saved.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Session cancelled.";
            foreach (var clip in Clips.Where(c => c.IsRunning))
            {
                clip.IsRunning = false;
                clip.Status = "Cancelled";
            }
            throw;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Video Story session failed");
            StatusText = "Error: " + ex.Message;
            notifications.Show("Video Story error", ex.Message, NotificationType.Error);
        }
        finally
        {
            foreach (var clip in Clips)
            {
                clip.IsRunning = false;
            }

            CurrentChunkStatus = "";
            Dispatcher.UIThread.Post(() => OutputProgress.ClearProgress());
        }
    }

    // ------------------------------------------------------------------ session state (runtime, not persisted)

    [JsonIgnore]
    private List<string> sessionVideos = new();

    [JsonIgnore]
    private int promptIndex = 0;

    [JsonIgnore]
    private string? previousClipPrompt;

    [JsonIgnore]
    private string? previousClipDescription;

    /// <summary>1-based clip number the next run starts from.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ResumeFromClip")]
    private int resumeFromClip = 1;

    /// <summary>When true, clips already marked "Done" are kept instead of regenerated.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("RetryFailedOnly")]
    private bool retryFailedOnly;

    /// <summary>Reuse the last frame extracted by the previous run as the continuity seed on resume.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ReuseContinuityFrame")]
    private bool reuseContinuityFrame = true;

    /// <summary>Chain all clip videos into a single session video at the end.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ChainSession")]
    private bool chainSession = true;

    /// <summary>Use best-frame scoring from the end of each video instead of raw last frame for continuity.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("UseBestFrameContinuity")]
    private bool useBestFrameContinuity = true;

    /// <summary>Enhance each beat's prompt using Florence-2 caption of the previous chunk's end frame.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("EnableBeatEnhance")]
    private bool enableBeatEnhance;

    /// <summary>Optional base prompt prepended to the Florence-2 caption when enhancing beats.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("BeatEnhanceBasePrompt")]
    private string beatEnhanceBasePrompt = "";

    /// <summary>Florence-2 model name (folder under ComfyUI models/LLM).</summary>
    [ObservableProperty]
    [property: JsonPropertyName("Florence2ModelName")]
    private string florence2ModelName = "Florence-2-large";

    /// <summary>Florence-2 task (detailed_caption, more_detailed_caption, etc.).</summary>
    [ObservableProperty]
    [property: JsonPropertyName("Florence2Task")]
    private string florence2Task = "detailed_caption";

    /// <summary>Generate a reference frame before each next beat and use it as that beat's start image.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("EnableGenerateFrame")]
    private bool enableGenerateFrame;

    /// <summary>Optional base prompt used when generating the reference frame for the next beat.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("GenerateFrameBasePrompt")]
    private string generateFrameBasePrompt = "";

    /// <summary>Model used for generating reference frames (txt2img).</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ReferenceFrameModel")]
    private string referenceFrameModel = "SD 1.5";

    /// <summary>Available models for reference frame generation (presets + scanned SD/SDXL checkpoints).</summary>
    [JsonIgnore]
    public ObservableCollection<string> ReferenceFrameModels { get; } =
        new() { "SD 1.5", "SDXL Turbo", "Wan 2.2 TI2V 5B Turbo" };

    /// <summary>Steps for reference frame generation.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ReferenceFrameSteps")]
    private int referenceFrameSteps = 8;

    /// <summary>CFG for reference frame generation.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ReferenceFrameCfg")]
    private double referenceFrameCfg = 7.0;

    /// <summary>Sampler for reference frame generation.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ReferenceFrameSampler")]
    private string referenceFrameSampler = "euler";

    /// <summary>Scheduler for reference frame generation.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ReferenceFrameScheduler")]
    private string referenceFrameScheduler = "simple";

    /// <summary>Custom model file path selected from disk (overrides preset model names).</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ReferenceFrameModelPath")]
    private string referenceFrameModelPath = "";

    /// <summary>Optional LoRA filename applied during reference frame generation ("(none)" = no LoRA).</summary>
    [JsonPropertyName("ReferenceFrameLoraName")]
    private string referenceFrameLoraName = "";
    public string ReferenceFrameLoraName
    {
        get => referenceFrameLoraName;
        set
        {
            var normalized = NormalizeLora(value);
            if (referenceFrameLoraName != normalized)
            {
                referenceFrameLoraName = normalized;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>LoRA strength applied during reference frame generation.</summary>
    [ObservableProperty]
    [property: JsonPropertyName("ReferenceFrameLoraStrength")]
    private double referenceFrameLoraStrength = 1.0;

    /// <summary>Browse for a model file from disk for reference frame generation.</summary>
    [RelayCommand]
    private async Task BrowseReferenceFrameModelAsync()
    {
        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
            {
                return;
            }

            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Select model file",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Model files")
                        {
                            Patterns = new[] { "*.safetensors", "*.ckpt", "*.pth", "*.pt", "*.bin" },
                        },
                    },
                }
            );

            var picked = files.FirstOrDefault();
            if (picked is not null && picked.TryGetLocalPath() is { } path)
            {
                ReferenceFrameModelPath = path;
                StatusText = $"Model selected: {Path.GetFileName(path)}";
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to pick model file");
            notifications.Show("Model error", ex.Message, NotificationType.Error);
        }
    }

    private async Task RunMinimaxClipAsync(
        ComfyClient client,
        string outputRoot,
        string workDir,
        string runId,
        int clipIndex,
        VideoStoryClip clip,
        long sessionSeed,
        string? continuityFrame,
        string ffmpeg,
        CancellationToken cancellationToken
    )
    {
        var fps = Math.Clamp(clip.FpsOverride ?? GlobalFps, 1, 60);
        var width = AlignDimension(clip.WidthOverride ?? GlobalWidth);
        var height = AlignDimension(clip.HeightOverride ?? GlobalHeight);
        var steps = Math.Clamp(clip.StepsOverride ?? GlobalSteps, 1, 100);
        var effectiveContinuity =
            clip.ContinuityMode == "inherit" ? DefaultContinuityMode : clip.ContinuityMode;

        // Wan2gp-style chunking: split long clips into chunks of MaxChunkSeconds each.
        var totalSeconds = Math.Max(0.1, clip.Seconds);
        var chunkCount =
            MaxChunkSeconds > 0 ? Math.Max(1, (int)Math.Ceiling(totalSeconds / MaxChunkSeconds)) : 1;

        var clipVideos = new List<(string Path, int TrimStart, int KeepFrames)>();
        var secondsPerChunk = totalSeconds / chunkCount;

        for (var chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var chunkSeconds = Math.Min(
                MaxChunkSeconds > 0 ? MaxChunkSeconds : totalSeconds,
                totalSeconds - chunkIndex * secondsPerChunk
            );
            if (chunkSeconds <= 0)
                break;

            var windows = BuildWindowPlan(chunkSeconds, fps);
            var seed = clip.Seed >= 0 ? clip.Seed + chunkIndex : sessionSeed + clipIndex * 1000 + chunkIndex;
            var prefix = $"{outputPrefix.Trim('/')}_{runId}_c{clipIndex + 1:00}_k{chunkIndex + 1:00}";

            var files = new List<(string SourcePath, string DestinationRelativePath)>();

            // Reference images: continuity frame + clip's own reference images + character sheets + environment.
            var referenceSources = new List<string>();
            if (effectiveContinuity == "last_frame" && continuityFrame is not null)
            {
                referenceSources.Add(continuityFrame);
            }
            if (effectiveContinuity != "none")
            {
                foreach (
                    var p in clip.ReferenceImagePaths.Where(p =>
                        !string.IsNullOrWhiteSpace(p) && File.Exists(p)
                    )
                )
                {
                    referenceSources.Add(p);
                }
            }

            // Character sheets are always fed as references (they define the characters).
            foreach (var p in CharacterSheetPaths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)))
            {
                referenceSources.Add(p);
            }

            // Environment image is fed as a reference.
            if (!string.IsNullOrWhiteSpace(EnvironmentImagePath) && File.Exists(EnvironmentImagePath))
            {
                referenceSources.Add(EnvironmentImagePath);
            }

            var refRelPaths = new List<string>();
            for (var r = 0; r < referenceSources.Count; r++)
            {
                var src = referenceSources[r];
                var ext = Path.GetExtension(src);
                if (string.IsNullOrWhiteSpace(ext))
                    ext = ".png";
                var rel = $"videostory/{runId}_ref_{promptIndex:000}_{r}{ext}";
                files.Add((src, "input/" + rel));
                refRelPaths.Add(rel);
            }

            var windowWorkflow = minimaxWorkflow!.Clone();
            var prompt = BuildMinimaxPrompt(clip, chunkIndex, chunkCount);
            windowWorkflow.Apply(
                new MinimaxDirectorInjection
                {
                    Prompt = prompt,
                    Seed = seed,
                    Width = width,
                    Height = height,
                    Length = windows.Sum(w => w.KeepFrames),
                    Steps = steps,
                    Fps = fps,
                    FilenamePrefix = prefix,
                    ReferenceImageRelativePaths = refRelPaths,
                    DisableAudio = DisableAudio,
                    BypassClassTypes = Array.Empty<string>(),
                    ModelName = ModelOverride.Trim(),
                    VaeName = VaeOverride.Trim(),
                    ClipName = ClipOverride.Trim(),
                    LoraName = LoraName.Trim(),
                    LoraStrength = LoraStrength,
                    AttentionBackend = "",
                    UseTiledVae = false,
                    VaeTileSize = 256,
                    CacheMethod = "",
                    UpscaleType = "",
                    UpscaleScale = 2.0,
                    UpscaleModelName = "",
                    UpscaleSharpness = 3,
                }
            );

            promptIndex++;
            CurrentChunkStatus = $"Chunk {chunkIndex + 1}/{chunkCount}";
            StatusText =
                $"Clip {clipIndex + 1}/{Clips.Count}, chunk {chunkIndex + 1}/{chunkCount} "
                + $"(prompt {promptIndex}) - queuing...";

            var videosBefore = SnapshotComfyOutputVideos(outputRoot);
            var generationStartedUtc = DateTime.UtcNow.AddSeconds(-2);

            await QueueWindowAsync(client, windowWorkflow.Nodes, files, StatusText, cancellationToken);

            // MiniMax workflows normally use the prefix. The snapshot path also covers workflows
            // that use SaveAnimatedMP4Advanced, which generates its own timestamped filename.
            var video =
                await DiscoverGeneratedVideoAsync(
                    outputRoot,
                    videosBefore,
                    generationStartedUtc,
                    cancellationToken
                ) ?? await WaitForVideoAsync(outputRoot, prefix, cancellationToken);
            if (video is null)
            {
                Logger.Warn("Video Story: no video found for prefix {Prefix}", prefix);
                clip.Status = $"Chunk {chunkIndex + 1}: no output video";
                RefreshTimeline();
                continue;
            }

            AddToGallery(video, $"Clip {clipIndex + 1} / chunk {chunkIndex + 1}");
            clipVideos.Add((video, 0, windows.Sum(w => w.KeepFrames)));

            if (effectiveContinuity == "last_frame" && !string.IsNullOrEmpty(ffmpeg))
            {
                var frame = Path.Combine(workDir, $"last_{promptIndex:000}.png");
                if (await ExtractLastFrameAsync(ffmpeg, video, frame, cancellationToken))
                {
                    continuityFrame = frame;
                    lastContinuityFramePath = frame;
                }
            }

            if (AggressiveMemoryCleanup)
            {
                TrimMemory();
            }
        }

        if (clipVideos.Count == 0)
        {
            clip.Status = "Failed (no output)";
            clip.IsRunning = false;
            RefreshTimeline();
            return;
        }

        string clipVideo;
        if (clipVideos.Count == 1)
        {
            clipVideo = clipVideos[0].Path;
        }
        else if (string.IsNullOrEmpty(ffmpeg))
        {
            clipVideo = clipVideos[0].Path;
            Logger.Warn("Video Story: ffmpeg unavailable, skipping chunk join");
        }
        else
        {
            clipVideo = Path.Combine(outputRoot, $"VideoStory_{runId}_clip{clipIndex + 1:00}.mp4");
            var joined = await JoinWindowsAsync(ffmpeg, clipVideos, clipVideo, fps, cancellationToken);
            if (!joined)
            {
                clipVideo = clipVideos[0].Path;
            }
            else
            {
                AddToGallery(clipVideo, $"Clip {clipIndex + 1} (joined)");
            }
        }

        sessionVideos.Add(clipVideo);
        lastRunClipVideos[clipIndex] = clipVideo;
        clip.Status = $"Done ({clipVideos.Count} chunk(s))";
        clip.IsRunning = false;
        StatusText = $"Clip {clipIndex + 1}/{Clips.Count} done.";
        RefreshTimeline();

        if (AggressiveMemoryCleanup)
        {
            TrimMemory();
        }
    }

    private async Task RunWan22ClipAsync(
        ComfyClient client,
        string outputRoot,
        string workDir,
        string runId,
        int clipIndex,
        VideoStoryClip clip,
        long sessionSeed,
        string? continuityFrame,
        string ffmpeg,
        CancellationToken cancellationToken
    )
    {
        var fps = Math.Clamp(clip.FpsOverride ?? GlobalFps, 1, 60);
        var width = AlignDimension(clip.WidthOverride ?? GlobalWidth);
        var height = AlignDimension(clip.HeightOverride ?? GlobalHeight);
        var steps = Math.Clamp(clip.StepsOverride ?? GlobalSteps, 1, 100);
        var cfg = Math.Clamp(WanCfg, 0.0, 30.0);
        var flowShift = Math.Clamp(WanFlowShift, 0.0, 20.0);
        var samplerName = string.IsNullOrWhiteSpace(WanSampler) ? "euler" : WanSampler.Trim();
        var schedulerName = string.IsNullOrWhiteSpace(WanScheduler) ? "simple" : WanScheduler.Trim();
        var effectiveContinuity =
            clip.ContinuityMode == "inherit" ? DefaultContinuityMode : clip.ContinuityMode;

        var totalSeconds = Math.Max(0.1, clip.Seconds);
        // Keep the FULL clip length here - only individual chunks are capped at 81 frames.
        var totalFrames = SnapWanFrameCount((int)Math.Round(totalSeconds * fps), int.MaxValue);

        // Wan attention memory grows with frame count. The old seconds-based splitting could
        // request 700+ frames at 24 fps, which OOMs even on 6-8 GB cards. Always split by
        // frames and hard-cap each chunk at 81 frames (4n+1).
        var maxFramesPerChunk =
            MaxChunkSeconds > 0
                ? Math.Min(
                    WanMaxFramesPerChunk,
                    SnapWanFrameCount((int)Math.Round((double)MaxChunkSeconds * fps), WanMaxFramesPerChunk)
                )
                : WanMaxFramesPerChunk;
        var chunkCount = Math.Max(1, (int)Math.Ceiling(totalFrames / (double)maxFramesPerChunk));

        var clipVideos = new List<string>();

        for (var chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CurrentChunkStatus = $"Chunk {chunkIndex + 1}/{chunkCount}";
            StatusText =
                $"Clip {clipIndex + 1}/{Clips.Count} · Chunk {chunkIndex + 1}/{chunkCount} — generating...";

            var remainingFrames = totalFrames - chunkIndex * maxFramesPerChunk;
            if (remainingFrames <= 0)
                break;

            var chunkFrames = SnapWanFrameCount(
                Math.Min(maxFramesPerChunk, remainingFrames),
                WanMaxFramesPerChunk
            );
            var seed = clip.Seed >= 0 ? clip.Seed + chunkIndex : sessionSeed + clipIndex * 1000 + chunkIndex;
            var prefix = $"{outputPrefix.Trim('/')}_{runId}_c{clipIndex + 1:00}_k{chunkIndex + 1:00}";

            var files = new List<(string SourcePath, string DestinationRelativePath)>();

            // Determine start image. Wan 2.2 TI2V encodes this image directly into the first
            // latent frames, so a missing/wrong file makes the output look unrelated.
            // Priority: per-beat image (explicitly set by user) > continuity frame > environment
            // > clip reference > character sheet.
            string? startImagePath = null;
            var beatImagePath =
                chunkIndex < clip.ChunkBeats.Count ? clip.ChunkBeats[chunkIndex].ImagePath : null;
            if (!string.IsNullOrWhiteSpace(beatImagePath) && File.Exists(beatImagePath))
            {
                startImagePath = beatImagePath;
            }
            else
            {
                if (effectiveContinuity == "last_frame" && continuityFrame is not null)
                {
                    startImagePath = continuityFrame;
                }
                if (
                    startImagePath is null
                    && !string.IsNullOrWhiteSpace(EnvironmentImagePath)
                    && File.Exists(EnvironmentImagePath)
                )
                {
                    startImagePath = EnvironmentImagePath;
                }
                if (startImagePath is null)
                {
                    startImagePath = clip.ReferenceImagePaths.FirstOrDefault(p =>
                        !string.IsNullOrWhiteSpace(p) && File.Exists(p)
                    );
                }
                if (startImagePath is null)
                {
                    // The user's person sheets were previously only used by MiniMax. Wan needs
                    // them too, otherwise the generated video has no visual anchor.
                    startImagePath = CharacterSheetPaths.FirstOrDefault(p =>
                        !string.IsNullOrWhiteSpace(p) && File.Exists(p)
                    );
                }
            }

            string? startImageRelativePath = null;
            if (startImagePath is not null)
            {
                var ext = Path.GetExtension(startImagePath);
                if (string.IsNullOrWhiteSpace(ext))
                    ext = ".png";
                startImageRelativePath = $"videostory/{runId}_start_{promptIndex:000}{ext}";
                files.Add((startImagePath, "input/" + startImageRelativePath));
            }

            var builder = new ComfyNodeBuilder();

            // Validate model selection before building the graph.
            if (string.IsNullOrWhiteSpace(WanModelOverride))
            {
                throw new ValidationException(
                    "No Wan 2.2 model selected. Click 'Scan ComfyUI models' and choose a diffusion model "
                        + "(UNETLoader) in Session Settings -> Wan 2.2 Model."
                );
            }
            if (string.IsNullOrWhiteSpace(WanVaeOverride))
            {
                throw new ValidationException(
                    "No Wan 2.2 VAE selected. Use 'Scan ComfyUI models' and choose a VAE."
                );
            }
            if (string.IsNullOrWhiteSpace(WanClipOverride))
            {
                throw new ValidationException(
                    "No Wan text encoder selected. Use 'Scan ComfyUI models' and choose a CLIP."
                );
            }

            // Load models (Wan 2.2 pattern)
            var unetLoader = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.UNETLoader
                {
                    Name = builder.Nodes.GetUniqueName("UNETLoader"),
                    UnetName = WanModelOverride.Trim(),
                    WeightDtype = "fp8_e4m3fn_fast",
                }
            );

            var clipLoader = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.CLIPLoader
                {
                    Name = builder.Nodes.GetUniqueName("CLIPLoader"),
                    ClipName = WanClipOverride.Trim(),
                    Type = "wan",
                }
            );

            // Optional LoRA applied to both model and text encoder.
            ModelNodeConnection modelConnection = unetLoader.Output;
            ClipNodeConnection clipConnection = clipLoader.Output;
            if (!string.IsNullOrWhiteSpace(WanLoraName) && WanLoraName != NoneLoraOption)
            {
                var lora = builder.Nodes.AddNamedNode(
                    ComfyNodeBuilder.LoraLoader(
                        builder.Nodes.GetUniqueName("WanLoraLoader"),
                        modelConnection,
                        clipConnection,
                        WanLoraName.Trim(),
                        WanLoraStrength,
                        WanLoraStrength
                    )
                );
                modelConnection = lora.Output1;
                clipConnection = lora.Output2;
            }

            var modelSampling = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ModelSamplingSD3
                {
                    Name = builder.Nodes.GetUniqueName("ModelSamplingSD3"),
                    Model = modelConnection,
                    Shift = flowShift,
                }
            );

            var vaeLoader = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.VAELoader
                {
                    Name = builder.Nodes.GetUniqueName("VAELoader"),
                    VaeName = WanVaeOverride.Trim(),
                }
            );

            // Encode positive prompt (descriptive for Wan 2.2)
            var positivePrompt = BuildWan22Prompt(clip, chunkIndex, chunkCount);
            var posEncode = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.CLIPTextEncode
                {
                    Name = builder.Nodes.GetUniqueName("CLIPTextEncodePositive"),
                    Clip = clipConnection,
                    Text = positivePrompt,
                }
            );

            var negEncode = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.CLIPTextEncode
                {
                    Name = builder.Nodes.GetUniqueName("CLIPTextEncodeNegative"),
                    Clip = clipConnection,
                    Text = "",
                }
            );

            // Load the start image using the EXACT uploaded extension (.jpg must stay .jpg).
            ImageNodeConnection? startImageConnection = null;
            if (startImageRelativePath is not null)
            {
                var loadStartImage = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.LoadImage
                    {
                        Name = builder.Nodes.GetUniqueName("LoadStartImage"),
                        Image = startImageRelativePath,
                    }
                );
                startImageConnection = loadStartImage.Output1;
            }

            // Wan 2.2 TI2V (5B) needs the 48-channel /16 latent that VAE-encodes the start
            // image into the first frames. The Wan 2.1 WanImageToVideo node silently ignores
            // the image on TI2V models and decodes at 2x resolution - both happened here.
            var wanLatent = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.Wan22ImageToVideoLatent
                {
                    Name = builder.Nodes.GetUniqueName("Wan22ImageToVideoLatent"),
                    Vae = vaeLoader.Output,
                    StartImage =
                        startImageConnection
                        ?? throw new ValidationException(
                            "Wan 2.2 requires a start image (environment, clip reference or character sheet)."
                        ),
                    Width = width,
                    Height = height,
                    Length = chunkFrames,
                    BatchSize = 1,
                }
            );

            // Offload transformer blocks to CPU during sampling. This is the only installed
            // helper that reduces VRAM *inside* KSampler; the cleanup node runs between nodes.
            ModelNodeConnection samplerModel = modelSampling.Output;
            if (UseBlockSwap)
            {
                var blockSwap = new NamedComfyNode(builder.Nodes.GetUniqueName("WanBlockSwap"))
                {
                    ClassType = "wanBlockSwap",
                    Inputs = new Dictionary<string, object?>
                    {
                        ["model"] = samplerModel.Data,
                        ["blocks_to_swap"] = Math.Clamp(BlockSwapBlocks, 0, 40),
                        ["offload_img_emb"] = true,
                        ["offload_txt_emb"] = true,
                        ["use_non_blocking"] = false,
                    },
                };
                builder.Nodes.Add(blockSwap.Name, blockSwap);
                samplerModel = new ModelNodeConnection { Data = [blockSwap.Name, 0] };
            }

            // KSampler
            var kSampler = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.KSampler
                {
                    Name = builder.Nodes.GetUniqueName("KSampler"),
                    Model = samplerModel,
                    Seed = (ulong)(seed >= 0 ? seed : Random.Shared.NextInt64(0, int.MaxValue)),
                    Steps = steps,
                    Cfg = cfg,
                    SamplerName = samplerName,
                    Scheduler = schedulerName,
                    Positive = posEncode.Output,
                    Negative = negEncode.Output,
                    LatentImage = wanLatent.Output,
                    Denoise = 1.0,
                }
            );

            // Offload the diffusion model before VAE decode. The passthrough output is consumed
            // by the decode node, so ComfyUI cannot prune this node.
            LatentNodeConnection decodeSamples = kSampler.Output;
            if (OffloadModelBeforeDecode)
            {
                var cleanup = new NamedComfyNode(builder.Nodes.GetUniqueName("Wan22DecodeCleanup"))
                {
                    ClassType = "WANMemoryCleanupNode",
                    Inputs = new Dictionary<string, object?>
                    {
                        ["anything"] = decodeSamples.Data,
                        ["offload_wan_models"] = true,
                        ["offload_cache"] = true,
                    },
                };
                builder.Nodes.Add(cleanup.Name, cleanup);
                decodeSamples = new LatentNodeConnection { Data = [cleanup.Name, 0] };
            }

            ImageNodeConnection decodedFrames;
            if (UseTiledVaeDecode)
            {
                var tiledDecode = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.TiledVAEDecode
                    {
                        Name = builder.Nodes.GetUniqueName("Wan22TiledVAEDecode"),
                        Samples = decodeSamples,
                        Vae = vaeLoader.Output,
                        TileSize = 512,
                        Overlap = 64,
                        TemporalSize = 16,
                        TemporalOverlap = 8,
                    }
                );
                decodedFrames = tiledDecode.Output;
            }
            else
            {
                var plainDecode = builder.Nodes.AddTypedNode(
                    new ComfyNodeBuilder.VAEDecode
                    {
                        Name = builder.Nodes.GetUniqueName("VAEDecode"),
                        Samples = decodeSamples,
                        Vae = vaeLoader.Output,
                    }
                );
                decodedFrames = plainDecode.Output;
            }

            // Live preview for the Story UI dock. Core PreviewImage writes every frame of the
            // batch into ComfyUI/output as a PNG. Select one frame and send it over the
            // websocket instead - SaveImageWebsocket emits preview bytes without touching disk.
            var previewFrame = builder.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ImageFromBatch
                {
                    Name = builder.Nodes.GetUniqueName("PreviewFrameSelect"),
                    Image = decodedFrames,
                    BatchIndex = chunkFrames / 2,
                    Length = 1,
                }
            );
            var preview = new NamedComfyNode(builder.Nodes.GetUniqueName("PreviewWebsocket"))
            {
                ClassType = "SaveImageWebsocket",
                Inputs = new Dictionary<string, object?> { ["images"] = previewFrame.Output.Data },
            };
            builder.Nodes.Add(preview.Name, preview);
            builder.Connections.OutputNodes.Add(preview);

            // Save video - use the Advanced MP4 node that ships as a custom node in this install.
            var saveVideo = builder.Nodes.AddTypedNode(
                new SaveAnimatedMP4Advanced
                {
                    Name = builder.Nodes.GetUniqueName("SaveAnimatedMP4Advanced"),
                    Images = decodedFrames,
                    FilenamePrefix = prefix,
                    Fps = fps,
                    Crf = 18,
                    Codec = "libx264",
                    Container = "mp4",
                    Bitrate = 8000,
                    Seed = (int)(seed >= 0 ? seed : 0),
                    Cfg = cfg,
                    Steps = steps,
                }
            );

            var nodes = builder.ToNodeDictionary();
            var outputNodeNames = new List<string> { saveVideo.Name };

            var generationArgs = new ImageGenerationEventArgs
            {
                Client = client,
                Nodes = nodes,
                OutputNodeNames = outputNodeNames,
                Parameters = new GenerationParameters { Seed = (ulong)seed },
                Project = InferenceProjectDocument.FromLoadable(this),
                FilesToTransfer = files,
                ClearOutputImages = chunkIndex == 0 && clipIndex == 0,
            };

            var videosBefore = SnapshotComfyOutputVideos(outputRoot);
            var generationStartedUtc = DateTime.UtcNow.AddSeconds(-2);

            await RunGeneration(generationArgs, cancellationToken);

            // SaveAnimatedMP4Advanced ignores FilenamePrefix and writes a timestamped file
            // straight to ComfyUI's output folder. Find it by diffing the folder, then fall
            // back to the old prefix wait for nodes that do honour FilenamePrefix.
            var video =
                await DiscoverGeneratedVideoAsync(
                    outputRoot,
                    videosBefore,
                    generationStartedUtc,
                    cancellationToken
                ) ?? await WaitForVideoAsync(outputRoot, prefix, cancellationToken);
            if (video is null)
            {
                Logger.Warn("Video Story: no video found for prefix {Prefix}", prefix);
                clip.Status = $"Chunk {chunkIndex + 1}: no output video";
                RefreshTimeline();
                continue;
            }

            AddToGallery(video, $"Clip {clipIndex + 1} / chunk {chunkIndex + 1}");
            clipVideos.Add(video);

            if (effectiveContinuity == "last_frame" && !string.IsNullOrEmpty(ffmpeg))
            {
                string? continuityFramePath;

                if (UseBestFrameContinuity)
                {
                    // Prefer the best frame from the end of the video (least oversaturated,
                    // most stable) instead of the raw last frame, which tends to be the most
                    // drifted frame and causes cumulative degradation across chunks.
                    continuityFramePath = await ExtractBestFrameFromVideoAsync(
                        ffmpeg,
                        video,
                        workDir,
                        cancellationToken
                    );
                }
                else
                {
                    continuityFramePath = null;
                }

                if (continuityFramePath is null)
                {
                    // Fallback to raw last frame if best-frame scoring fails or is disabled.
                    var fallbackFrame = Path.Combine(workDir, $"last_{promptIndex:000}.png");
                    if (await ExtractLastFrameAsync(ffmpeg, video, fallbackFrame, cancellationToken))
                    {
                        continuityFramePath = fallbackFrame;
                    }
                }

                if (continuityFramePath is not null)
                {
                    continuityFrame = continuityFramePath;
                    lastContinuityFramePath = continuityFramePath;
                }
            }

            if (AggressiveMemoryCleanup)
            {
                TrimMemory();
            }

            promptIndex++;

            // Beat Enhance: use Florence-2 caption of this chunk's end frame to improve the
            // next beat's prompt. Only runs when enabled and there is a next beat to fill.
            if (EnableBeatEnhance && promptIndex < clip.ChunkBeats.Count)
            {
                var nextBeat = clip.ChunkBeats[promptIndex];
                var caption = await Florence2CaptionAsync(
                    ffmpeg,
                    video,
                    workDir,
                    promptIndex,
                    cancellationToken
                );

                var enhancedPrompt = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(BeatEnhanceBasePrompt))
                {
                    enhancedPrompt.Append(BeatEnhanceBasePrompt.Trim());
                    enhancedPrompt.Append(' ');
                }
                if (!string.IsNullOrWhiteSpace(caption))
                {
                    enhancedPrompt.Append(caption.Trim());
                }
                else
                {
                    // Florence-2 not wired - keep existing beat text or use base prompt only.
                    enhancedPrompt.Append(
                        string.IsNullOrWhiteSpace(nextBeat.Prompt)
                            ? "A cinematic continuation of the previous shot."
                            : nextBeat.Prompt
                    );
                }

                nextBeat.Prompt = enhancedPrompt.ToString().Trim();
                StatusText = $"Clip {clipIndex + 1}/{Clips.Count} · beat {promptIndex + 1} enhanced.";
            }

            // Generate Frame: create a reference image for the next beat and set it as that
            // beat's per-beat start image. Per-beat images have highest priority in the start
            // image selection, so this overrides continuity frame / environment / references.
            if (EnableGenerateFrame && promptIndex < clip.ChunkBeats.Count)
            {
                var nextBeat = clip.ChunkBeats[promptIndex];

                var framePrompt = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(GenerateFrameBasePrompt))
                {
                    framePrompt.Append(GenerateFrameBasePrompt.Trim());
                    framePrompt.Append(' ');
                }
                framePrompt.Append(
                    !string.IsNullOrWhiteSpace(nextBeat.Prompt)
                        ? nextBeat.Prompt.Trim()
                        : "A cinematic continuation of the previous shot."
                );

                var refPath = await GenerateReferenceFrameAsync(
                    framePrompt.ToString().Trim(),
                    workDir,
                    promptIndex,
                    cancellationToken
                );

                if (refPath is not null)
                {
                    nextBeat.ImagePath = refPath;
                    StatusText =
                        $"Clip {clipIndex + 1}/{Clips.Count} · beat {promptIndex + 1} reference frame generated.";
                }
                else
                {
                    StatusText =
                        $"Clip {clipIndex + 1}/{Clips.Count} · beat {promptIndex + 1} reference frame skipped (not wired).";
                }
            }
        }

        if (clipVideos.Count == 0)
        {
            clip.Status = "Failed (no output)";
            clip.IsRunning = false;
            RefreshTimeline();
            return;
        }

        string clipVideo;
        if (clipVideos.Count == 1)
        {
            clipVideo = clipVideos[0];
        }
        else if (string.IsNullOrEmpty(ffmpeg))
        {
            clipVideo = clipVideos[0];
            Logger.Warn("Video Story: ffmpeg unavailable, skipping chunk join");
        }
        else
        {
            clipVideo = Path.Combine(outputRoot, $"VideoStory_{runId}_clip{clipIndex + 1:00}.mp4");
            var joined = await JoinVideoFilesAsync(ffmpeg, clipVideos, clipVideo, cancellationToken);
            if (!joined)
            {
                clipVideo = clipVideos[0];
            }
            else
            {
                AddToGallery(clipVideo, $"Clip {clipIndex + 1} (joined)");
            }
        }

        sessionVideos.Add(clipVideo);
        lastRunClipVideos[clipIndex] = clipVideo;
        clip.Status = $"Done ({clipVideos.Count} chunk(s))";
        clip.IsRunning = false;
        StatusText = $"Clip {clipIndex + 1}/{Clips.Count} done.";
        RefreshTimeline();

        if (AggressiveMemoryCleanup)
        {
            TrimMemory();
        }
    }

    // ------------------------------------------------------------------ prompt building

    private string BuildMinimaxPrompt(VideoStoryClip clip, int chunkIndex, int chunkCount)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(clip.Prompt))
        {
            sb.Append(clip.Prompt.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(clip.Description))
        {
            // Minimax H3 structured: fold description into structured fields
            sb.Append($"[Scene: {clip.Description.Trim()}]");
        }

        if (chunkCount > 1)
        {
            sb.Append($" [Chunk {chunkIndex + 1}/{chunkCount}]");
        }

        // Continuity anchor from previous clip
        if (chunkIndex > 0 && !string.IsNullOrWhiteSpace(previousClipPrompt))
        {
            var anchor =
                previousClipPrompt.Trim().Length > 200
                    ? previousClipPrompt.Trim()[..200]
                    : previousClipPrompt.Trim();
            sb.Insert(0, $"CONTINUITY from previous clip: {anchor}...\n\n");
        }

        return sb.ToString();
    }

    private string BuildWan22Prompt(VideoStoryClip clip, int chunkIndex, int chunkCount)
    {
        var sb = new StringBuilder();

        // Per-chunk beat from the local beat splitter takes precedence.
        if (
            chunkIndex < clip.ChunkBeats.Count
            && !string.IsNullOrWhiteSpace(clip.ChunkBeats[chunkIndex].Prompt)
        )
        {
            sb.Append(clip.ChunkBeats[chunkIndex].Prompt.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(clip.Prompt))
        {
            sb.Append(clip.Prompt.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(clip.Description))
        {
            // Wan 2.2 descriptive prompt from description
            sb.Append(clip.Description.Trim());
        }

        if (sb.Length == 0)
        {
            sb.Append("A cinematic scene, smooth motion, high quality.");
        }

        // Keep one short continuity bridge so later chunks know they follow the same shot.
        if (chunkIndex > 0 && sb.Length > 0)
        {
            sb.Append(" The shot continues smoothly from the previous beat.");
        }

        sb.Append(" Smooth camera movement, consistent lighting and characters, cinematic quality.");

        return sb.ToString();
    }

    // ------------------------------------------------------------------ MiniMax H3 window planning & queueing

    private sealed record VideoStoryWindow(int Index, int Length, int TrimStart, int KeepFrames);

    /// <summary>
    /// Builds a single-window plan for a chunk. Video Story already splits by MaxChunkSeconds,
    /// so each chunk is short enough for one H3 generation window.
    /// </summary>
    private List<VideoStoryWindow> BuildWindowPlan(double seconds, int fps)
    {
        fps = Math.Clamp(fps, 1, 60);
        var totalFrames = NormalizeFrameCount((int)Math.Round(Math.Max(0.2, seconds) * fps));
        return new List<VideoStoryWindow> { new(0, totalFrames, 0, totalFrames) };
    }

    /// <summary>
    /// Uploads referenced files, queues the prompt with ComfyUI, and waits for completion.
    /// </summary>
    private async Task QueueWindowAsync(
        ComfyClient client,
        NodeDictionary nodes,
        IReadOnlyList<(string SourcePath, string DestinationRelativePath)> files,
        string status,
        CancellationToken cancellationToken
    )
    {
        foreach (var (source, destination) in files)
        {
            await client.UploadFileAsync(source, destination, cancellationToken);
        }

        Dispatcher.UIThread.Post(() =>
        {
            OutputProgress.IsIndeterminate = true;
            OutputProgress.Text = status;
        });

        var interrupt = cancellationToken.Register(() =>
            client
                .InterruptPromptAsync(new CancellationTokenSource(5000).Token)
                .SafeFireAndForget(ex => Logger.Warn(ex, "Error while interrupting prompt"))
        );

        ComfyTask? promptTask = null;
        client.PreviewImageReceived += OnPreviewImageReceived;
        try
        {
            promptTask = await client.QueuePromptAsync(nodes, cancellationToken);
            promptTask.ProgressUpdate += OnProgressUpdateReceived;
            await promptTask.Task.WaitAsync(cancellationToken);
            Logger.Info("Video Story prompt {Id} finished", promptTask.Id);
        }
        finally
        {
            client.PreviewImageReceived -= OnPreviewImageReceived;
            ImageGalleryCardViewModel.PreviewImage = null;
            ImageGalleryCardViewModel.IsPreviewOverlayEnabled = false;
            await interrupt.DisposeAsync();
            promptTask?.Dispose();
        }
    }

    // ------------------------------------------------------------------ timeline / resume / preflight

    private bool ShouldSkipClip(int index, VideoStoryClip clip)
    {
        var startIndex = Math.Clamp(ResumeFromClip - 1, 0, Math.Max(0, Clips.Count - 1));
        if (index < startIndex)
            return true;

        if (
            RetryFailedOnly
            && (
                clip.Status.StartsWith("Done", StringComparison.OrdinalIgnoreCase)
                || clip.Status.StartsWith("Kept", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            return true;
        }

        return false;
    }

    private void RefreshTimeline()
    {
        void Build()
        {
            TimelineSegments.Clear();
            MaxStartClip = Math.Max(1, Clips.Count);

            if (Clips.Count == 0)
            {
                TimelineSummary = "No clips queued.";
                ResumeSummary = "Add clips to the queue first.";
                return;
            }

            var totalSeconds = Math.Max(0.1, Clips.Sum(c => Math.Max(0.1, c.Seconds)));
            const double available = 900.0;
            var startIndex = Math.Clamp(ResumeFromClip - 1, 0, Clips.Count - 1);
            var planned = 0;

            for (var i = 0; i < Clips.Count; i++)
            {
                var clip = Clips[i];
                var fps = Math.Clamp(clip.FpsOverride ?? GlobalFps, 1, 60);
                var chunkCount =
                    MaxChunkSeconds > 0 ? Math.Max(1, (int)Math.Ceiling(clip.Seconds / MaxChunkSeconds)) : 1;
                var skipped = ShouldSkipClip(i, clip);
                if (!skipped)
                    planned++;

                TimelineSegments.Add(
                    new VideoStoryTimelineSegment
                    {
                        Index = i + 1,
                        Title = clip.DisplayTitle,
                        Seconds = clip.Seconds,
                        ChunkCount = chunkCount,
                        Status = clip.Status,
                        Width = Math.Max(78, Math.Max(0.1, clip.Seconds) / totalSeconds * available),
                        IsResumeStart = i == startIndex && startIndex > 0,
                        IsSkipped = skipped,
                    }
                );
            }

            TimelineSummary = $"{Clips.Count} clip(s) · {totalSeconds:0.#}s";
            ResumeSummary =
                planned == 0
                    ? "Nothing would run - all clips are skipped."
                    : $"Next run: {planned} of {Clips.Count} clip(s), starting at #{startIndex + 1}. "
                        + (RetryFailedOnly ? "Finished clips are kept." : "Earlier clips are kept.");
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Build();
        }
        else
        {
            Dispatcher.UIThread.Post(Build);
        }
    }

    private void UpdatePlanSummary()
    {
        if (Clips.Count == 0)
        {
            PlanSummary = "No clips queued.";
            RefreshTimeline();
            return;
        }

        var builder = new StringBuilder();
        var totalSeconds = 0d;
        var totalChunks = 0;

        for (var i = 0; i < Clips.Count; i++)
        {
            var clip = Clips[i];
            var chunkCount =
                MaxChunkSeconds > 0 ? Math.Max(1, (int)Math.Ceiling(clip.Seconds / MaxChunkSeconds)) : 1;
            totalSeconds += clip.Seconds;
            totalChunks += chunkCount;
            builder.AppendLine($"#{i + 1} {clip.Seconds:0.#}s -> {chunkCount} chunk(s): {clip.DisplayTitle}");
        }

        builder.AppendLine($"Total: {Clips.Count} clip(s), {totalSeconds:0.#}s, {totalChunks} chunk(s)");
        PlanSummary = builder.ToString().TrimEnd();
        RefreshTimeline();
    }

    [RelayCommand]
    private void PreviewPlan()
    {
        UpdatePlanSummary();
        StatusText = "Plan refreshed (nothing was generated).";
    }

    // ------------------------------------------------------------------ reference image handling

    [RelayCommand]
    private async Task AddReferenceImageAsync()
    {
        if (SelectedClip is null)
        {
            return;
        }

        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
            {
                return;
            }

            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Add reference image(s)",
                    AllowMultiple = true,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Image files")
                        {
                            Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" },
                        },
                    },
                }
            );

            var added = 0;
            foreach (var file in files)
            {
                if (file.TryGetLocalPath() is { } path)
                {
                    SelectedClip.ReferenceImagePaths.Add(path);
                    added++;
                }
            }

            if (added > 0)
            {
                StatusText = $"Added {added} reference image(s).";
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to pick reference image");
            notifications.Show("Image error", ex.Message, NotificationType.Error);
        }
    }

    [RelayCommand]
    private void RemoveReferenceImage(string? path)
    {
        if (SelectedClip is not null && path is not null)
        {
            SelectedClip.ReferenceImagePaths.Remove(path);
        }
    }

    [RelayCommand]
    private void ClearReferenceImages()
    {
        SelectedClip?.ReferenceImagePaths.Clear();
    }

    // ------------------------------------------------------------------ per-beat image

    /// <summary>Assign a local image as the start image for a specific beat (chunk).</summary>
    [RelayCommand]
    private async Task AddBeatImageAsync(object? parameter)
    {
        if (parameter is not VideoStoryBeat beat)
        {
            return;
        }

        try
        {
            var provider = App.StorageProvider;
            if (provider is null)
            {
                return;
            }

            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Add start image for this beat",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Image files")
                        {
                            Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" },
                        },
                    },
                }
            );

            var picked = files.FirstOrDefault();
            if (picked is not null && picked.TryGetLocalPath() is { } path)
            {
                beat.ImagePath = path;
                StatusText = $"Start image set for beat: {Path.GetFileName(path)}";
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to pick beat start image");
            notifications.Show("Image error", ex.Message, NotificationType.Error);
        }
    }

    [RelayCommand]
    private void ClearBeatImage(VideoStoryBeat beat)
    {
        if (beat is not null)
        {
            beat.ImagePath = null;
        }
    }

    // ------------------------------------------------------------------ preflight

    [RelayCommand]
    private async Task RunPreflightAsync()
    {
        var client = ClientManager.Client;
        var outputRoot = client?.OutputImagesDir?.FullPath;
        var ok = await RunPreflightCoreAsync(client, outputRoot);
        StatusText = PreflightSummary;
        notifications.Show(
            "Video Story preflight",
            PreflightSummary,
            ok ? NotificationType.Success : NotificationType.Error
        );
    }

    [ObservableProperty]
    [property: JsonIgnore]
    private string preflightSummary = "Preflight has not been run yet.";

    [ObservableProperty]
    [property: JsonIgnore]
    private bool preflightHasErrors;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool preflightHasResult;

    [JsonIgnore]
    public ObservableCollection<VideoStoryPreflightCheck> PreflightChecks { get; } = new();

    private async Task<bool> RunPreflightCoreAsync(ComfyClient? client, string? outputRoot)
    {
        var checks = new List<VideoStoryPreflightCheck>();

        void Add(string label, string detail, PreflightSeverity severity = PreflightSeverity.Ok) =>
            checks.Add(
                new VideoStoryPreflightCheck
                {
                    Label = label,
                    Detail = detail,
                    Severity = severity,
                }
            );

        // 1. Connection
        var connected = ClientManager.IsConnected && client is not null;
        Add(
            "ComfyUI connection",
            connected ? "Connected." : "Not connected - start ComfyUI before running.",
            connected ? PreflightSeverity.Ok : PreflightSeverity.Error
        );

        // 2. Output folder
        if (string.IsNullOrWhiteSpace(outputRoot) || !Directory.Exists(outputRoot))
        {
            Add("Output folder", "ComfyUI's output folder is unavailable.", PreflightSeverity.Error);
        }
        else
        {
            var writable = false;
            try
            {
                var probe = Path.Combine(outputRoot, ".sm_videostory_preflight");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                writable = true;
            }
            catch { }

            Add(
                "Output folder",
                writable ? $"{outputRoot} (writable)" : $"{outputRoot} (NOT writable)",
                writable ? PreflightSeverity.Ok : PreflightSeverity.Error
            );
        }

        // 3. Workflow (Minimax only)
        if (StoryModel == "MinimaxH3")
        {
            if (minimaxWorkflow is null || minimaxWorkflow.OutputNodeNames.Count == 0)
            {
                Add("Workflow", "No Minimax H3 workflow loaded.", PreflightSeverity.Error);
            }
            else
            {
                Add(
                    "Workflow",
                    $"{minimaxWorkflow.SourceLabel}: {minimaxWorkflow.Nodes.Count} nodes.",
                    PreflightSeverity.Ok
                );
            }
        }

        // 4. ffmpeg
        var ffmpeg = client is not null ? ResolveFfmpeg(client) : "";
        var ffmpegResolved = IsFfmpegResolvable(ffmpeg);
        var ffmpegNeeded =
            ChainSession
            || MaxChunkSeconds > 0
            || DefaultContinuityMode == "last_frame"
            || Clips.Any(c => c.ContinuityMode == "last_frame");
        Add(
            "ffmpeg",
            ffmpegResolved
                ? $"Found: {ffmpeg}"
                : $"Not found ({ffmpeg}). Chunk joins, session concat and continuity will be skipped.",
            ffmpegResolved || !ffmpegNeeded ? PreflightSeverity.Ok : PreflightSeverity.Warning
        );

        // 5. Queue
        Add(
            "Clip queue",
            Clips.Count == 0 ? "Queue is empty." : $"{Clips.Count} clip(s) queued.",
            Clips.Count == 0 ? PreflightSeverity.Error : PreflightSeverity.Ok
        );

        // 6. Prompts / descriptions
        var blankClips = Enumerable
            .Range(0, Clips.Count)
            .Where(i =>
                string.IsNullOrWhiteSpace(Clips[i].Prompt) && string.IsNullOrWhiteSpace(Clips[i].Description)
            )
            .Select(i => i + 1)
            .ToList();
        Add(
            "Prompts / descriptions",
            blankClips.Count == 0
                ? "Every clip has a prompt or description."
                : $"Missing prompt/description on clip(s): {string.Join(", ", blankClips)}",
            blankClips.Count == 0 ? PreflightSeverity.Ok : PreflightSeverity.Warning
        );

        // 7. Work estimate
        var totalSeconds = Clips.Sum(c => Math.Max(0.1, c.Seconds));
        var totalChunks = Clips.Sum(c =>
        {
            var cc = MaxChunkSeconds > 0 ? Math.Max(1, (int)Math.Ceiling(c.Seconds / MaxChunkSeconds)) : 1;
            return cc;
        });
        Add(
            "Work estimate",
            $"{totalChunks} ComfyUI prompt(s) for {totalSeconds:0.#}s of video.",
            PreflightSeverity.Ok
        );

        // 8. Resume range
        var startIndex = Math.Clamp(ResumeFromClip - 1, 0, Math.Max(0, Clips.Count - 1));
        var planned = Enumerable.Range(0, Clips.Count).Where(i => !ShouldSkipClip(i, Clips[i])).ToList();
        Add(
            "Resume range",
            planned.Count == 0
                ? "No clips would run - all are skipped."
                : $"Clips #{planned.Min() + 1}..#{planned.Max() + 1} will run ({planned.Count} of {Clips.Count}).",
            planned.Count == 0 ? PreflightSeverity.Error : PreflightSeverity.Ok
        );

        // 9. Reference image paths
        var missingRefs = new List<string>();
        foreach (var clip in Clips)
        {
            foreach (var reference in clip.ReferenceImagePaths)
            {
                if (string.IsNullOrWhiteSpace(reference))
                    continue;
                if (!File.Exists(reference))
                {
                    missingRefs.Add(Path.GetFileName(reference));
                }
            }
        }
        Add(
            "Reference images",
            missingRefs.Count == 0
                ? "All reference images exist."
                : $"Missing: {string.Join("; ", missingRefs.Take(8))}",
            missingRefs.Count == 0 ? PreflightSeverity.Ok : PreflightSeverity.Warning
        );

        // 10. Character sheets
        var missingChars = CharacterSheetPaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && !File.Exists(p))
            .ToList();
        Add(
            "Character sheets",
            missingChars.Count == 0
                ? $"All {CharacterSheetPaths.Count} character sheet(s) exist."
                : $"Missing: {string.Join("; ", missingChars)}",
            missingChars.Count == 0 ? PreflightSeverity.Ok : PreflightSeverity.Warning
        );

        // 11. Environment image
        if (!string.IsNullOrWhiteSpace(EnvironmentImagePath))
        {
            Add(
                "Environment image",
                File.Exists(EnvironmentImagePath) ? EnvironmentImagePath : "NOT found",
                File.Exists(EnvironmentImagePath) ? PreflightSeverity.Ok : PreflightSeverity.Warning
            );
        }

        var errors = checks.Count(c => c.Severity == PreflightSeverity.Error);
        var warnings = checks.Count(c => c.Severity == PreflightSeverity.Warning);
        var ok = checks.Count(c => c.Severity == PreflightSeverity.Ok);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            PreflightChecks.Clear();
            foreach (var check in checks)
                PreflightChecks.Add(check);
            PreflightHasErrors = errors > 0;
            PreflightHasResult = true;
            PreflightSummary =
                $"{checks.Count} checks - {ok} OK, {warnings} warning(s), {errors} error(s). "
                + (
                    errors > 0 ? "Fix the errors before running."
                    : warnings > 0 ? "Ready to run, but review the warnings."
                    : "Ready to run."
                );
        });

        return errors == 0;
    }

    private static bool IsFfmpegResolvable(string ffmpeg)
    {
        if (string.IsNullOrWhiteSpace(ffmpeg))
            return false;
        if (ffmpeg.Contains(Path.DirectorySeparatorChar) || ffmpeg.Contains(Path.AltDirectorySeparatorChar))
        {
            return File.Exists(ffmpeg);
        }
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        return pathEnv
            .Split(Path.PathSeparator)
            .Any(dir => !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir.Trim('"'), ffmpeg)));
    }

    // ------------------------------------------------------------------ shared with Director

    [RelayCommand]
    private void ResetClipStatuses()
    {
        foreach (var clip in Clips)
        {
            clip.Status = "Queued";
            clip.IsRunning = false;
        }
        RefreshTimeline();
        StatusText = "All clip statuses reset to Queued.";
    }

    [RelayCommand]
    private void ResumeFromSelectedClip()
    {
        if (SelectedClip is null)
            return;
        var index = Clips.IndexOf(SelectedClip);
        if (index < 0)
            return;
        ResumeFromClip = index + 1;
        RetryFailedOnly = false;
        RefreshTimeline();
        StatusText = $"Next run will start at clip {ResumeFromClip}. Press 'Run session' when ready.";
    }

    [RelayCommand]
    private void RetryFromFirstUnfinished()
    {
        if (Clips.Count == 0)
            return;
        var target = Clips.Count - 1;
        for (var i = 0; i < Clips.Count; i++)
        {
            if (
                !Clips[i].Status.StartsWith("Done", StringComparison.OrdinalIgnoreCase)
                && !Clips[i].Status.StartsWith("Kept", StringComparison.OrdinalIgnoreCase)
            )
            {
                target = i;
                break;
            }
        }
        ResumeFromClip = target + 1;
        RetryFailedOnly = true;
        RefreshTimeline();
        StatusText = $"Retrying from clip {ResumeFromClip}...";
        ((System.Windows.Input.ICommand)GenerateImageCommand).Execute(GenerateFlags.None);
    }

    // ------------------------------------------------------------------ ffmpeg helpers (copied/adapted from Director)

    private string ResolveFfmpeg(ComfyClient client)
    {
        if (!string.IsNullOrWhiteSpace(FfmpegPath) && File.Exists(FfmpegPath))
        {
            return FfmpegPath;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;
            try
            {
                var candidate = Path.Combine(
                    dir.Trim('"'),
                    OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"
                );
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException) { }
        }

        var comfyRoot = client.LocalServerPath?.FullPath;
        if (!string.IsNullOrEmpty(comfyRoot))
        {
            var binaries = Path.Combine(
                comfyRoot,
                "venv",
                "Lib",
                "site-packages",
                "imageio_ffmpeg",
                "binaries"
            );
            if (Directory.Exists(binaries))
            {
                var bundled = Directory
                    .GetFiles(binaries, OperatingSystem.IsWindows() ? "ffmpeg*.exe" : "ffmpeg*")
                    .FirstOrDefault();
                if (bundled is not null)
                    return bundled;
            }
        }

        return OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
    }

    private static async Task<bool> ExtractLastFrameAsync(
        string ffmpeg,
        string video,
        string output,
        CancellationToken cancellationToken
    )
    {
        var args = new[]
        {
            "-y",
            "-sseof",
            "-0.4",
            "-i",
            video,
            "-frames:v",
            "1",
            "-update",
            "1",
            "-q:v",
            "2",
            output,
        };
        var (code, stderr) = await RunProcessAsync(ffmpeg, args, cancellationToken);
        if (code != 0 || !File.Exists(output))
        {
            Logger.Warn("ffmpeg last-frame extraction failed ({Code}): {Error}", code, stderr);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Extracts candidate frames from the last portion of a generated video and scores each
    /// using ffmpeg signalstats (saturation, brightness). Returns the path to the best frame
    /// — the one least likely to be oversaturated or drifted — suitable as the continuity
    /// start image for the next chunk.
    /// </summary>
    private static async Task<string?> ExtractBestFrameFromVideoAsync(
        string ffmpeg,
        string video,
        string outputDir,
        CancellationToken cancellationToken
    )
    {
        // 1. Get video duration.
        var durationArgs = new[]
        {
            "-v",
            "error",
            "-show_entries",
            "format=duration",
            "-of",
            "default=noprint_wrappers=1:nokey=1",
            video,
        };
        var (durCode, durOut, durErr) = await RunProcessWithStdoutAsync(
            ffmpeg,
            durationArgs,
            cancellationToken
        );
        if (durCode != 0)
        {
            Logger.Warn("ffprobe duration read failed ({Code}): {Error}", durCode, durErr);
            return null;
        }

        if (
            !double.TryParse(
                durOut.Trim(),
                System.Globalization.CultureInfo.InvariantCulture,
                out var duration
            )
            || duration <= 0
        )
        {
            return null;
        }

        // 2. Sample frames from the last ~1.5 seconds (or whole video if shorter).
        var sampleStart = Math.Max(0.2, duration - 1.5);
        var sampleDuration = Math.Min(1.5, duration - sampleStart);

        var candidatesDir = Path.Combine(outputDir, $"videostory_bestframe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(candidatesDir);

        // Extract 5 candidate frames evenly spaced across the sample window.
        var extractArgs = new List<string>
        {
            "-y",
            "-ss",
            sampleStart.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-t",
            sampleDuration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i",
            video,
            "-vf",
            "fps=5,select='eq(pict_type\\,I)'", // keyframes only, up to 5 fps
            "-frames:v",
            "5",
            "-q:v",
            "2",
            Path.Combine(candidatesDir, "cand_%02d.png"),
        };

        var (code, stderr) = await RunProcessAsync(ffmpeg, extractArgs, cancellationToken);
        if (code != 0)
        {
            Logger.Warn("ffmpeg candidate frame extraction failed ({Code}): {Error}", code, stderr);
            return null;
        }

        var candidates = Directory.GetFiles(candidatesDir, "cand_*.png");
        if (candidates.Length == 0)
        {
            return null;
        }

        // 3. Score each candidate using signalstats: prefer moderate saturation, good brightness.
        string? bestPath = null;
        var bestScore = double.MinValue;

        foreach (var cand in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var statsArgs = new[]
            {
                "-v",
                "info",
                "-i",
                cand,
                "-filter_complex",
                "signalstats=stat=tout+verbose",
                "-f",
                "null",
                "-",
            };
            var (statsCode, statsOut, statsErr) = await RunProcessWithStdoutAsync(
                ffmpeg,
                statsArgs,
                cancellationToken
            );
            if (statsCode != 0)
                continue;

            var satAvg = ExtractSignalStat(statsOut, "sat_avg");
            var briAvg = ExtractSignalStat(statsOut, "bri_avg");

            if (!satAvg.HasValue || !briAvg.HasValue)
                continue;

            // Scoring:
            // - Penalty for oversaturation (sat_avg > 0.75 → colors look unnatural)
            // - Penalty for extreme brightness (< 0.15 too dark, > 0.85 too bright)
            // - Prefer frames close to neutral saturation ~0.4-0.6
            var satPenalty = Math.Max(0, satAvg.Value - 0.70) * 3.0; // oversaturated
            var satTooLowPenalty = Math.Max(0, 0.25 - satAvg.Value) * 1.0; // too desaturated
            var briPenalty = Math.Max(0, 0.15 - briAvg.Value) * 2.0 + Math.Max(0, briAvg.Value - 0.85) * 2.0;

            var score = 1.0 - satPenalty - satTooLowPenalty - briPenalty;

            if (score > bestScore)
            {
                bestScore = score;
                bestPath = cand;
            }
        }

        if (bestPath is not null)
        {
            Logger.Info(
                "Video Story: best continuity frame selected (score={Score:F2}) from {Count} candidates",
                bestScore,
                candidates.Length
            );
        }
        else
        {
            Logger.Warn("Video Story: could not score any candidate frames, falling back to last frame");
        }

        return bestPath;
    }

    private static double? ExtractSignalStat(string statsOutput, string statName)
    {
        // signalstats output lines look like:
        // [Parsed_signalstats_0 @ 000001] n: 0 sat_avg: 0.4567 bri_avg: 0.3210 ...
        var match = System.Text.RegularExpressions.Regex.Match(statsOutput, $@"{statName}:\s*([\d.]+)");
        if (
            match.Success
            && double.TryParse(
                match.Groups[1].Value,
                System.Globalization.CultureInfo.InvariantCulture,
                out var value
            )
        )
        {
            return value;
        }
        return null;
    }

    /// <summary>
    /// Enhances the next beat's prompt using a Florence-2 caption of the end of the current video.
    /// Wires to ComfyUI's Florence2ModelLoader + Florence2Run + PreviewAny nodes, then reads
    /// the caption text back from ComfyUI history.
    /// </summary>
    private async Task<string?> Florence2CaptionAsync(
        string ffmpeg,
        string video,
        string workDir,
        int promptIndex,
        CancellationToken cancellationToken
    )
    {
        var client = ClientManager.Client;
        if (client is null)
        {
            Logger.Warn("Video Story Beat Enhance: ComfyUI not connected.");
            return null;
        }

        // Verify Florence-2 nodes are available before queuing.
        var hasModelLoader = await client.HasNodeTypeAsync("Florence2ModelLoader", cancellationToken);
        var hasFlorenceRun = await client.HasNodeTypeAsync("Florence2Run", cancellationToken);
        var hasPreviewAny = await client.HasNodeTypeAsync("PreviewAny", cancellationToken);
        if (!hasModelLoader || !hasFlorenceRun || !hasPreviewAny)
        {
            Logger.Warn(
                "Video Story Beat Enhance: Florence-2 nodes not found (ModelLoader={0}, Run={1}, PreviewAny={2}). "
                    + "Install the comfyui-florence2 custom node pack and restart ComfyUI.",
                hasModelLoader,
                hasFlorenceRun,
                hasPreviewAny
            );
            return null;
        }

        // 1. Extract the best frame from the end of the video (same logic as continuity).
        var framePath = Path.Combine(workDir, $"florence_frame_{promptIndex:000}.png");
        var ok = await ExtractLastFrameAsync(ffmpeg, video, framePath, cancellationToken);
        if (!ok)
        {
            Logger.Warn("Video Story Beat Enhance: could not extract frame for Florence-2 caption");
            return null;
        }

        var ext = Path.GetExtension(framePath);
        if (string.IsNullOrWhiteSpace(ext))
            ext = ".png";
        var frameRelativePath = $"videostory/{promptIndex:000}_florence{ext}";
        var workDirForUpload = Path.GetDirectoryName(framePath) ?? workDir;

        // 2. Build the Florence-2 caption graph.
        var builder = new ComfyNodeBuilder();

        var loadImage = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadImage
            {
                Name = builder.Nodes.GetUniqueName("FlorenceLoadImage"),
                Image = frameRelativePath,
            }
        );

        var florenceLoader = builder.Nodes.AddNamedNode(
            new ComfyNode
            {
                ClassType = "Florence2ModelLoader",
                Inputs = new Dictionary<string, object?>
                {
                    ["model"] = Florence2ModelName,
                    ["precision"] = "fp16",
                },
            }.ToNamedNode(builder.Nodes.GetUniqueName("Florence2ModelLoader"))
        );
        var florenceModel = florenceLoader.GetOutput<StringNodeConnection>(0).Data;

        var florenceRun = builder.Nodes.AddNamedNode(
            new ComfyNode
            {
                ClassType = "Florence2Run",
                Inputs = new Dictionary<string, object?>
                {
                    ["image"] = loadImage.Output1.Data,
                    ["florence2_model"] = florenceModel,
                    ["text_input"] = "",
                    ["task"] = Florence2Task,
                    ["fill_mask"] = false,
                    ["keep_model_loaded"] = false,
                    ["max_new_tokens"] = 256,
                    ["num_beams"] = 3,
                    ["do_sample"] = false,
                },
            }.ToNamedNode(builder.Nodes.GetUniqueName("Florence2Run"))
        );
        var caption = florenceRun.GetOutput<StringNodeConnection>(2).Data;

        var preview = builder.Nodes.AddNamedNode(
            new ComfyNode
            {
                ClassType = "PreviewAny",
                Inputs = new Dictionary<string, object?> { ["source"] = caption },
            }.ToNamedNode(builder.Nodes.GetUniqueName("Florence2PreviewAny"))
        );

        var nodes = builder.ToNodeDictionary();
        var outputNodeNames = new List<string> { preview.Name };

        // Upload the extracted frame to ComfyUI input.
        var files = new List<(string SourcePath, string DestinationRelativePath)>
        {
            (framePath, "input/" + frameRelativePath),
        };
        foreach (var (source, destination) in files)
        {
            await client.UploadFileAsync(source, destination, cancellationToken);
        }

        // Queue and wait.
        var interrupt = cancellationToken.Register(() =>
            client
                .InterruptPromptAsync(new CancellationTokenSource(5000).Token)
                .SafeFireAndForget(ex => Logger.Warn(ex, "Error while interrupting Florence-2 caption"))
        );

        ComfyTask? promptTask = null;
        try
        {
            promptTask = await client.QueuePromptAsync(nodes, cancellationToken);
            await promptTask.Task.WaitAsync(cancellationToken);
            Logger.Info("Video Story Beat Enhance: Florence-2 prompt {Id} finished", promptTask.Id);
        }
        finally
        {
            await interrupt.DisposeAsync();
            promptTask?.Dispose();
        }

        // Read the caption text back from ComfyUI history.
        var texts = await client.GetTextOutputsForExecutedPromptAsync(promptTask.Id, cancellationToken);

        if (texts.TryGetValue(preview.Name, out var lines) && lines.Count > 0)
        {
            var captionText = string.Join(" ", lines.Where(l => !string.IsNullOrWhiteSpace(l))).Trim();
            Logger.Info("Video Story Beat Enhance: Florence-2 caption: {Caption}", captionText);
            return captionText;
        }

        Logger.Warn("Video Story Beat Enhance: no caption text returned from Florence-2");
        return null;
    }

    /// <summary>
    /// Generates a reference frame for the next beat using a real ComfyUI txt2img workflow:
    /// CheckpointLoaderSimple -> CLIPTextEncode (positive) -> KSampler -> VAEDecode -> SaveImage.
    /// The output PNG is discovered from ComfyUI's output folder and returned as the path
    /// to set as the next beat's per-beat start image.
    /// </summary>
    private async Task<string?> GenerateReferenceFrameAsync(
        string prompt,
        string workDir,
        int promptIndex,
        CancellationToken cancellationToken
    )
    {
        var client = ClientManager.Client;
        if (client is null)
        {
            Logger.Warn("Video Story Generate Frame: ComfyUI not connected.");
            return null;
        }

        var modelName = string.IsNullOrWhiteSpace(ReferenceFrameModelPath)
            ? ReferenceFrameModel
            : Path.GetFileName(ReferenceFrameModelPath);

        if (string.IsNullOrWhiteSpace(modelName))
        {
            Logger.Warn("Video Story Generate Frame: no model selected.");
            return null;
        }

        var steps = Math.Clamp(ReferenceFrameSteps, 1, 100);
        var cfg = Math.Clamp(ReferenceFrameCfg, 0.0, 30.0);
        var sampler = string.IsNullOrWhiteSpace(ReferenceFrameSampler)
            ? "euler"
            : ReferenceFrameSampler.Trim();
        var scheduler = string.IsNullOrWhiteSpace(ReferenceFrameScheduler)
            ? "simple"
            : ReferenceFrameScheduler.Trim();
        var seed = (ulong)Random.Shared.NextInt64(0, int.MaxValue);
        var width = AlignDimension(GlobalWidth);
        var height = AlignDimension(GlobalHeight);

        var refPath = Path.Combine(workDir, $"videostory_ref_{promptIndex:000}.png");
        Directory.CreateDirectory(workDir);

        var builder = new ComfyNodeBuilder();

        // 1. CheckpointLoaderSimple loads model + clip + vae in one node.
        var ckptLoader = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.CheckpointLoaderSimple
            {
                Name = builder.Nodes.GetUniqueName("CheckpointLoaderSimple"),
                CkptName = modelName,
            }
        );

        // 2. Encode positive prompt.
        var posEncode = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.CLIPTextEncode
            {
                Name = builder.Nodes.GetUniqueName("CLIPTextEncodePositive"),
                Clip = ckptLoader.Output2,
                Text = prompt,
            }
        );

        // 3. Encode empty negative prompt.
        var negEncode = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.CLIPTextEncode
            {
                Name = builder.Nodes.GetUniqueName("CLIPTextEncodeNegative"),
                Clip = ckptLoader.Output2,
                Text = "",
            }
        );

        // 4. Empty latent for txt2img (no input image).
        var emptyLatent = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.EmptyLatentImage
            {
                Name = builder.Nodes.GetUniqueName("EmptyLatentImage"),
                BatchSize = 1,
                Height = height,
                Width = width,
            }
        );

        // 5. KSampler.
        var kSampler = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.KSampler
            {
                Name = builder.Nodes.GetUniqueName("KSampler"),
                Model = ckptLoader.Output1,
                Seed = seed,
                Steps = steps,
                Cfg = cfg,
                SamplerName = sampler,
                Scheduler = scheduler,
                Positive = posEncode.Output,
                Negative = negEncode.Output,
                LatentImage = emptyLatent.Output,
                Denoise = 1.0,
            }
        );

        // 6. VAEDecode using the VAE from the checkpoint.
        var vaeDecode = builder.Nodes.AddTypedNode(
            new ComfyNodeBuilder.VAEDecode
            {
                Name = builder.Nodes.GetUniqueName("VAEDecode"),
                Samples = kSampler.Output,
                Vae = ckptLoader.Output3,
            }
        );

        // 7. SaveImage - no typed record exists, so use NamedComfyNode directly.
        var prefix = $"videostory_ref_{promptIndex:000}";
        var saveImage = new NamedComfyNode(builder.Nodes.GetUniqueName("SaveImage"))
        {
            ClassType = "SaveImage",
            Inputs = new Dictionary<string, object?>
            {
                ["images"] = vaeDecode.Output.Data,
                ["filename_prefix"] = prefix,
            },
        };
        builder.Nodes.Add(saveImage.Name, saveImage);
        builder.Connections.OutputNodes.Add(saveImage);

        var nodes = builder.ToNodeDictionary();
        var outputNodeNames = new List<string> { saveImage.Name };

        // Snapshot PNGs already in ComfyUI's output folder so we can diff after generation.
        var outputRoot = client.OutputImagesDir?.FullPath;
        var pngsBefore = SnapshotComfyOutputImages(outputRoot);
        var generationStartedUtc = DateTime.UtcNow.AddSeconds(-2);

        // Queue the prompt and wait for completion.
        var interrupt = cancellationToken.Register(() =>
            client
                .InterruptPromptAsync(new CancellationTokenSource(5000).Token)
                .SafeFireAndForget(ex => Logger.Warn(ex, "Error while interrupting prompt"))
        );

        ComfyTask? promptTask = null;
        try
        {
            promptTask = await client.QueuePromptAsync(nodes, cancellationToken);
            await promptTask.Task.WaitAsync(cancellationToken);
            Logger.Info("Video Story Generate Frame: prompt {Id} finished", promptTask.Id);
        }
        finally
        {
            await interrupt.DisposeAsync();
            promptTask?.Dispose();
        }

        // Discover the newly written PNG.
        var png = await DiscoverGeneratedImageAsync(
            outputRoot,
            pngsBefore,
            generationStartedUtc,
            cancellationToken
        );

        if (png is not null)
        {
            Logger.Info(
                "Video Story Generate Frame: reference frame saved to {Path}. "
                    + "Model={Model}, LoRA={Lora} (strength {Strength}), Steps={Steps}, CFG={Cfg}, "
                    + "Sampler={Sampler}, Scheduler={Scheduler}, Seed={Seed}, Size={W}x{H}.",
                png,
                modelName,
                string.IsNullOrWhiteSpace(ReferenceFrameLoraName) ? "(none)" : ReferenceFrameLoraName,
                ReferenceFrameLoraStrength,
                steps,
                cfg,
                sampler,
                scheduler,
                seed,
                width,
                height
            );
        }
        else
        {
            Logger.Warn("Video Story Generate Frame: no output PNG discovered for prefix {Prefix}", prefix);
        }

        return png;
    }

    /// <summary>
    /// Snapshot PNG files already present in ComfyUI's output directory.
    /// SaveImage writes directly to disk, so this is how we identify the file produced by a generation.
    /// </summary>
    private static Dictionary<string, (long Ticks, long Length)> SnapshotComfyOutputImages(string? outputDir)
    {
        var snapshot = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(outputDir) || !Directory.Exists(outputDir))
        {
            return snapshot;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(outputDir, "*.png", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(file);
                    snapshot[file] = (info.LastWriteTimeUtc.Ticks, info.Length);
                }
                catch
                {
                    // File may be in use or removed while we scan - ignore it.
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Video Story: could not snapshot ComfyUI's output folder for PNGs");
        }

        return snapshot;
    }

    /// <summary>
    /// Poll for a newly written PNG after the prompt finishes. Waits briefly for the encoder
    /// to stop growing the file before returning it.
    /// </summary>
    private static async Task<string?> DiscoverGeneratedImageAsync(
        string? outputDir,
        IReadOnlyDictionary<string, (long Ticks, long Length)> before,
        DateTime startedUtc,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(outputDir) || !Directory.Exists(outputDir))
        {
            return null;
        }

        for (var attempt = 0; attempt < 40; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = new List<(string Path, DateTime Modified)>();

            try
            {
                foreach (
                    var file in Directory.EnumerateFiles(outputDir, "*.png", SearchOption.TopDirectoryOnly)
                )
                {
                    FileInfo info;
                    try
                    {
                        info = new FileInfo(file);
                    }
                    catch
                    {
                        continue;
                    }

                    if (!info.Exists || info.Length < 1024 || info.LastWriteTimeUtc < startedUtc)
                    {
                        continue;
                    }

                    if (
                        before.TryGetValue(file, out var old)
                        && old.Ticks == info.LastWriteTimeUtc.Ticks
                        && old.Length == info.Length
                    )
                    {
                        continue; // Pre-existing file, unchanged.
                    }

                    candidates.Add((file, info.LastWriteTimeUtc));
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Video Story: error while scanning for the generated PNG");
            }

            if (candidates.Count > 0)
            {
                var newest = candidates.OrderByDescending(c => c.Modified).First().Path;
                try
                {
                    var size = new FileInfo(newest).Length;
                    await Task.Delay(200, cancellationToken);
                    if (size == new FileInfo(newest).Length)
                    {
                        return newest;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return newest;
                }

                continue;
            }

            await Task.Delay(300, cancellationToken);
        }

        return null;
    }

    private static async Task<bool> JoinWindowsAsync(
        string ffmpeg,
        IReadOnlyList<(string Path, int TrimStart, int KeepFrames)> segments,
        string output,
        double fps,
        CancellationToken cancellationToken
    )
    {
        var args = new List<string> { "-y" };
        foreach (var segment in segments)
        {
            args.Add("-i");
            args.Add(segment.Path);
        }

        var filter = new StringBuilder();
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            filter.Append(
                $"[{i}:v]trim=start_frame={segment.TrimStart}:end_frame={segment.TrimStart + segment.KeepFrames},"
                    + $"setpts=PTS-STARTPTS[v{i}];"
            );
        }
        filter.Append(string.Concat(Enumerable.Range(0, segments.Count).Select(i => $"[v{i}]")));
        filter.Append($"concat=n={segments.Count}:v=1:a=0[outv]");

        args.AddRange(
            new[]
            {
                "-filter_complex",
                filter.ToString(),
                "-map",
                "[outv]",
                "-c:v",
                "libx264",
                "-preset",
                "veryfast",
                "-crf",
                "18",
                "-pix_fmt",
                "yuv420p",
                "-r",
                fps.ToString(CultureInfo.InvariantCulture),
                output,
            }
        );

        var (code, stderr) = await RunProcessAsync(ffmpeg, args, cancellationToken);
        if (code != 0 || !File.Exists(output))
        {
            Logger.Warn("ffmpeg chunk join failed ({Code}): {Error}", code, stderr);
            return false;
        }
        return true;
    }

    private static async Task<bool> JoinVideoFilesAsync(
        string ffmpeg,
        IReadOnlyList<string> videos,
        string output,
        CancellationToken cancellationToken
    )
    {
        var listPath = Path.Combine(
            Path.GetDirectoryName(output) ?? Path.GetTempPath(),
            Path.GetFileNameWithoutExtension(output) + "_concat.txt"
        );
        var lines = videos.Select(v => $"file '{v.Replace("\\", "/").Replace("'", "'\\''")}'");
        await File.WriteAllLinesAsync(listPath, lines, cancellationToken);

        var (code, stderr) = await RunProcessAsync(
            ffmpeg,
            new[] { "-y", "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy", output },
            cancellationToken
        );

        if (code != 0 || !File.Exists(output))
        {
            Logger.Warn("ffmpeg video concat failed ({Code}): {Error}", code, stderr);
            return false;
        }
        return true;
    }

    private static async Task<bool> ConcatVideosAsync(
        string ffmpeg,
        IReadOnlyList<string> videos,
        string output,
        CancellationToken cancellationToken
    )
    {
        return await JoinVideoFilesAsync(ffmpeg, videos, output, cancellationToken);
    }

    private static async Task<(int ExitCode, string Stderr)> RunProcessAsync(
        string executable,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process =
            Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {executable}");

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(cancellationToken);
        await stdout;
        return (process.ExitCode, await stderr);
    }

    /// <summary>
    /// Like <see cref="RunProcessAsync"/> but also returns stdout, needed for ffprobe/signalstats output.
    /// </summary>
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessWithStdoutAsync(
        string executable,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process =
            Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {executable}");

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(cancellationToken);
        await stdout;
        return (process.ExitCode, await stdout, await stderr);
    }

    private static int AlignDimension(int value) => Math.Max(16, value / 16 * 16);

    private const int WanMaxFramesPerChunk = 81;

    private static int NormalizeFrameCount(int frames)
    {
        frames = Math.Max(5, frames);
        return (int)Math.Ceiling((frames - 5) / 17d) * 17 + 5;
    }

    /// <summary>
    /// Wan accepts 4n+1 frame counts (5, 9, 13 ... 81). Snap to the nearest valid value
    /// without exceeding the cap, so a 6 GB card never receives a 700-frame latent.
    /// </summary>
    private static int SnapWanFrameCount(int frames, int cap)
    {
        var snapped = Math.Max(5, ((frames + 2) / 4) * 4 + 1);
        return cap <= 0 ? snapped : Math.Min(cap, snapped);
    }

    /// <summary>
    /// Snapshot MP4s already present in ComfyUI's output directory. SaveAnimatedMP4Advanced
    /// writes directly to disk and does not emit a gallery image, so this is the primary way
    /// to identify the file produced by a finished chunk.
    /// </summary>
    private static Dictionary<string, (long Ticks, long Length)> SnapshotComfyOutputVideos(string? outputDir)
    {
        var snapshot = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(outputDir) || !Directory.Exists(outputDir))
        {
            return snapshot;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(outputDir, "*.mp4", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(file);
                    snapshot[file] = (info.LastWriteTimeUtc.Ticks, info.Length);
                }
                catch
                {
                    // File may be in use or removed while we scan - ignore it.
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Video Story: could not snapshot ComfyUI's output folder");
        }

        return snapshot;
    }

    /// <summary>
    /// Poll for a newly written MP4 after the prompt finishes. Waits briefly for the encoder
    /// to stop growing the file before returning it.
    /// </summary>
    private static async Task<string?> DiscoverGeneratedVideoAsync(
        string? outputDir,
        IReadOnlyDictionary<string, (long Ticks, long Length)> before,
        DateTime startedUtc,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(outputDir) || !Directory.Exists(outputDir))
        {
            return null;
        }

        for (var attempt = 0; attempt < 40; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = new List<(string Path, DateTime Modified)>();

            try
            {
                foreach (
                    var file in Directory.EnumerateFiles(outputDir, "*.mp4", SearchOption.TopDirectoryOnly)
                )
                {
                    FileInfo info;
                    try
                    {
                        info = new FileInfo(file);
                    }
                    catch
                    {
                        continue;
                    }

                    if (!info.Exists || info.Length < 1024 || info.LastWriteTimeUtc < startedUtc)
                    {
                        continue;
                    }

                    if (
                        before.TryGetValue(file, out var old)
                        && old.Ticks == info.LastWriteTimeUtc.Ticks
                        && old.Length == info.Length
                    )
                    {
                        continue; // Pre-existing file, unchanged.
                    }

                    candidates.Add((file, info.LastWriteTimeUtc));
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Video Story: error while scanning for the generated MP4");
            }

            if (candidates.Count > 0)
            {
                var newest = candidates.OrderByDescending(c => c.Modified).First().Path;
                try
                {
                    var size = new FileInfo(newest).Length;
                    await Task.Delay(200, cancellationToken);
                    if (size == new FileInfo(newest).Length)
                    {
                        return newest;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return newest;
                }

                continue;
            }

            await Task.Delay(300, cancellationToken);
        }

        return null;
    }

    private static async Task<string?> WaitForVideoAsync(
        string outputRoot,
        string prefix,
        CancellationToken cancellationToken
    )
    {
        var normalized = prefix
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);
        var directory = Path.Combine(outputRoot, Path.GetDirectoryName(normalized) ?? "");
        var filePrefix = Path.GetFileName(normalized);

        for (var attempt = 0; attempt < 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(directory))
            {
                var matches = Directory
                    .GetFiles(directory, filePrefix + "*")
                    .Where(x =>
                        x.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                        || x.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
                        || x.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)
                    )
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .ToList();
                if (matches.Count > 0)
                    return matches[0];
            }
            await Task.Delay(1000, cancellationToken);
        }
        return null;
    }

    private void AddToGallery(string path, string label)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var filePath = new FilePath(path);
            if (
                ImageGalleryCardViewModel.ImageSources.Any(source =>
                    string.Equals(
                        source.LocalFile?.FullPath,
                        filePath.FullPath,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
            )
            {
                return;
            }

            ImageGalleryCardViewModel.ImageSources.Add(new ImageSource(filePath) { Label = label });
            EventManager.Instance.OnImageFileAdded(filePath);
        });
    }

    /// <summary>
    /// Host-side memory hygiene (GC + working set trim on Windows).
    /// </summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSize(IntPtr hProcess, nint min, nint max);

    public static void TrimMemory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        if (OperatingSystem.IsWindows())
        {
            try
            {
                SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (nint)(-1), (nint)(-1));
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ small JSON helpers

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static double GetDouble(JsonElement element, string name, double fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : fallback;

    private static long GetLong(JsonElement element, string name, long fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? (long)value.GetDouble()
            : fallback;

    private static int? GetNullableInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? (int)value.GetDouble()
            : null;
}
