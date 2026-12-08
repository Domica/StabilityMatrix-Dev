using System;
using System.IO;

namespace StabilityMatrix.Core.Models.FileInterfaces;

/// <summary>
/// Extension methods for identifying MOSS-Image model files.
/// </summary>
public static class MossImageModelExtensions
{
    /// <summary>
    /// Cached architecture detection results, keyed by absolute file path.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string,
        bool
    > ArchitectureCache = new();

    /// <summary>
    /// Detects whether a safetensors file uses the MOSS-Image architecture by
    /// inspecting the tensor names in the safetensors header.
    /// <para>
    /// MOSS-Image weights carry <c>shared_block_modulation.weight</c> together with
    /// <c>layers.0.proj.ffn_up_gate.weight</c> (the same pair ComfyUI core uses in
    /// <c>model_detection.py</c> to set <c>image_model = "moss_image"</c>). Checking
    /// the architecture instead of only the file name means renamed or fine-tuned
    /// MOSS files are recognized as well.
    /// </para>
    /// </summary>
    public static bool IsMossImageArchitecture(this string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        if (!filePath.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))
            return false;

        return ArchitectureCache.GetOrAdd(
            filePath,
            static path =>
            {
                try
                {
                    if (!File.Exists(path))
                        return false;

                    using var stream = File.OpenRead(path);

                    // 8 bytes: little-endian uint64 with the length of the JSON header
                    Span<byte> lengthBuffer = stackalloc byte[8];
                    stream.ReadExactly(lengthBuffer);
                    var jsonLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(
                        lengthBuffer
                    );

                    const ulong MAX_ALLOWED_JSON_LENGTH = 100 * 1024 * 1024;
                    if (jsonLength is 0 or > MAX_ALLOWED_JSON_LENGTH)
                        return false;

                    var jsonBytes = new byte[(int)jsonLength];
                    stream.ReadExactly(jsonBytes);
                    var header = System.Text.Encoding.UTF8.GetString(jsonBytes);

                    // Keys may be prefixed ("model.diffusion_model....") or not, so
                    // match without the leading quote.
                    return header.Contains("shared_block_modulation.weight", StringComparison.Ordinal)
                        && header.Contains("layers.0.proj.ffn_up_gate.weight", StringComparison.Ordinal);
                }
                catch
                {
                    return false;
                }
            }
        );
    }

    /// <summary>
    /// Checks whether a file name belongs to a MOSS-Image diffusion model.
    /// </summary>
    public static bool IsMossImageModel(this string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName))
            return false;

        return fileName.Contains("moss", StringComparison.OrdinalIgnoreCase);
    }
}
