using System.IO;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AchievementSync.Core.Models;
using AchievementSync.Core.Platforms;
using AchievementSync.Core.Scanning.PlatformAdapters;
using AchievementSync.Core.Synchronization;
using AchievementSync.Desktop.Services;

/// <summary>
/// Small anonymized fixtures that exercise the real platform parsers and the real export builder:
/// EA log rollover, Ubisoft spool + cache, ShadPS4 (modern, legacy, NPWR to CUSA), KytyPS5, RPCS3,
/// Xbox 360 per-game recomp rules, Xenia GPD, Steam userdata, GOG gameplay.db and RetroAchievements.
/// </summary>
static class PlatformRegressionChecks
{
    private const long SampleUnix = 1700000000;

    public static async Task RunAsync(string tempRoot, Action<bool, string> check)
    {
        var root = Path.Combine(tempRoot, "platform-fixtures");
        Directory.CreateDirectory(root);
        await CheckCanonicalExportSafetyAsync(Path.Combine(root, "canonical-export"), check);
        await CheckEaRolloverAsync(Path.Combine(root, "ea"), check);
        await CheckUbisoftAsync(Path.Combine(root, "ubisoft"), check);
        await CheckPlayStationAsync(Path.Combine(root, "playstation"), check);
        await CheckXbox360RecompRulesAsync(Path.Combine(root, "recomp"), check);
        await CheckXeniaGpdAndExportAsync(Path.Combine(root, "xenia"), check);
        await CheckSteamAsync(Path.Combine(root, "steam"), check);
        await CheckGogAsync(Path.Combine(root, "gog"), check);
        await CheckRetroAchievementsAsync(check);
    }

