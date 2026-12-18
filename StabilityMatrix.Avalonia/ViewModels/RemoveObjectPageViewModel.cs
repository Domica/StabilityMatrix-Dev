using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using Injectio.Attributes;
using SkiaSharp;
using StabilityMatrix.Avalonia.Controls;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.ViewModels.Inference;
using StabilityMatrix.Avalonia.Views;
using StabilityMatrix.Core.Attributes;

namespace StabilityMatrix.Avalonia.ViewModels;

/// <summary>
/// Removes a duplicated person or object from a video using the same
/// crop -> BigLama plate -> feathered paste-back pipeline that was validated
/// on the Minimax H3 clips. All geometry is in pixels of the source frame.
/// </summary>
[View(typeof(RemoveObjectPage))]
[RegisterSingleton<RemoveObjectPageViewModel>]
public partial class RemoveObjectPageViewModel : PageViewModelBase
{
    private readonly IServiceManager<ViewModelBase> vmFactory;

    public RemoveObjectPageViewModel(IServiceManager<ViewModelBase> vmFactory)
    {
        this.vmFactory = vmFactory;
        MaskImageCard = CreateMaskCard(vmFactory);
        MaskImageCard.PropertyChanged += OnMaskCardPropertyChanged;
    }

    private void OnMaskCardPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectImageCardViewModel.ImageSource))
        {
            _ = AutoDetectRangeAsync();
        }
    }

    public override string Title => "Remove Object / Person";

    public override IconSource IconSource => new FASymbolIconSource { Symbol = "fa-solid fa-eraser" };

    private const string DefaultPython = @"F:\StabilityMatrix\Packages\ComfyUI\venv\Scripts\python.exe";
    private const string DefaultFfmpeg = @"F:\FFMPEG\ffmpeg.exe";
    private const string DefaultLamaModel =
        @"F:\StabilityMatrix\Packages\ComfyUI\custom_nodes\comfyui-lama-remover\ckpts\big-lama.pt";
    private const string DefaultComfyRoot = @"F:\StabilityMatrix\Packages\ComfyUI";
    private const string DefaultSam2Model = @"F:\StabilityMatrix\Models\sam2\sam2.1_hiera_small.safetensors";
    private const string DefaultSam2Config =
        @"F:\StabilityMatrix\Packages\ComfyUI\custom_nodes\comfyui-segment-anything-2\sam2_configs\sam2.1_hiera_s.yaml";

    [ObservableProperty]
    private string? videoPath;

    [ObservableProperty]
    private string? outputDirectory;

    [ObservableProperty]
    private string pythonPath = DefaultPython;

    [ObservableProperty]
    private string ffmpegPath = DefaultFfmpeg;

    [ObservableProperty]
    private string lamaModelPath = DefaultLamaModel;

    [ObservableProperty]
    private string comfyRoot = DefaultComfyRoot;

    [ObservableProperty]
    private string sam2ModelPath = DefaultSam2Model;

    [ObservableProperty]
    private string sam2ConfigPath = DefaultSam2Config;

    [ObservableProperty]
    private bool useSam2 = true;

    [ObservableProperty]
    private int maskX = 512;

    [ObservableProperty]
    private int maskY = 52;

    [ObservableProperty]
    private int maskWidth = 170;

    [ObservableProperty]
    private int maskHeight = 384;

    [ObservableProperty]
    private int maskDilation = 3;

    [ObservableProperty]
    private int startFrame;

    [ObservableProperty]
    private int frameCount = 60;

    // Duration in seconds is the primary control. It is converted to a frame
    // count using the source video's real fps inside the worker, so the user
    // does not have to guess "60 frames" any more.
    [ObservableProperty]
    private double startSeconds;

    [ObservableProperty]
    private double durationSeconds = 2.5;

    [ObservableProperty]
    private bool useSeconds = true;

    [ObservableProperty]
    private bool fullVideo = true;

    // 0 = one plate for the whole shot (best for static cameras, no flicker).
    // N > 0 = rebuild the plate every N frames and crossfade (moving camera).
    [ObservableProperty]
    private int plateStride;

    [ObservableProperty]
    private int cleanStripOffset = 8;

    [ObservableProperty]
    private int cleanStripWidth = 40;

    [ObservableProperty]
    private int wallTransitionY = 375;

    [ObservableProperty]
    private double grainAmount = 0.4;

    [ObservableProperty]
    private double bandGain = 1.4;

    [ObservableProperty]
    private double bandSlope = 0.15;

    [ObservableProperty]
    private bool autoBandSlope = true;

    [ObservableProperty]
    private bool bandDetail = true;

    [ObservableProperty]
    private string debugLog = "";

    [ObservableProperty]
    private string? outputPath;

    [ObservableProperty]
    private bool isBusy;
    private int autoDetectBusy;

    public SelectImageCardViewModel MaskImageCard { get; }

    /// <summary>
    /// When true the loaded image is used directly as a mask (white or alpha =
    /// remove); otherwise it is a frame on which the user paints the mask.
    /// </summary>
    [ObservableProperty]
    private bool loadedImageIsMask;

    /// <summary>
    /// When a painted mask is supplied, let SAM2 snap it to the real person
    /// outline. Turning this off paints exactly what was marked, which can
    /// make LaMA invent wall structure around a loose drawing.
    /// </summary>
    [ObservableProperty]
    private bool refineDrawnMask = true;

    private static SelectImageCardViewModel CreateMaskCard(IServiceManager<ViewModelBase> factory)
    {
        var card = factory.Get<SelectImageCardViewModel>();
        card.IsMaskEditorEnabled = true;
        card.IsMaskOverlayEnabled = true;
        return card;
    }

    [RelayCommand]
    private async Task BrowseVideoAsync()
    {
        var files = await App.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = "Select source video",
                AllowMultiple = false,
                FileTypeFilter = new List<FilePickerFileType>
                {
                    new("Video Files") { Patterns = new[] { "*.mp4", "*.mov", "*.avi", "*.mkv", "*.webm" } },
                },
            }
        );
        if (files.Count > 0)
        {
            VideoPath = files[0].TryGetLocalPath();
            AppendDebug("Video: " + VideoPath);
            await AutoDetectRangeAsync();
        }
    }

    [RelayCommand]
    private async Task BrowseOutputAsync()
    {
        var folders = await App.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "Select output folder", AllowMultiple = false }
        );
        if (folders.Count > 0)
        {
            OutputDirectory = folders[0].TryGetLocalPath();
            AppendDebug("Output folder: " + OutputDirectory);
        }
    }

    [RelayCommand]
    private async Task UseNextCutDurationAsync()
    {
        if (string.IsNullOrWhiteSpace(VideoPath) || !File.Exists(VideoPath))
        {
            AppendDebug("ERROR: select a video first");
            return;
        }

        var ffmpeg = string.IsNullOrWhiteSpace(FfmpegPath) ? "ffmpeg" : FfmpegPath;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(VideoPath);
            psi.ArgumentList.Add("-filter_complex");
            psi.ArgumentList.Add("select='gt(scene,0.2)',showinfo");
            psi.ArgumentList.Add("-an");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("null");
            psi.ArgumentList.Add("-");

            using var process =
                Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg");
            var err = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            var cuts = new List<double>();
            foreach (var line in err.Split('\n'))
            {
                var idx = line.IndexOf("pts_time:", StringComparison.Ordinal);
                if (idx < 0)
                    continue;
                var rest = line[(idx + 9)..].Trim();
                var end = rest.IndexOfAny(new[] { ' ', '\t', '\r' });
                if (end >= 0)
                    rest = rest[..end];
                if (
                    double.TryParse(
                        rest,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var t
                    )
                    && t > StartSeconds + 0.05
                )
                {
                    cuts.Add(t);
                }
            }

            if (cuts.Count == 0)
            {
                AppendDebug("No scene cut found after Start; keeping current duration");
                return;
            }

            var next = cuts.OrderBy(t => t).First();
            UseSeconds = true;
            DurationSeconds = Math.Round(next - StartSeconds, 2);
            AppendDebug(
                "Duration set to next scene cut: "
                    + next.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " s (duration "
                    + DurationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " s)"
            );
        }
        catch (Exception e)
        {
            AppendDebug("ERROR: scene-cut detection failed: " + e.Message);
        }
    }

    [RelayCommand]
    private async Task AutoDetectRangeAsync()
    {
        if (System.Threading.Interlocked.Exchange(ref autoDetectBusy, 1) != 0)
            return;
        try
        {
            var maskPath = MaskImageCard.ImageSource?.LocalFile?.FullPath;
            if (string.IsNullOrWhiteSpace(VideoPath) || !File.Exists(VideoPath))
            {
                AppendDebug("Auto range: select a video first");
                return;
            }
            if (string.IsNullOrWhiteSpace(maskPath) || !File.Exists(maskPath))
            {
                AppendDebug(
                    "Auto range: load the mask image (a frame with the person painted) to detect timing"
                );
                return;
            }
            if (!File.Exists(PythonPath))
            {
                AppendDebug("Auto range: Python executable not found");
                return;
            }

            var scriptPath = Path.Combine(
                Path.GetTempPath(),
                "sm_auto_range_" + Guid.NewGuid().ToString("N") + ".py"
            );
            File.WriteAllText(scriptPath, AutoRangeScript);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = PythonPath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetTempPath(),
                };
                psi.ArgumentList.Add("-u");
                psi.ArgumentList.Add(scriptPath);
                psi.ArgumentList.Add("--video");
                psi.ArgumentList.Add(VideoPath);
                psi.ArgumentList.Add("--mask");
                psi.ArgumentList.Add(maskPath);
                psi.ArgumentList.Add("--ffmpeg");
                psi.ArgumentList.Add(string.IsNullOrWhiteSpace(FfmpegPath) ? "ffmpeg" : FfmpegPath);

                using var process =
                    Process.Start(psi)
                    ?? throw new InvalidOperationException("Could not start Python process");
                var stdout = await process.StandardOutput.ReadToEndAsync();
                var stderr = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();

                var line = stdout
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault(l => l.StartsWith("RESULT ", StringComparison.Ordinal));
                if (line is null)
                {
                    AppendDebug(
                        "Auto range failed: "
                            + (
                                stderr
                                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                    .LastOrDefault() ?? "no result from detector"
                            )
                    );
                    return;
                }

                var match = System.Text.RegularExpressions.Regex.Match(
                    line,
                    @"start=([0-9.]+)\s+duration=([0-9.]+)\s+score=([0-9.]+)"
                );
                if (!match.Success)
                {
                    AppendDebug("Auto range failed to parse: " + line);
                    return;
                }

                var start = double.Parse(
                    match.Groups[1].Value,
                    System.Globalization.CultureInfo.InvariantCulture
                );
                var duration = double.Parse(
                    match.Groups[2].Value,
                    System.Globalization.CultureInfo.InvariantCulture
                );
                var score = double.Parse(
                    match.Groups[3].Value,
                    System.Globalization.CultureInfo.InvariantCulture
                );

                if (score > 15.0)
                {
                    AppendDebug(
                        "Auto range: mask does not match any shot (score "
                            + score.ToString(System.Globalization.CultureInfo.InvariantCulture)
                            + "), keeping manual timing"
                    );
                    return;
                }

                UseSeconds = true;
                StartSeconds = Math.Round(start, 2);
                DurationSeconds = Math.Round(duration, 2);
                AppendDebug(
                    "Auto range from mask: start="
                        + StartSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " s, duration="
                        + DurationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " s (match score "
                        + score.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + ")"
                );
            }
            finally
            {
                try
                {
                    File.Delete(scriptPath);
                }
                catch
                { /* temp, ignore */
                }
            }
        }
        catch (Exception e)
        {
            AppendDebug("ERROR: auto range detection failed: " + e.Message);
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref autoDetectBusy, 0);
        }
    }

    [RelayCommand]
    private void ClearDebugLog()
    {
        DebugLog = "";
    }

    [RelayCommand]
    private async Task CopyDebugLogAsync()
    {
        if (string.IsNullOrWhiteSpace(DebugLog))
        {
            AppendDebug("[Copy] Nothing to copy");
            return;
        }
        if (App.Clipboard is not { } clipboard)
        {
            AppendDebug("[Copy] Clipboard unavailable");
            return;
        }
        await clipboard.SetTextAsync(DebugLog);
        AppendDebug("[Copy] Debug log copied");
    }

    /// <summary>
    /// Returns either the loaded image itself (already-masked mode) or a
    /// temporary binary PNG rendered from the mask editor.
    /// </summary>
    private string? PrepareMaskImage()
    {
        var path = MaskImageCard.ImageSource?.LocalFile?.FullPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        if (LoadedImageIsMask)
        {
            AppendDebug("Mask: using loaded image directly");
            return path;
        }

        var editor = MaskImageCard.MaskEditorViewModel;
        var canvas = editor?.PaintCanvasViewModel;
        if (canvas is null || !canvas.HasDrawnContent)
        {
            AppendDebug("Mask: no painted area found on the loaded frame");
            return null;
        }

        using var source = SKBitmap.Decode(path);
        if (source is null)
            return null;
        canvas.CanvasSize = new System.Drawing.Size(source.Width, source.Height);

        using var mask = canvas.RenderToBinaryMaskImage(out var replacePixels);
        if (mask is null || replacePixels == 0)
        {
            AppendDebug("Mask: painted area is empty");
            return null;
        }

        var temp = Path.Combine(
            Path.GetTempPath(),
            "sm_remove_mask_" + Guid.NewGuid().ToString("N") + ".png"
        );
        using (var data = mask.Encode(SKEncodedImageFormat.Png, 100))
        using (var stream = File.Create(temp))
            data.SaveTo(stream);
        AppendDebug("Mask: painted " + replacePixels + " pixels");
        return temp;
    }

    [RelayCommand]
    private async Task GenerateAsync()
    {
        if (IsBusy)
            return;

        if (string.IsNullOrWhiteSpace(VideoPath) || !File.Exists(VideoPath))
        {
            AppendDebug("ERROR: Select an existing source video first.");
            return;
        }
        if (!File.Exists(PythonPath))
        {
            AppendDebug("ERROR: Python executable not found: " + PythonPath);
            return;
        }
        if (!File.Exists(LamaModelPath))
        {
            AppendDebug("ERROR: BigLama checkpoint not found: " + LamaModelPath);
            return;
        }
        if (UseSam2 && !File.Exists(Sam2ModelPath))
        {
            AppendDebug("ERROR: SAM2 checkpoint not found: " + Sam2ModelPath);
            return;
        }

        var outputDir = OutputDirectory;
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            outputDir = Path.GetDirectoryName(VideoPath) ?? Path.GetTempPath();
        }
        Directory.CreateDirectory(outputDir);

        var outputFile = Path.Combine(
            outputDir,
            Path.GetFileNameWithoutExtension(VideoPath) + "_removed.mp4"
        );
        var scriptPath = Path.Combine(
            Path.GetTempPath(),
            "sm_remove_object_" + Guid.NewGuid().ToString("N") + ".py"
        );
        var generatedMaskPath = PrepareMaskImage();
        var maskImagePath =
            generatedMaskPath ?? (LoadedImageIsMask ? MaskImageCard.ImageSource?.LocalFile?.FullPath : null);

        File.WriteAllText(scriptPath, PythonScript);

        IsBusy = true;
        OutputPath = null;
        AppendDebug("Remove Object build v14 (2026-12-12) - worker v13, auto range detection from mask");
        AppendDebug(
            "settings: UseSeconds="
                + UseSeconds
                + ", StartSeconds="
                + StartSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ", DurationSeconds="
                + DurationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ", FullVideo="
                + FullVideo
                + ", UseSam2="
                + UseSam2
                + ", RefineDrawnMask="
                + RefineDrawnMask
                + ", AutoBandSlope="
                + AutoBandSlope
        );
        AppendDebug(
            "mask source: " + (string.IsNullOrWhiteSpace(maskImagePath) ? "rectangle" : maskImagePath)
        );
        AppendDebug("Starting removal...");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = PythonPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath(),
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("--video");
            psi.ArgumentList.Add(VideoPath);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(outputFile);
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(LamaModelPath);
            psi.ArgumentList.Add("--ffmpeg");
            psi.ArgumentList.Add(string.IsNullOrWhiteSpace(FfmpegPath) ? "ffmpeg" : FfmpegPath);
            psi.ArgumentList.Add("--x");
            psi.ArgumentList.Add(MaskX.ToString());
            psi.ArgumentList.Add("--y");
            psi.ArgumentList.Add(MaskY.ToString());
            psi.ArgumentList.Add("--w");
            psi.ArgumentList.Add(MaskWidth.ToString());
            psi.ArgumentList.Add("--h");
            psi.ArgumentList.Add(MaskHeight.ToString());
            psi.ArgumentList.Add("--dilate");
            psi.ArgumentList.Add(MaskDilation.ToString());
            psi.ArgumentList.Add("--start");
            psi.ArgumentList.Add(StartFrame.ToString());
            psi.ArgumentList.Add("--count");
            psi.ArgumentList.Add(FrameCount.ToString());
            psi.ArgumentList.Add("--use-seconds");
            psi.ArgumentList.Add(UseSeconds ? "1" : "0");
            psi.ArgumentList.Add("--full-video");
            psi.ArgumentList.Add(FullVideo ? "1" : "0");
            psi.ArgumentList.Add("--start-seconds");
            psi.ArgumentList.Add(StartSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--duration-seconds");
            psi.ArgumentList.Add(DurationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--plate-stride");
            psi.ArgumentList.Add(PlateStride.ToString());
            psi.ArgumentList.Add("--offset");
            psi.ArgumentList.Add(CleanStripOffset.ToString());
            psi.ArgumentList.Add("--strip");
            psi.ArgumentList.Add(CleanStripWidth.ToString());
            psi.ArgumentList.Add("--wall-y");
            psi.ArgumentList.Add(WallTransitionY.ToString());
            psi.ArgumentList.Add("--grain");
            psi.ArgumentList.Add(GrainAmount.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--band-gain");
            psi.ArgumentList.Add(BandGain.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--band-slope");
            psi.ArgumentList.Add(BandSlope.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--auto-band-slope");
            psi.ArgumentList.Add(AutoBandSlope ? "1" : "0");
            psi.ArgumentList.Add("--band-detail");
            psi.ArgumentList.Add(BandDetail ? "1" : "0");
            psi.ArgumentList.Add("--use-sam2");
            psi.ArgumentList.Add(UseSam2 ? "1" : "0");
            psi.ArgumentList.Add("--refine-mask");
            psi.ArgumentList.Add(RefineDrawnMask ? "1" : "0");
            psi.ArgumentList.Add("--sam2-model");
            psi.ArgumentList.Add(Sam2ModelPath);
            psi.ArgumentList.Add("--sam2-config");
            psi.ArgumentList.Add(Sam2ConfigPath);
            psi.ArgumentList.Add("--comfy-root");
            psi.ArgumentList.Add(ComfyRoot);
            if (!string.IsNullOrWhiteSpace(maskImagePath))
            {
                psi.ArgumentList.Add("--mask-image");
                psi.ArgumentList.Add(maskImagePath);
            }

            using var process =
                Process.Start(psi) ?? throw new InvalidOperationException("Could not start Python process");

            process.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    Dispatcher.UIThread.Post(() => AppendDebug(e.Data));
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    Dispatcher.UIThread.Post(() => AppendDebug("ERR " + e.Data));
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await process.WaitForExitAsync();
            if (process.ExitCode == 0 && File.Exists(outputFile))
            {
                OutputPath = outputFile;
                AppendDebug("DONE: " + outputFile);
            }
            else
            {
                AppendDebug("FAILED with exit code " + process.ExitCode);
            }
        }
        catch (Exception e)
        {
            AppendDebug("EXCEPTION: " + e.Message);
        }
        finally
        {
            IsBusy = false;
            try
            {
                File.Delete(scriptPath);
            }
            catch
            { /* temp script, ignore */
            }
            if (generatedMaskPath is not null)
            {
                try
                {
                    File.Delete(generatedMaskPath);
                }
                catch
                { /* temp mask, ignore */
                }
            }
        }
    }

    [RelayCommand]
    private void OpenOutput()
    {
        if (string.IsNullOrWhiteSpace(OutputPath))
            return;
        var folder = Path.GetDirectoryName(OutputPath);
        if (folder is null)
            return;
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }

    private void AppendDebug(string message)
    {
        var line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + message;
        DebugLog += line + Environment.NewLine;
    }

    private const string AutoRangeScript =
        @"import argparse, subprocess, sys
import cv2, numpy as np

p = argparse.ArgumentParser()
p.add_argument('--video', required=True)
p.add_argument('--mask', required=True)
p.add_argument('--ffmpeg', default='ffmpeg')
a = p.parse_args()

cap = cv2.VideoCapture(a.video)
fps = cap.get(cv2.CAP_PROP_FPS) or 24.0
total = int(cap.get(cv2.CAP_PROP_FRAME_COUNT))
width = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH)); height = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
duration = total / fps
if total < 2 or width < 2:
    print('RESULT start=0.000 duration=2.500 score=999 note=bad video')
    sys.exit(0)

cmd = [a.ffmpeg, '-hide_banner', '-i', a.video, '-filter_complex',
       ""select='gt(scene,0.2)',showinfo"", '-an', '-f', 'null', '-']
try:
    pr = subprocess.run(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)
    err = pr.stderr
except Exception as ex:
    err = ''
cuts = []
for line in err.splitlines():
    i = line.find('pts_time:')
    if i < 0:
        continue
    tok = line[i + 9:].split()
    if not tok:
        continue
    try:
        t = float(tok[0])
    except ValueError:
        continue
    if 0.1 < t < duration - 0.1:
        cuts.append(t)
cuts = sorted(set(round(t, 3) for t in cuts))
bounds = [0.0] + cuts + [duration]

mask = cv2.imread(a.mask)
if mask is None:
    print('RESULT start=0.000 duration=%.3f score=999 note=no mask' % min(2.5, duration))
    sys.exit(0)
mask = cv2.resize(mask, (width, height))
rgb = cv2.cvtColor(mask, cv2.COLOR_BGR2RGB)
white = np.min(rgb, axis=2) > 225
sw, sh = 160, 72
valid = cv2.resize((~white).astype(np.uint8) * 255, (sw, sh), interpolation=cv2.INTER_AREA) > 100
if valid.sum() < 100:
    valid = np.ones((sh, sw), dtype=bool)

def gray_small(img):
    g = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY).astype(np.float32)
    g = cv2.resize(g, (sw, sh), interpolation=cv2.INTER_AREA)
    return cv2.GaussianBlur(g, (0, 0), 0.8)

