using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AchievementSync.Core.Enabler;

/// <summary>Looks up a Steam AppID by game name using the public Steam store and community search APIs.</summary>
public static class SteamDbAppIdLookup
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>Searches the Steam store for a game by name and returns the best-matching AppID.</summary>
    /// <param name="gameName">The game name to search for (typically the folder name or product name).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The matching Steam AppID, or null if no match was found.</returns>
    public static async Task<string?> LookupAppIdAsync(string gameName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameName)) return null;

        var term = gameName.Trim();

        // 1. Primary: Steam Store Search API (store.steampowered.com/api/storesearch/)
        try
        {
            var url = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(term)}&cc=us&l=en";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AchievementSync/1.0");
            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(json) && JsonNode.Parse(json) is JsonObject obj)
                {
                    JsonArray? arr = null;
                    if (obj.TryGetPropertyValue("items", out var itemsNode) && itemsNode is JsonArray itemsArr)
                        arr = itemsArr;
                    else if (obj.TryGetPropertyValue("results", out var resultsNode) && resultsNode is JsonArray resultsArr)
                        arr = resultsArr;

                    if (arr is not null)
                    {
                        foreach (var item in arr)
                        {
                            if (item is JsonObject resultObj)
                            {
                                if ((resultObj.TryGetPropertyValue("id", out var idNode) ||
                                     resultObj.TryGetPropertyValue("appid", out idNode) ||
                                     resultObj.TryGetPropertyValue("app_id", out idNode))
                                    && idNode is JsonValue val)
                                {
                                    if (val.TryGetValue(out int intId) && intId > 0)
                                        return intId.ToString();
                                    if (val.TryGetValue(out string? strId) && int.TryParse(strId, out int parsedId) && parsedId > 0)
                                        return parsedId.ToString();
                                }
                            }
                        }
                    }
                }
            }
        }
        catch { }

        // 2. Secondary fallback: Steam Community Search (steamcommunity.com/actions/SearchApps/)
        try
        {
            var communityUrl = $"https://steamcommunity.com/actions/SearchApps/{Uri.EscapeDataString(term)}";
            using var commReq = new HttpRequestMessage(HttpMethod.Get, communityUrl);
            commReq.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AchievementSync/1.0");
            using var commResp = await Http.SendAsync(commReq, cancellationToken).ConfigureAwait(false);
            if (commResp.IsSuccessStatusCode)
            {
                var commJson = await commResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(commJson) && JsonNode.Parse(commJson) is JsonArray commArr)
                {
                    foreach (var item in commArr)
                    {
                        if (item is JsonObject cObj &&
                            (cObj.TryGetPropertyValue("appid", out var cIdNode) ||
                             cObj.TryGetPropertyValue("id", out cIdNode)) &&
                            cIdNode is JsonValue cVal)
                        {
                            if (cVal.TryGetValue(out int cInt) && cInt > 0) return cInt.ToString();
                            if (cVal.TryGetValue(out string? cStr) && int.TryParse(cStr, out int parsed) && parsed > 0) return parsed.ToString();
                        }
                    }
                }
            }
        }
        catch { }

        return null;
    }

    /// <summary>Looks up a Steam AppID only when the Store search result has the exact normalized title.</summary>
    public static async Task<string?> LookupExactAppIdAsync(string gameName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameName)) return null;
        try
        {
            var matchingIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var searchTerm in BuildSearchTerms(gameName))
            {
                var url = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(searchTerm)}&cc=us&l=en";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("User-Agent", "Mozilla/5.0 AchievementSync/1.0");
                using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject obj) continue;
                var items = obj["items"] as JsonArray ?? obj["results"] as JsonArray;
                if (items is null) continue;

                foreach (var item in items.OfType<JsonObject>())
                {
                    var returnedTitle = item["name"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(returnedTitle)
                        || !IsExactTitleMatch(gameName, returnedTitle)) continue;
                    var idNode = item["id"] ?? item["appid"] ?? item["app_id"];
                    if (idNode is JsonValue value)
                    {
                        if (value.TryGetValue(out int numericId) && numericId > 0) matchingIds.Add(numericId.ToString());
                        if (value.TryGetValue(out string? textId) && int.TryParse(textId, out var parsedId) && parsedId > 0)
                            matchingIds.Add(parsedId.ToString());
                    }
                }
                if (matchingIds.Count > 0) break;
            }
            return matchingIds.Count == 1 ? matchingIds.Single() : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException
                                           or OperationCanceledException or InvalidOperationException)
        {
            // A network lookup is optional; callers keep the save under its portable native folder when unavailable.
        }

        return null;
    }

    private static IEnumerable<string> BuildSearchTerms(string gameName)
    {
        var compact = gameName.Trim();
        var spaced = Regex.Replace(compact, @"(?<=[a-z])(?=[A-Z])|(?<=[A-Za-z])(?=\d)|(?<=\d)(?=[A-Za-z])", " ");
        return new[] { compact, spaced }.Where(term => !string.IsNullOrWhiteSpace(term))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Matches a folder title to an exact store title or to its complete trailing title words.
    /// This handles games such as a folder named "Nightreign" whose store title is
    /// "ELDEN RING NIGHTREIGN", without accepting arbitrary partial-word matches.
    /// </summary>
    public static bool IsExactTitleMatch(string folderTitle, string storeTitle)
    {
        if (string.IsNullOrWhiteSpace(folderTitle) || string.IsNullOrWhiteSpace(storeTitle)) return false;
        if (string.Equals(NormalizeTitle(folderTitle), NormalizeTitle(storeTitle), StringComparison.Ordinal)) return true;

        var folderWords = Regex.Matches(folderTitle, @"[\p{L}\p{N}]+")
            .Cast<Match>().Select(match => NormalizeTitle(match.Value)).Where(word => word.Length > 0).ToArray();
        var storeWords = Regex.Matches(storeTitle, @"[\p{L}\p{N}]+")
            .Cast<Match>().Select(match => NormalizeTitle(match.Value)).Where(word => word.Length > 0).ToArray();
        if (folderWords.Length == 0 || storeWords.Length < folderWords.Length) return false;
        // A short one-word suffix is too ambiguous (for example, "Ring").
        if (folderWords.Length == 1 && folderWords[0].Length < 7) return false;
        return storeWords.Skip(storeWords.Length - folderWords.Length)
            .SequenceEqual(folderWords, StringComparer.Ordinal);
    }

    private static string NormalizeTitle(string value)
    {
        // Join normalized title tokens so "Mortal Shell II" matches a folder named "MortalShell2".
        var tokens = Regex.Matches(value, @"[\p{L}\p{N}]+")
            .Cast<Match>().Select(match => NormalizeRomanNumeralToken(match.Value)).ToArray();
        return string.Concat(tokens);
    }

    private static string NormalizeRomanNumeralToken(string token)
    {
        var normalized = new string(token.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        if (!string.Equals(token, token.ToUpperInvariant(), StringComparison.Ordinal)) return normalized;
        return normalized switch
        {
            "ii" => "2", "iii" => "3", "iv" => "4", "vi" => "6", "vii" => "7", "viii" => "8", "ix" => "9",
            "x" => "10", "xi" => "11", "xii" => "12", "xiii" => "13", "xiv" => "14", "xv" => "15",
            "xvi" => "16", "xvii" => "17", "xviii" => "18", "xix" => "19", "xx" => "20",
            _ => normalized
        };
    }
}
