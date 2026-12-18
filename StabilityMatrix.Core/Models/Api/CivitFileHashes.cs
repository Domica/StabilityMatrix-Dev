using System.Text.Json.Serialization;

namespace StabilityMatrix.Core.Models.Api;

public record CivitFileHashes
{
    public string? SHA256 { get; set; }

    public string? CRC32 { get; set; }

    public string? BLAKE3 { get; set; }

    [JsonIgnore]
    public string ShortSha256 =>
        string.IsNullOrEmpty(SHA256) ? string.Empty
        : SHA256.Length >= 8 ? SHA256[..8]
        : SHA256;

    [JsonIgnore]
    public string ShortBlake3 =>
        string.IsNullOrEmpty(BLAKE3) ? string.Empty
        : BLAKE3.Length >= 8 ? BLAKE3[..8]
        : BLAKE3;
}