mg = gray_small(mask)

best = None
for si in range(len(bounds) - 1):
    s0, s1 = bounds[si], bounds[si + 1]
    if s1 - s0 < 0.12:
        continue
    for frac in (0.15, 0.50, 0.85):
        t = s0 + (s1 - s0) * frac
        cap.set(cv2.CAP_PROP_POS_MSEC, t * 1000.0)
        ok, f = cap.read()
        if not ok:
            continue
        score = float(np.abs(gray_small(f) - mg)[valid].mean())
        if best is None or score < best[0]:
            best = (score, si, t)
cap.release()

if best is None:
    print('RESULT start=0.000 duration=%.3f score=999 note=no frames' % min(2.5, duration))
    sys.exit(0)

score, si, probe = best
start = bounds[si]
end = bounds[si + 1]
dur = max(0.1, end - start)
print('RESULT start=%.3f duration=%.3f score=%.2f shot=%d probe=%.3f cuts=%s' %
      (start, dur, score, si, probe, ','.join('%.2f' % c for c in cuts)))
";

    private const string PythonScript =
        @"import argparse
import cv2
import numpy as np
import torch
import subprocess
import os
import sys
import types


def log(msg):
    print('[remove] ' + str(msg), flush=True)


WORKER_VERSION = 'v13 (2026-12-12)'
log('worker ' + WORKER_VERSION + ' - duplicate + keeper tracks / 2x crop plate / full video')


