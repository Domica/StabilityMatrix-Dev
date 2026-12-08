using System;
using System.IO;

namespace StabilityMatrix.Core.Models.FileInterfaces;

/// <summary>
/// Extension methods for identifying Krea 2 (K2) model files.
/// </summary>
public static class Krea2ModelExtensions
{
    /// <summary>
    /// Cached architecture detection results, keyed by absolute file path.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string,
        bool
    > ArchitectureCache = new();

    /// <summary>
    /// Detects whether a safetensors file uses the Krea 2 (K2) architecture by
    /// inspecting the tensor names in the safetensors header.
    /// <para>
    /// Krea 2 weights carry the <c>txtfusion.projector.weight</c> tensor. Checking the
    /// architecture instead of only the file name means renamed or fine-tuned Krea 2
    /// files are recognized as well.
    /// </para>
    /// </summary>
    public static bool IsKrea2Architecture(this string filePath)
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

                    return header.Contains("\"txtfusion.projector.weight\"", StringComparison.Ordinal)
                        || header.Contains(
                            "\"model.diffusion_model.txtfusion.projector.weight\"",
                            StringComparison.Ordinal
                        );
                }
                catch
                {
                    return false;
                }
            }
        );
    }

    /// <summary>
    /// Checks whether a file name belongs to a Krea 2 diffusion model.
    /// <para>
    /// Krea 2 fine-tunes are often renamed, but usually keep either <c>krea2</c> /
    /// <c>krea-2</c> or the <c>krea ... turbo/raw</c> naming. Flux.1 Krea Dev is
    /// deliberately excluded because it is a Flux model, not Krea 2.
    /// </para>
    /// </summary>
    public static bool IsKrea2Model(this string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName))
            return false;

        if (
            fileName.Contains("krea2", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("krea-2", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("krea_2", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("krea 2", StringComparison.OrdinalIgnoreCase)
        )
        {
            return true;
        }

        // Krea 2 Turbo / Raw fine-tunes: "krea-turbo", "krea_turbo", "krea raw".
        return fileName.Contains("krea", StringComparison.OrdinalIgnoreCase)
            && (
                fileName.Contains("turbo", StringComparison.OrdinalIgnoreCase)
                || fileName.Contains("raw", StringComparison.OrdinalIgnoreCase)
            );
    }
}
