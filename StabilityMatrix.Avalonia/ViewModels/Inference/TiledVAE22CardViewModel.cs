using System.ComponentModel.DataAnnotations;
using CommunityToolkit.Mvvm.ComponentModel;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Core.Attributes;

namespace StabilityMatrix.Avalonia.ViewModels.Inference;

/// <summary>
/// Settings for the Wan 2.2 (TI2V 5B) tiled VAE decode addon.
/// <para>
/// Wan 2.2's VAE is a 48-channel, /16 spatial, 4x temporal VAE. Keep it tiled in space
/// only: <c>temporal_size</c> 256 is larger than a normal clip, so the time split never
/// kicks in and spatial tiles still keep decode inside VRAM. Controlled A/B tests showed
/// temporal tiling was NOT the cause of coloured-frame corruption (wrong resolution was),
/// but the larger value is kept as a harmless spatial-only default.
/// </para>
/// </summary>
[View(typeof(TiledVAE22Card))]
[ManagedService]
[RegisterTransient<TiledVAE22CardViewModel>]
public partial class TiledVAE22CardViewModel : LoadableViewModelBase
{
    public const string ModuleKey = "TiledVAE22";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required]
    [Range(64, 4096)]
    private int tileSize = 512;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required]
    [Range(0, 4096)]
    private int overlap = 64;

    /// <summary>
    /// Output frames per temporal tile. Keep this ABOVE the clip length so only spatial
    /// tiling is active. 256 disables the time split for normal short clips; lowering it
    /// is allowed but was not the cause of the earlier colour-blob corruption.
    /// </summary>
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required]
    [Range(8, 4096)]
    private int temporalSize = 256;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required]
    [Range(4, 4096)]
    private int temporalOverlap = 8;

    /// <summary>
    /// Chain a WANMemoryCleanupNode between the sampler and the decode. Because the node's
    /// <c>anything</c> passthrough output is consumed by the decode, it is guaranteed to execute
    /// immediately before the VAE loads - offloading the diffusion model from VRAM first.
    /// </summary>
    [ObservableProperty]
    private bool offloadModelBeforeDecode = true;
}