p = argparse.ArgumentParser()
p.add_argument('--video', required=True)
p.add_argument('--output', required=True)
p.add_argument('--model', required=True)
p.add_argument('--ffmpeg', default='ffmpeg')
p.add_argument('--x', type=int, default=0)
p.add_argument('--y', type=int, default=0)
p.add_argument('--w', type=int, default=200)
p.add_argument('--h', type=int, default=300)
p.add_argument('--dilate', type=int, default=3)
p.add_argument('--start', type=int, default=0)
p.add_argument('--count', type=int, default=60)
p.add_argument('--plate-stride', type=int, default=0)
p.add_argument('--offset', type=int, default=8)
p.add_argument('--strip', type=int, default=40)
p.add_argument('--wall-y', type=int, default=0)
p.add_argument('--grain', type=float, default=0.4)
p.add_argument('--band-gain', type=float, default=1.4)
p.add_argument('--band-slope', type=float, default=0.15)
p.add_argument('--auto-band-slope', type=int, default=1)
p.add_argument('--band-detail', type=int, default=1)
p.add_argument('--use-sam2', type=int, default=1)
p.add_argument('--sam2-model', default=r'F:\StabilityMatrix\Models\sam2\sam2.1_hiera_small.safetensors')
p.add_argument('--sam2-config', default=r'F:\StabilityMatrix\Packages\ComfyUI\custom_nodes\comfyui-segment-anything-2\sam2_configs\sam2.1_hiera_s.yaml')
p.add_argument('--comfy-root', default=r'F:\StabilityMatrix\Packages\ComfyUI')
p.add_argument('--mask-image', default='')
p.add_argument('--refine-mask', type=int, default=1)
p.add_argument('--use-seconds', type=int, default=1)
p.add_argument('--start-seconds', type=float, default=0.0)
p.add_argument('--duration-seconds', type=float, default=2.5)
p.add_argument('--full-video', type=int, default=1)
a = p.parse_args()
count = max(1, a.count)

