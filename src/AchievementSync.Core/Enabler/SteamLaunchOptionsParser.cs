namespace AchievementSync.Core.Enabler;

public sealed record SteamLaunchEntry(string? Executable, string? Arguments, string? OsList, string? Type);

/// <summary>Reads Windows default launch entries from Steam's app_info_print KeyValues data.</summary>
public static class SteamLaunchOptionsParser
{
    public static IReadOnlyList<SteamLaunchEntry> ParseWindowsLaunchEntries(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new Parser(text);
        var root = parser.ParseObject();
        if (root is null) return [];

        var launch = root.GetObjectRecursive("launch");
        if (launch is null) return [];

        var entries = launch.Values
            .Where(pair => int.TryParse(pair.Key, out _))
            .OrderBy(pair => int.Parse(pair.Key, System.Globalization.CultureInfo.InvariantCulture));
        var result = new List<SteamLaunchEntry>();
        foreach (var (key, value) in entries)
        {
            if (value is not VdfObject entry) continue;
            var config = entry.GetObject("config");
            var osList = config?.GetString("oslist") ?? entry.GetString("oslist");
            var type = entry.GetString("type");
            var args = entry.GetString("arguments");
            if (!string.IsNullOrWhiteSpace(osList) && !osList.Contains("windows", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(type) && !type.Equals("default", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new SteamLaunchEntry(entry.GetString("executable"), args?.Trim(), osList, type));
        }

        return result;
    }

    public static string? ParseDefaultWindowsArguments(string text)
    {
        var entries = ParseWindowsLaunchEntries(text);
        return entries.FirstOrDefault(entry => !string.IsNullOrWhiteSpace(entry.Arguments))?.Arguments
            ?? (entries.Count > 0 ? string.Empty : null);
    }

    private sealed class VdfObject
    {
        public List<KeyValuePair<string, object?>> Values { get; } = [];

        public string? GetString(string key) => Values.LastOrDefault(pair =>
            pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value as string;

        public VdfObject? GetObject(string key) => Values.LastOrDefault(pair =>
            pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value as VdfObject;

        public VdfObject? GetObjectRecursive(string key)
        {
            var direct = GetObject(key);
            if (direct is not null) return direct;
            foreach (var child in Values.Select(pair => pair.Value).OfType<VdfObject>())
            {
                var nested = child.GetObjectRecursive(key);
                if (nested is not null) return nested;
            }
            return null;
        }
    }

    private sealed class Parser(string text)
    {
        private int _position;

        public VdfObject? ParseObject(bool expectClosingBrace = false)
        {
            var result = new VdfObject();
            while (TryReadToken(out var key))
            {
                if (key == "}") return result;
                if (key == "{") continue;
                if (!TryReadToken(out var next)) break;
                if (next == "{")
                {
                    var child = ParseObject(expectClosingBrace: true);
                    result.Values.Add(new KeyValuePair<string, object?>(key, child));
                }
                else if (next != "}")
                {
                    result.Values.Add(new KeyValuePair<string, object?>(key, next));
                }
                else
                {
                    return result;
                }
            }

            return result.Values.Count == 0 ? null : result;
        }

        private bool TryReadToken(out string token)
        {
            SkipWhitespaceAndComments();
            if (_position >= text.Length)
            {
                token = string.Empty;
                return false;
            }

            var current = text[_position++];
            if (current is '{' or '}')
            {
                token = current.ToString();
                return true;
            }

            if (current == '"')
            {
                var value = new System.Text.StringBuilder();
                while (_position < text.Length)
                {
                    current = text[_position++];
                    if (current == '"') break;
                    if (current == '\\' && _position < text.Length)
                    {
                        var escaped = text[_position++];
                        value.Append(escaped switch { '"' => '"', '\\' => '\\', _ => '\\' });
                        if (escaped is not ('"' or '\\')) value.Append(escaped);
                    }
                    else
                    {
                        value.Append(current);
                    }
                }
                token = value.ToString();
                return true;
            }

            var start = _position - 1;
            while (_position < text.Length && !char.IsWhiteSpace(text[_position]) && text[_position] is not ('{' or '}'))
                _position++;
            token = text[start.._position];
            return true;
        }

        private void SkipWhitespaceAndComments()
        {
            while (_position < text.Length)
            {
                if (char.IsWhiteSpace(text[_position])) { _position++; continue; }
                if (_position + 1 < text.Length && text[_position] == '/' && text[_position + 1] == '/')
                {
                    _position += 2;
                    while (_position < text.Length && text[_position] is not ('\r' or '\n')) _position++;
                    continue;
                }
                break;
            }
        }
    }
}
