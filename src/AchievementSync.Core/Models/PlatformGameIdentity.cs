using System.Security.Cryptography;
using System.Text;

namespace AchievementSync.Core.Models;

/// <summary>Stable, path-safe identities for games whose platform does not provide a Steam AppID.</summary>
public static class PlatformGameIdentity
{
    public static string CreateKey(string platform, string nativeGameId)
    {
        var normalizedPlatform = NormalizePlatform(platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeGameId);
        return $"native:{normalizedPlatform}:{Hash(normalizedPlatform, nativeGameId)}";
    }

    public static string CreateRepositorySegment(string platform, string nativeGameId)
    {
        var normalizedPlatform = NormalizePlatform(platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeGameId);
        var readableId = Sanitize(nativeGameId);
        if (readableId.Length > 48) readableId = readableId[..48];
        return $"{readableId}--{Hash(normalizedPlatform, nativeGameId)[..16]}";
    }

    public static bool IsValidKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("native:", StringComparison.Ordinal)) return false;
        var parts = value.Split(':');
        if (parts.Length != 3 || parts[1].Length is < 1 or > 32
            || !parts[1].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            || parts[2].Length != 64 || !parts[2].All(Uri.IsHexDigit)) return false;
        return string.Equals(parts[1], NormalizePlatform(parts[1]), StringComparison.Ordinal);
    }

    public static bool IsTrackableIdentity(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && ((value.Length is >= 1 and <= 10 && value.All(char.IsAsciiDigit)) || IsValidKey(value));

    public static string NormalizePlatform(string platform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);
        var normalized = new string(platform.Trim().ToLowerInvariant()
            .Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            .Take(32).ToArray());
        return string.IsNullOrWhiteSpace(normalized)
            ? throw new ArgumentException("The platform identifier contains no safe characters.", nameof(platform))
            : normalized;
    }

    private static string Hash(string normalizedPlatform, string nativeGameId) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPlatform + "\0" + nativeGameId))).ToLowerInvariant();

    private static string Sanitize(string value)
    {
        var result = new string(value.Trim()
            .Where(char.IsAsciiLetterOrDigit)
            .ToArray());
        return string.IsNullOrWhiteSpace(result) ? "game" : result;
    }
}