log('args use-seconds=%d start=%.3f duration=%.3f full-video=%d use-sam2=%d refine-mask=%d auto-band=%d stride=%d' % (
    a.use_seconds, a.start_seconds, a.duration_seconds, a.full_video,
    a.use_sam2, a.refine_mask, a.auto_band_slope, a.plate_stride))
log('args start-frame=%d frame-count=%d rect=%d,%d,%dx%d dilate=%d' % (
    a.start, a.count, a.x, a.y, a.w, a.h, a.dilate))

log('opening ' + a.video)
cap = cv2.VideoCapture(a.video)
if not cap.isOpened():
    raise RuntimeError('cannot open video')
fps = cap.get(cv2.CAP_PROP_FPS) or 24.0
width = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH))
height = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
log('frame %dx%d @ %.2f fps' % (width, height, fps))

if a.use_seconds:
    a.start = int(round(a.start_seconds * fps))
    count = max(1, int(round(a.duration_seconds * fps)))
    log('timeline %.2f-%.2f s = frames %d..%d (%d frames)' % (
        a.start_seconds, a.start_seconds + a.duration_seconds,
        a.start, a.start + count, count))

x0 = max(0, a.x)
y0 = max(0, a.y)
x1 = min(width, a.x + a.w)
y1 = min(height, a.y + a.h)
if x1 - x0 < 8 or y1 - y0 < 8:
    raise RuntimeError('mask rectangle is outside the frame')

