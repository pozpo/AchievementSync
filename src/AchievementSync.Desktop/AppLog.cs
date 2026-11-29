using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace AchievementSync.Desktop;

/// <summary>Single-session, privacy-filtered application activity log.</summary>
internal static class AppLog
{
    private static readonly object Sync = new();
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AchievementSync", "Logs");
    private static readonly string LogPath = Path.Combine(LogDirectory, "app.log");

    private static readonly Regex SecretPattern = new(
        @"(?i)\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|Bearer\s+[A-Za-z0-9._~+/-]{12,})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DeviceCodePattern = new(
        @"\b[A-Z0-9]{4}-[A-Z0-9]{4}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EmailPattern = new(
        @"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SteamIdPattern = new(
        @"(?<!\d)7656119\d{10}(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex GuidPattern = new(
        @"(?i)\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LongHexIdentifierPattern = new(
        @"(?i)(?<![0-9a-f])[0-9a-f]{16,32}(?![0-9a-f])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LongNumericIdentifierPattern = new(
        @"(?<!\d)\d{12,}(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CredentialFieldPattern = new(
        @"(?i)\b(password|passwd|username|user|login|email|access[_ -]?token|refresh[_ -]?token|authorization|owner|account|display[_ -]?name)\s*[:=]\s*[^\s,;]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex JsonCredentialFieldPattern = new(
        @"(?i)""(password|passwd|username|user|login|email|access[_ -]?token|refresh[_ -]?token|authorization|owner|account|display[_ -]?name)""\s*:\s*""[^""]*""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex QueryCredentialPattern = new(
        @"(?i)(?:access_token|refresh_token|authorization|client_secret|device_code)=([^&\s]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LocalPathPattern = new(
        @"(?i)(?:[A-Z]:\\|%LOCALAPPDATA%\\|%APPDATA%\\|%USERPROFILE%\\|%PROGRAMDATA%\\|\\\\[^\\\s]+\\[^\\\s]+)[^\r\n<>|""']*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool _sessionReady;

    /// <summary>Starts a fresh log and removes older log files from the log directory.</summary>
    public static void BeginSession()
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(LogDirectory);
                foreach (var oldLog in Directory.EnumerateFiles(LogDirectory, "*.log", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(oldLog); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                File.WriteAllText(LogPath, $"{DateTimeOffset.Now:O} [INFO] Application session started.{Environment.NewLine}");
                _sessionReady = true;
            }
        }
        catch { /* Logging must never prevent the application from starting. */ }
    }

    public static void EndSession() => Info("Application session ended.");

    public static void Info(string message) => Write("INFO", message);
    public static void Action(string message) => Write("ACTION", message);
    public static void Warning(string message) => Write("WARN", message);
    public static void Error(string message, Exception exception) =>
        Write("ERROR", $"{message} ({SafeFailureReason(exception)})");
    public static void Failure(string operation, Exception exception) =>
        Write("ERROR", $"{operation} failed: {SafeFailureReason(exception)}");

    public static string SafeText(string? value) => Sanitize(value ?? string.Empty);

    public static string SafeFailureReason(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // Do not write arbitrary exception messages: HTTP bodies, native errors and file exceptions
        // can contain account names, repository names, usernames or absolute paths. Prefer a
        // stable technical reason plus an HTTP status when one is available.
        if (exception is HttpRequestException http && http.StatusCode is { } statusCode)
            return $"{exception.GetType().Name}: {SafeHttpStatus((int)statusCode)}";
        if (exception is TaskCanceledException or TimeoutException)
            return $"{exception.GetType().Name}: operation timed out";
        if (exception is UnauthorizedAccessException)
            return "UnauthorizedAccessException: access denied";
        if (exception is IOException)
            return "IOException: file or stream operation failed";
        if (exception is System.Text.Json.JsonException)
            return "JsonException: response or local data was invalid";
        if (exception is InvalidDataException)
            return "InvalidDataException: unsupported or invalid data";
        if (exception is OperationCanceledException)
            return "OperationCanceledException: operation canceled";

        // Surface only a numeric HTTP code from custom API exception messages, never the raw text.
        var statusMatch = Regex.Match(exception.Message ?? string.Empty, @"\bHTTP\s+(?<code>[1-5]\d{2})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return statusMatch.Success
            ? $"{exception.GetType().Name}: {SafeHttpStatus(int.Parse(statusMatch.Groups["code"].Value, System.Globalization.CultureInfo.InvariantCulture))}"
            : exception.GetType().Name;
    }

    private static string SafeHttpStatus(int statusCode) => statusCode switch
    {
        401 => "HTTP 401: authentication failed or expired",
        403 => "HTTP 403: permission denied",
        404 => "HTTP 404: resource not found",
        409 => "HTTP 409: remote resource conflict",
        422 => "HTTP 422: request validation failed",
        429 => "HTTP 429: rate limit reached",
        >= 500 => $"HTTP {statusCode}: remote service error",
        _ => $"HTTP {statusCode}: remote request failed",
    };

    private static string Sanitize(string value)
    {
        var safe = SecretPattern.Replace(value, "[credential redacted]");
        safe = DeviceCodePattern.Replace(safe, "[one-time code redacted]");
        safe = EmailPattern.Replace(safe, "[email redacted]");
        safe = SteamIdPattern.Replace(safe, "[SteamID redacted]");
        safe = GuidPattern.Replace(safe, "[identifier redacted]");
        safe = LongHexIdentifierPattern.Replace(safe, "[identifier redacted]");
        safe = LongNumericIdentifierPattern.Replace(safe, "[identifier redacted]");
        safe = CredentialFieldPattern.Replace(safe, "$1=[redacted]");
        safe = JsonCredentialFieldPattern.Replace(safe, "\"$1\":\"[redacted]\"");
        safe = QueryCredentialPattern.Replace(safe, "[credential redacted]");
        safe = LocalPathPattern.Replace(safe, "[local path redacted]");
        return safe.Length > 2400 ? safe[..2400] + "…" : safe;
    }

    private static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(LogDirectory);
                if (!_sessionReady)
                {
                    // Defensive fallback for unhandled errors raised before OnStartup initializes logging.
                    File.WriteAllText(LogPath, $"{DateTimeOffset.Now:O} [INFO] Application session started (late logger initialization).{Environment.NewLine}");
                    _sessionReady = true;
                }
                File.AppendAllText(LogPath,
                    $"{DateTimeOffset.Now:O} [{level}] {Sanitize(message)}{Environment.NewLine}");
            }
        }
        catch { /* Never prevent local scanning/UI */ }
    }
}