    private static async Task CheckCanonicalExportSafetyAsync(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        const string appId = "730";
        var existing = new AchievementExportFile($"AppID/{appId}/achievements.json", appId, 2, """
            {"ACH_KEEP":{"earned":true,"earned_time":1700000001},"ACH_LOCKED":{"earned":false,"earned_time":0}}
            """);
        var steamSnapshot = new PlatformGameSnapshot("steam", appId, "Fixture Game", "steam://fixture", [
            new PlatformAchievement("ACH_KEEP", Earned: false, EarnedKnown: true),
            new PlatformAchievement("ACH_NEW", Earned: true, EarnedTimeUnix: 1700000002),
            new PlatformAchievement("ACH_UNKNOWN", Earned: true, EarnedKnown: false)
        ]);
        var steamPlan = await PlatformAchievementExportBuilder.BuildAsync(
            [existing], [steamSnapshot], new SteamAppIdResolver((_, _) => Task.FromResult<string?>(null)));
        var canonical = steamPlan.CanonicalFiles.Single(file => file.AppId == appId);
        using (var document = JsonDocument.Parse(canonical.Json))
        {
            var states = document.RootElement;
            check(states.GetProperty("ACH_KEEP").GetProperty("earned").GetBoolean()
                && states.GetProperty("ACH_KEEP").GetProperty("earned_time").GetInt64() == 1700000001
                && states.GetProperty("ACH_NEW").GetProperty("earned_time").GetInt64() == 1700000002
                && !states.GetProperty("ACH_LOCKED").GetProperty("earned").GetBoolean()
                && !states.TryGetProperty("ACH_UNKNOWN", out _),
                "the shared canonical conversion preserves existing Steam unlocks and timestamps without fabricating unknown states");
        }

        var lowConfidence = new PlatformGameSnapshot("gog", "product-42", "Unrelated Title", "gog://fixture", [
            new PlatformAchievement("GOG_ONLY", Earned: true, EarnedTimeUnix: 1700000100)
        ]);
        var lowResolver = new SteamAppIdResolver(
            (_, _) => Task.FromResult<string?>(appId),
            _ => [new AchievementSync.Core.Models.AchievementRecord("STEAM_SCHEMA_ONLY", "Schema entry", null, null, null)]);
        var lowPlan = await PlatformAchievementExportBuilder.BuildAsync([existing], [lowConfidence], lowResolver);
        check(lowPlan.Resolutions.Single().Confidence == SteamMappingConfidence.Low
            && lowPlan.CanonicalFiles.All(file => file.AppId != appId || !file.Json.Contains("GOG_ONLY", StringComparison.Ordinal))
            && lowPlan.Files.All(file => !file.Json.Contains("GOG_ONLY", StringComparison.Ordinal)),
            "a schema-incompatible title candidate is kept out of Steam AppID export data");

        var store = new PlatformSnapshotStore(Path.Combine(root, "metadata"));
        var source = Path.Combine(root, "source", "Achievements.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllTextAsync(source, "original achievement source");
        var snapshot = new PlatformGameSnapshot("gog", "product:42", "Fixture Game", source, [
            new PlatformAchievement("ACH_LOCAL", Name: "Local name", Description: "Local description", Earned: true,
                EarnedTimeUnix: 1700000200, IconPath: "images/earned.png"),
            new PlatformAchievement("ACH_STATE_UNKNOWN", Name: "Pending", Earned: false, EarnedKnown: false)
        ]);
        var nativeWrite = await store.SaveAsync([snapshot]);
        var cached = await store.LoadCachedSnapshotsAsync();
        var inMemory = PlatformSnapshotStore.MergeSnapshots([snapshot, snapshot with
        {
            Achievements = [snapshot.Achievements[0] with { Earned = false, EarnedTimeUnix = 0 }]
        }]);
        var nativeProfile = new LocalMetadataGameLibrary(Path.Combine(root, "metadata"))
            .MergeProfiles([], [snapshot]).Single();
        var rejectsNativeDirectory = false;
        try { _ = store.DirectoryFor("gog", "product:42", "Fixture Game"); }
        catch (ArgumentException) { rejectsNativeDirectory = true; }
        check(nativeWrite.GamesWritten == 0 && nativeWrite.FilesWritten == 0 && cached.Count == 0
            && !Directory.Exists(Path.Combine(root, "metadata"))
            && rejectsNativeDirectory
            && inMemory.Single().Achievements.Single(item => item.Id == "ACH_LOCAL").Earned
            && nativeProfile.Identity == PlatformGameIdentity.CreateKey("gog", "product:42")
            && nativeProfile.Achievements.Single(item => item.ApiName == "ACH_STATE_UNKNOWN").IsUnlocked is null
            && File.ReadAllText(source) == "original achievement source",
            "native sources stay read-only and session-only while in-memory merging preserves confirmed unlocks");

        var storeSteamSnapshot = new PlatformGameSnapshot("steam", "730", "Fixture Steam Game", "steam://fixture", [
            new PlatformAchievement("Defeat_Mantis", Earned: true, EarnedTimeUnix: 1754144765),
            new PlatformAchievement("Obtain_Archetype", Earned: false, EarnedKnown: true)
        ]);
        var steamWrite = await store.SaveAsync([storeSteamSnapshot]);
        using var localStates = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(root, "metadata", "730", "achievements.json")));
        var lockedState = localStates.RootElement.GetProperty("Obtain_Archetype");
        check(steamWrite.GamesWritten == 1
            && store.DirectoryFor("steam", "730") == Path.Combine(root, "metadata", "730")
            && localStates.RootElement.GetProperty("Defeat_Mantis").GetProperty("earned").GetBoolean()
            && localStates.RootElement.GetProperty("Defeat_Mantis").GetProperty("earned_time").GetInt64() == 1754144765
            && lockedState.GetProperty("earned").ValueKind == JsonValueKind.False
            && lockedState.GetProperty("earned_time").GetInt64() == 0,
            "verified Steam snapshots write the exact AppID JSON contract with boolean states and Unix-second times");
    }

    private static string WriteText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    private static string WriteBytes(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static long Unix(int year, int month, int day, int hour, int minute, int second) =>
        new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero).ToUnixTimeSeconds();

    private static PlatformAchievement? Find(PlatformGameSnapshot? game, string id) =>
        game?.Achievements.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));

    private static double? CompletionPercent(PlatformGameSnapshot snapshot) =>
        new LocalMetadataGameLibrary(Path.GetTempPath()).MergeProfiles([], [snapshot]).Single().CompletionPercent;

    // ---------------------------------------------------------------------------------------------
    // EA Desktop: .bak is read before .log, unlocks are unioned and the latest timestamp wins.
    // ---------------------------------------------------------------------------------------------
    private static async Task CheckEaRolloverAsync(string root, Action<bool, string> check)
    {
        WriteText(Path.Combine(root, "EADesktopVerbose.bak"),
            "2025-01-02T03:04:05Z GrantAchievement achievementSetId=EAGAME1 achievementId=ACH_A gameTitle=\"Fixture Game\"\n"
            + "2025-01-02T03:05:00Z GrantAchievement achievementSetId=EAGAME1 achievementId=ACH_B\n");
        WriteText(Path.Combine(root, "EADesktopVerbose.log"),
            "2025-02-03T04:05:06Z GrantAchievement achievementSetId=EAGAME1 achievementId=ACH_B\n"
            + "2025-02-03T04:06:00Z GrantAchievement achievementSetId=EAGAME1 achievementId=ACH_C\n"
            + "2025-02-03T04:07:00Z achievement service heartbeat without any identifiers\n");

        var options = new PlatformSourceOptions { EaRoot = root };
        var adapter = new EaDesktopDataAdapter(options);
        var collected = await adapter.CollectAsync(options);
        var game = collected.Games.FirstOrDefault(item => item.GameId == "EAGAME1");

        check(adapter.IsConfiguredFor(options) && game is not null && game.Achievements.Count == 3,
            "EA Desktop merges unlocks from the rotated .bak and the current .log into one game");
        check(Find(game, "ACH_A") is { Earned: true } a && a.EarnedTimeUnix == Unix(2025, 1, 2, 3, 4, 5)
            && Find(game, "ACH_C") is { Earned: true } c && c.EarnedTimeUnix == Unix(2025, 2, 3, 4, 6, 0),
            "EA Desktop keeps unlocks that only exist in the .bak and the new unlocks from the .log with their log timestamps");
        check(Find(game, "ACH_B") is { Earned: true } b && b.EarnedTimeUnix == Unix(2025, 2, 3, 4, 5, 6)
            && game?.Title == "Fixture Game",
            "EA Desktop rollover never downgrades an unlock and keeps the title seen only in the .bak");
    }

    // ---------------------------------------------------------------------------------------------
    // Ubisoft Connect: protobuf spool plus cached achievement definitions.
    // ---------------------------------------------------------------------------------------------
    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            var current = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) current |= 0x80;
            bytes.Add(current);
        } while (value != 0);
        return [.. bytes];
    }

    private static byte[] SpoolRecord(ulong achievementId, ulong earnedTime)
    {
        var inner = new List<byte> { 0x08 };
        inner.AddRange(Varint(achievementId));
        inner.Add(0x10);
        inner.AddRange(Varint(earnedTime));
        var record = new List<byte> { 0x0A };
        record.AddRange(Varint((ulong)inner.Count));
        record.AddRange(inner);
        return [.. record];
    }

    private static async Task CheckUbisoftAsync(string root, Action<bool, string> check)
    {
        var spoolBytes = SpoolRecord(7, SampleUnix)
            .Concat(SpoolRecord(9, 0)) // not earned: must not be reported as an unlock
            .Concat(SpoolRecord(8, SampleUnix * 1000 + 500)) // millisecond timestamp
            .ToArray();
        var parsed = UplayDataAdapter.ReadSpool(spoolBytes);
        check(parsed.Select(item => item.Id).SequenceEqual(new[] { "7", "8" })
            && parsed.All(item => item.Earned && item.EarnedTimeUnix == SampleUnix),
            "Ubisoft spool parsing returns only earned records and normalizes millisecond timestamps");

        var spoolRoot = Path.Combine(root, "spool");
        var cacheRoot = Path.Combine(root, "cache", "achievements");
        WriteBytes(Path.Combine(spoolRoot, "5678.spool"), spoolBytes);
        WriteText(Path.Combine(cacheRoot, "5678.json"),
            "{\"7\":{\"name\":\"Seven\",\"description\":\"Do seven\"},\"8\":{\"name\":\"Eight\"}}");
        var options = new PlatformSourceOptions { UplayRoot = spoolRoot, UplayCacheRoot = cacheRoot };
        var collected = await new UplayDataAdapter(options).CollectAsync(options);
        var game = collected.Games.FirstOrDefault(item => item.GameId == "5678");
        check(game is not null && game.Achievements.Count == 2
            && Find(game, "7") is { Earned: true, Name: "Seven", Description: "Do seven" } seven && seven.EarnedTimeUnix == SampleUnix
            && Find(game, "8") is { Earned: true, Name: "Eight" },
            "Ubisoft collection enriches spool unlocks with names and descriptions from the achievement cache");
    }

    // ---------------------------------------------------------------------------------------------
    // PlayStation: ShadPS4 modern + NPWR to CUSA mapping, ShadPS4 legacy, KytyPS5 legacy/modern, RPCS3.
    // ---------------------------------------------------------------------------------------------
    private static string TrophySchemaXml(params string[] trophies) =>
        "<trophyconf version=\"1.1\"><title-name>Fixture</title-name>" + string.Concat(trophies) + "</trophyconf>";

    private static string Trophy(int id, string name, string extraAttributes = "") =>
        $"<trophy id=\"{id}\" ttype=\"B\" hidden=\"no\" {extraAttributes}><name>{name}</name><detail>{name} detail</detail></trophy>";

    private static async Task CheckPlayStationAsync(string root, Action<bool, string> check)
    {
        var ps4 = Path.Combine(root, "shadps4");
        var ps5 = Path.Combine(root, "kyty");
        var rpcs3 = Path.Combine(root, "rpcs3");

        // ShadPS4 modern layout: schema under trophy/<NPWR>, progress under home/<user>/trophy/<NPWR>.xml,
        // and the CUSA id learned from the emulator log.
        WriteText(Path.Combine(ps4, "trophy", "NPWR12345_00", "Xml", "TROP.XML"),
            TrophySchemaXml(Trophy(0, "Zero"), Trophy(1, "One"), Trophy(2, "Two")));
        WriteText(Path.Combine(ps4, "home", "1000", "trophy", "NPWR12345_00.xml"),
            "<trophyconf><trophy id=\"0\" unlockstate=\"true\" unlocked_timestamp=\"1700000000\"/>"
            + "<trophy id=\"2\" unlockstate=\"false\"/></trophyconf>");
        WriteText(Path.Combine(ps4, "log", "shad.log"), "[Lib.NpTrophy] context for NPWR12345_00 opened by CUSA22222\n");
        // A legacy folder for the SAME game must not override the modern data.
        WriteText(Path.Combine(ps4, "game_data", "CUSA22222", "TrophyFiles", "trophy00", "Xml", "TROP.XML"),
            TrophySchemaXml(Trophy(9, "Legacy duplicate", "unlockstate=\"true\" unlocked_timestamp=\"1700000999\"")));
        // ShadPS4 legacy layout for another game, with the unlock state stored in the XML itself.
        WriteText(Path.Combine(ps4, "game_data", "CUSA33333", "TrophyFiles", "trophy00", "Xml", "TROP.XML"),
            TrophySchemaXml(
                Trophy(0, "Legacy zero", "unlockstate=\"true\" unlocked_timestamp=\"1700000100\""),
                Trophy(1, "Legacy one")));

        // KytyPS5 legacy state file and modern _Trophies file.
        WriteText(Path.Combine(ps5, "_Trophies", "PPSA01234", "trophies_0_1.json"),
            "{\"unlockedTrophies\":[0,2],\"unlockedAt\":{\"0\":1700000000000}}");
        WriteText(Path.Combine(ps5, "_Trophies", "PPSA05678", "trophies_0_1.json"),
            "{\"title_id\":\"PPSA05678\",\"trophies\":[{\"trophy_id\":0,\"type\":\"gold\",\"unlocked\":true,"
            + "\"unlocked_timestamp\":\"1700000100\"},{\"trophy_id\":1,\"type\":\"bronze\",\"unlocked\":false}]}");

        // RPCS3: TROPCONF.SFM metadata plus a TROPUSR.DAT unlock bit map.
        var tropconf = WriteText(Path.Combine(rpcs3, "dev_hdd0", "home", "00000001", "trophy", "NPWR00001_00", "TROPCONF.SFM"),
            TrophySchemaXml(Trophy(0, "First"), Trophy(1, "Second"), Trophy(2, "Third")));
        var tropusr = WriteBytes(Path.Combine(rpcs3, "dev_hdd0", "home", "00000001", "trophy", "NPWR00001_00", "TROPUSR.DAT"),
            BuildTropusr(true, false, true));

        var options = new PlatformSourceOptions { Ps4Root = ps4, Ps5Root = ps5, Rpcs3Root = rpcs3 };
        var collected = await new PlayStationDataAdapter().CollectAsync(options);
        PlatformGameSnapshot? Game(string id) => collected.Games.FirstOrDefault(item => item.GameId == id);

        var modern = Game("CUSA22222");
        check(PlayStationDataAdapter.ReadNpwrToCusaMapping(ps4).GetValueOrDefault("NPWR12345_00") == "CUSA22222"
            && Game("NPWR12345_00") is null && modern is not null && modern.Version == "shadps4-modern",
            "ShadPS4 maps the NPWR trophy set to its CUSA game id and prefers the modern layout over a legacy duplicate");
        check(modern is not null && modern.Achievements.Count == 3 && modern.HasCompleteCatalog
            && Find(modern, "0") is { Earned: true } zero && zero.EarnedTimeUnix == SampleUnix
            && Find(modern, "1") is { EarnedKnown: false } && Find(modern, "2") is { Earned: false, EarnedKnown: true }
            && Find(modern, "9") is null,
            "ShadPS4 modern layout keeps its complete catalog while preserving absent player state as unknown");

        var legacy = Game("CUSA33333");
        check(legacy is not null && legacy.Version == "shadps4-legacy" && legacy.HasCompleteCatalog && legacy.Achievements.Count == 2
            && Find(legacy, "0") is { Earned: true } legacyZero && legacyZero.EarnedTimeUnix == SampleUnix + 100
            && Find(legacy, "1") is { EarnedKnown: false },
            "ShadPS4 legacy trophy definitions preserve missing unlock state as unknown");

        var kytyLegacy = Game("PPSA01234");
        check(kytyLegacy is not null && kytyLegacy.Achievements.Select(item => item.Id).SequenceEqual(new[] { "0", "2" })
            && Find(kytyLegacy, "0") is { Earned: true } kyty0 && kyty0.EarnedTimeUnix == SampleUnix
            && Find(kytyLegacy, "2") is { Earned: true } kyty2 && kyty2.EarnedTimeUnix == 0,
            "KytyPS5 legacy unlockedTrophies/unlockedAt state is parsed and millisecond timestamps are normalized");
        var kytyModern = Game("PPSA05678");
        check(kytyModern is not null && kytyModern.HasCompleteCatalog
            && Find(kytyModern, "0") is { Earned: true, TrophyType: "gold" } k0
            && k0.EarnedTimeUnix == SampleUnix + 100 && Find(kytyModern, "1") is { Earned: false, EarnedKnown: true },
            "KytyPS5 modern _Trophies JSON keeps trophy type, unlock state and timestamp");

        var rpcs3Game = Game("NPWR00001_00");
        check(rpcs3Game is not null && rpcs3Game.Title == "Fixture" && rpcs3Game.Achievements.Count == 3
            && Find(rpcs3Game, "0") is { Earned: true, TrophyType: "bronze" }
            && Find(rpcs3Game, "1") is { Earned: false } && Find(rpcs3Game, "2") is { Earned: true },
            "RPCS3 TROPCONF.SFM metadata and TROPUSR.DAT unlock map produce the expected trophy states");
        var direct = PlayStationDataAdapter.ReadRpcs3TrophySet(tropconf, tropusr);
        check(direct.Count == 3 && direct.Count(item => item.Earned) == 2,
            "RPCS3 trophy set reader returns two earned trophies for the fixture");
        var unknownDirect = PlayStationDataAdapter.ReadRpcs3TrophySet(tropconf, Path.Combine(rpcs3, "missing", "TROPUSR.DAT"));
        var missingXmlState = PlayStationDataAdapter.ReadPs4TrophyXmlDocuments([
            ("TROP.XML", TrophySchemaXml(Trophy(5, "No state attribute")))
        ]).Single();
        var missingKytyStatePath = WriteText(Path.Combine(ps5, "missing-state.json"),
            "{\"trophies\":[{\"trophy_id\":5,\"type\":\"bronze\"}]}");
        var missingKytyState = PlayStationDataAdapter.ReadPs5TrophyState(missingKytyStatePath).Single();
        check(unknownDirect.All(item => !item.EarnedKnown)
            && !missingXmlState.EarnedKnown && !missingKytyState.EarnedKnown,
            "PlayStation schema or progress entries without an unlock field remain unknown, not locked");
        check(Game("CUSA33333")?.HasCompleteCatalog == true && Game("PPSA05678")?.HasCompleteCatalog == true
            && Game("NPWR00001_00")?.HasCompleteCatalog == true,
            "PlayStation readers mark complete catalogs only when the local trophy schema provides the full list");

        // Export: the RPCS3 unlocks end up in the AppID achievements.json through the real export builder.
        if (rpcs3Game is not null)
        {
            var json = await ExportAsync(rpcs3Game, "playstation:npwr00001_00", "731");
            check(json is not null && json.RootElement.GetProperty("0").GetProperty("earned").GetBoolean()
                && !json.RootElement.GetProperty("1").GetProperty("earned").GetBoolean()
                && json.RootElement.GetProperty("2").GetProperty("earned").GetBoolean(),
                "RPCS3 trophies export to AppID achievements.json with the earned states preserved");
            json?.Dispose();
        }
    }

    /// <summary>Builds a TROPUSR.DAT-style file the heuristic reader accepts: descriptor, then 0x30-byte entries.</summary>
    private static byte[] BuildTropusr(params bool[] unlocked)
    {
        const int entrySize = 0x20;
        const int baseOffset = 0x100;
        const int stride = entrySize + 0x10;
        var bytes = new byte[baseOffset + unlocked.Length * stride];
        void U32(int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset, 4), value);
        U32(0x10, 6);
        U32(0x14, entrySize);
        U32(0x1C, (uint)unlocked.Length);
        U32(0x24, baseOffset);
        for (var index = 0; index < unlocked.Length; index++)
        {
            var entry = baseOffset + index * stride;
            U32(entry + 0x10, (uint)index);
            U32(entry + 0x14, unlocked[index] ? 1u : 0u);
        }
        return bytes;
    }

    private static async Task<JsonDocument?> ExportAsync(PlatformGameSnapshot snapshot, string overrideKey, string appId)
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [overrideKey] = appId };
        var plan = await PlatformAchievementExportBuilder.BuildAsync(
            Array.Empty<AchievementExportFile>(), [snapshot],
            new SteamAppIdResolver((_, _) => Task.FromResult<string?>(null)), overrides);
        var file = plan.Files.FirstOrDefault(item => item.RelativePath == $"AppID/{appId}/achievements.json");
        return file is null ? null : JsonDocument.Parse(file.Json);
    }

    // ---------------------------------------------------------------------------------------------
    // Xbox 360: each recomp rule is applied only to its own game; GPD parsing and export for Xenia.
    // ---------------------------------------------------------------------------------------------
    private static async Task CheckXbox360RecompRulesAsync(string root, Action<bool, string> check)
    {
        // Dante's Inferno, Blue Dragon (re:Blue) and Deadly Premonition are installed; no other rule's executable exists.
        WriteText(Path.Combine(root, "dantes", "dantes_inferno.exe"), "stub");
        WriteText(Path.Combine(root, "dantes", "user", "achievements.json"), "{\"1\":true,\"2\":true,\"3\":{\"earned\":false}}");
        WriteText(Path.Combine(root, "bluedragon", "reblue.exe"), "stub");
        WriteText(Path.Combine(root, "bluedragon", "profiles", "achievements.json"), "{\"10\":true}");
        WriteText(Path.Combine(root, "premonition", "deadlyprem.exe"), "stub");
        WriteText(Path.Combine(root, "premonition", "userdata", "achievements.json"),
            "{\"entries\":[{\"id\":\"20\",\"unlocked\":true},{\"id\":\"21\",\"unlocked\":false}]}");

        var options = new PlatformSourceOptions { RecompRoot = root };
        var collected = await new Xbox360DataAdapter().CollectAsync(options);
        PlatformGameSnapshot? Game(string titleId) => collected.Games.FirstOrDefault(item => item.GameId == titleId);

        var dantes = Game("454108CF");
        check(dantes is not null && dantes.Title == "Dante's Inferno" && dantes.Version == "xbox360-recomp"
            && dantes.Achievements.Count == 3 && dantes.UnlockedCount == 2,
            "Xbox 360 recomp rule maps Dante's Inferno progress to its own TitleID");
        var blueDragon = Game("4D5307DF");
        var premonition = Game("4D4A07DD");
        check(blueDragon is not null && blueDragon.Title == "Blue Dragon (re:Blue)" && blueDragon.UnlockedCount == 1
            && premonition is not null && premonition.Title == "Deadly Premonition"
            && premonition.Achievements.Count == 2 && premonition.UnlockedCount == 1,
            "Xbox 360 recomp rules for Blue Dragon and Deadly Premonition each read their own save folder format");
        check(collected.Games.Count == 3
            && collected.Games.Select(item => item.GameId).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { "454108CF", "4D4A07DD", "4D5307DF" }),
            "Xbox 360 recomp rules do not report games whose executable is not installed");

        // Gears of War 2 Hollow is detected from GearGame\SaveData even without an executable name.
        var gearsRoot = Path.Combine(root, "gears-root");
        WriteText(Path.Combine(gearsRoot, "GearGame", "SaveData", "achievements.json"), "{\"5\":true,\"6\":true}");
        var gearsOptions = new PlatformSourceOptions { Xbox360Root = gearsRoot };
        var gears = (await new Xbox360DataAdapter().CollectAsync(gearsOptions)).Games.FirstOrDefault(item => item.GameId == "4D53082D");
        check(gears is not null && gears.Title == "Gears of War 2 Hollow" && gears.UnlockedCount == 2,
            "Xbox 360 recomp rule detects Gears of War 2 Hollow from its GearGame\\SaveData folder");
    }

    private static byte[] Utf16BeZ(string text) => [.. Encoding.BigEndianUnicode.GetBytes(text), 0, 0];

    private static byte[] GpdPayload(uint id, bool earned, long unixTime, string name, string unlockedText, string lockedText)
    {
        var strings = Utf16BeZ(name).Concat(Utf16BeZ(unlockedText)).Concat(Utf16BeZ(lockedText)).ToArray();
        var payload = new byte[0x1C + strings.Length];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0x00, 4), 0x1C);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0x04, 4), id);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0x0C, 4), 10);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0x10, 4), earned ? 0x20000u : 0u);
        var fileTime = earned ? (ulong)((unixTime + 11644473600L) * 10_000_000L) : 0UL;
        BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(0x14, 8), fileTime);
        strings.CopyTo(payload, 0x1C);
        return payload;
    }

    private static byte[] BuildGpd(params byte[][] payloads)
    {
        const int headerSize = 0x18;
        const int entrySize = 18;
        var baseData = headerSize + payloads.Length * entrySize;
        var bytes = new byte[baseData + payloads.Sum(payload => payload.Length)];
        "XDBF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x04, 4), 0x10000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x08, 4), (uint)payloads.Length);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x0C, 4), (uint)payloads.Length);
        var dataOffset = 0;
        for (var index = 0; index < payloads.Length; index++)
        {
            var entry = headerSize + index * entrySize;
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(entry, 2), 1); // achievement namespace
            BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(entry + 2, 8), (ulong)(index + 1));
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(entry + 10, 4), (uint)dataOffset);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(entry + 14, 4), (uint)payloads[index].Length);
            payloads[index].CopyTo(bytes, baseData + dataOffset);
            dataOffset += payloads[index].Length;
        }
        return bytes;
    }

    private static async Task CheckXeniaGpdAndExportAsync(string root, Action<bool, string> check)
    {
        var gpdBytes = BuildGpd(
            GpdPayload(1, true, SampleUnix, "First Blood", "Won a match", "Win a match"),
            GpdPayload(2, false, 0, "Marathon", "Played a lot", "Play a lot"));
        var parsed = Xbox360DataAdapter.ParseGpd(gpdBytes);
        check(parsed.Count == 2
            && parsed[0] is { Id: "1", Name: "First Blood", Description: "Won a match", Earned: true } first && first.EarnedTimeUnix == SampleUnix
            && parsed[1] is { Id: "2", Name: "Marathon", Description: "Play a lot", Earned: false, EarnedTimeUnix: 0 },
            "Xbox 360 GPD parsing reads names, locked/unlocked descriptions, earned flags and FILETIME unlock times");

        WriteBytes(Path.Combine(root, "content", "4D530001", "4D530001.gpd"), gpdBytes);
        var options = new PlatformSourceOptions { XeniaRoot = root };
        var collected = await new Xbox360DataAdapter().CollectAsync(options);
        var game = collected.Games.FirstOrDefault(item => item.GameId == "4D530001");
        check(game is not null && game.Achievements.Count == 2 && game.UnlockedCount == 1
            && game.HasCompleteCatalog && game.DefinitionSourcePath == game.SourcePath
            && CompletionPercent(game) == 50,
            "Xenia GPD exposes its complete achievement catalog, exact source and measurable completion");

        if (game is null) return;
        using var json = await ExportAsync(game, "xbox360:4d530001", "730");
        check(json is not null
            && json.RootElement.GetProperty("1").GetProperty("earned").GetBoolean()
            && json.RootElement.GetProperty("1").GetProperty("earned_time").GetInt64() == SampleUnix
            && (!json.RootElement.TryGetProperty("2", out var locked) || !locked.GetProperty("earned").GetBoolean()),
            "Xenia GPD unlocks export to AppID achievements.json with their original unlock time");
    }

    // ---------------------------------------------------------------------------------------------
    // Steam userdata JSON.
    // ---------------------------------------------------------------------------------------------
    private static async Task CheckSteamAsync(string root, Action<bool, string> check)
    {
        WriteText(Path.Combine(root, "userdata", "1000", "220", "stats", "achievements.json"),
            "{\"ACH_A\":{\"earned\":true,\"earned_time\":1700000000},\"ACH_B\":{\"earned\":false},\"ACH_C\":{\"unlocktime\":1700000500}}");
        var options = new PlatformSourceOptions { SteamRoot = root };
        var adapter = new SteamDataAdapter(options);
        var collected = await adapter.CollectAsync(options);
        var game = collected.Games.FirstOrDefault(item => item.GameId == "220");
        check(game is not null && game.Achievements.Count == 3
            && Find(game, "ACH_A") is { Earned: true } a && a.EarnedTimeUnix == SampleUnix
            && Find(game, "ACH_B") is { Earned: false, EarnedTimeUnix: 0 }
            && Find(game, "ACH_C") is { Earned: true },
            "Steam userdata achievements.json is parsed with earned flags and unlock times");

        var resolved = await adapter.ResolveAsync("220");
        var missing = await adapter.ResolveAsync("221");
        check(resolved.Succeeded && resolved.States is not null
            && resolved.States["ACH_A"] == new PlatformAchievementState(true, SampleUnix)
            && !resolved.States["ACH_B"].Earned && !missing.Succeeded,
            "Steam resolve returns the local states for a known AppID and nothing for an unknown AppID");
    }

    // ---------------------------------------------------------------------------------------------
    // GOG gameplay.db: a hand-built SQLite file (page 1 carries the 100-byte header).
    // ---------------------------------------------------------------------------------------------
    private static byte[] SqliteRecord(params object?[] values)
    {
        var serials = new List<byte>();
        var body = new List<byte>();
        foreach (var value in values)
        {
            switch (value)
            {
                case null: serials.Add(0); break;
                case double number:
                    serials.Add(7);
                    var doubleBytes = new byte[8];
                    BinaryPrimitives.WriteDoubleBigEndian(doubleBytes, number);
                    body.AddRange(doubleBytes);
                    break;
                case long number when number == 0: serials.Add(8); break;
                case long number when number == 1: serials.Add(9); break;
                case long number:
                    var width = number is >= int.MinValue and <= int.MaxValue ? 4 : 6;
                    serials.Add(width == 4 ? (byte)4 : (byte)5);
                    for (var shift = (width - 1) * 8; shift >= 0; shift -= 8) body.Add((byte)(number >> shift));
                    break;
                case string text:
                    var textBytes = Encoding.UTF8.GetBytes(text);
                    if (textBytes.Length > 57) throw new InvalidOperationException("Fixture strings must stay short.");
                    serials.Add((byte)(textBytes.Length * 2 + 13));
                    body.AddRange(textBytes);
                    break;
                default: throw new NotSupportedException(value.GetType().Name);
            }
        }
        return [(byte)(serials.Count + 1), .. serials, .. body];
    }

    private static byte[] SqliteCell(long rowId, byte[] record)
    {
        if (record.Length > 127 || rowId > 127) throw new InvalidOperationException("Fixture cell is too large.");
        return [(byte)record.Length, (byte)rowId, .. record];
    }

    private static byte[] SqliteLeafPage(int pageSize, bool firstPage, IReadOnlyList<byte[]> cells)
    {
        var page = new byte[pageSize];
        var headerBase = firstPage ? 100 : 0;
        page[headerBase] = 0x0D;
        BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(headerBase + 3, 2), (ushort)cells.Count);
        var content = pageSize;
        for (var index = 0; index < cells.Count; index++)
        {
            content -= cells[index].Length;
            cells[index].CopyTo(page, content);
            BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(headerBase + 8 + index * 2, 2), (ushort)content);
        }
        BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(headerBase + 5, 2), (ushort)content);
        return page;
    }

    private static byte[] BuildGogDatabase()
    {
        const int pageSize = 4096;
        var master = SqliteLeafPage(pageSize, true,
        [
            SqliteCell(1, SqliteRecord("table", "achievement", "achievement", 2L, "CREATE TABLE achievement(id)")),
        ]);
        "SQLite format 3\0"u8.CopyTo(master);
        BinaryPrimitives.WriteUInt16BigEndian(master.AsSpan(16, 2), pageSize);
        master[18] = 1;
        master[19] = 1;
        master[21] = 64;
        master[22] = 32;
        master[23] = 32;

        // Columns: id, key, name, description, visible_while_locked, unlock_time, image unlocked, image locked, unused, rarity
        var table = SqliteLeafPage(pageSize, false,
        [
            SqliteCell(1, SqliteRecord(null, "ACH_ONE", "One", "First", 1L, SampleUnix * 1000 + 123, "u1.png", "l1.png", null, 12.5)),
            SqliteCell(2, SqliteRecord(null, "ACH_TWO", "Two", "Second", 0L, 0L, "u2.png", "l2.png", null, 3.25)),
            SqliteCell(3, SqliteRecord(null, "ACH_THREE", "Three", "Third", 1L, SampleUnix + 200, "u3.png", "l3.png", null, null)),
        ]);
        return [.. master, .. table];
    }

    private static async Task CheckGogAsync(string root, Action<bool, string> check)
    {
        var database = WriteBytes(Path.Combine(root, "Applications", "12345", "Gameplay", "user1", "gameplay.db"), BuildGogDatabase());
        var parsed = GogDataAdapter.ReadGameplayDatabase(database);
        var one = parsed.FirstOrDefault(item => item.Id == "ACH_ONE");
        var two = parsed.FirstOrDefault(item => item.Id == "ACH_TWO");
        var three = parsed.FirstOrDefault(item => item.Id == "ACH_THREE");
        check(parsed.Count == 3
            && one is { Earned: true, Name: "One", Description: "First", RarityPercent: 12.5, Hidden: false } && one.EarnedTimeUnix == SampleUnix
            && two is { Earned: false, EarnedTimeUnix: 0, RarityPercent: 3.25, Hidden: true }
            && three is { Earned: true, RarityPercent: null } && three.EarnedTimeUnix == SampleUnix + 200,
            "GOG gameplay.db parsing reads page-1 rows, 6-byte millisecond unlock times, big-endian rarity and hidden flags");

        var options = new PlatformSourceOptions { GogRoot = root };
        var collected = await new GogDataAdapter(options).CollectAsync(options);
        var game = collected.Games.FirstOrDefault(item => item.GameId == "12345");
        check(game is not null && game.UnlockedCount == 2 && game.Achievements.Count == 3
            && game.HasCompleteCatalog && CompletionPercent(game) == 66.7,
            "GOG collection keys the complete Galaxy database catalog and measures completion");
    }

    // ---------------------------------------------------------------------------------------------
    // RetroAchievements: fake HTTP, no request without credentials, only games with awards are fetched.
    // ---------------------------------------------------------------------------------------------
    private sealed class StubHandler(Func<Uri, string> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request.RequestUri!), Encoding.UTF8, "application/json")
            });
        }
    }

    private static async Task CheckRetroAchievementsAsync(Action<bool, string> check)
    {
        var handler = new StubHandler(uri => uri.AbsolutePath.EndsWith("API_GetUserCompletionProgress.php", StringComparison.Ordinal)
            ? "{\"Results\":[{\"GameID\":1,\"Title\":\"Fixture Sonic\",\"NumAwarded\":1},{\"GameID\":2,\"Title\":\"Untouched\",\"NumAwarded\":0}]}"
            : "{\"Title\":\"Fixture Sonic\",\"Achievements\":{"
              + "\"101\":{\"Title\":\"Ring\",\"Description\":\"Get a ring\",\"DateEarned\":\"2024-01-02 03:04:05\",\"Rarity\":12.5},"
              + "\"102\":{\"Title\":\"Boss\",\"Description\":\"Beat the boss\"}}}");
        using var http = new HttpClient(handler);
        var adapter = new RetroAchievementsDataAdapter(http);

        var withoutCredentials = await adapter.CollectAsync(new PlatformSourceOptions());
        check(handler.Requests.Count == 0 && withoutCredentials.Games.Count == 0 && !adapter.IsConfiguredFor(new PlatformSourceOptions()),
            "RetroAchievements makes no request until a username and API key are configured");

        var options = new PlatformSourceOptions { RetroAchievementsUser = "tester", RetroAchievementsApiKey = "synthetic-key" };
        var collected = await adapter.CollectAsync(options);
        var game = collected.Games.SingleOrDefault();
        check(game is not null && game.GameId == "1" && game.Title == "Fixture Sonic" && game.Achievements.Count == 2
            && Find(game, "101") is { Earned: true, Name: "Ring", RarityPercent: 12.5 } ring
            && ring.EarnedTimeUnix == Unix(2024, 1, 2, 3, 4, 5)
            && Find(game, "102") is { Earned: false, EarnedKnown: true, EarnedTimeUnix: 0 }
            && game.HasCompleteCatalog && CompletionPercent(game) == 50,
            "RetroAchievements returns its complete game catalog, parses earned dates, and measures known locked states");
        check(handler.Requests.Count == 2
            && handler.Requests.All(uri => uri.Query.Contains("u=tester", StringComparison.Ordinal))
            && !handler.Requests.Any(uri => uri.Query.Contains("g=2", StringComparison.Ordinal)),
            "RetroAchievements fetches game details only for games that have awards");
    }
}