cap.set(cv2.CAP_PROP_POS_FRAMES, a.start)
ok, first = cap.read()
if not ok:
    raise RuntimeError('start frame is beyond end of video')

rect_x1 = x1
mask = np.zeros((height, width), np.uint8)
cv2.rectangle(mask, (x0, y0), (x1 - 1, y1 - 1), 255, -1)
if a.dilate > 0:
    k = cv2.getStructuringElement(cv2.MORPH_RECT, (a.dilate * 2 + 1, a.dilate * 2 + 1))
    mask = cv2.dilate(mask, k)

mask_from_image = False
frame_masks = []
painted_keep = None
if a.mask_image and os.path.exists(a.mask_image):
    mi = cv2.imread(a.mask_image, cv2.IMREAD_UNCHANGED)
    if mi is None:
        raise RuntimeError('cannot read mask image: ' + a.mask_image)
    log('mask image %dx%d channels=%d' % (mi.shape[1], mi.shape[0],
                                          1 if mi.ndim == 2 else mi.shape[2]))
    src_rgb = None
    if mi.ndim == 3 and mi.shape[2] == 4:
        alpha = mi[:, :, 3]
        if int(alpha.min()) < 250 and int(alpha.max()) > 5:
            gray = alpha
            log('mask source: alpha channel')
        else:
            src_rgb = mi[:, :, :3]
    elif mi.ndim == 3:
        src_rgb = mi
    else:
        gray = mi

    if src_rgb is not None:
        # A saved frame with a white painted silhouette is a common input.
        # Do not threshold the whole RGB frame: bright walls, TVs and faces
        # would become part of the mask. Prefer pure-white paint only.
        b, g, r = cv2.split(src_rgb)
        white = (np.minimum(np.minimum(b, g), r) > 235).astype(np.uint8) * 255
        white_px = int((white > 0).sum())
        log('near-white paint pixels: %d' % white_px)
        if white_px >= 500:
            gray = white
            log('mask source: near-white paint from RGB')
        else:
            gray = cv2.cvtColor(src_rgb, cv2.COLOR_BGR2GRAY)
            log('mask source: RGB grayscale')

    if gray.shape != (height, width):
        gray = cv2.resize(gray, (width, height), interpolation=cv2.INTER_NEAREST)
        log('mask image resized to frame %dx%d' % (width, height))
    m8 = (gray > 127).astype(np.uint8) * 255
    closed = cv2.morphologyEx(
        m8, cv2.MORPH_CLOSE,
        cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (31, 31)))
    contours, _ = cv2.findContours(closed, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    filled = np.zeros_like(m8)
    for cnt in contours:
        if cv2.contourArea(cnt) > 60:
            cv2.drawContours(filled, [cnt], -1, 255, -1)
    m8 = filled
    if a.dilate > 0:
        kk = cv2.getStructuringElement(cv2.MORPH_ELLIPSE,
                                       (a.dilate * 2 + 1, a.dilate * 2 + 1))
        m8 = cv2.dilate(m8, kk)
    ys, xs = np.where(m8 > 0)
    if len(xs):
        coverage = len(xs) / float(m8.size)
        bw = (xs.max() - xs.min() + 1) / float(m8.shape[1])
        bh = (ys.max() - ys.min() + 1) / float(m8.shape[0])
        log('painted mask coverage %.3f bbox %.3f x %.3f' % (coverage, bw, bh))
        if coverage > 0.45 or bw * bh > 0.70:
            raise RuntimeError(
                'mask covers too much of the frame (coverage %.1f%%, bbox %.1f%%); '
                'load a tight pure-white silhouette, not a full bright frame'
                % (coverage * 100, bw * bh * 100))
    mask = m8
    mask_from_image = True
    log('mask from image: %d pixels' % int((mask > 0).sum()))


def sam2_setup():
    node_dir = os.path.join(a.comfy_root, 'custom_nodes', 'comfyui-segment-anything-2')
    if a.comfy_root not in sys.path:
        sys.path.insert(0, a.comfy_root)
    pkg = types.ModuleType('sam2node')
    pkg.__path__ = [node_dir]
    sys.modules['sam2node'] = pkg
    from sam2node.load_model import load_model as load_sam2
    dev = torch.device('cuda' if torch.cuda.is_available() else 'cpu')
    log('loading SAM2 on ' + str(dev))
    sm = load_sam2(a.sam2_model, a.sam2_config, 'video', torch.float32, dev)

    S = 1024
    nh = int(round(height * S / float(width)))
    canv = []
    cap.set(cv2.CAP_PROP_POS_FRAMES, a.start)
    for _ in range(count):
        ok, f = cap.read()
        if not ok:
            break
        small = cv2.resize(cv2.cvtColor(f, cv2.COLOR_BGR2RGB), (S, nh),
                           interpolation=cv2.INTER_AREA)
        c = np.zeros((S, S, 3), np.uint8)
        c[:nh] = small
        canv.append(c)
    # SAM2 needs 0..1 input. Feeding 0..255 returns scattered noise, which is
    # what produced the fake corners, 94% masks and leftover body parts.
    vid = torch.from_numpy(np.stack(canv)).permute(0, 3, 1, 2).contiguous().float().to(dev) / 255.0
    log('SAM2 input frames: %d (normalized 0-1)' % len(canv))
    return sm, dev, vid, S, nh


def sam2_track(sm, dev, vid, S, nh, points, labels, box=None, first_only=False):
    sx = S / float(width)
    sy = S / float(height)
    pts = np.array([[p[0] * sx, p[1] * sy] for p in points], np.float32)
    bxx = None
    if box is not None:
        bxx = np.array([box[0] * sx, box[1] * sy, box[2] * sx, box[3] * sy], np.float32)
    out = []
    with torch.inference_mode():
        state = sm.init_state(vid, S, S, device=dev)
        sm.add_new_points_or_box(state, 0, 1, points=pts, labels=labels, box=bxx)
        for _, _, logits in sm.propagate_in_video(state):
            m = (logits[0] > 0).float().cpu().numpy()[0][:nh]
            out.append(cv2.resize(m, (width, height), interpolation=cv2.INTER_LINEAR))
            if first_only:
                break
    return out


def mask_of(prob):
    m = (prob > 0.5).astype(np.uint8) * 255
    m = cv2.morphologyEx(m, cv2.MORPH_CLOSE,
                         cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (21, 21)))
    cs, _ = cv2.findContours(m, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    solid = np.zeros_like(m)
    for c in cs:
        if cv2.contourArea(c) > 400:
            cv2.drawContours(solid, [c], -1, 255, -1)
    return solid


def _solid_from_prob(m, cx0, cy0, cx1, cy1):
    clip = np.zeros_like(m, np.float32)
    clip[cy0:cy1, cx0:cx1] = m[cy0:cy1, cx0:cx1]
    raw = (clip > 0.5).astype(np.uint8) * 255
    closed = cv2.morphologyEx(
        raw, cv2.MORPH_CLOSE,
        cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (31, 31)))
    contours, _ = cv2.findContours(closed, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    solid = np.zeros_like(raw)
    for cnt in contours:
        if cv2.contourArea(cnt) > 500:
            cv2.drawContours(solid, [cnt], -1, 255, -1)
    kk = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (11, 11))
    return cv2.dilate(solid, kk)


