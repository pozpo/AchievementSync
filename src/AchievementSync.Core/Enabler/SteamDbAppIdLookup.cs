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


    /// <summary>
    /// Resolves a native save-folder title using Steam Store and Steam Community search in the background,
    /// then verifies candidates with Steam's official App Details endpoint. No browser or other application
    /// is opened. Ambiguous results, DLC, soundtracks and non-game entries are rejected.
    /// </summary>
    public static async Task<string?> LookupAppIdWithSearchFallbackAsync(
        string gameName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameName)) return null;
        try
        {
            var candidates = await LookupCandidateAppIdsAsync(gameName, cancellationToken).ConfigureAwait(false);
            var verifiedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in candidates.Take(12))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var verified = await VerifySteamGameAppIdAsync(gameName, candidate, cancellationToken).ConfigureAwait(false);
                    if (verified is not null) verifiedIds.Add(verified);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or InvalidOperationException or TaskCanceledException)
                {
                    // Continue verifying other candidates when one request or response fails.
                }
            }
            return verifiedIds.Count == 1 ? verifiedIds.Single() : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            // AppID discovery is best-effort; unverified titles remain in the Native namespace.
            return null;
        }
    }

    private static async Task<IReadOnlyList<string>> LookupCandidateAppIdsAsync(
        string gameName,
        CancellationToken cancellationToken)
    {
        var matchingIds = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var searchTerm in BuildSearchTerms(gameName))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Steam Store search.
            try
            {
                var storeUrl = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(searchTerm)}&cc=us&l=en";
                using var request = new HttpRequestMessage(HttpMethod.Get, storeUrl);
                request.Headers.TryAddWithoutValidation("User-Agent", "AchievementSync/1.0");
                using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(json) && JsonNode.Parse(json) is JsonObject obj)
                    {
                        var items = obj["items"] as JsonArray ?? obj["results"] as JsonArray;
                        if (items is not null)
                        {
                            foreach (var item in items.OfType<JsonObject>())
                            {
                                var title = item["name"]?.GetValue<string>();
                                if (string.IsNullOrWhiteSpace(title) || !IsExactTitleMatch(gameName, title)) continue;
                                var id = ParseSteamAppId(item["id"] ?? item["appid"] ?? item["app_id"]);
                                if (id is not null && seenIds.Add(id)) matchingIds.Add(id);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or InvalidOperationException or TaskCanceledException)
            {
                // Try Steam Community search even when the Store request fails.
            }

            // Steam Community SearchApps search; HTTP-only, no external process or browser.
            try
            {
                var communityUrl = $"https://steamcommunity.com/actions/SearchApps/{Uri.EscapeDataString(searchTerm)}";
                using var request = new HttpRequestMessage(HttpMethod.Get, communityUrl);
                request.Headers.TryAddWithoutValidation("User-Agent", "AchievementSync/1.0");
                using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(json) && JsonNode.Parse(json) is JsonArray items)
                    {
                        foreach (var item in items.OfType<JsonObject>())
                        {
                            var title = item["name"]?.GetValue<string>();
                            if (string.IsNullOrWhiteSpace(title) || !IsExactTitleMatch(gameName, title)) continue;
                            var id = ParseSteamAppId(item["appid"] ?? item["id"] ?? item["app_id"]);
                            if (id is not null && seenIds.Add(id)) matchingIds.Add(id);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or InvalidOperationException or TaskCanceledException)
            {
                // A valid Store result can still be used if Community search is unavailable.
            }
        }
        return matchingIds;
    }

    private static string? ParseSteamAppId(JsonNode? idNode)
    {
        if (idNode is not JsonValue value) return null;
        if (value.TryGetValue(out int numericId) && numericId > 0) return numericId.ToString();
        if (value.TryGetValue(out string? textId) && int.TryParse(textId, out var parsedId) && parsedId > 0)
            return parsedId.ToString();
        return null;
    }

    private static async Task<string?> VerifySteamGameAppIdAsync(
        string folderTitle,
        string appId,
        CancellationToken cancellationToken)
    {
        if (!int.TryParse(appId, out var numericId) || numericId <= 0) return null;
        var url = $"https://store.steampowered.com/api/appdetails?appids={numericId}&cc=us&l=en";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "AchievementSync/1.0");
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject root
            || root[numericId.ToString()] is not JsonObject app
            || app["success"] is not JsonValue successValue
            || !successValue.TryGetValue(out bool success) || !success
            || app["data"] is not JsonObject data)
            return null;
        var type = data["type"]?.GetValue<string>();
        var storeTitle = data["name"]?.GetValue<string>();
        if (!string.Equals(type, "game", StringComparison.OrdinalIgnoreCase)
            || data["fullgame"] is JsonObject
            || string.IsNullOrWhiteSpace(storeTitle)
            || !IsExactTitleMatch(folderTitle, storeTitle)) return null;
        return numericId.ToString();
    }

    public static IReadOnlyList<string> BuildSearchTerms(string gameName)
    {
        if (string.IsNullOrWhiteSpace(gameName)) return [];
        var compact = gameName.Trim();
        var separatorNormalized = Regex.Replace(compact, @"[_\-.]+", " ");
        var spaced = Regex.Replace(separatorNormalized,
            @"(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[A-Za-z])(?=\d)|(?<=\d)(?=[A-Za-z])", " ");
        spaced = Regex.Replace(spaced, @"\s+", " ").Trim();
        var terms = new List<string> { compact, separatorNormalized, spaced };
        var projectCode = Regex.Match(compact, @"^[A-Za-z]{1,5}[-_ ]*(?<digits>\d{3,})$", RegexOptions.CultureInvariant);
        var numericSequel = Regex.Match(spaced, @"^(?<base>.+?)\s+(?<number>\d+)$", RegexOptions.CultureInvariant);
        if (!projectCode.Success && numericSequel.Success)
        {
            var baseTitle = numericSequel.Groups["base"].Value;
            terms.Add(baseTitle);
            if (int.TryParse(numericSequel.Groups["number"].Value, out var sequelNumber))
            {
                var roman = sequelNumber switch
                {
                    1 => "I", 2 => "II", 3 => "III", 4 => "IV", 5 => "V",
                    6 => "VI", 7 => "VII", 8 => "VIII", 9 => "IX", 10 => "X",
                    11 => "XI", 12 => "XII", 13 => "XIII", 14 => "XIV", 15 => "XV",
                    16 => "XVI", 17 => "XVII", 18 => "XVIII", 19 => "XIX", 20 => "XX",
                    _ => string.Empty
                };
                if (roman.Length > 0) terms.Add($"{baseTitle} {roman}");
            }
        }
        if (projectCode.Success) terms.Add(projectCode.Groups["digits"].Value);
        return terms.Where(term => !string.IsNullOrWhiteSpace(term))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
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

        var folderWords = SplitNormalizedTitleWords(folderTitle);
        var storeWords = SplitNormalizedTitleWords(storeTitle);
        if (folderWords.Length == 0 || storeWords.Length < folderWords.Length) return false;
        var projectCode = Regex.Match(folderTitle.Trim(), @"^[A-Za-z]{1,5}[-_ ]*(?<digits>\d{3,})$", RegexOptions.CultureInvariant);
        if (projectCode.Success && string.Equals(storeWords[0], projectCode.Groups["digits"].Value, StringComparison.Ordinal))
            return true;

        // A short one-word title remains too ambiguous (for example, "Ring" or "Mound").
        if (folderWords.Length == 1 && folderWords[0].Length < 7) return false;

        // Some save-folder names are shortened to a distinctive title phrase. Accept that whole
        // phrase at either end of the verified Steam title: HouseOfAshes -> "... House of Ashes",
        // TheMound -> "The Mound: Omen of Cthulhu".
        var matchesAtStart = storeWords.Take(folderWords.Length).SequenceEqual(folderWords, StringComparer.Ordinal);
        var matchesAtEnd = storeWords.Skip(storeWords.Length - folderWords.Length)
            .SequenceEqual(folderWords, StringComparer.Ordinal);
        if (matchesAtStart || matchesAtEnd) return true;

        // Compact sequel folders can omit franchise words, e.g. Rivals2 -> Rivals of Aether II.
        // Require a distinctive leading word and the same final numeric/roman-numeral sequel token.
        return folderWords.Length == 2
            && folderWords[0].Length >= 4
            && folderWords[1].All(char.IsAsciiDigit)
            && string.Equals(storeWords[0], folderWords[0], StringComparison.Ordinal)
            && string.Equals(storeWords[^1], folderWords[1], StringComparison.Ordinal);
    }

    private static string[] SplitNormalizedTitleWords(string value)
    {
        // HouseOfAshes -> House Of Ashes; TheMound -> The Mound; Rivals2 -> Rivals 2.
        var spaced = Regex.Replace(value,
            @"(?<=[a-z])(?=[A-Z])|(?<=[A-Za-z])(?=\d)|(?<=\d)(?=[A-Za-z])", " ");
        return Regex.Matches(spaced, @"[\p{L}\p{N}]+")
            .Cast<Match>()
            .Select(match => NormalizeRomanNumeralToken(match.Value))
            .Where(word => word.Length > 0)
            .ToArray();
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