def sam2_silhouettes():
    # Tight person silhouettes: one union (for the plate) and one per frame
    # (for paste-back, so a person walking into the area is not overwritten).
    union, per_frame = track_sam2()
    cx0 = max(0, x0 - 24)
    cx1 = min(width, rect_x1 + 24)
    cy0 = max(0, y0 - 24)
    cy1 = min(height, y1 + 24)
    solid = _solid_from_prob(union, cx0, cy0, cx1, cy1)
    frames = [_solid_from_prob(m, cx0, cy0, cx1, cy1) for m in per_frame]
    return solid, frames


dup_masks = []
keeper_masks = []
painted_mask = mask.copy()
if a.use_sam2:
    try:
        sm, dev, vid, S, nh = sam2_setup()
        py, px = np.where(mask > 0)
        bx0, bx1 = int(px.min()), int(px.max()) + 1
        by0, by1 = int(py.min()), int(py.max()) + 1
        dupc = ((bx0 + bx1) // 2, (by0 + by1) // 2)
        neg = [
            (max(0, bx0 - 70), by0 + int((by1 - by0) * 0.45)),
            (min(width - 1, bx1 + 90), by0 + int((by1 - by0) * 0.45)),
            (min(width - 1, bx1 + 110), max(0, by1 - 40)),
        ]
        log('SAM2 duplicate track from painted box x%d-%d y%d-%d' % (bx0, bx1, by0, by1))
        raw_dup = sam2_track(sm, dev, vid, S, nh, neg,
                             np.zeros(len(neg), np.int32),
                             box=(bx0, by0, bx1, by1))
        dup_masks = [mask_of(m) for m in raw_dup]
        if dup_masks:
            ar = [int((m > 0).sum()) for m in dup_masks]
            log('duplicate tracked %d frames (area %d..%d)' % (
                len(dup_masks), min(ar), max(ar)))

        # The person who must stay is the one standing next to the painted
        # silhouette. Try a few points around the mask, keep the closest one
        # that actually yields a standing person.
        best = None
        for side in (-1, 1):
            for dx in (60, 120):
                for fy in (0.35, 0.60):
                    cx = (bx0 - dx) if side < 0 else (bx1 + dx)
                    cy = by0 + int((by1 - by0) * fy)
                    if cx < 4 or cx >= width - 4 or cy < 4 or cy >= height - 4:
                        continue
                    if mask[cy, cx] > 0:
                        continue
                    try:
                        m1 = sam2_track(sm, dev, vid, S, nh, [(cx, cy), dupc],
                                        np.array([1, 0], np.int32), first_only=True)[0]
                    except Exception:
                        continue
                    mm = mask_of(m1)
                    ys2, xs2 = np.where(mm > 0)
                    if len(xs2) < 4000:
                        continue
                    hh = ys2.max() - ys2.min()
                    ww = xs2.max() - xs2.min()
                    if hh < 0.35 * height or ww > 0.45 * width or mm[cy, cx] == 0:
                        continue
                    dist = abs(cx - (bx0 if cx < bx0 else bx1))
                    if best is None or dist < best[0]:
                        best = (dist, (cx, cy), len(xs2))
        if best is not None:
            kp = best[1]
            log('keeper seed (%d,%d) person area %d; tracking the person to keep'
                % (kp[0], kp[1], best[2]))
            raw_k = sam2_track(sm, dev, vid, S, nh, [kp, dupc],
                               np.array([1, 0], np.int32))
            keeper_masks = [mask_of(m) for m in raw_k]
            log('keeper tracked %d frames' % len(keeper_masks))
        else:
            log('no person found beside the mask; plate applies everywhere')

        if dup_masks:
            union0 = dup_masks[0]
            mask = cv2.bitwise_or(mask, union0)
            mask = cv2.dilate(mask, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (11, 11)))
            log('plate mask = painted + duplicate silhouette (%d px)' % int((mask > 0).sum()))

        del sm, vid
        if dev.type == 'cuda':
            torch.cuda.empty_cache()
    except Exception as e:
        log('SAM2 tracking failed, using static mask: ' + str(e)[:200])
        dup_masks = []
        keeper_masks = []
elif mask_from_image:
    log('using supplied mask image directly (SAM2 off)')

yy, xx = np.where(mask > 0)
if len(xx):
    x0 = max(0, int(xx.min()) - 4)
    x1 = min(width, int(xx.max()) + 5)
    y0 = max(0, int(yy.min()) - 4)
    y1 = min(height, int(yy.max()) + 5)
rect_x1 = x1
log('mask x%d-%d y%d-%d area=%d' % (
    x0, x1, y0, y1, int((mask > 0).sum())))

# The duplicate is static, so a temporal median of the window is a cleaner
# plate source than a single frame: transient motion is averaged away.
med_frames = []
step = max(1, count // 48)
k = 0
while k < count and len(med_frames) < 48:
    cap.set(cv2.CAP_PROP_POS_FRAMES, a.start + k)
    ok, f = cap.read()
    if not ok:
        break
    med_frames.append(f)
    k += step
if med_frames:
    ry0 = max(0, y0 - 40)
    ry1 = min(height, y1 + 40)
    rx0 = max(0, x0 - 40)
    rx1 = min(width, x1 + 40)
    stk = np.stack([f[ry0:ry1, rx0:rx1] for f in med_frames], axis=0)
    plate_src = med_frames[0].copy()
    plate_src[ry0:ry1, rx0:rx1] = np.median(stk, axis=0).astype(np.uint8)
    log('plate source: temporal median of %d frames' % len(med_frames))
else:
    plate_src = first

log('loading BigLama')
try:
    model = torch.jit.load(a.model, map_location='cuda').eval().cuda()
    device = 'cuda'
except Exception as e:
    log('cuda load failed, using cpu: ' + str(e)[:120])
    model = torch.jit.load(a.model, map_location='cpu').eval()
    device = 'cpu'


def fit(n):
    return n if n % 8 == 0 else int(n // 8 + 1) * 8


def lama_inpaint(image, m):
    img = Image.fromarray(cv2.cvtColor(image, cv2.COLOR_BGR2RGB))
    w, h = img.size
    pw, ph = fit(w), fit(h)
    if (pw, ph) != (w, h):
        bg = Image.new('RGB', (pw, ph), (0, 0, 0))
        bg.paste(img, (0, 0))
        img = bg
    mm = Image.fromarray(m).convert('L')
    if (pw, ph) != (w, h):
        bgm = Image.new('L', (pw, ph), 0)
        bgm.paste(mm, (0, 0))
        mm = bgm
    mm = ImageOps.invert(mm)
    mm = mm.filter(ImageFilter.GaussianBlur(radius=8))
    mm = mm.point(lambda v: 0 if v > 250 else 255)
    ti = torch.from_numpy(np.array(img).astype(np.float32) / 255).permute(2, 0, 1)[None].to(device)
    tm = torch.from_numpy(np.array(mm).astype(np.float32) / 255)[None, None].to(device)
    with torch.inference_mode():
        out = model(ti, tm)[0]
    out = np.clip(out.cpu().numpy() * 255, 0, 255).astype(np.uint8)
    out = cv2.cvtColor(out.transpose(1, 2, 0), cv2.COLOR_RGB2BGR)
    return out[:h, :w]


from PIL import Image, ImageOps, ImageFilter

log('inpainting plate')
wall_y = a.wall_y if a.wall_y > y0 else y0 + int((y1 - y0) * 0.84)
wall_y = min(wall_y, height - 1)


def lama_crop(image, m):
    # Inpaint a 2x upscaled crop around the hole instead of the whole frame.
    # LaMa sees twice the detail per pixel, which restores real edges (table
    # tops, floor lines) instead of leaving a flat smudge on large masks.
    mx0 = max(0, x0 - 70)
    my0 = max(0, y0 - 70)
    mx1 = min(width, x1 + 70)
    my1 = min(height, y1 + 70)
    crop = image[my0:my1, mx0:mx1]
    cmask = m[my0:my1, mx0:mx1]
    ch, cw = crop.shape[:2]
    scale = 2.0
    while scale > 1.0 and (cw * scale) * (ch * scale) > 2000000:
        scale -= 0.25
    if scale > 1.0:
        up = cv2.resize(crop, None, fx=scale, fy=scale, interpolation=cv2.INTER_CUBIC)
        upm = cv2.resize(cmask, None, fx=scale, fy=scale, interpolation=cv2.INTER_NEAREST)
        o = lama_inpaint(up, upm)
        o = cv2.resize(o, (cw, ch), interpolation=cv2.INTER_AREA)
        log('plate inpaint crop %dx%d at %.2fx' % (cw, ch, scale))
    else:
        o = lama_inpaint(crop, cmask)
    out = image.copy()
    out[my0:my1, mx0:mx1] = o
    return out


def build_plate(frame):
    sx0 = min(width - 4, rect_x1 + a.offset)
    sx1 = min(width, sx0 + max(8, a.strip))
    if sx1 - sx0 < 8:
        sx1 = min(width, rect_x1)
        sx0 = max(0, sx1 - max(8, a.strip))
    clean = frame[y0:wall_y, sx0:sx1].astype(np.float32)
    fill = lama_crop(frame, mask)
    roi = fill[y0:y1, x0:x1].astype(np.float32)

    if not a.band_detail:
        return np.clip(roi, 0, 255).astype(np.uint8)

    # Keep LaMA's 2D structure (corner, ceiling line, furniture) and only add
    # back the horizontal glass bands from a clean strip of the same wall.
    vb = cv2.GaussianBlur(clean, (1, 41), 0)
    band = np.median(clean - vb, axis=1).astype(np.float32)
    # Shear the glass band per column so it follows the real perspective:
    # the beige band is lower on the left and higher on the right. A flat
    # band breaks the corner and reads as a fake horizontal shelf.
    anchor_x = float((sx0 + sx1) // 2)
    slope = a.band_slope
    if a.auto_band_slope:
        # Measure the beige band directly in the clean wall on both sides of
        # the cleared area. Linear fit gives the perspective the eye follows.
        fit_x, fit_y = [], []
        for gx in list(range(max(0, x0 - 60), max(1, x0 - 4), 4)) + \
                   list(range(sx0, min(width, sx1 + 50), 4)):
            col = frame[100:145, gx].mean(axis=1)
            sm = cv2.GaussianBlur(col.reshape(-1, 1), (1, 7), 0).reshape(-1)
            fit_x.append(gx)
            fit_y.append(100 + int(np.argmax(sm)))
        if len(fit_x) >= 4:
            measured = float(np.polyfit(fit_x, fit_y, 1)[0])
            if -0.4 <= measured <= 0.4:
                slope = measured
                log('band slope auto %.3f' % slope)
    band_pad = np.zeros((roi.shape[0], roi.shape[1], 3), np.float32)
    band_n = band.shape[0]
    for col in range(roi.shape[1]):
        gx = x0 + col
        dy = int(round(slope * (gx - anchor_x)))
        for row in range(band_n):
            sy = row + dy
            if 0 <= sy < band_n:
                band_pad[row, col] = band[sy]
    grain_src = clean - cv2.GaussianBlur(clean, (0, 0), 2.0)
    gstd = float(grain_src.std())
    rng = np.random.default_rng(20261210)
    noise = rng.normal(0.0, gstd * a.grain, size=roi.shape).astype(np.float32)

    yy = np.arange(y0, y1)[:, None]
    w_y = np.clip((wall_y - yy) / 25.0, 0, 1).astype(np.float32)
    out = roi + (band_pad * a.band_gain + noise * 0.25) * w_y[:, :, None]
    return np.clip(out, 0, 255).astype(np.uint8)


stride = max(0, a.plate_stride)
plates = []
if stride == 0:
    plates.append(build_plate(plate_src))
    log('clean strip ready (single plate)')
else:
    for key in range(0, count, stride):
        cap.set(cv2.CAP_PROP_POS_FRAMES, a.start + key)
        ok, kf = cap.read()
        if not ok:
            break
        plates.append(build_plate(kf))
    log('built %d plates (stride %d)' % (len(plates), stride))
    if not plates:
        plates.append(build_plate(first))

alpha = cv2.GaussianBlur(mask.astype(np.float32) / 255.0, (0, 0), 3.0)[:, :, None]

# Per-frame paste-back: clear exactly the duplicate, and subtract the person
# who has to stay in front. Without that subtraction the plate is painted over
# the walking man and he turns into a ghost behind the wall.
frame_alpha = []
if dup_masks:
    kd = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (11, 11))
    kk = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (19, 19))
    for fi in range(min(count, len(dup_masks))):
        # SAM2 often stops a little short at the head, so keep everything the
        # user painted as well. The keeper mask below protects the real man.
        dm = cv2.bitwise_or(cv2.dilate(dup_masks[fi], kd), painted_mask)
        a_d = cv2.GaussianBlur(dm.astype(np.float32) / 255.0, (0, 0), 2.5)
        if fi < len(keeper_masks):
            km = cv2.dilate(keeper_masks[fi], kk)
            a_k = cv2.GaussianBlur(km.astype(np.float32) / 255.0, (0, 0), 3.0)
            a_d = a_d * (1.0 - a_k)
        frame_alpha.append(a_d[:, :, None])
if frame_alpha:
    areas = [int((fa[:, :, 0] > 0.5).sum()) for fa in frame_alpha]
    log('per-frame alpha: %d frames (area %d..%d), keeper protection %s' % (
        len(frame_alpha), min(areas), max(areas),
        'on' if keeper_masks else 'off'))
else:
    log('per-frame alpha: 0 - falling back to static mask')

total_frames = int(cap.get(cv2.CAP_PROP_FRAME_COUNT)) or (a.start + count)
if a.full_video:
    out_start = 0
    out_count = total_frames
    log('full video mode: writing all %d frames (%.2f s)' % (
        out_count, out_count / fps))
else:
    out_start = a.start
    out_count = count

cap.set(cv2.CAP_PROP_POS_FRAMES, out_start)
raw_path = os.path.join(os.path.dirname(a.output), '_lama_raw_' + str(os.getpid()) + '.mp4')
writer = cv2.VideoWriter(raw_path, cv2.VideoWriter_fourcc(*'mp4v'), fps, (width, height))
for oi in range(out_count):
    ok, f = cap.read()
    if not ok:
        break
    i = oi if not a.full_video else (oi - a.start)
    in_window = 0 <= i < count
    if in_window:
        if stride == 0 or len(plates) == 1:
            plate = plates[0].astype(np.float32)
        else:
            seg = min(i // stride, len(plates) - 1)
            plate = plates[seg].astype(np.float32)
            if seg > 0:
                fade = min(1.0, (i - seg * stride) / 4.0)
                if fade < 1.0:
                    plate = plates[seg - 1].astype(np.float32) * (1.0 - fade) + plate * fade
        region = f[y0:y1, x0:x1].astype(np.float32)
        if frame_alpha and i < len(frame_alpha):
            al = frame_alpha[i][y0:y1, x0:x1]
        else:
            al = alpha[y0:y1, x0:x1]
        f[y0:y1, x0:x1] = np.clip(plate * al + region * (1 - al), 0, 255).astype(np.uint8)
    writer.write(f)
    if (oi + 1) % 50 == 0:
        log('written %d / %d frames' % (oi + 1, out_count))
writer.release()
log('encoding with audio')

common = ['-y', '-v', 'error', '-i', raw_path]
video_args = ['-c:v', 'libx264', '-crf', '16', '-preset', 'medium', '-pix_fmt', 'yuv420p']
with_audio = common + ['-i', a.video, '-map', '0:v:0', '-map', '1:a:0',
                       '-t', str(out_count / fps)] + video_args + [
                       '-c:a', 'aac', '-b:a', '160k', '-shortest', a.output]
r = subprocess.run([a.ffmpeg] + with_audio, capture_output=True, text=True)
if r.returncode != 0 or not os.path.exists(a.output):
    log('audio mux failed, retrying video only: ' + r.stderr[:200])
    r = subprocess.run([a.ffmpeg] + common + video_args + [a.output],
                       capture_output=True, text=True)
if r.returncode != 0:
    raise RuntimeError('ffmpeg failed: ' + r.stderr[:300])
try:
    os.remove(raw_path)
except Exception:
    pass
log('saved ' + a.output)
";
}
