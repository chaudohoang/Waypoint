using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Waypoint.Pob;

namespace Waypoint.Tests;

public sealed class PobImportTests : IDisposable
{
    readonly string _tempRoot;

    public PobImportTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "waypoint-pob-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // -----------------------------------------------------------------------
    // 1. Share code decoding, Adler-32 validation, DTD/XML security, URLs
    // -----------------------------------------------------------------------

    [Fact]
    public void DecodeToXml_ValidShareCodeWithWhitespace_DecodesCleanly()
    {
        string xml = MinimalXml(treeVersion: "3_29");
        string code = EncodePobCode(xml);
        string withWhitespace = code[..12] + " \r\n\t " + code[12..];

        string decoded = PobParser.DecodeToXml(withWhitespace);
        Assert.Equal(xml, decoded);
    }

    [Fact]
    public void DecodeToXml_RawXmlWithBom_AcceptedDirectly()
    {
        string xml = MinimalXml(treeVersion: "3_29");
        string decoded = PobParser.DecodeToXml("\uFEFF  " + xml + "\r\n");
        Assert.Equal(xml, decoded);
    }

    [Fact]
    public void DecodeToXml_Adler32Mismatch_ThrowsFormatException()
    {
        byte[] compressed = CompressZlib(MinimalXml(treeVersion: "3_29"));

        // 1. Corrupt the big-endian Adler-32 checksum trailer (last 4 bytes).
        byte[] corrupted = compressed.ToArray();
        corrupted[^1] ^= 0xFF;
        Assert.Throws<FormatException>(() => PobParser.DecodeToXml(ToBase64Url(corrupted)));

        // 2. Truncate 2 bytes of the Adler-32 trailer (ZLibStream can succeed without throwing here; our trailer check catches it).
        byte[] truncatedTrailer = compressed[..^2];
        var ex = Assert.Throws<FormatException>(() => PobParser.DecodeToXml(ToBase64Url(truncatedTrailer)));
        Assert.Contains("checksum", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DecodeToXml_TruncatedStream_ThrowsFormatException()
    {
        string truncated = ToBase64Url([0x78, 0x9C, 0x01]);
        Assert.Throws<FormatException>(() => PobParser.DecodeToXml(truncated));
    }

    [Fact]
    public void Preview_DtdXmlRejectedWithoutNetwork()
    {
        string repo = CreateSyntheticRepo();
        string xxeXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE foo [ <!ENTITY xxe SYSTEM "file:///etc/passwd"> ]>
            <PathOfBuilding><Build className="Witch" level="1" /></PathOfBuilding>
            """;

        var result = PobBuildImporter.Preview(xxeXml, repo);
        Assert.False(result.Success);
        Assert.Null(result.PreparedBuild);
        Assert.Contains(result.Errors, e => e.Contains("Invalid PoB XML", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Preview_UrlInputIsNeverFetchedAutomatically()
    {
        string repo = CreateSyntheticRepo();
        var result = PobBuildImporter.Preview("https://pobb.in/abc123XYZ", repo);
        Assert.False(result.Success);
        Assert.Null(result.PreparedBuild);
        Assert.Contains(result.Errors, e => e.Contains("fetch", StringComparison.OrdinalIgnoreCase) || e.Contains("link", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("https://pobb.in/abc_123-XYZ", true)]
    [InlineData("https://pobb.in/pob/abc_123-XYZ", true)]
    [InlineData("https://pobb.in/abc_123/raw", true)]
    [InlineData("https://poe.ninja/pob/7aBc1", true)]
    [InlineData("https://poe.ninja/poe1/pob/7aBc1", true)]
    [InlineData("https://poe.ninja/poe1/profile/OnlyMove-3933/covens/character/LocalExilee", false)]
    [InlineData("https://maxroll.gg/poe/pob/abc123", true)]
    [InlineData("https://pob.codes/a1b2c3", true)]
    [InlineData("https://pob.codes/b/a1b2c3", true)]
    [InlineData("https://pastebin.com/AbCd1234", true)]
    [InlineData("https://poedb.tw/pob/xyz99", true)]
    [InlineData("http://pobb.in/abc123", false)]
    [InlineData("https://example.com/build", false)]
    [InlineData("not-a-url", false)]
    public void UrlFetcher_SupportedUrlValidation(string url, bool expected)
    {
        Assert.Equal(expected, PobUrlFetcher.IsSupportedUrl(url));
    }

    [Fact]
    public async Task UrlFetcher_PoeNinjaProfileUrl_ReturnsClearCopyPobGuidance()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PobUrlFetcher.FetchAsync("https://poe.ninja/poe1/profile/OnlyMove-3933/covens/character/LocalExilee"));
        Assert.Contains("Copy PoB code", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // -----------------------------------------------------------------------
    // 2. Tree version enforcement (3_29 / 3_29_ruthless vs 3_30 / 3_28)
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("3_30")]
    [InlineData("3_28")]
    [InlineData("3_25_ruthless")]
    public void Preview_Non329TreeVersion_WarnsInNormalModeAndRejectsInStrictMode(string version)
    {
        string repo = CreateSyntheticRepo();

        // Normal (non-strict) mode: warns and converts compatible nodes/items.
        var lenient = PobBuildImporter.Preview(MinimalXml(treeVersion: version), repo, strict: false);
        Assert.True(lenient.Success, string.Join("; ", lenient.Errors));
        Assert.NotNull(lenient.PreparedBuild);
        Assert.Contains(lenient.Warnings, w => w.Contains("3.29", StringComparison.Ordinal) && w.Contains(version, StringComparison.Ordinal));

        // Strict mode: refuses non-3.29 trees.
        var strict = PobBuildImporter.Preview(MinimalXml(treeVersion: version), repo, strict: true);
        Assert.False(strict.Success);
        Assert.Null(strict.PreparedBuild);
        Assert.Contains(strict.Errors, e => e.Contains("3.29", StringComparison.Ordinal) && e.Contains(version, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("3_29")]
    [InlineData("3_29_ruthless")]
    public void Preview_329TreeVersions_Accepted(string version)
    {
        string repo = CreateSyntheticRepo();
        var result = PobBuildImporter.Preview(MinimalXml(treeVersion: version), repo);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.NotNull(result.PreparedBuild);
        Assert.Equal(version, result.TreeVersion);
        Assert.Equal("Witch", result.Class);
        Assert.Equal(90, result.Level);
    }

    // -----------------------------------------------------------------------
    // 3. Data availability checks
    // -----------------------------------------------------------------------

    [Fact]
    public void IsDataAvailable_MissingClientDb_ReturnsFalseWithReason()
    {
        string emptyRepo = Path.Combine(_tempRoot, "empty-repo");
        Directory.CreateDirectory(emptyRepo);

        bool available = PobBuildImporter.IsDataAvailable(emptyRepo, out string? reason);
        Assert.False(available);
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.Contains("client.db", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IsDataAvailable_ValidSyntheticRepo_ReturnsTrue()
    {
        string repo = CreateSyntheticRepo();
        bool available = PobBuildImporter.IsDataAvailable(repo, out string? reason);
        Assert.True(available, reason);
        Assert.Null(reason);
    }

    [Fact]
    public void ToolsAvailability_ReevaluatesAfterClientDbIsCreated()
    {
        string repo = Path.Combine(_tempRoot, "tools-refresh-repo");
        string dataDir = Path.Combine(repo, "data");
        Directory.CreateDirectory(dataDir);

        var before = Launcher.Core.ToolsAvailability.Evaluate(repo, isInstall: true);
        Assert.False(before.MapReady);
        Assert.False(before.PobReady);
        Assert.Contains("client.db", before.PobMissingReason ?? "", StringComparison.OrdinalIgnoreCase);

        BuildSyntheticClientDb(Path.Combine(dataDir, "client.db"));

        var after = Launcher.Core.ToolsAvailability.Evaluate(repo, isInstall: true);
        Assert.False(after.MapReady);
        Assert.True(after.PobReady, after.PobMissingReason);
        Assert.Null(after.PobMissingReason);
    }

    // -----------------------------------------------------------------------
    // 4. All 3.29 & PR #114 item/skill/cluster mechanics (synthetic DB)
    // -----------------------------------------------------------------------

    [Fact]
    public void Preview_329Features_TalismanVestigialEldritchCatalystGraftTinctureImbued()
    {
        string repo = CreateSyntheticRepo();
        string xml = """
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="Elementalist" level="90" bandit="Alira" pantheonMajorGod="TheBrineKing" pantheonMinorGod="None" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="1" secondaryAscendClassId="0" nodes="100,101,102,200,65548" masteryEffects="{102,5001}">
                  <Sockets />
                  <Overrides />
                </Spec>
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Item Level: 86
            Implicits: 2
            {crafted}20% increased Spell Damage
            {vestigial}+30 to maximum Life
            100% increased Implicit Modifier magnitudes
                </Item>
                <Item id="2">
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Sockets: B-B
            Implicits: 2
            {exarch}+15 to maximum Life
            {eater}+12% to Fire Resistance
            {unveiled}{unscalable}30% increased Attack Speed while Focused
            {synthesis}{mutated}+20% to Cold Resistance
            {disabled}+999 to maximum Life
                </Item>
                <Item id="3">
            Rarity: RARE
            Catalysed Band
            Iron Ring
            Catalyst: Life
            CatalystQuality: 20
            Item Level: 86
            Implicits: 0
            +60 to maximum Life
                </Item>
                <Item id="4">
            Rarity: MAGIC
            Prismatic Tincture
            Item Level: 86
            Implicits: 0
            +20% to Fire Resistance
                </Item>
                <Item id="5">
            Rarity: NORMAL
            Vaal Regalia
            Item Level: 80
            Implicits: 0
                </Item>
                <ItemSet id="1">
                  <Slot name="Amulet" itemId="1" />
                  <Slot name="Body Armour" itemId="2" />
                  <Slot name="Ring 1" itemId="3" />
                  <Slot name="Flask 1" itemId="4" />
                  <Slot name="Graft 1" itemId="5" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1">
                <SkillSet id="1">
                  <Skill slot="Body Armour" enabled="true" imbuedSupport="SupportSwiftAffliction">
                    <Gem nameSpec="Fireball" level="20" quality="20" enabled="true" />
                  </Skill>
                </SkillSet>
              </Skills>
            </PathOfBuilding>
            """;

        // Non-strict mode: Graft 1, Tincture and an imbuedSupport this client cannot imbue emit clear English warnings
        // and skip cleanly.
        var preview = PobBuildImporter.Preview(xml, repo, strict: false);
        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.NotNull(preview.PreparedBuild);

        Assert.Equal("Elementalist", preview.Ascendancy);
        Assert.Equal("Alira", preview.Bandit);
        Assert.Equal("TheBrineKing", preview.PantheonMajor);
        Assert.Equal(2, preview.PassiveCount); // 101 + 102 (100 is start, 200 is ascendancy, 65548 is mastery decoration index 12)
        Assert.Equal(1, preview.AscendancyNodeCount);
        Assert.Equal(1, preview.MasteryCount);
        Assert.Equal(0, preview.ClusterCount); // 65548 = 0x10000 | 12 (mastery decoration skipped!)

        // Warnings must mention Graft 1, Tincture, and imbuedSupport in clear English.
        Assert.Contains(preview.Warnings, w => w.Contains("Graft 1", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(preview.Warnings, w => w.Contains("tincture", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(preview.Warnings, w => w.Contains("imbued support", StringComparison.OrdinalIgnoreCase));

        // 1. Amulet (row 5): Greatwolf Talisman disambiguated via world.db unique_items to TalismanGreatwolf,
        //    {crafted} inside Implicits: 2 -> Enchant (TalismanEnchantSpellDmg),
        //    {vestigial} -> Vestigial = true + DivergentLifeUnique,
        //    Implicit magnitude 100% -> NativeRoll inverted +30 displayed -> +15 stored!
        var amulet = Assert.Single(preview.PreparedBuild!.Inventories[5]).Item;
        Assert.Equal(5002u, amulet.Type); // TalismanGreatwolf HASH32
        Assert.True(amulet.Vestigial);
        Assert.Contains(amulet.Mods!, m => m.Id == "TalismanEnchantSpellDmg" && m.Section == PobModSection.Enchant);
        Assert.Contains(amulet.Mods!, m => m.Id == "DivergentLifeUnique" && m.Section == PobModSection.Implicit && m.Values[0] == 15);

        // 2. Body Armour (row 1): Eldritch exarch (28) + eater (29) implicits preserved, {unveiled}/{unscalable}/{synthesis}/{mutated} accepted, {disabled} ignored, gem socketed!
        var body = Assert.Single(preview.PreparedBuild.Inventories[1]).Item;
        Assert.True(body.Synthesised);
        Assert.Contains(body.Mods!, m => m.Id == "EldritchExarchLife1" && m.Section == PobModSection.Implicit);
        Assert.Contains(body.Mods!, m => m.Id == "EldritchEaterFireRes1" && m.Section == PobModSection.Implicit);
        Assert.Contains(body.Mods!, m => m.Id == "JunUnveiledFocus1" && m.Section == PobModSection.Explicit && m.Values[0] == 30 && m.Values[1] == 1);
        Assert.DoesNotContain(body.Mods!, m => m.Values.Contains(999));
        Assert.NotNull(body.Sockets);
        Assert.Single(body.Sockets!, s => s.Gem is not null);

        // 3. Ring 1 (row 6): Life Catalyst 20% -> displayed +60 life inverted via NativeRoll to native roll +50!
        var ring = Assert.Single(preview.PreparedBuild.Inventories[6]).Item;
        Assert.Equal((byte)20, ring.Quality);
        Assert.Equal((byte)0, ring.AlternateQualityType);
        Assert.Contains(ring.Mods!, m => m.Id == "IncreasedLifeRing1" && m.Values[0] == 50);

        // 4. Flask 1 (tincture) skipped, not saved in row 11.
        Assert.False(preview.PreparedBuild.Inventories.ContainsKey(11));

        // Strict mode must reject the build cleanly due to Graft 1 / Tincture / imbuedSupport.
        var strictPreview = PobBuildImporter.Preview(xml, repo, strict: true);
        Assert.False(strictPreview.Success);
        Assert.Null(strictPreview.PreparedBuild);
        Assert.NotEmpty(strictPreview.Errors);
    }

    static void AddImportData(string repo, string database, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(repo, "data", database), Pooling = false,
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static PobSavedItem PreviewItem(string repo, string item, string slot, byte inventory) =>
        PreviewItem(repo, item, slot, inventory, out _);

    static PobSavedItem PreviewItem(string repo, string item, string slot, byte inventory, out IReadOnlyList<string> warnings)
    {
        string xml = $"""
            <PathOfBuilding>
              <Build className="Witch" level="80" />
              <Tree activeSpec="1"><Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101" /></Tree>
              <Items activeItemSet="1"><Item id="1">{item}</Item>
                <ItemSet id="1"><Slot name="{slot}" itemId="1" /></ItemSet>
              </Items>
            </PathOfBuilding>
            """;
        var preview = PobBuildImporter.Preview(xml, repo);
        warnings = preview.Warnings;
        Assert.True(preview.Success, string.Join("\n", preview.Errors));
        Assert.True(preview.PreparedBuild!.Inventories.ContainsKey(inventory), string.Join("\n", preview.Warnings));
        return Assert.Single(preview.PreparedBuild.Inventories[inventory]).Item;
    }

    [Fact]
    public void Preview_PreservesBenchHybridAndHeaderOnlyEldritchImplicits()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            ALTER TABLE Mods ADD COLUMN CraftingItemClassRestrictions JSON;
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, CraftingItemClassRestrictions)
            VALUES (8,'BenchLifeAndSpellDamage',109,9,1,1,0,10,20,3,15,25,'[0]'),
                   (9,'WrongClassCraft',110,9,1,1,0,15,15,3,20,20,'[1]');
            """);
        var body = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Searing Exarch Item
            Eater of Worlds Item
            Implicits: 2
            +15 to maximum Life
            +12% to Fire Resistance
            +55 to maximum Life
            {crafted}+15 to maximum Life
            {crafted}20% increased Spell Damage
            """, "Body Armour", 1);

        var mods = body.Mods!;
        Assert.Equal(4, mods.Count);
        Assert.Contains(mods, m => m.Section == PobModSection.Implicit && m.Id == "EldritchExarchLife1");
        Assert.Contains(mods, m => m.Section == PobModSection.Implicit && m.Id == "EldritchEaterFireRes1");
        Assert.Contains(mods, m => m.Section == PobModSection.Explicit && m.Id == "BenchLifeAndSpellDamage"
            && m.Values.SequenceEqual(new[] { 15, 20 }));
        Assert.Contains(mods, m => m.Id == "IncreasedLifeRing1" && m.Values[0] == 55);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Preview_PreservesCorruptionUniqueMutationAndMultipleAnoints(bool foulborn)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            UPDATE BaseItemTypes SET Implicit_ModsKeys='[14]' WHERE _row=2;
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
            VALUES (8,'CorruptCold',109,1,5,1,2,2,2),
                   (9,'NativeCold',110,1,3,1,2,5,5),
                   (10,'MutatedGreatwolfArtCold',111,1,3,1,2,7,7),
                   (11,'MutatedOtherArtCold',112,1,3,1,2,7,7),
                   (12,'GrantedPassive',113,1,10,1,0,0,65535),
                   (13,'GrantedPassive2',114,1,10,1,0,0,65535),
                   (14,'BaseFire',115,1,3,1,1,10,10);
            UPDATE PassiveSkills SET IsNotable=1 WHERE _row=2;
            """);
        AddImportData(repo, "world.db", """
            ALTER TABLE unique_items ADD COLUMN mirrored INTEGER DEFAULT 1;
            UPDATE unique_item_mods SET mod='NativeCold';
            """);
        string title = foulborn ? "Foulborn Eyes of the Greatwolf" : "Eyes of the Greatwolf";
        string explicitLine = foulborn ? "{mutated}{modGroup:MutatedGreatwolfArtCold}+7% to Cold Resistance" : "+5% to Cold Resistance";
        var amulet = PreviewItem(repo, $$"""
            Rarity: UNIQUE
            {{title}}
            Greatwolf Talisman
            Item Level: 86
            Implicits: 1
            +2% to Cold Resistance
            {enchant}Allocates Spell Node
            {disabled}{enchant}Allocates Spell Node
            {enchant}Allocates Life Mastery
            {{explicitLine}}
            Corrupted
            """, "Amulet", 5);

        var mods = amulet.Mods!;
        Assert.True(amulet.Mirrored);
        Assert.Equal(foulborn, amulet.Foulborn);
        Assert.Equal(4, mods.Count);
        Assert.Contains(mods, m => m.Section == PobModSection.Implicit && m.Id == "CorruptCold" && m.Values[0] == 2);
        Assert.Contains(mods, m => m.Id == (foulborn ? "MutatedGreatwolfArtCold" : "NativeCold") && m.Values[0] == (foulborn ? 7 : 5));
        Assert.Contains(mods, m => m.Section == PobModSection.Enchant && m.Id == "GrantedPassive" && m.Values[0] == 101);
        Assert.Contains(mods, m => m.Section == PobModSection.Enchant && m.Id == "GrantedPassive2" && m.Values[0] == 102);
    }

    [Theory]
    [InlineData("MAGIC", "Iron Ring", "Ring 1", 6)]
    [InlineData("RARE", "Dread Shell\nVaal Regalia", "Body Armour", 1)]
    public void Preview_ReversedLifeRequiresRareJewellery(string rarity, string name, string slot, byte inventory)
    {
        var item = PreviewItem(CreateSyntheticRepo(), $"""
            Rarity: {rarity}
            {name}
            Item Level: 86
            Implicits: 0
            -100 to maximum Life
            """, slot, inventory, out var warnings);
        Assert.False(item.Mirrored);
        Assert.Contains(warnings, w => w.Contains("beyond the native roll"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Preview_ImplicitNeverCountsAsAReflectedAffix(bool mirrored)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
            VALUES (8,'RingImplicitLife',109,1,3,1,0,20,30);
            UPDATE BaseItemTypes SET Implicit_ModsKeys='[8]' WHERE _row=3;
            """);
        var ring = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 1
            -25 to maximum Life
            +55 to maximum Life
            {(mirrored ? "Mirrored" : "")}
            """, "Ring 1", 6, out var warnings);
        Assert.Equal(mirrored, ring.Mirrored);
        Assert.Contains(ring.Mods!, m => m.Section == PobModSection.Implicit && m.Values[0] == -25);
        Assert.Contains("beyond the native roll", Assert.Single(warnings));
    }

    [Fact]
    public void Preview_ExtrapolatedAffixRollAndCustomLineImportWithWarnings()
    {
        // Path of Building keeps a roll outside its data's range extrapolated ({range:-1}) and marks a line its user typed
        // in as {custom}: the roll comes to the nearest end of the client's range, a custom line this client has a
        // modifier for is imported (a {prefix} tag on it does not make it one of the exported affixes), and one it has
        // none for is left out.
        var ring = PreviewItem(CreateSyntheticRepo(), """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Crafted: true
            Prefix: {range:-1}IncreasedLifeRing1
            Item Level: 86
            Implicits: 0
            {prefix}+40 to maximum Life
            {prefix}{custom}{range:1}+(14-16) to maximum Life
            {suffix}{custom}Grants nothing this client words
            """, "Ring 1", 6, out var warnings);
        Assert.Contains(ring.Mods!, m => m.Id == "IncreasedLifeRing1" && m.Values[0] == 40);
        Assert.Contains(ring.Mods!, m => m.Values[0] == 16);
        Assert.Contains(warnings, w => w.Contains("IncreasedLifeRing1") && w.Contains("lowest roll"));
        Assert.Contains(warnings, w => w.StartsWith("Imported the custom modifier '+16 to maximum Life'", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.StartsWith("Left out the custom modifier 'Grants nothing", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_BaseImplicitAmongTheExplicitLinesIsTheImplicit()
    {
        // Newer Path of Building data can list a base's implicit (Helical Ring's) after the Implicits count.
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'local_implicit_mod_cannot_be_changed',1,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
                VALUES (8,'LockedImplicit',109,1,3,1,7,1,1);
            UPDATE BaseItemTypes SET Implicit_ModsKeys='[8]' WHERE _row=3;
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 local_implicit_mod_cannot_be_changed' || char(10) || '1' || char(10) || '# "Implicit Modifiers Cannot Be Changed"');
            """);
        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            Implicit Modifiers Cannot Be Changed
            +40 to maximum Life
            """, "Ring 1", 6, out var warnings);

        Assert.Contains(ring.Mods!, m => m.Section == PobModSection.Implicit && m.Id == "LockedImplicit");
        Assert.Contains(ring.Mods!, m => m.Section == PobModSection.Explicit && m.Values[0] == 40);
        Assert.Contains(warnings, w => w.Contains("LockedImplicit") && w.Contains("an implicit modifier"));
    }

    [Fact]
    public void Preview_NewerWordingOfAnotherValueKeepsItsValue()
    {
        // 3.30 data words Choir of the Storm's Foulborn modifier at a value 3.29 does not roll ("50% of" for 2, where the
        // client's modifier is 4, "1% per 4%"). It is the client's modifier, with the exported value.
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'mana_per_overcapped_lightning',0,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
                VALUES (8,'OvercappedMana',109,1,1,1,7,4,4);
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 mana_per_overcapped_lightning' || char(10) || '2' || char(10)
                    || '2 "Mana is increased by 50% of Overcapped Lightning Resistance"' || char(10)
                    || '3|# "Mana is increased by 1% per {0}% Overcapped Lightning Resistance"');
            """);
        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            Mana is increased by 50% of Overcapped Lightning Resistance
            """, "Ring 1", 6, out var warnings);

        var mod = Assert.Single(ring.Mods!);
        Assert.Equal(("OvercappedMana", 2), (mod.Id, mod.Values[0]));
        Assert.Contains(warnings, w => w.Contains("OvercappedMana") && w.Contains("closest modifier"));
    }

    [Fact]
    public void Preview_CrucibleLinesMatchTheCrucibleTreesModifierFirst()
    {
        // "100% chance to Avoid being Shocked" alone fits an ordinary affix; tagged {crucible}, it is one node with
        // "+20% chance to be Frozen". A class-name line ("Rune Dagger") is no modifier.
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'test_avoid_shock_%',0,0),(8,'test_chance_to_be_frozen_%',0,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max) VALUES
                (8,'AvoidShockAffix',109,1,2,1,7,100,100,NULL,0,0),
                (9,'CrucibleAvoidShockFrozen',110,1,31,1,7,60,60,8,20,20);
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 test_avoid_shock_%' || char(10) || '1' || char(10)
                    || '# "{0}% chance to Avoid being Shocked"'),
                (7,'description' || char(10) || '1 test_chance_to_be_frozen_%' || char(10) || '1' || char(10)
                    || '# "{0:+d}% chance to be Frozen"');
            UPDATE ItemClasses SET Id='Rune Dagger' WHERE _row=(SELECT MAX(_row) FROM ItemClasses);
            """);
        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            Rune Dagger
            {crucible}100% chance to Avoid being Shocked
            {crucible}+20% chance to be Frozen
            """, "Ring 1", 6, out var warnings);

        var mod = Assert.Single(ring.Mods!);
        Assert.Equal("CrucibleAvoidShockFrozen", mod.Id);
        Assert.Equal(new[] { 100, 20 }, mod.Values);
        Assert.DoesNotContain(warnings, w => w.Contains("Skipped modifier", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_PassageLineAndNewerPassivesWordingMatch()
    {
        // Thread of Hope: 3.29 ends the description with "Passage" and says "Passive Skills in Radius"; newer Path of
        // Building writes neither.
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'test_disconnected_passives_can_be_allocated',1,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
                VALUES (8,'DisconnectedTest',109,1,1,1,7,1,1);
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 test_disconnected_passives_can_be_allocated' || char(10) || '1' || char(10)
                    || '# "Passive Skills in Radius can be Allocated without being connected to your tree\nPassage"');
            """);
        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            Passives in Radius can be Allocated without being connected to your tree
            """, "Ring 1", 6, out var warnings);

        Assert.Equal("DisconnectedTest", Assert.Single(ring.Mods!).Id);
        Assert.DoesNotContain(warnings, w => w.Contains("Skipped modifier", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_UnmarkedEldritchImplicitMakesTheArmourEldritch()
    {
        // An older export leaves out "Eater of Worlds Item" and {eater}: an implicit only an Eldritch implicit words is one.
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'test_cold_exposure_on_hit_magnitude',0,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
                VALUES (8,'ColdExposureEaterTest',109,1,29,1,7,-13,-13);
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 test_cold_exposure_on_hit_magnitude' || char(10) || '1' || char(10)
                    || '# "Inflict Cold Exposure on Hit, applying {0}% to Cold Resistance"');
            """);
        var body = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Implicits: 1
            Inflict Cold Exposure on Hit, applying -13% to Cold Resistance
            +80 to maximum Life
            """, "Body Armour", 1, out var warnings);

        Assert.Contains(body.Mods!, m => m.Section == PobModSection.Implicit && m.Id == "ColdExposureEaterTest" && m.Values[0] == -13);
        Assert.Contains(warnings, w => w.Contains("Eater of Worlds", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_CraftShownWithFewerLinesGetsItsOtherLinesAtTheLowestRoll()
    {
        // Newer data shows the Jun Shatter craft without its Critical Strike Chance line, and untagged.
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'test_multiplier_if_shattered',0,0),(8,'test_critical_strike_chance_+%',0,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max) VALUES (8,'JunShatterTest',109,9,2,1,7,21,23,8,14,16);
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 test_multiplier_if_shattered' || char(10) || '1' || char(10)
                    || '# "{0:+d}% to Critical Strike Multiplier if you''ve Shattered an Enemy Recently"'),
                (7,'description' || char(10) || '1 test_critical_strike_chance_+%' || char(10) || '1' || char(10)
                    || '# "{0}% increased Critical Strike Chance"');
            """);
        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            +22% to Critical Strike Multiplier if you've Shattered an Enemy Recently
            """, "Ring 1", 6, out var warnings);

        var mod = Assert.Single(ring.Mods!);
        Assert.Equal("JunShatterTest", mod.Id);
        Assert.Equal(new[] { 22, 14 }, mod.Values);
        Assert.Contains(warnings, w => w.Contains("also grants '14% increased Critical Strike Chance'"));
    }

    [Fact]
    public void Preview_IndependentAffixRollsAreReadFromTheItemsLine()
    {
        // PoB gives each range of "Adds (a-b) to (c-d)" its own roll ({range:0,1}): the values come from the item's line.
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'test_minimum_added_cold',0,0),(8,'test_maximum_added_cold',0,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max) VALUES (8,'AddedColdTest',109,1,1,1,7,10,12,8,20,24);
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '2 test_minimum_added_cold test_maximum_added_cold' || char(10) || '1' || char(10)
                    || '# # "Adds {0} to {1} Cold Damage"');
            """);
        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Crafted: true
            Prefix: {range:0.5}IncreasedLifeRing1
            Prefix: {range:0,1}AddedColdTest
            Item Level: 86
            Implicits: 0
            {prefix}+40 to maximum Life
            {prefix}Adds 10 to 24 Cold Damage
            """, "Ring 1", 6);

        Assert.Contains(ring.Mods!, m => m.Id == "AddedColdTest" && m.Values.SequenceEqual(new[] { 10, 24 }));
        Assert.Contains(ring.Mods!, m => m.Id == "IncreasedLifeRing1");
    }

    [Theory]
    [InlineData(30, false, 20)] // a 20% gem in a socket of its colour (+10%)
    [InlineData(33, false, 23)]
    [InlineData(65, false, 20)] // Enhance's quality on top: past what 10% explains
    [InlineData(30, true, -1)] // strict refuses it
    public void Preview_GemQualityPastTheClientsIsFitted(int quality, bool strict, int expected)
    {
        string xml = $"""
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="Elementalist" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="1" nodes="100" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Sockets: B-B
            Implicits: 0
            +80 to maximum Life
                </Item>
                <ItemSet id="1">
                  <Slot name="Body Armour" itemId="1" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1">
                <SkillSet id="1">
                  <Skill slot="Body Armour" enabled="true">
                    <Gem nameSpec="Fireball" level="20" quality="{quality}" enabled="true" />
                  </Skill>
                </SkillSet>
              </Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, CreateSyntheticRepo(), strict);

        if (expected < 0)
        {
            Assert.False(preview.Success);
            Assert.Contains(preview.Errors, e => e.Contains($"quality {quality}"));
            return;
        }
        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.Contains(preview.Warnings, w => w.Contains($"{quality}% quality") && w.Contains($"imported at {expected}%"));
        var body = Assert.Single(preview.PreparedBuild!.Inventories[1]).Item;
        var gem = Assert.Single(body.Sockets!, s => s.Gem is not null).Gem!;
        Assert.Equal((byte)expected, gem.Quality);
        Assert.Equal(expected > 20, gem.Corrupted);
    }

    [Fact]
    public void Preview_OrdinaryNegativeAffixIsNotReflectionEvidence()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'RingLifePenalty', 109, 1, 1, 1, 0, -70, -40, '[3]', '[1000]');
            """);
        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            -55 to maximum Life
            """, "Ring 1", 6, out var warnings);
        Assert.False(ring.Mirrored);
        Assert.Equal("RingLifePenalty", Assert.Single(ring.Mods!).Id);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Ring", true)]
    [InlineData("Amulet", false)]
    public void Preview_ReflectionEvidenceIncludesOnlyEssencesForTheItemClass(string itemClass, bool mirrored)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", $"""
            UPDATE Mods SET IsEssenceOnlyModifier=1, SpawnWeight_Values='[0,0]' WHERE _row=0;
            CREATE TABLE Essences (_row INTEGER PRIMARY KEY, {itemClass}_ModsKey INTEGER);
            INSERT INTO Essences VALUES (0, 0);
            """);
        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            -100 to maximum Life
            """, "Ring 1", 6, out var warnings);
        Assert.Equal(mirrored, ring.Mirrored);
        Assert.Equal(-100, Assert.Single(ring.Mods!).Values[0]);
        Assert.Equal(!mirrored, warnings.Any(w => w.Contains("native roll")));
    }

    [Fact]
    public void Preview_KalandrasTouchKeepsItsCatalogueFlagWithoutMistScaling()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Words VALUES (5, 'Kalandra''s Touch', '', 906, 6);
            INSERT INTO UniqueStashLayout VALUES (1, 5, 2, 0);
            """);
        AddImportData(repo, "world.db", """
            ALTER TABLE unique_items ADD COLUMN mirrored INTEGER DEFAULT 0;
            INSERT INTO unique_items (name, base_type, mirrored) VALUES ('Kalandra''s Touch', 'Metadata/Items/Rings/Ring1', 1);
            """);
        var ring = PreviewItem(repo, """
            Rarity: UNIQUE
            Kalandra's Touch
            Iron Ring
            Implicits: 0
            """, "Ring 1", 6, out var warnings);
        Assert.True(ring.Mirrored);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Mirrored")]
    public void Preview_InfersUnnamedCatalystFromReflectedRoll(string flag)
    {
        var ring = PreviewItem(CreateSyntheticRepo(), $"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            CatalystQuality: 20
            Implicits: 0
            -133 to maximum Life
            {flag}
            """, "Ring 1", 6, out var warnings);
        Assert.True(ring.Mirrored);
        Assert.Equal(20, ring.Quality);
        Assert.Equal(-111, Assert.Single(ring.Mods!).Values[0]);
        Assert.Contains("Life Catalyst", Assert.Single(warnings));
    }

    [Theory]
    [InlineData(-133, -111, false)]
    [InlineData(-134, -112, true)]
    public void Preview_ReflectedAmuletChecksNativeRollsAndKeepsAnoint(int life, int native, bool beyondMist)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            UPDATE BaseItemTypes SET Name='Amber Amulet' WHERE _row=1;
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
            VALUES (8,'GrantedPassive',109,1,10,1,0,0,65535), (9,'CraftedFire',110,9,2,1,1,20,30);
            """);
        var amulet = PreviewItem(repo, $$"""
            Rarity: RARE
            Dread Shell
            Amber Amulet
            Item Level: 86
            Catalyst: Life
            CatalystQuality: 20
            Implicits: 0
            {enchant}Allocates Spell Node
            {fractured}{{life}} to maximum Life
            {crafted}-47% to Fire Resistance
            Fractured Item
            """, "Amulet", 5, out var warnings);
        Assert.True(amulet.Mirrored);
        Assert.Equal(1, amulet.Fractured);
        Assert.Equal(20, amulet.Quality);
        Assert.Equal(native, amulet.Mods![0].Values[0]);
        Assert.Contains(amulet.Mods, m => m.Id == "CraftedFire" && m.Values[0] == -47);
        Assert.Contains(amulet.Mods, m => m.Section == PobModSection.Enchant && m.Values[0] == 101);
        if (beyondMist) Assert.Contains("Reflecting Mist", Assert.Single(warnings));
        else Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(-111, "Mirrored", true, null)]
    [InlineData(-111, "", true, null)]
    [InlineData(-111, "Corrupted", false, "native")]
    [InlineData(-111, "Corrupted\nMirrored", true, null)]
    [InlineData(-111, "Shaper Item", false, "native")]
    [InlineData(-111, "Synthesised Item", false, "native")]
    [InlineData(-112, "", true, "Reflecting Mist")]
    [InlineData(-39, "", true, "Reflecting Mist")]
    [InlineData(111, "Mirrored", true, null)]
    [InlineData(112, "Mirrored", true, "Reflecting Mist")]
    [InlineData(55, "", false, null)]
    [InlineData(120, "", false, "native")]
    public void Preview_RingDetectsReflectionAndPreservesLifeRoll(int life, string flag, bool mirrored, string? warning)
    {
        string repo = CreateSyntheticRepo();
        var ring = PreviewItem(repo, $$"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            {{life:+0;-0}} to maximum Life
            {{flag}}
            """, "Ring 1", 6, out var warnings);
        Assert.Equal(mirrored, ring.Mirrored);
        Assert.Equal(flag.Contains("Corrupted"), ring.Corrupted);
        Assert.Contains(ring.Mods!, m => m.Id == "IncreasedLifeRing1" && m.Values[0] == life);
        Assert.Equal(warning is null ? [] : new[] { $"Iron Ring: kept a value beyond the {warning} roll of '{life:+0;-0} to maximum Life'." }, warnings);
    }

    [Theory]
    [InlineData(45, 45, true, false)]
    [InlineData(45, 45, false, false, true)]
    [InlineData(45, 45, false, false, true, 28)]
    [InlineData(48, 45, true, true)]
    [InlineData(45, 30, false, false)]
    public void Preview_InfersMirroredFromThreeOversizedPositiveAffixes(int fire, int cold, bool mirrored, bool beyondMist, bool mergedLife = false, int domain = 1)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'RingFire', 109, 1, 2, 1, 1, 20, 30, '[3]', '[1000]'),
                (9, 'RingCold', 110, 1, 2, 1, 2, 20, 30, '[3]', '[1000]');
            """);
        if (mergedLife)
            AddImportData(repo, "client.db", $"""
                INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                    SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                    (10, 'RingExtraLife', 111, {domain}, 1, 1, 0, 25, 30, '[3]', '[1000]');
                """);
        var ring = PreviewItem(repo, $$"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            +100 to maximum Life
            +{{fire}}% to Fire Resistance
            +{{cold}}% to Cold Resistance
            """, "Ring 1", 6, out var warnings);

        Assert.Equal(mirrored, ring.Mirrored);
        Assert.Contains(ring.Mods!, m => m.Id == "RingFire" && m.Values[0] == fire);
        Assert.Equal(beyondMist, warnings.Any(w => w.Contains("beyond the Reflecting Mist roll", StringComparison.Ordinal)));
        if (mirrored && !beyondMist) Assert.Empty(warnings);
        if (mergedLife) Assert.Contains(ring.Mods!, m => m.Id == "RingExtraLife" && m.Values[0] == 30);
    }

    [Theory]
    [InlineData(4, "SynthesisImplicitLife1")]
    [InlineData(5, "UniqueJewelLife")]
    public void Preview_SynthesisImplicitIsPreferredToAUniqueOnlyModifierWhenItsRollFits(int life, string expected)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            UPDATE BaseItemTypes SET ModDomain=10 WHERE _row=3;
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max) VALUES
                (8,'UniqueJewelLife',109,10,3,1,0,5,5),
                (9,'SynthesisImplicitLife1',110,1,3,1,0,3,4);
            """);
        var item = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 1
            +{life} to maximum Life
            """, "Ring 1", 6, out var warnings);

        var mod = Assert.Single(item.Mods!);
        Assert.Equal((expected, life), (mod.Id, mod.Values[0]));
        Assert.DoesNotContain(warnings, w => w.Contains("native roll", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_SelectsJewelSynthesisImplicitOverEquipmentAndUniqueLookalikes()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO ItemClasses VALUES (5, 'Jewel', 0);
            INSERT INTO BaseItemTypes VALUES
                (6,'Metadata/Items/Jewels/TestCobalt','Cobalt Jewel',8001,1,1,0,5,0,1,'[]','[]',10);
            INSERT INTO item_types VALUES (6,'Metadata/Items/Jewels/TestCobalt','["Base","Mods"]',2,'[]');
            INSERT INTO PassiveSkills VALUES
                (4,'socket','Socket',103,'[]',0,0,NULL,0,'[]',NULL,0,0,0,0,0,1,0,NULL);
            INSERT INTO PassiveJewelSlots VALUES (0,4,2,0,'[0,0,0]',NULL,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max) VALUES
                (8,'UniqueJewelLife',109,10,3,1,0,4,4),
                (9,'SynthesisImplicitLife1',110,1,3,1,0,4,4),
                (10,'SynthesisImplicitLifeJewel1_',111,1,3,1,0,3,4);
            """);
        var preview = PobBuildImporter.Preview("""
            <PathOfBuilding>
              <Build className="Witch" level="80" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101,103">
                  <Sockets><Socket nodeId="103" itemId="1" /></Sockets>
                </Spec>
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Cobalt Jewel
            Implicits: 1
            {synthesis}+4 to maximum Life
                </Item>
                <ItemSet id="1" />
              </Items>
            </PathOfBuilding>
            """, repo, strict: true);

        Assert.True(preview.Success, string.Join(Environment.NewLine, preview.Errors.Concat(preview.Warnings)));
        var jewel = Assert.Single(preview.PreparedBuild!.Inventories[23]).Item;
        Assert.True(jewel.Synthesised);
        var mod = Assert.Single(jewel.Mods!);
        Assert.Equal((PobModSection.Implicit, "SynthesisImplicitLifeJewel1_", 4), (mod.Section, mod.Id, mod.Values[0]));
    }

    [Fact]
    public void Preview_MagicNameFindsItsBaseOutsideTheSuffix()
    {
        // "Cobalt Jewel of the Leviathan" ends with a divination card's name; a base is never inside the suffix.
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO ItemClasses VALUES (5, 'Jewel', 0), (6, 'DivinationCard', 0);
            INSERT INTO BaseItemTypes VALUES
                (6,'Metadata/Items/Jewels/TestCobalt','Cobalt Jewel',8001,1,1,0,5,0,1,'[]','[]',10),
                (7,'Metadata/Items/DivinationCards/DivinationCardTheLeviathan','The Leviathan',8002,1,1,0,6,0,1,'[]','[]',1);
            INSERT INTO item_types VALUES (6,'Metadata/Items/Jewels/TestCobalt','["Base","Mods"]',2,'[]'),
                (7,'Metadata/Items/DivinationCards/DivinationCardTheLeviathan','["Base","Stack"]',2,'[]');
            INSERT INTO PassiveSkills VALUES
                (4,'socket','Socket',103,'[]',0,0,NULL,0,'[]',NULL,0,0,0,0,0,1,0,NULL);
            INSERT INTO PassiveJewelSlots VALUES (0,4,2,0,'[0,0,0]',NULL,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max) VALUES
                (8,'JewelLifeSuffix',109,10,2,1,0,4,6);
            """);
        var preview = PobBuildImporter.Preview("""
            <PathOfBuilding>
              <Build className="Witch" level="80" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101,103">
                  <Sockets><Socket nodeId="103" itemId="1" /></Sockets>
                </Spec>
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: MAGIC
            Cobalt Jewel of the Leviathan
            Implicits: 0
            +5 to maximum Life
                </Item>
                <ItemSet id="1" />
              </Items>
            </PathOfBuilding>
            """, repo);

        Assert.True(preview.Success, string.Join(Environment.NewLine, preview.Errors.Concat(preview.Warnings)));
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("Leviathan", StringComparison.Ordinal));
        var jewel = Assert.Single(preview.PreparedBuild!.Inventories[23]).Item;
        Assert.Contains(jewel.Mods!, m => m.Id == "JewelLifeSuffix" && m.Values[0] == 5);
    }

    [Theory]
    [InlineData(-325, -217)]
    [InlineData(-324, -216)]
    [InlineData(91, 61)]
    public void Preview_ScaledRollsRoundTowardZero(int displayed, int native)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'local_prefix_mod_effect_+%',1,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
                VALUES (8,'PrefixMagnitudeImplicit',109,1,3,1,7,50,50);
            UPDATE BaseItemTypes SET Implicit_ModsKeys='[8]' WHERE _row=3;
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 local_prefix_mod_effect_+%' || char(10) || '1' || char(10) || '# "{0}% increased Prefix Modifier magnitudes"');
            """);
        var ring = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 1
            50% increased Prefix Modifier magnitudes
            {displayed:+0;-0} to maximum Life
            """, "Ring 1", 6, out var warnings);

        Assert.Contains(ring.Mods!, m => m.Id == "IncreasedLifeRing1" && m.Values[0] == native);
        Assert.DoesNotContain(warnings, w => w.Contains("displays exactly as", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_KeepsNativeUniqueModifiersSeparateWhenAHybridMatchesBothLines()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max) VALUES
                (8,'UniqueLife',109,1,3,1,0,4,6,NULL,0,0),
                (9,'UniqueSpellDamage',110,1,3,1,3,4,6,NULL,0,0),
                (10,'HybridLifeAndSpellDamage',111,1,1,1,0,5,5,3,6,6);
            """);
        AddImportData(repo, "world.db", """
            UPDATE unique_item_mods SET mod='UniqueLife';
            INSERT INTO unique_item_mods SELECT name,base_type,0,1,'UniqueSpellDamage' FROM unique_items;
            """);
        var item = PreviewItem(repo, """
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Implicits: 0
            +5 to maximum Life
            6% increased Spell Damage
            """, "Amulet", 5);

        var mods = item.Mods!;
        Assert.Equal(2, mods.Count);
        Assert.Contains(mods, m => m.Id == "UniqueLife" && m.Values[0] == 5);
        Assert.Contains(mods, m => m.Id == "UniqueSpellDamage" && m.Values[0] == 6);
    }

    [Fact]
    public void Preview_SeparatesUnveilsFromOrdinaryAndBenchRollsWithIdenticalWording()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8,'JunLife',109,28,1,1,0,45,55,'[3]','[100]'),
                (9,'JunCold',110,28,2,1,2,20,25,'[3]','[100]'),
                (10,'BenchLife',111,9,1,1,0,45,55,'[3]','[100]');
            """);
        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            +50 to maximum Life
            {unveiled}{tags:life}+51 to maximum Life
            {unveiled}+22% to Cold Resistance
            {crafted}+52 to maximum Life
            """, "Ring 1", 6, out var warnings);

        Assert.Empty(warnings);
        Assert.False(ring.Mirrored);
        Assert.Equal(4, ring.Mods!.Count);
        Assert.Contains(ring.Mods, m => m.Id == "IncreasedLifeRing1" && m.Values[0] == 50);
        Assert.Contains(ring.Mods, m => m.Id == "JunLife" && m.Values[0] == 51);
        Assert.Contains(ring.Mods, m => m.Id == "JunCold" && m.Values[0] == 22);
        Assert.Contains(ring.Mods, m => m.Id == "BenchLife" && m.Values[0] == 52);
    }

    [Theory]
    [InlineData(-75, true)]
    [InlineData(50, false)]
    public void Preview_KeepsTaggedUnveiledRollWhenAnOrdinaryAffixAlsoFits(int life, bool mirrored)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES (8,'JunLife',109,28,1,1,0,45,55,'[3]','[100]');
            """);
        var ring = PreviewItem(repo, $$"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            {unveiled}{{life:+0;-0}} to maximum Life
            """, "Ring 1", 6, out var warnings);

        Assert.Empty(warnings);
        Assert.Equal(mirrored, ring.Mirrored);
        Assert.Equal("JunLife", Assert.Single(ring.Mods!).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Preview_RecoversNativeRollsOfScaledUnveiledModifiers(bool options)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'unveiled_mod_effect_+%',1,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max) VALUES
                (8,'VeiledEffect',109,1,3,1,7,60,90,NULL,0,0),
                (9,'VeiledLife',110,28,1,1,0,18,22,NULL,0,0),
                (10,'OtherUniqueLife',111,1,3,1,0,36,36,NULL,0,0);
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 unveiled_mod_effect_+%' || char(10) || '1' || char(10) || '# "{0}% increased Unveiled Modifier magnitudes"');
            """);
        AddImportData(repo, "client.db", "UPDATE Mods SET GrantedEffectsPerLevelKeys='[0]' WHERE Id='VeiledLife';");
        AddImportData(repo, "world.db", "UPDATE unique_item_mods SET mod='VeiledEffect';");
        AddImportData(repo, "world.db", options ? """
            CREATE TABLE unique_item_roll_options (name TEXT, base_type TEXT, grp INTEGER, ord INTEGER, mod TEXT);
            INSERT INTO unique_item_roll_options SELECT name,base_type,0,0,'VeiledLife' FROM unique_items;
            """ : "CREATE TABLE unique_item_roll_options (name TEXT, base_type TEXT);");
        var item = PreviewItem(repo, """
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Implicits: 0
            84% increased Unveiled Modifier magnitudes
            +36 to maximum Life
            """, "Amulet", 5, out var warnings);

        var veiled = Assert.Single(item.Mods!, m => m.Id == "VeiledLife");
        Assert.Equal(20, veiled.Values[0]);
        Assert.DoesNotContain(warnings, w => w.Contains("native roll", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_ReconstructsAPairWithAnUnveiledAffix()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO ItemClasses VALUES (5,'Staff',0);
            INSERT INTO Tags VALUES (7,'weapon');
            INSERT INTO BaseItemTypes VALUES
                (6,'Metadata/Items/Weapons/TestStaff','Ezomyte Staff',8001,2,4,0,5,0,1,'[]','[7]',1);
            INSERT INTO item_types VALUES
                (6,'Metadata/Items/Weapons/TestStaff','["Base","Mods","Weapon"]',3,'["weapon"]');
            INSERT INTO Stats VALUES (7,'local_physical_damage_+%',1,1),(8,'local_accuracy_rating',1,1),
                (9,'local_gem_level_+',1,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, Families, SpawnWeight_TagsKeys, SpawnWeight_Values)
            VALUES (8,'Natural',109,1,1,1,7,7,9,8,16,16,'[1]','[7]','[25]'),
                   (9,'Unveiled',110,28,1,1,7,8,10,9,2,2,'[2]','[7]','[25]'),
                   (10,'NotAnAffix',111,1,24,1,9,1,1,NULL,0,0,'[]','[]','[]');
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 local_physical_damage_+%' || char(10) || '1' || char(10) || '# "{0}% increased Physical Damage"'),
                (7,'description' || char(10) || '1 local_accuracy_rating' || char(10) || '1' || char(10) || '# "{0:+d} to Accuracy Rating"'),
                (8,'description' || char(10) || '1 local_gem_level_+' || char(10) || '1' || char(10) || '# "{0:+d} to Level of Socketed Gems"');
            """);
        var mods = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Ezomyte Staff
            Item Level: 85
            Implicits: 0
            19% increased Physical Damage
            +16 to Accuracy Rating
            +2 to Level of Socketed Gems
            """, "Weapon 1", 2).Mods!;

        Assert.Equal([9, 16], Assert.Single(mods, m => m.Id == "Natural").Values);
        Assert.Equal([10, 2], Assert.Single(mods, m => m.Id == "Unveiled").Values);
        Assert.DoesNotContain(mods, m => m.Id == "NotAnAffix");
    }

    [Theory]
    [InlineData(4041, 4)]
    [InlineData(-819, 1)]
    public void Preview_SplitsConsumedAbyssJewelModifiers(int displayed, int count)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Tags VALUES (7,'abyss_jewel');
            INSERT INTO Stats VALUES (7,'local_explicit_mod_effect_+%',1,0),(8,'local_accuracy_rating',1,1),
                (9,'accuracy_rating',1,1),(10,'consume_abyssal_jewel_when_socketed_display_stat',1,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, Families, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8,'Magnitude',109,1,3,1,7,120,240,NULL,0,0,'[]','[]','[]'),
                (9,'ConsumeAbyssJewelUnique__1',110,1,3,1,10,1,1,NULL,0,0,'[]','[]','[]'),
                (10,'LocalAccuracyUnique',111,1,3,1,8,400,500,NULL,0,0,'[]','[]','[]'),
                (11,'AbyssAccuracy',112,13,1,1,9,241,300,NULL,0,0,'[1]','[7]','[25]');
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 local_explicit_mod_effect_+%' || char(10) || '1' || char(10) || '# "{0}% increased Explicit Modifier magnitudes"'),
                (7,'description' || char(10) || '1 local_accuracy_rating' || char(10) || '1' || char(10) || '# "{0:+d} to Accuracy Rating"'),
                (8,'description' || char(10) || '1 accuracy_rating' || char(10) || '1' || char(10) || '# "{0:+d} to Accuracy Rating"');
            """);
        AddImportData(repo, "world.db", """
            UPDATE unique_item_mods SET mod='Magnitude';
            INSERT INTO unique_item_mods SELECT name,base_type,0,1,'ConsumeAbyssJewelUnique__1' FROM unique_items;
            """);
        if (displayed < 0)
            AddImportData(repo, "client.db", "UPDATE Mods SET Stat1Min=-300, Stat1Max=-241 WHERE Id='AbyssAccuracy';");
        var item = PreviewItem(repo, $"""
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Implicits: 0
            240% increased Explicit Modifier magnitudes
            {displayed:+0;-0} to Accuracy Rating
            """, "Amulet", 5, out var warnings);

        var retained = item.Mods!.Where(m => m.Id == "AbyssAccuracy").ToArray();
        Assert.Equal(count, retained.Length);
        Assert.All(retained, m => Assert.InRange(Math.Abs(m.Values[0]), 241, 300));
        Assert.Equal(displayed, retained.Sum(m => m.Values[0] * 340 / 100));
        Assert.DoesNotContain(item.Mods!, m => m.Id == "LocalAccuracyUnique");
        Assert.DoesNotContain(warnings, w => w.Contains("native roll", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(28, true, false)]
    [InlineData(16, true, false)]
    [InlineData(31, true, false)]
    [InlineData(32, true, true)]
    [InlineData(15, true, true)]
    [InlineData(28, false, true)]
    public void Preview_AcceptsVolatileVaalRollsOfCorruptedUniques(int value, bool corrupted, bool warns)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max) VALUES (8,'VolatileLife',109,1,3,1,0,20,25,NULL,0,0);
            """);
        AddImportData(repo, "world.db", "UPDATE unique_item_mods SET mod='VolatileLife';");
        var item = PreviewItem(repo, $"""
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Implicits: 0
            +{value} to maximum Life
            {(corrupted ? "Corrupted" : "")}
            """, "Amulet", 5, out var warnings);

        Assert.Equal(value, Assert.Single(item.Mods!).Values[0]);
        Assert.Equal(warns, warnings.Any(w => w.Contains("beyond the native roll", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Preview_KeepsSelectedPearlOfTsoathaSupports(int variant)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max) VALUES
                (8,'UniquePearlSupportOne',109,1,3,1,0,4,6,NULL,0,0),
                (9,'UniquePearlSupportTwo',110,1,3,1,3,4,6,NULL,0,0);
            """);
        AddImportData(repo, "world.db", """
            UPDATE unique_item_mods SET mod='UniquePearlSupportOne';
            INSERT INTO unique_item_mods SELECT name,base_type,0,1,'UniquePearlSupportTwo' FROM unique_items;
            """);
        var item = PreviewItem(repo, $$"""
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Selected Variant: {{variant}}
            Implicits: 0
            {variant:1,2}{range:0.5}+(4-6) to maximum Life
            {variant:2}{range:0}(4-6)% increased Spell Damage
            """, "Amulet", 5, out var warnings);

        Assert.Empty(warnings);
        Assert.Equal(variant, item.Mods!.Count);
        Assert.Equal(5, Assert.Single(item.Mods, m => m.Id == "UniquePearlSupportOne").Values[0]);
        if (variant == 2) Assert.Equal(4, Assert.Single(item.Mods, m => m.Id == "UniquePearlSupportTwo").Values[0]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Preview_RollsNegativeRangesAndReadsVariantFlagsAndDisplayLines(int variant)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max) VALUES
                (8,'UniqueNegativeLife',109,1,3,1,0,-80,-70);
            """);
        AddImportData(repo, "world.db", "UPDATE unique_item_mods SET mod='UniqueNegativeLife';");
        var item = PreviewItem(repo, $$"""
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Selected Variant: {{variant}}
            Implicits: 0
            Quality (Attribute Modifiers): +20%
            Inflicts Mana Burn every 0,42 Seconds
            +(-80--70) to maximum Life
            Lasts 6.90 Seconds
            Consumes 40 of 60 Charges on use
            Currently has 60 Charges
            {variant:2}Corrupted
            <ModRange id="1" range="0.9"/>
            <ModRange id="2" range="0.9"/>
            <ModRange id="3" range="0.1"/>
            """, "Amulet", 5, out var warnings);

        Assert.Empty(warnings);
        Assert.Equal(-79, Assert.Single(item.Mods!, m => m.Id == "UniqueNegativeLife").Values[0]);
        Assert.Equal(variant == 2, item.Corrupted);
    }

    [Theory]
    [InlineData("Eyes of the Greatwolf", "WolfLife")]
    [InlineData("Foulborn Eyes of the Greatwolf", "WolfLife")]
    [InlineData("Replica Eyes of the Greatwolf", "ReplicaLife")]
    public void Preview_UsesOnlyRollOptionsForTheMatchingUniqueAndBase(string name, string expected)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Words VALUES (5, 'Replica Eyes of the Greatwolf', '', 906, 6);
            INSERT INTO UniqueStashLayout VALUES (1, 5, 5, 0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max) VALUES
                (8,'WolfLife',109,1,3,1,0,40,60),
                (9,'ReplicaLife',110,1,3,1,0,40,60),
                (10,'DifferentBaseLife',111,1,3,1,0,50,50);
            """);
        AddImportData(repo, "world.db", """
            DELETE FROM unique_item_mods;
            INSERT INTO unique_items (name,base_type) SELECT 'Replica Eyes of the Greatwolf',base_type FROM unique_items;
            CREATE TABLE unique_item_roll_options (name TEXT, base_type TEXT, mod TEXT);
            INSERT INTO unique_item_roll_options SELECT name,base_type,
                CASE WHEN name LIKE 'Replica %' THEN 'ReplicaLife' ELSE 'WolfLife' END FROM unique_items;
            INSERT INTO unique_item_roll_options SELECT name,'Metadata/Items/Amulets/Talisman4','DifferentBaseLife' FROM unique_items;
            """);
        var item = PreviewItem(repo, $"""
            Rarity: UNIQUE
            {name}
            Greatwolf Talisman
            Implicits: 0
            +50 to maximum Life
            Corrupted
            """, "Amulet", 5, out var warnings);

        Assert.Empty(warnings);
        Assert.True(item.Corrupted);
        Assert.False(item.Mirrored);
        Assert.Equal(expected, Assert.Single(item.Mods!).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Preview_PreservesRadiusAndExportedConversion(bool embeddedRadius)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            CREATE TABLE PassiveJewelRadii (_row INTEGER PRIMARY KEY, ID TEXT, Radius INTEGER);
            INSERT INTO PassiveJewelRadii VALUES (0,'Large',1500);
            INSERT INTO Stats VALUES (7,'local_jewel_effect_base_radius',1,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max)
            VALUES (8,'SmallConversion',109,1,3,1,3,12,12,7,800,800),
                   (9,'LargeConversion',110,1,3,1,3,12,12,7,1500,1500),
                   (10,'JewelEffectBaseRadiusUnique__1',111,1,3,1,7,1500,1500,NULL,0,0),
                   (11,'LifeVariant',112,1,3,1,0,6,6,NULL,0,0),
                   (12,'ColdVariant',113,1,3,1,2,6,6,NULL,0,0);
            """);
        AddImportData(repo, "world.db", """
            CREATE TABLE radius_jewels(kind TEXT,name TEXT,base TEXT,conversion_mod TEXT,radius INTEGER,
                variant_keeps_conversion_mod INTEGER,enabled INTEGER);
            CREATE TABLE radius_jewel_variants(kind TEXT,name TEXT,base TEXT,mod_id TEXT);
            """ + (embeddedRadius ? """
            UPDATE unique_item_mods SET mod='SmallConversion';
            INSERT INTO radius_jewels VALUES('radius','Eyes of the Greatwolf','Greatwolf Talisman','LargeConversion',0,0,1);
            """ : """
            UPDATE unique_item_mods SET mod='LifeVariant';
            INSERT INTO radius_jewels VALUES('radius','Eyes of the Greatwolf','Greatwolf Talisman','LifeVariant',1500,0,1);
            INSERT INTO radius_jewel_variants VALUES('radius','Eyes of the Greatwolf','Greatwolf Talisman','ColdVariant');
            """));
        string effect = embeddedRadius ? "12% increased Spell Damage" : "+6% to Cold Resistance";
        var item = PreviewItem(repo, $"""
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Radius: Large
            Implicits: 0
            {effect}
            """, "Amulet", 5);

        var mods = item.Mods!;
        if (embeddedRadius)
        {
            var conversion = Assert.Single(mods);
            Assert.Equal("LargeConversion", conversion.Id);
            Assert.Equal(new[] { 12, 1500 }, conversion.Values.ToArray());
        }
        else
        {
            Assert.Equal(2, mods.Count);
            Assert.Contains(mods, m => m.Id == "ColdVariant" && m.Values[0] == 6);
            Assert.Contains(mods, m => m.Id == "JewelEffectBaseRadiusUnique__1" && m.Values[0] == 1500);
        }
    }

    [Theory]
    [InlineData("272% increased Physical Damage", true)]
    [InlineData("83% increased Physical Damage", false)]
    public void Preview_ReconstructsWeaponPrefixesOnlyWhenOneHybridCannotDisplayTheRoll(string damage, bool split)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO ItemClasses VALUES (5,'Staff',0);
            INSERT INTO Tags VALUES (7,'weapon'),(8,'physical');
            INSERT INTO BaseItemTypes VALUES
                (6,'Metadata/Items/Weapons/TestStaff','Ezomyte Staff',8001,2,4,0,5,0,1,'[]','[7]',1);
            INSERT INTO item_types VALUES
                (6,'Metadata/Items/Weapons/TestStaff','["Base","Mods","Weapon"]',3,'["weapon"]');
            INSERT INTO Stats VALUES (7,'local_physical_damage_+%',1,1),(8,'local_accuracy_rating',1,1),
                (9,'heist_enchantment_physical_mod_effect_+%',1,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, Families, SpawnWeight_TagsKeys, SpawnWeight_Values, TagsKeys)
            VALUES (8,'HybridPhysAccuracy',109,1,1,83,7,75,79,8,175,200,'[1]','[7]','[25]','[8]'),
                   (9,'SoloPhys',110,1,1,83,7,170,179,NULL,0,0,'[2]','[7]','[25]','[8]'),
                   (10,'PhysicalMagnitude',111,1,10,1,9,8,8,NULL,0,0,'[]','[]','[]','[]');
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 local_physical_damage_+%' || char(10) || '1' || char(10) || '# "{0}% increased Physical Damage"'),
                (7,'description' || char(10) || '1 local_accuracy_rating' || char(10) || '1' || char(10) || '# "{0:+d} to Accuracy Rating"'),
                (8,'description' || char(10) || '1 heist_enchantment_physical_mod_effect_+%' || char(10) || '1' || char(10) || '# "{0}% increased Explicit Physical Modifier magnitudes"');
            """);
        var staff = PreviewItem(repo, $$"""
            Rarity: RARE
            Dread Shell
            Ezomyte Staff
            Item Level: 85
            Implicits: 1
            {crafted}8% increased Explicit Physical Modifier magnitudes
            {{damage}}
            +200 to Accuracy Rating
            """, "Weapon 1", 2);

        var prefixes = staff.Mods!.Where(m => m.Section == PobModSection.Explicit).ToArray();
        Assert.Equal(split ? 2 : 1, prefixes.Length);
        var hybrid = Assert.Single(prefixes, m => m.Id == "HybridPhysAccuracy");
        Assert.InRange(hybrid.Values[0], 75, 79);
        Assert.Equal(200, hybrid.Values[1] * 108 / 100);
        Assert.Equal(split ? 272 : 83, prefixes.Sum(m => m.Values[0] * 108 / 100));
    }

    [Theory]
    [InlineData(91, true)]
    [InlineData(23, false)]
    [InlineData(101, false)]
    public void Preview_SplitsOverlappingRingAffixesOnlyForAnExactLegalSum(int life, bool split)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'mana_regeneration_rate_+%',0,1);
            INSERT INTO Mods (_row,Id,HASH16,Domain,GenerationType,Level,StatsKey1,Stat1Min,Stat1Max,
                StatsKey2,Stat2Min,Stat2Max,Families,SpawnWeight_TagsKeys,SpawnWeight_Values)
                VALUES (8,'ManaRegenAndLife',109,1,2,1,7,10,20,0,20,25,'[8]','[3]','[100]');
            INSERT INTO stat_descriptions VALUES (6,'description' || char(10) || '1 mana_regeneration_rate_+%' ||
                char(10) || '1' || char(10) || '# "{0}% increased Mana Regeneration Rate"');
            """);
        var ring = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 80
            Implicits: 0
            +{life} to maximum Life
            15% increased Mana Regeneration Rate
            """, "Ring 1", 6);
        var mods = ring.Mods!;
        var hybrid = Assert.Single(mods, m => m.Id == "ManaRegenAndLife");
        Assert.Equal(15, hybrid.Values[0]);
        Assert.Equal(split ? 2 : 1, mods.Count);
        if (split)
        {
            var solo = Assert.Single(mods, m => m.Id == "IncreasedLifeRing1");
            Assert.InRange(solo.Values[0], 40, 70);
            Assert.InRange(hybrid.Values[1], 20, 25);
            Assert.Equal(life, solo.Values[0] + hybrid.Values[1]);
        }
        else Assert.Equal(life, hybrid.Values[1]);
    }

    [Fact]
    public void Preview_PreservesWrappedVestigialAndConditionalEldritchImplicits()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES (7,'shocked_enemies_explode_for_%_life_as_lightning_damage',0,1),
                (8,'attack_speed_+%',0,1),(9,'local_influence_mod_requires_unique_monster_presence',1,1);
            INSERT INTO Mods (_row,Id,HASH16,Domain,GenerationType,Level,StatsKey1,Stat1Min,Stat1Max,
                StatsKey2,Stat2Min,Stat2Max,SpawnWeight_TagsKeys,SpawnWeight_Values) VALUES
                (8,'DivergentShockedEnemiesExplode',109,1,3,1,7,3,3,NULL,0,0,'[]','[]'),
                (9,'ExarchAttackSpeedUniquePresence',110,1,28,1,8,15,15,9,1,1,'[2]','[100]'),
                (10,'NaturalAttackSpeed',111,1,2,1,8,10,20,NULL,0,0,'[2]','[100]');
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 shocked_enemies_explode_for_%_life_as_lightning_damage' ||
                    char(10) || '1' || char(10) || '# "Shocked Enemies you Kill Explode, dealing {0}% of\ntheir Life as Lightning Damage which cannot Shock"'),
                (7,'description' || char(10) || '1 attack_speed_+%' || char(10) || '1' || char(10) || '# "{0}% increased Attack Speed"');
            """);
        var body = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Searing Exarch Item
            Eater of Worlds Item
            Implicits: 4
            {vestigial}Shocked Enemies you Kill Explode, dealing 3% of
            their Life as Lightning Damage which cannot Shock
            +12% to Fire Resistance
            While a Unique Enemy is in your Presence, 15% increased Attack Speed
            18% increased Attack Speed
            """, "Body Armour", 1);
        var mods = body.Mods!;
        Assert.Contains(mods, m => m.Id == "DivergentShockedEnemiesExplode" && m.Section == PobModSection.Implicit && m.Values[0] == 3);
        Assert.Contains(mods, m => m.Id == "ExarchAttackSpeedUniquePresence" && m.Section == PobModSection.Implicit
            && m.Values.SequenceEqual(new[] { 15, 1 }));
        Assert.Contains(mods, m => m.Id == "EldritchEaterFireRes1" && m.Section == PobModSection.Implicit);
        Assert.Contains(mods, m => m.Id == "NaturalAttackSpeed" && m.Section == PobModSection.Explicit && m.Values[0] == 18);
    }

    [Theory]
    [InlineData("Elder", "OfTheElder")]
    [InlineData("Hunter", "OfTheHunt")]
    public void Preview_PicksInfluencedAffixForExportedInfluence(string influence, string expected)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            ALTER TABLE Mods ADD COLUMN InfluenceTypes INTEGER;
            CREATE TABLE InfluenceTags (_row INTEGER PRIMARY KEY, ItemClass INTEGER, Influence INTEGER, Tag INTEGER);
            INSERT INTO InfluenceTags VALUES (0,2,1,7),(1,2,4,8);
            INSERT INTO Tags VALUES (7,'ring_elder'),(8,'ring_basilisk');
            INSERT INTO Mods (_row,Id,HASH16,Domain,GenerationType,Level,StatsKey1,Stat1Min,Stat1Max,
                InfluenceTypes,SpawnWeight_TagsKeys,SpawnWeight_Values) VALUES
                (8,'OfTheElder',109,1,2,1,0,40,70,1,'[7]','[100]'),
                (9,'OfTheHunt',110,1,2,1,0,40,70,4,'[8]','[100]');
            UPDATE Mods SET SpawnWeight_Values='[0,0]' WHERE Id='IncreasedLifeRing1';
            """);
        var ring = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 85
            {influence} Item
            Implicits: 0
            +55 to maximum Life
            """, "Ring 1", 6);
        Assert.Equal(expected, Assert.Single(ring.Mods!).Id);
    }

    static string Description(params string[] lines) =>
        string.Join(" || char(10) || ", lines.Select(l => "'" + l.Replace("'", "''") + "'"));

    [Theory]
    [InlineData("", "+14% to Cold Resistance", 9002u)]
    [InlineData("", "+14% to Fire Resistance", 9001u)]
    // A Life catalyst scales the implicit past its roll; its wording still tells the bases apart.
    [InlineData("Catalyst: Life\nCatalystQuality: 20", "+19% to Cold Resistance", 9002u)]
    public void Preview_TellsBasesOfOneNameApartByImplicit(string catalyst, string implicitLine, uint expectedType)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Name, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max, TagsKeys) VALUES
                (8, 'TwinFireImplicit', 109, '', 1, 3, 1, 1, 12, 16, '[5]'),
                (9, 'TwinColdImplicit', 110, '', 1, 3, 1, 2, 12, 16, '[5]');
            INSERT INTO BaseItemTypes VALUES
                (15, 'Metadata/Items/Rings/RingTwinFire', 'Twin Ring', 9001, 1, 1, 2, 2, 0, 1, '[8]', '[3]', 1),
                (16, 'Metadata/Items/Rings/RingTwinCold', 'Twin Ring', 9002, 1, 1, 2, 2, 0, 1, '[9]', '[3]', 1);
            INSERT INTO item_types VALUES (15, 'Metadata/Items/Rings/RingTwinFire', '["Base","Mods","Quality"]', 3, '["ring"]'),
                (16, 'Metadata/Items/Rings/RingTwinCold', '["Base","Mods","Quality"]', 3, '["ring"]');
            """);
        var ring = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Twin Ring
            Item Level: 86
            {catalyst}
            Implicits: 1
            {implicitLine}
            """, "Ring 1", 6);
        Assert.Equal(expectedType, ring.Type);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Mirrored")]
    public void Preview_InfersAnUnnamedCatalystFromTheRolls(string flag)
    {
        string repo = CreateSyntheticRepo();
        // PoB gives the quality but no "Catalyst:" line; 84 Life is 70 (the tier's top) with a 20% Life catalyst.
        var ring = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            CatalystQuality: 20
            Implicits: 0
            +84 to maximum Life
            {flag}
            """, "Ring 1", 6);
        Assert.Equal((byte)20, ring.Quality);
        Assert.Equal((byte?)0, ring.AlternateQualityType);
        Assert.Equal(70, Assert.Single(ring.Mods!, m => m.Id == "IncreasedLifeRing1").Values[0]);
    }

    [Fact]
    public void Preview_WordsModifiersAsTheItemShowsThem()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", $"""
            INSERT INTO Stats VALUES (7, 'raise_zombie_gem_level_+', 0, 1), (8, 'raise_spectre_gem_level_+', 0, 1),
                (9, 'local_display_nearby_enemy_chaos_damage_resistance_%', 1, 1), (10, 'base_chaos_damage_resistance_%', 0, 1),
                (11, 'debuff_on_kill_duration_ms', 0, 1), (12, 'debuff_on_kill_chaos_damage_per_minute', 0, 1);
            INSERT INTO stat_descriptions VALUES
                (20, {Description("description", "\t1 raise_zombie_gem_level_+", "\t1", "\t\t# \"{0:+d} to Level of all Raise Zombie Gems\"")}),
                (21, {Description("description", "\t1 raise_spectre_gem_level_+", "\t1", "\t\t# \"{0:+d} to Level of all Raise Spectre Gems\"")}),
                (22, {Description("description", "\t1 local_display_nearby_enemy_chaos_damage_resistance_%", "\t1", "\t\t# \"Nearby Enemies have {0:+d}% to Chaos Resistance\"")}),
                (23, {Description("description", "\t1 base_chaos_damage_resistance_%", "\t1", "\t\t# \"{0:+d}% to Chaos Resistance\"")}),
                (24, {Description("description", "\t2 debuff_on_kill_duration_ms debuff_on_kill_chaos_damage_per_minute", "\t1",
                    "\t\t# # \"You take {1} Chaos Damage per second for {0} seconds on Kill\" milliseconds_to_seconds_0dp 1 per_minute_to_per_second_0dp 2")});
            INSERT INTO Mods (_row, Id, HASH16, Name, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'MinionLevelElevated', 109, 'of Spectres', 1, 2, 1, 7, 0, 0, 8, 2, 2, '[2]', '[1000]'),
                (9, 'NearbyChaosAura', 110, 'Hexing', 1, 1, 1, 9, -12, -12, 10, -12, -12, '[2]', '[1000]'),
                (10, 'ChaosOnKill', 111, 'of Doom', 1, 2, 1, 11, 3000, 3000, 12, 27000, 27000, '[2]', '[1000]');
            """);
        var body = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Implicits: 0
            +2 to Level of all Raise Spectre Gems
            Nearby Enemies have -12% to Chaos Resistance
            You take 450 Chaos Damage per second for 3 seconds on Kill
            """, "Body Armour", 1);
        var mods = body.Mods!;
        // A stat fixed at zero has no line; a display stat's aura stat has none of its own; per-minute and
        // millisecond values are shown per second.
        Assert.Equal(new[] { 0, 2 }, Assert.Single(mods, m => m.Id == "MinionLevelElevated").Values);
        Assert.Equal(new[] { -12, -12 }, Assert.Single(mods, m => m.Id == "NearbyChaosAura").Values);
        Assert.Equal(new[] { 3000, 27000 }, Assert.Single(mods, m => m.Id == "ChaosOnKill").Values);
    }

    [Fact]
    public void Preview_RareAffixesIgnoreOtherItemKindsAndOutOfRangeHybrids()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Name, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'JewelSpellDamage', 109, 'of Jewels', 10, 2, 1, 3, 15, 25, NULL, 0, 0, '[0]', '[1000]'),
                (9, 'RingColdRes', 110, 'of Frost', 1, 2, 1, 2, 10, 20, NULL, 0, 0, '[3]', '[1000]'),
                (10, 'RingLifeAndColdRes', 111, 'Hybrid', 1, 1, 1, 0, 20, 30, 2, 10, 15, '[3]', '[1000]');
            """);

        var ring = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Implicits: 0
            +60 to maximum Life
            +12% to Cold Resistance
            20% increased Spell Damage
            """, "Ring 1", 6);

        var mods = ring.Mods!.Select(m => m.Id).ToArray();
        // A jewel affix or a talisman enchantment never rolls on a ring; the hybrid cannot hold 60 Life.
        Assert.DoesNotContain("JewelSpellDamage", mods);
        Assert.DoesNotContain("TalismanEnchantSpellDmg", mods);
        Assert.DoesNotContain("RingLifeAndColdRes", mods);
        Assert.Contains("IncreasedLifeRing1", mods);
        Assert.Contains("RingColdRes", mods);
    }

    [Theory]
    [InlineData(12, true, 85)]
    [InlineData(10, false, 85)]
    // Elevated affixes come from an upgrade, so an item below their level can still hold them.
    [InlineData(12, true, 84)]
    public void Preview_MatchesElevatedHelmetAffixesByInfluenceClassWordingAndRoll(int intelligence, bool elevated, int itemLevel)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            ALTER TABLE Mods ADD COLUMN InfluenceTypes INTEGER;
            INSERT INTO ItemClasses VALUES (5,'Helmet',0);
            INSERT INTO BaseItemTypes VALUES (6,'Metadata/Items/Armours/Helmets/TestCirclet','Test Circlet',
                8001,2,2,0,5,0,1,'[]','[1]',1);
            INSERT INTO item_types VALUES (6,'Metadata/Items/Armours/Helmets/TestCirclet',
                '["Base","Armour","Mods"]',5,'["armour","helmet"]');
            INSERT INTO Tags VALUES (7,'helmet_warlord'),(8,'helmet_hunter'),(9,'ring_hunter');
            CREATE TABLE InfluenceTags (_row INTEGER PRIMARY KEY, ItemClass INTEGER, Influence INTEGER, Tag INTEGER);
            INSERT INTO InfluenceTags VALUES (0,5,5,7),(1,5,4,8),(2,2,4,9);
            INSERT INTO Stats VALUES (7,'gain_accuracy_rating_equal_to_strength',0,0),
                (8,'critical_strike_chance_+%_per_10_strength',0,1),(9,'intelligence_+%',0,1);
            INSERT INTO stat_descriptions VALUES
                (6,'description' || char(10) || '1 gain_accuracy_rating_equal_to_strength' || char(10) ||
                    '1' || char(10) || '1 "Gain Accuracy Rating equal to your Strength"'),
                (7,'description' || char(10) || '1 critical_strike_chance_+%_per_10_strength' || char(10) ||
                    '1' || char(10) || '1|# "{0}% increased Critical Strike Chance per 10 Strength"'),
                (8,'description' || char(10) || '1 intelligence_+%' || char(10) ||
                    '1' || char(10) || '# "{0}% increased Intelligence"');
            INSERT INTO Mods (_row,Id,HASH16,Domain,GenerationType,Level,StatsKey1,Stat1Min,Stat1Max,
                StatsKey2,Stat2Min,Stat2Max,InfluenceTypes,SpawnWeight_TagsKeys,SpawnWeight_Values) VALUES
                (8,'NormalAccuracy',109,1,2,75,7,1,1,NULL,0,0,5,'[7,0]','[500,0]'),
                (9,'ElevatedAccuracy',110,1,2,85,7,1,1,8,1,1,5,'[7,0]','[0,0]'),
                (10,'NormalIntelligence',111,1,2,75,9,9,10,NULL,0,0,4,'[8,0]','[500,0]'),
                (11,'ElevatedIntelligence',112,1,2,85,9,11,12,NULL,0,0,4,'[8,0]','[0,0]'),
                (12,'ElevatedRingOnly',113,1,2,85,9,12,12,NULL,0,0,4,'[9,0]','[0,0]');
            CREATE TABLE InfluenceModUpgrades (_row INTEGER PRIMARY KEY, InfluenceMod INTEGER, UpgradedMod INTEGER, HighestTier BOOLEAN);
            INSERT INTO InfluenceModUpgrades VALUES (0,8,9,1),(1,9,9,1),(2,10,11,1),(3,12,12,1);
            """);
        string criticalStrike = elevated ? "1% increased Critical Strike Chance per 10 Strength" : "";
        var helmet = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Test Circlet
            Warlord Item
            Hunter Item
            Item Level: {itemLevel}
            Implicits: 0
            {intelligence}% increased Intelligence
            {criticalStrike}
            Gain Accuracy Rating equal to your Strength
            """, "Helmet", 4);
        var mods = helmet.Mods!;
        Assert.Equal(2, mods.Count);
        var accuracy = Assert.Single(mods, m => m.Id == (elevated ? "ElevatedAccuracy" : "NormalAccuracy"));
        Assert.Equal(elevated ? new[] { 1, 1 } : new[] { 1 }, accuracy.Values.ToArray());
        var intellect = Assert.Single(mods, m => m.Id == (elevated ? "ElevatedIntelligence" : "NormalIntelligence"));
        Assert.Equal(intelligence, Assert.Single(intellect.Values));
    }

    [Theory]
    [InlineData(true, "250", true)]
    [InlineData(false, "250", true)]
    [InlineData(true, "{range:0.98}(100-150)", true)]
    [InlineData(true, "251", false)]
    public void Preview_TinctureRecoversNativeRolls(bool duplicateBase, string exportedCrit, bool recoverable)
    {
        string repo = CreateSyntheticRepo();
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(repo, "data", "client.db"), Pooling = false,
        }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Stats VALUES (7, 'critical_strike_chance_+%_with_tinctured_weapons', 0, 1),
                    (8, 'local_tincture_mod_effect_+%', 1, 0), (9, 'local_tincture_toxicity_rate_+%', 1, 1),
                    (10, 'critical_strike_multiplier_+_with_tinctured_weapons', 0, 1);
                INSERT INTO Mods (_row, Id, HASH16, Name, Domain, GenerationType, Level,
                    StatsKey1, Stat1Min, Stat1Max, StatsKey2, Stat2Min, Stat2Max) VALUES
                    (8, 'TinctureCrit', 109, '', 34, 3, 1, 7, 100, 150, NULL, 0, 0),
                    (9, 'TinctureEffect', 110, 'Potent', 34, 1, 1, 8, 35, 35, 9, 47, 51),
                    (10, 'TinctureMultiplier', 111, 'of Ferocity', 34, 2, 1, 10, 29, 33, NULL, 0, 0);
                INSERT INTO BaseItemTypes VALUES
                    (6, 'Metadata/Items/Tinctures/Tincture2', 'Rosethorn Tincture', 4002, 1, 2, 3, 3, 0, 18, '[8]', '[6]', 34);
                INSERT INTO item_types VALUES (6, 'Metadata/Items/Tinctures/Tincture2', '["Base","Mods","Quality","Tincture"]', 4, '["tincture"]');
                CREATE TABLE Tinctures (_row INTEGER PRIMARY KEY, BaseItem INTEGER);
                INSERT INTO Tinctures VALUES (0, 6);
                UPDATE BaseItemTypes SET Name='Rosethorn Tincture' WHERE _row=4 AND $duplicate=1;
                """;
            cmd.Parameters.AddWithValue("$duplicate", duplicateBase ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
        string xml = MinimalXml("3_29").Replace("""<ItemSet id="1" />""", $$"""
            <Item id="1">
            Rarity: MAGIC
            Potent Rosethorn Tincture of Ferocity
            Item Level: 85
            Quality: 25
            Implicits: 1
            {{exportedCrit}}% increased Critical Strike Chance with Melee Weapons
            35% increased effect
            80% increased Mana Burn rate
            +55% to Melee Weapon Critical Strike Multiplier
            </Item>
            <Item id="2">
            Rarity: NORMAL
            Iron Ring
            Implicits: 0
            </Item>
            <ItemSet id="1"><Slot name="Flask 2" itemId="1" /><Slot name="Ring 1" itemId="2" /></ItemSet>
            """);
        var preview = PobBuildImporter.Preview(xml, repo);
        Assert.True(preview.Success, string.Join("\n", preview.Errors));
        var inventories = preview.PreparedBuild!.Inventories;
        Assert.Single(inventories[6]);
        if (!recoverable)
        {
            Assert.False(inventories.ContainsKey(11));
            Assert.Contains(preview.Warnings, w => w.Contains("Rosethorn Tincture") && w.Contains("251%"));
            return;
        }
        var placement = Assert.Single(inventories[11]);
        Assert.Equal((byte)1, placement.X);
        var item = placement.Item;
        Assert.Equal(4002u, item.Type);
        Assert.Equal((byte)25, item.Quality);
        var mods = item.Mods!;
        Assert.Equal(3, mods.Count);
        Assert.Equal(149, Assert.Single(mods, m => m.Section == PobModSection.Implicit).Values[0]);
        Assert.Equal(new[] { 35, 48 }, Assert.Single(mods, m => m.Id == "TinctureEffect").Values);
        Assert.Equal(33, Assert.Single(mods, m => m.Id == "TinctureMultiplier").Values[0]);
    }

    [Theory]
    [InlineData("Broadhead", "10% increased Attack Speed", "", 6007, "BroadheadCurrent", 10, false)]
    [InlineData("Broadhead", "6 to 12 Added Physical Damage with Bow Attacks", "Corrupted", 6006, "BroadheadLegacy", 6, false)]
    [InlineData("Broadhead", "10% increased Attack Speed\n+15% to Fire Resistance", "Corrupted", 6007, "BroadheadCurrent", 10, false)]
    [InlineData("Sharktooth", "Gain 4 Life per Enemy Hit with Attacks", "", 6008, "SharktoothLegacy", 4, false)]
    [InlineData("Sharktooth", "Gain {range:0.5}(6-8) Life per Enemy Hit with Attacks", "", 6009, "SharktoothCurrent", 7, false)]
    [InlineData("Broadhead", "+15% to Fire Resistance", "Corrupted", 6007, "QuiverCorruption", 15, true)]
    [InlineData("Penetrating", "Arrows Pierce an additional Target", "", 6011, "PenetratingCurrent", 1, true)]
    [InlineData("Serrated", "+15% to Fire Resistance", "Corrupted", 0, "", 0, false)]
    public void Preview_QuiverBasesWithLegacyVariants(string baseName, string implicitText, string state, uint typeHash,
        string modId, int roll, bool fallsBackToCurrent)
    {
        string repo = CreateSyntheticRepo();
        AddLegacyQuiverBases(repo);
        int implicitCount = implicitText.Split('\n').Length;
        string xml = $$"""
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="None" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shell
            {{baseName}} Arrow Quiver
            Item Level: 85
            Implicits: {{implicitCount}}
            {{implicitText}}
            {{state}}
                </Item>
                <ItemSet id="1"><Slot name="Weapon 2" itemId="1" /></ItemSet>
              </Items>
              <Skills activeSkillSet="1"><SkillSet id="1" /></Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);
        Assert.True(preview.Success, string.Join("\n", preview.Errors.Concat(preview.Warnings)));
        var inventories = preview.PreparedBuild!.Inventories;
        if (typeHash == 0)
        {
            Assert.False(inventories.ContainsKey(3));
            string warning = Assert.Single(preview.Warnings, w =>
                w.Contains($"Dread Shell ({baseName} Arrow Quiver): the native base is ambiguous", StringComparison.Ordinal));
            var strictPreview = PobBuildImporter.Preview(xml, repo, strict: true);
            Assert.False(strictPreview.Success);
            Assert.Null(strictPreview.PreparedBuild);
            Assert.Contains(warning, strictPreview.Errors);
            return;
        }

        var item = Assert.Single(inventories[3]).Item;
        Assert.Equal(typeHash, item.Type);
        Assert.Equal(state == "Corrupted", item.Corrupted);
        var mods = item.Mods!;
        Assert.Equal(implicitCount, mods.Count);
        var mod = Assert.Single(mods, m => m.Id == modId);
        Assert.Equal(PobModSection.Implicit, mod.Section);
        Assert.Equal(modId, mod.Id);
        Assert.Equal(roll, mod.Values[0]);
        if (implicitCount > 1)
            Assert.Contains(mods, m => m.Id == "QuiverCorruption" && m.Section == PobModSection.Implicit && m.Values[0] == 15);
        if (fallsBackToCurrent)
            Assert.Contains(preview.Warnings, w => w.Contains("Selected the current base (", StringComparison.Ordinal));
        else
            Assert.DoesNotContain(preview.Warnings, w => w.Contains("Selected the current base", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Explicit", 50, false, -76, -37)]
    [InlineData("Explicit", 100, false, 100, 50)]
    [InlineData("Explicit", 100, false, 101, 50)]
    [InlineData("Explicit", 100, true, 110, 50)]
    [InlineData("Prefix", 25, true, 72, 25)]
    [InlineData("Suffix", 50, true, 60, 37)]
    public void Preview_HeistJewelleryRestoresNativeRolls(string category, int magnitude, bool catalyst,
        int displayedLife, int displayedResistance)
    {
        string repo = CreateSyntheticRepo();
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(repo, "data", "client.db"),
            Pooling = false,
        }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Stats VALUES (7, $stat, 1, 0), (8, 'local_heist_implicit_locked', 1, 0),
                    (9, 'local_display_grants_skill_lunaris_aspect_level', 1, 0);
                INSERT INTO Mods VALUES
                    (8, 'HeistRingImplicit', 109, '', 1, 3, 1, 7, $magnitude, $magnitude, 8, 1, 1, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 1, '[]', '[]'),
                    (9, 'IncreasedLifeRing2', 110, 'Robust', 1, 1, 1, 0, 71, 125, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[3]', '[1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[5]', '[]'),
                    (10, 'CraftedFireResRing', 111, '', 9, 2, 1, 1, 20, 30, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[3]', '[1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                    (11, 'NaturalFireResRing', 112, 'Flame', 1, 2, 1, 1, 20, 55, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[3]', '[1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                    (12, 'GrantsLunarisAspectCrafted', 113, '', 42, 2, 1, 9, 20, 20, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[0]', 0, '[]', '[]');
                UPDATE BaseItemTypes SET Name = 'Heist Ring', Implicit_ModsKeys = '[8]' WHERE _row = 3;
                INSERT INTO stat_descriptions VALUES
                    (6, 'description' || char(10) || ' 1 ' || $stat || char(10) || ' 1' || char(10) || '  # "{0}% increased ' || $category || ' Modifier magnitudes"'),
                    (7, 'description' || char(10) || ' 1 local_heist_implicit_locked' || char(10) || ' 1' || char(10) || '  # "Implicit Modifiers Cannot Be Changed"'),
                    (8, 'description' || char(10) || ' 1 local_display_grants_skill_lunaris_aspect_level' || char(10) || ' 1' || char(10) || '  # "Grants Level {0} Aspect of Lunaris Skill"');
                """;
            string effect = category == "Explicit" ? "explicit" : category.ToLowerInvariant();
            cmd.Parameters.AddWithValue("$stat", $"local_{effect}_mod_effect_+%");
            cmd.Parameters.AddWithValue("$category", category);
            cmd.Parameters.AddWithValue("$magnitude", magnitude);
            cmd.ExecuteNonQuery();
        }

        string catalystLines = catalyst ? "Catalyst: Life\nCatalystQuality: 20" : "";
        // With a catalyst, the skill line is worded as newer Path of Building data words it, without the client's "Skill".
        string xml = $$"""
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="None" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Catalysed Band
            Heist Ring
            Item Level: 86
            {{catalystLines}}
            Implicits: 2
            Implicit Modifiers Cannot Be Changed
            {{magnitude}}% increased {{category}} Modifier magnitudes
            {fractured}{{displayedLife:+0;-0}} to maximum Life
            {crafted}{{displayedResistance:+0;-0}}% to Fire Resistance
            Grants Level 20 Aspect of Lunaris{{(catalyst ? "" : " Skill")}}
            Fractured Item
                </Item>
                <ItemSet id="1">
                  <Slot name="Ring 1" itemId="1" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1"><SkillSet id="1" /></Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo, strict: true);
        Assert.True(preview.Success, string.Join("; ", preview.Errors.Concat(preview.Warnings)));
        var ring = Assert.Single(preview.PreparedBuild!.Inventories[6]).Item;
        Assert.Equal((byte)1, ring.Fractured);
        Assert.Equal((byte)(catalyst ? 20 : 0), ring.Quality);
        Assert.Equal(catalyst ? (byte?)0 : null, ring.AlternateQualityType);
        var mods = ring.Mods!;
        Assert.Equal(4, mods.Count);
        Assert.Equal(displayedLife < 0, ring.Mirrored);
        Assert.Equal(("IncreasedLifeRing1", displayedLife < 0 ? -51 : 50), (mods[0].Id, mods[0].Values[0]));
        var implicitMod = Assert.Single(mods, m => m.Section == PobModSection.Implicit);
        Assert.Equal("HeistRingImplicit", implicitMod.Id);
        Assert.Equal(new[] { magnitude, 1 }, implicitMod.Values);
        Assert.Contains(mods, m => m.Id == "CraftedFireResRing" && m.Values[0] == (displayedResistance < 0 ? -25 : 25));
        Assert.Contains(mods, m => m.Id == "GrantsLunarisAspectCrafted" && m.Values[0] == 20);
        if (displayedLife == 101)
            Assert.Contains(preview.Warnings, w => w.Contains("Heist Ring: no native roll of IncreasedLifeRing1 displays exactly as 101", StringComparison.Ordinal));
        else
            Assert.DoesNotContain(preview.Warnings, w => w.Contains("Heist Ring:", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_LegacyCatalogEntriesFallback_DisambiguatesUnique()
    {
        string repo = CreateSyntheticRepo(useLegacyCatalogEntries: true);
        string xml = """
            <PathOfBuilding>
              <Build className="Witch" level="80" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: UNIQUE
            Foulborn Eyes of the Greatwolf
            Greatwolf Talisman
            Item Level: 86
            Implicits: 1
            {crafted}20% increased Spell Damage
            100% increased Implicit Modifier magnitudes
                </Item>
                <ItemSet id="1">
                  <Slot name="Amulet" itemId="1" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1"><SkillSet id="1" /></Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);
        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var amulet = Assert.Single(preview.PreparedBuild!.Inventories[5]).Item;
        Assert.Equal(5002u, amulet.Type); // Resolved via Foulborn fallback in catalog_entries!
    }

    [Fact]
    public void DecodeClusterNodeId_V1AndV2AndMasteryDecoration()
    {
        // v1: index=3, size=2 (Large), large=4, medium=1
        uint v1 = 0x10000u | (1u << 9) | (4u << 6) | (2u << 4) | 3u;
        var (idx1, sz1, lg1, md1) = PobBuildImporter.DecodeClusterNodeId(v1);
        Assert.Equal((3, 2, 4, 1), (idx1, sz1, lg1, md1));

        // v2 (bit 11 set): index=5, size=1 (Medium), large=2, medium=0
        uint v2 = 0x10000u | 0x800u | (0u << 9) | (2u << 6) | (1u << 4) | 5u;
        var (idx2, sz2, lg2, md2) = PobBuildImporter.DecodeClusterNodeId(v2);
        Assert.Equal((5, 1, 2, 0), (idx2, sz2, lg2, md2));

        // Mastery decoration index 12
        uint mastery = 0x10000u | (2u << 4) | 12u;
        Assert.Equal(12, PobBuildImporter.DecodeClusterNodeId(mastery).Index);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Cluster Jewel Skill: affliction_chaos_damage")]
    public void Preview_ClusterImportPreservesCountAndTheme(string themeMetadata)
    {
        string repo = CreateSyntheticRepo();
        using (var db = new SqliteConnection($"Data Source={Path.Combine(repo, "data", "client.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ItemClasses VALUES (5, 'Jewel', 0);
                INSERT INTO BaseItemTypes VALUES
                    (6, 'Metadata/Items/Jewels/JewelPassiveTreeExpansionLarge', 'Large Cluster Jewel', 8001,
                     1, 1, 0, 5, 0, 1, '[]', '[]', 21);
                INSERT INTO item_types VALUES
                    (6, 'Metadata/Items/Jewels/JewelPassiveTreeExpansionLarge', '["Base","Mods"]', 2, '[]');
                INSERT INTO Stats VALUES
                    (7, 'local_jewel_expansion_passive_node_count', 1, 0),
                    (8, 'chaos_damage_+%', 0, 1);
                INSERT INTO Mods (_row, Id, HASH16, Name, Domain, GenerationType, Level,
                                  StatsKey1, Stat1Min, Stat1Max, SpawnWeight_TagsKeys, SpawnWeight_Values)
                VALUES (8, 'JewelExpansionPassiveNodesUnique__1', 109, '', 21, 10, 1,
                        7, 8, 12, '[0]', '[1000]');
                INSERT INTO PassiveSkills VALUES
                    (4, 'large_socket', 'Large Socket', 103, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 0, 0, 0, 0, 1, 0, NULL),
                    (5, 'affliction_other', 'Other Damage', 0, '[3]', 10, 0, NULL, 0, '[]', NULL, 0, 0, 1, 0, 0, 0, 0, NULL),
                    (6, 'affliction_chaos_damage', 'Chaos Damage', 0, '[8]', 12, 0, NULL, 0, '[]', NULL, 0, 0, 1, 0, 0, 0, 0, NULL);
                INSERT INTO PassiveJewelSlots VALUES (0, 4, 2, 0, '[0,0,0]', NULL, 0);
                INSERT INTO PassiveTreeExpansionJewels VALUES (0, 2, '[4,8]', 12);
                ALTER TABLE PassiveTreeExpansionSkills ADD COLUMN PassiveTreeExpansionJewelSizesKey INTEGER;
                INSERT INTO PassiveTreeExpansionSkills VALUES (0, 5, 2), (1, 6, 2);
                INSERT INTO stat_descriptions VALUES
                    (6, 'description' || char(10) || '1 local_jewel_expansion_passive_node_count' || char(10)
                        || '1' || char(10) || '# "Adds {0} Passive Skills"'),
                    (7, 'description' || char(10) || '1 chaos_damage_+%' || char(10)
                        || '1' || char(10) || '# "{0}% increased Chaos Damage"');
                """;
            cmd.ExecuteNonQuery();
        }

        string xml = $$"""
            <PathOfBuilding>
              <Build className="Witch" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="103,65568">
                  <Sockets><Socket nodeId="103" itemId="1" /></Sockets>
                </Spec>
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shell
            Large Cluster Jewel
            Item Level: 84
            {{themeMetadata}}
            Implicits: 0
            {crafted}Adds 8 Passive Skills
            {crafted}Added Small Passive Skills grant: 12% increased Chaos Damage
                </Item>
                <ItemSet id="1" />
              </Items>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(EncodePobCode(xml), repo);
        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var prepared = Assert.IsType<PobPreparedBuild>(preview.PreparedBuild);
        var jewel = Assert.Single(prepared.Inventories[23]).Item;
        var enchant = Assert.Single(jewel.Mods!);
        Assert.Equal("JewelExpansionPassiveNodes", enchant.Id);
        Assert.Equal(new[] { 2, 8 }, enchant.Values);
        Assert.Equal(new ushort[] { 0 }, prepared.ClusterPassives);
    }

    // -----------------------------------------------------------------------
    // 5. Relational SQLite Save Applier round-trip + preservation + backup
    // -----------------------------------------------------------------------

    [Fact]
    public void Apply_RelationalSplitDb_PreservesMainInventoryAndMetadataAndWritesBackup()
    {
        string repo = CreateSyntheticRepo();
        var (accountId, charId, deadCharId) = SeedRelationalSplitDb(repo);

        // 1. ListAccountsAndCharacters works offline without Python.
        var accounts = PobSaveApplier.ListAccountsAndCharacters(repo);
        var acc = Assert.Single(accounts);
        Assert.Equal("TestAccount", acc.Name);
        Assert.Equal(2, acc.Characters.Count);
        var alive = acc.Characters.Single(c => c.Name == "HeroOne");
        var dead = acc.Characters.Single(c => c.Name == "DeadHero");
        Assert.False(alive.IsHardcoreDead);
        Assert.True(dead.IsHardcoreDead);

        // 2. Preview a build to apply.
        string xml = """
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="Elementalist" level="90" bandit="Alira" pantheonMajorGod="TheBrineKing" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="1" nodes="100,101,102,200" masteryEffects="{102,5001}" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Sockets: B-B
            Implicits: 0
            +80 to maximum Life
                </Item>
                <ItemSet id="1">
                  <Slot name="Body Armour" itemId="1" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1">
                <SkillSet id="1">
                  <Skill slot="Body Armour" enabled="true">
                    <Gem nameSpec="Fireball" level="20" quality="20" enabled="true" />
                  </Skill>
                </SkillSet>
              </Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);
        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var prepared = preview.PreparedBuild!;

        // 3. Refuses permanently dead Hardcore character.
        Assert.Throws<InvalidDataException>(() => PobSaveApplier.Apply(repo, "TestAccount", "DeadHero", prepared));

        // 4. Create pure-C# SQLite backup before applying.
        string backupDir = Path.Combine(_tempRoot, "sqlite-backup");
        var backup = PobSaveApplier.CreateSqliteBackup(repo, backupDir);
        Assert.Equal(2, backup.FilesBackedUp.Count);
        Assert.True(File.Exists(Path.Combine(backupDir, "characters.db")));
        Assert.True(File.Exists(Path.Combine(backupDir, "auth.db")));

        // 5. Apply build transactionally. This save has no support_gem_index column, so the imbue on Fireball is counted
        // as left out.
        var imbued = prepared with
        {
            Inventories = prepared.Inventories.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<PobSavedPlacement>)[.. kv.Value.Select(p =>
                p with { Item = p.Item with { Sockets = p.Item.Sockets?.Select(s => s with { Gem = s.Gem is null ? null : s.Gem with { SupportGemIndex = 7 } }).ToList() } })]),
        };
        var apply = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", imbued);
        Assert.True(apply.Ok);
        Assert.True(apply.IsRelational);
        Assert.Equal(1, apply.ImbuesLeftOut);
        Assert.StartsWith($"character-build-backup/{Guid.Parse(charId):N}/", apply.BackupKey);

        // 6. Verify DB state directly.
        string charsDbPath = Path.Combine(repo, "data", "characters.db");
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = charsDbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        conn.Open();

        // Class and level updated on account_characters.
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT class, level FROM account_characters WHERE id = $id";
            c.Parameters.AddWithValue("$id", charId);
            using var r = c.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal((long)PobCharacterClass.Witch, r.GetInt64(0));
            Assert.Equal(90L, r.GetInt64(1));
        }

        // Pre-import backup written into meta.
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT value FROM meta WHERE key = $k";
            c.Parameters.AddWithValue("$k", apply.BackupKey!);
            string? backupJson = c.ExecuteScalar() as string;
            Assert.False(string.IsNullOrWhiteSpace(backupJson));
            Assert.Contains("HeroOne", backupJson);
        }

        // Preserved waypoints, gold, atlas, custom module data; cleared vitals, auras, golems, tutorial.
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT waypoints, gold, active_auras, life, mana, vitals_character, pantheon_major, passives FROM character_saves WHERE name = 'HeroOne'";
            using var r = c.ExecuteReader();
            Assert.True(r.Read());
            Assert.Contains("1_1_town", r.GetString(0));
            Assert.Equal(12345L, r.GetInt64(1));
            Assert.True(r.IsDBNull(2)); // active_auras cleared
            Assert.True(r.IsDBNull(3)); // life cleared
            Assert.True(r.IsDBNull(4)); // mana cleared
            Assert.True(r.IsDBNull(5)); // vitals_character cleared
            Assert.Equal("TheBrineKing", r.GetString(6));
            Assert.Contains("101", r.GetString(7));
        }

        // MainInventory (row 0) item untouched with original placement=42; new Body Armour (row 1) has placement=43 + socketed Fireball gem + item_mods!
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT inventory, role, placement, type FROM items ORDER BY inventory, role";
            using var r = c.ExecuteReader();
            var rows = new List<(long Inv, string Role, long? Placement, long Type)>();
            while (r.Read())
                rows.Add((r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetInt64(3)));

            Assert.Contains(rows, x => x.Inv == 0 && x.Role == "placed" && x.Placement == 42 && x.Type == 9999);
            Assert.Contains(rows, x => x.Inv == 1 && x.Role == "placed" && x.Placement == 43 && x.Type == 1001);
            Assert.Contains(rows, x => x.Inv == 1 && x.Role == "socketed" && x.Type == 7001); // Fireball
            Assert.DoesNotContain(rows, x => x.Type == 8888); // Old body armour replaced!
        }

        // Custom module_data preserved, Game.Golems removed, Game.ImportedBanditChoice = Alira.
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT key, value FROM character_module_data";
            using var r = c.ExecuteReader();
            var modData = new Dictionary<string, string>();
            while (r.Read()) modData[r.GetString(0)] = r.GetString(1);
            Assert.Equal("keep-me", modData["CustomMod.Flag"]);
            Assert.False(modData.ContainsKey("Game.Golems"));
            Assert.Equal("Alira", modData["Game.ImportedBanditChoice"]);
        }

        // Ascendancy written with family = "Normal".
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT family, ascendancy, nodes FROM character_ascendancies";
            using var r = c.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal("Normal", r.GetString(0));
            Assert.Equal("Elementalist", r.GetString(1));
            Assert.Contains("200", r.GetString(2));
        }

        // PRAGMA integrity_check passes.
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", c.ExecuteScalar() as string);
        }
    }

    // -----------------------------------------------------------------------
    // 6. Legacy JSON saves.db round-trip test
    // -----------------------------------------------------------------------

    [Fact]
    public void Apply_LegacyJsonSavesDb_PreservesMainInventoryAndWritesBackup()
    {
        string repo = CreateSyntheticRepo();
        string charId = SeedLegacyJsonDb(repo);

        var accounts = PobSaveApplier.ListAccountsAndCharacters(repo);
        var acc = Assert.Single(accounts);
        Assert.Equal("LegacyAcc", acc.Name);
        Assert.Single(acc.Characters);

        var preview = PobBuildImporter.Preview(MinimalXml("3_29"), repo);
        Assert.True(preview.Success, string.Join("; ", preview.Errors));

        var apply = PobSaveApplier.Apply(repo, "LegacyAcc", "LegacyChar", preview.PreparedBuild!);
        Assert.True(apply.Ok);
        Assert.False(apply.IsRelational);
        Assert.StartsWith($"character-build-backup/{Guid.Parse(charId):N}/", apply.BackupKey);

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(repo, "data", "saves.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        conn.Open();

        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT save FROM characters WHERE name = 'LegacyChar'";
            string json = (string)c.ExecuteScalar()!;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("Inventories").TryGetProperty("0", out var bag));
            Assert.Equal(1, bag.GetArrayLength());
            Assert.Equal(5555u, bag[0].GetProperty("Item").GetProperty("Type").GetUInt32());
            Assert.Equal(777u, root.GetProperty("Gold").GetUInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("ActiveAuras").ValueKind);
            Assert.Equal("keep-legacy", root.GetProperty("ModuleData").GetProperty("Custom.Key").GetString());
            Assert.False(root.GetProperty("ModuleData").TryGetProperty("Game.Golems", out _));
        }

        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT value FROM meta WHERE key = $k";
            c.Parameters.AddWithValue("$k", apply.BackupKey!);
            Assert.NotNull(c.ExecuteScalar());
        }
    }

    [Fact]
    public void Preview_FindsRenamedGemsByIdAndFitsOverfullGroupsIntoTheSockets()
    {
        string repo = CreateSyntheticRepo();
        string xml = """
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="Elementalist" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="1" nodes="100" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Sockets: B-B
            Implicits: 0
            +80 to maximum Life
                </Item>
                <ItemSet id="1">
                  <Slot name="Body Armour" itemId="1" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1">
                <SkillSet id="1">
                  <Skill slot="Body Armour" enabled="true">
                    <Gem nameSpec="Unknown Gem" gemId="Metadata/Items/Gems/SkillGemUnknown" level="20" quality="0" enabled="true" />
                    <Gem nameSpec="Old Fireball Name" gemId="Metadata/Items/Gems/SkillGemFireball" level="20" quality="0" enabled="true" />
                    <Gem nameSpec="Fireball" level="20" quality="0" enabled="true" />
                    <Gem nameSpec="Fireball" level="20" quality="0" enabled="true" />
                  </Skill>
                </SkillSet>
              </Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        // The unknown gem takes no socket; the renamed one is found by its id; the third Fireball does not fit.
        Assert.Contains(preview.Warnings, w => w.StartsWith("Skipped gem 'Unknown Gem'", StringComparison.Ordinal));
        Assert.Contains(preview.Warnings, w => w.Contains("has 2 free socket(s) for 3 gems; left out Fireball", StringComparison.Ordinal));
        Assert.DoesNotContain(preview.Warnings, w => w.StartsWith("Skipped skill group", StringComparison.Ordinal));
        var body = Assert.Single(preview.PreparedBuild!.Inventories[1]).Item;
        Assert.Equal(2, body.Sockets!.Count(s => s.Gem is not null));
    }

    [Theory]
    [InlineData("nil")]
    [InlineData("1")]
    public void Preview_TakesTheBloodlineFromItsPassivesWhenTheBuildNamesNone(string declared)
    {
        string repo = CreateSyntheticRepo();
        // PoB exports a character imported from the game with secondaryAscendClassId="nil" but its bloodline passives, and
        // can list another bloodline's starting passive (777, Lycia's) too: that one grants nothing and is left out.
        AddImportData(repo, "client.db", """
            INSERT INTO Descendancy VALUES (1, 'Aul', 'Aul Bloodline'), (2, 'Lycia', 'Lycia Bloodline');
            INSERT INTO PassiveSkills VALUES
                (10, 'AulStart', 'Aul Bloodline', 542, '[]', 0, 0, NULL, 1, '[]', NULL, 0, 0, 0, 0, 0, 0, 0, 1),
                (11, 'Aul1', 'Precursor''s Release', 9437, '[]', 0, 0, NULL, 0, '[]', NULL, 1, 0, 0, 0, 0, 0, 0, 1),
                (12, 'LyciaStart', 'Lycia Bloodline', 777, '[]', 0, 0, NULL, 1, '[]', NULL, 0, 0, 0, 0, 0, 0, 0, 2);
            """);
        string xml = $"""
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="Elementalist" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="1" secondaryAscendClassId="{declared}" nodes="100,101,542,9437,777" />
              </Tree>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.Equal((byte)1, preview.PreparedBuild!.Descendancy);
        Assert.Equal([(ushort)9437], preview.PreparedBuild.DescendancyNodes!);
        Assert.Equal(declared == "nil", preview.Warnings.Any(w => w.Contains("took Aul Bloodline from its passives", StringComparison.Ordinal)));
    }

    [Fact]
    public void Preview_ImbuesTheSupportTheImbuedSupportAttributeNamesIntoTheSkillGem()
    {
        string repo = CreateSyntheticRepo();
        // Any SkillGems row serves the lookup: IndexableSupportGems names it by row and gives its 1-based Index.
        AddImportData(repo, "client.db", """
            CREATE TABLE IndexableSupportGems (_row INTEGER PRIMARY KEY, "Index" INTEGER, SupportGem INTEGER, Name TEXT);
            INSERT INTO IndexableSupportGems VALUES (0, 7, 0, 'Fireball');
            """);
        string xml = """
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="Elementalist" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="1" nodes="100" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Sockets: B-B
            Implicits: 0
            +80 to maximum Life
                </Item>
                <ItemSet id="1">
                  <Slot name="Body Armour" itemId="1" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1">
                <SkillSet id="1">
                  <Skill slot="Body Armour" enabled="true" imbuedSupport="Fireball">
                    <Gem nameSpec="Fireball" level="20" quality="0" enabled="true" />
                  </Skill>
                </SkillSet>
              </Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("imbued support", StringComparison.OrdinalIgnoreCase));
        var body = Assert.Single(preview.PreparedBuild!.Inventories[1]).Item;
        var gem = Assert.Single(body.Sockets!, s => s.Gem is not null).Gem!;
        Assert.Equal((ushort)7, gem.SupportGemIndex);
    }

    [Fact]
    public void Preview_OverfullSocketsLeaveOutDisabledGemsFirst()
    {
        string xml = """
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="Elementalist" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="1" nodes="100" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Sockets: B
            Implicits: 0
            +80 to maximum Life
                </Item>
                <ItemSet id="1">
                  <Slot name="Body Armour" itemId="1" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1">
                <SkillSet id="1">
                  <Skill slot="Body Armour" enabled="true">
                    <Gem nameSpec="Fireball" level="20" quality="5" enabled="false" />
                    <Gem nameSpec="Fireball" level="20" quality="15" enabled="true" />
                  </Skill>
                </SkillSet>
              </Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, CreateSyntheticRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var body = Assert.Single(preview.PreparedBuild!.Inventories[1]).Item;
        Assert.Equal(15, Assert.Single(body.Sockets!, s => s.Gem is not null).Gem!.Quality);
    }

    [Fact]
    public void Preview_MirageTreeImbuesOnlyIndexableLevelOneSupports()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO BaseItemTypes VALUES
                (6, 'Metadata/Items/Gems/SupportGemAddedFire', 'Added Fire Damage Support', 7002, 1, 1, 4, 4, 0, 1, '[]', '[]', 1),
                (7, 'Metadata/Items/Gems/SupportGemEnlighten', 'Enlighten Support', 7003, 1, 1, 4, 4, 0, 1, '[]', '[]', 1);
            INSERT INTO item_types VALUES
                (6, 'Metadata/Items/Gems/SupportGemAddedFire', '["Base","Quality","SkillGem"]', 3, '[]'),
                (7, 'Metadata/Items/Gems/SupportGemEnlighten', '["Base","Quality","SkillGem"]', 3, '[]');
            INSERT INTO GrantedEffects VALUES
                (1, 'SupportAddedFire', 1, NULL),
                (2, 'SupportEnlighten', 1, NULL);
            INSERT INTO GemEffects VALUES
                (1, 'SupportAddedFire', 'Added Fire Damage Support', 1, NULL),
                (2, 'SupportEnlighten', 'Enlighten Support', 2, NULL);
            INSERT INTO SkillGems VALUES
                (1, 6, 1, '[1]', 0, 0, NULL, 1),
                (2, 7, 1, '[2]', 0, 0, NULL, 3);
            CREATE TABLE IndexableSupportGems (_row INTEGER PRIMARY KEY, "Index" INTEGER, SupportGem INTEGER, Name TEXT);
            INSERT INTO IndexableSupportGems VALUES (0, 11, 1, 'Added Fire Damage');
            """);
        string xml = """
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="Elementalist" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_28" classId="3" ascendClassId="1" nodes="100" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Sockets: B-B
            Implicits: 0
            +80 to maximum Life
                </Item>
                <ItemSet id="1">
                  <Slot name="Body Armour" itemId="1" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1">
                <SkillSet id="1">
                  <Skill slot="Body Armour" enabled="true">
                    <Gem nameSpec="Fireball" gemId="Metadata/Items/Gems/SkillGemFireball" level="20" quality="0" enabled="true" />
                    <Gem nameSpec="Enlighten" gemId="Metadata/Items/Gems/SupportGemEnlighten" skillId="SupportEnlighten" level="1" quality="0" enabled="true" />
                    <Gem nameSpec="Added Fire Damage" gemId="Metadata/Items/Gems/SupportGemAddedFire" skillId="SupportAddedFire" level="1" quality="0" enabled="true" />
                  </Skill>
                </SkillSet>
              </Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("imbued support", StringComparison.OrdinalIgnoreCase));
        var body = Assert.Single(preview.PreparedBuild!.Inventories[1]).Item;
        var socketed = body.Sockets!.Where(s => s.Gem is not null).Select(s => s.Gem!).ToList();
        Assert.Equal(2, socketed.Count);
        Assert.Equal((ushort)11, Assert.Single(socketed, g => g.Type == 7001u).SupportGemIndex);
        Assert.Contains(socketed, g => g.Type == 7003u);
    }

    // -----------------------------------------------------------------------
    // 7. Optional real LocalExile 3.29 data integration test
    // -----------------------------------------------------------------------

    [Fact]
    public void Preview_RealLocalExile329Data_EndToEndIntegration()
    {
        const string localExileRoot = @"C:\Users\Frost\Desktop\Projects\LocalExile";
        if (!PobBuildImporter.IsDataAvailable(localExileRoot, out _))
            return; // Skipped cleanly in environments without extracted client.db.

        string xml = """
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="Elementalist" level="95" bandit="Alira" pantheonMajorGod="TheBrineKing" pantheonMinorGod="None" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="1" secondaryAscendClassId="0" nodes="30439,42533" masteryEffects="{42533,57597}">
                  <Sockets />
                  <Overrides />
                </Spec>
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shroud
            Vaal Regalia
            Item Level: 86
            Quality: 20
            Sockets: B-B-B-B
            Implicits: 0
            +85 to maximum Life
            +42% to Fire Resistance
            +38% to Cold Resistance
                </Item>
                <Item id="2">
            Rarity: UNIQUE
            Tabula Rasa
            Simple Robe
            Item Level: 50
            Sockets: W-W-W-W-W-W
            Implicits: 0
                </Item>
                <ItemSet id="1">
                  <Slot name="Body Armour" itemId="1" />
                </ItemSet>
              </Items>
              <Skills activeSkillSet="1">
                <SkillSet id="1">
                  <Skill slot="Body Armour" enabled="true">
                    <Gem nameSpec="Fireball" level="20" quality="20" enabled="true" />
                    <Gem nameSpec="Spell Echo" level="20" quality="20" enabled="true" />
                  </Skill>
                </SkillSet>
              </Skills>
            </PathOfBuilding>
            """;

        // Test through compressed PoB share code round-trip!
        string shareCode = EncodePobCode(xml);
        var preview = PobBuildImporter.Preview(shareCode, localExileRoot, strict: false);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.NotNull(preview.PreparedBuild);
        Assert.Equal("Witch", preview.Class);
        Assert.Equal("Elementalist", preview.Ascendancy);
        Assert.Equal(95, preview.Level);
        Assert.Equal("Alira", preview.Bandit);
        Assert.Equal("TheBrineKing", preview.PantheonMajor);
        Assert.Equal(2, preview.PassiveCount);
        Assert.Equal(1, preview.MasteryCount);
        Assert.Equal(1, preview.EquippedItemCount);
        Assert.Equal(2, preview.SocketedGemCount);

        var body = Assert.Single(preview.PreparedBuild!.Inventories[1]).Item;
        Assert.True(body.Mods!.Count >= 3);
        Assert.Equal(2, body.Sockets!.Count(s => s.Gem is not null));
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    static string MinimalXml(string treeVersion) => $"""
        <PathOfBuilding>
          <Build className="Witch" ascendClassName="None" level="90" />
          <Tree activeSpec="1">
            <Spec treeVersion="{treeVersion}" classId="3" ascendClassId="0" nodes="100,101" />
          </Tree>
          <Items activeItemSet="1"><ItemSet id="1" /></Items>
          <Skills activeSkillSet="1"><SkillSet id="1" /></Skills>
        </PathOfBuilding>
        """;

    static byte[] CompressZlib(string text)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            zlib.Write(utf8, 0, utf8.Length);
        }
        return ms.ToArray();
    }

    static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    static string EncodePobCode(string xml) => ToBase64Url(CompressZlib(xml));

    [Fact]
    public void SaveApplier_CreateAndApply_CreatesNewCharacterOnRelationalAndLegacyDb()
    {
        // 1. Relational split DB
        string relRepo = CreateSyntheticRepo();
        SeedRelationalSplitDb(relRepo);
        var preview = PobBuildImporter.Preview(MinimalXml(treeVersion: "3_29"), relRepo);
        Assert.True(preview.Success, string.Join("; ", preview.Errors));

        var created = PobSaveApplier.CreateAndApply(relRepo, "TestAccount", "FreshPobWitch", "Standard", preview.PreparedBuild!);
        Assert.True(created.Ok);
        Assert.True(created.IsRelational);

        var accounts = PobSaveApplier.ListAccountsAndCharacters(relRepo);
        var newChar = accounts.Single().Characters.Single(c => c.Name == "FreshPobWitch");
        Assert.Equal("Witch", newChar.Class);
        Assert.Equal(90, newChar.Level);
        Assert.Equal("Standard", newChar.League);
        Assert.True(newChar.HasSave);

        // Duplicate name must fail cleanly.
        Assert.Throws<InvalidDataException>(() =>
            PobSaveApplier.CreateAndApply(relRepo, "TestAccount", "freshpobwitch", "Standard", preview.PreparedBuild!));

        // Invalid name must fail cleanly.
        Assert.Throws<ArgumentException>(() =>
            PobSaveApplier.CreateAndApply(relRepo, "TestAccount", "ab", "Standard", preview.PreparedBuild!));

        // 2. Legacy JSON DB
        string legacyRepo = CreateSyntheticRepo();
        SeedLegacyJsonDb(legacyRepo);
        var createdLegacy = PobSaveApplier.CreateAndApply(legacyRepo, "LegacyAcc", "LegacyPobWitch", "SSF Standard", preview.PreparedBuild!);
        Assert.True(createdLegacy.Ok);
        Assert.False(createdLegacy.IsRelational);
        var legacyAccounts = PobSaveApplier.ListAccountsAndCharacters(legacyRepo);
        var legacyChar = legacyAccounts.Single().Characters.Single(c => c.Name == "LegacyPobWitch");
        Assert.Equal("Witch", legacyChar.Class);
        Assert.Equal(90, legacyChar.Level);
        Assert.Equal("SSF Standard", legacyChar.League);
    }

    string CreateSyntheticRepo(bool useLegacyCatalogEntries = false)
    {
        string repo = Path.Combine(_tempRoot, "repo-" + Guid.NewGuid().ToString("N")[..8]);
        string dataDir = Path.Combine(repo, "data");
        Directory.CreateDirectory(dataDir);

        BuildSyntheticClientDb(Path.Combine(dataDir, "client.db"));
        BuildSyntheticWorldDb(Path.Combine(dataDir, "world.db"), useLegacyCatalogEntries);
        return repo;
    }

    static void AddLegacyQuiverBases(string repo)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(repo, "data", "client.db"),
            Pooling = false,
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Tags VALUES (7, 'trade_market_legacy_item'), (8, 'not_for_sale');
            INSERT INTO ItemClasses VALUES (5, 'Quiver', 0);
            INSERT INTO Stats VALUES
                (7, 'attack_speed_+%', 0, 1),
                (8, 'base_life_gain_per_target', 0, 1),
                (9, 'attack_minimum_added_physical_damage_with_bow', 0, 1),
                (10, 'attack_maximum_added_physical_damage_with_bow', 0, 1),
                (11, 'arrow_base_number_of_targets_to_pierce', 0, 1);
            INSERT INTO Mods VALUES
                (8, 'BroadheadLegacy', 109, '', 1, 3, 1, 9, 6, 6, 10, 12, 12, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (9, 'BroadheadCurrent', 110, '', 1, 3, 1, 7, 8, 10, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (10, 'SharktoothLegacy', 111, '', 1, 3, 1, 8, 3, 4, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (11, 'SharktoothCurrent', 112, '', 1, 3, 1, 8, 6, 8, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (12, 'QuiverCorruption', 113, '', 1, 5, 1, 1, 10, 20, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (13, 'PenetratingLegacy', 114, '', 1, 3, 1, 11, 1, 1, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (14, 'PenetratingCurrent', 115, '', 1, 3, 1, 11, 1, 1, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]');
            INSERT INTO BaseItemTypes VALUES
                (6, 'Metadata/Items/Quivers/Quiver11', 'Broadhead Arrow Quiver', 6006, 2, 3, 0, 5, 0, 28, '[8]', '[7]', 1),
                (7, 'Metadata/Items/Quivers/QuiverNew10', 'Broadhead Arrow Quiver', 6007, 2, 3, 0, 5, 0, 49, '[9]', '[]', 1),
                (8, 'Metadata/Items/Quivers/Quiver8', 'Sharktooth Arrow Quiver', 6008, 2, 3, 0, 5, 0, 10, '[10]', '[7]', 1),
                (9, 'Metadata/Items/Quivers/QuiverNew3', 'Sharktooth Arrow Quiver', 6009, 2, 3, 0, 5, 0, 14, '[11]', '[]', 1),
                (10, 'Metadata/Items/Quivers/Quiver12', 'Penetrating Arrow Quiver', 6010, 2, 3, 0, 5, 0, 36, '[13]', '[7]', 1),
                (11, 'Metadata/Items/Quivers/QuiverNew5', 'Penetrating Arrow Quiver', 6011, 2, 3, 0, 5, 0, 25, '[14]', '[]', 1),
                (12, 'Metadata/Items/Quivers/Quiver6', 'Serrated Arrow Quiver', 6012, 2, 3, 0, 5, 0, 5, '[]', '[7]', 1),
                (13, 'Metadata/Items/Quivers/QuiverNew1', 'Serrated Arrow Quiver', 6013, 2, 3, 0, 5, 0, 4, '[]', '[]', 1),
                (14, 'Metadata/Items/Quivers/QuiverDescent', 'Serrated Arrow Quiver', 6014, 2, 3, 0, 5, 0, 1, '[]', '[8]', 1);
            INSERT INTO item_types SELECT _row, Id, '["Base","Mods"]', 2, '[]' FROM BaseItemTypes WHERE _row >= 6;
            INSERT INTO stat_descriptions VALUES
                (6, 'description' || char(10) || ' 1 attack_speed_+%' || char(10) || ' 1' || char(10) || '  # "{0}% increased Attack Speed"'),
                (7, 'description' || char(10) || ' 1 base_life_gain_per_target' || char(10) || ' 1' || char(10) || '  # "Gain {0} Life per Enemy Hit with Attacks"'),
                (8, 'description' || char(10) || ' 2 attack_minimum_added_physical_damage_with_bow attack_maximum_added_physical_damage_with_bow'
                    || char(10) || ' 1' || char(10) || '  # # "{0} to {1} Added Physical Damage with Bow Attacks"'),
                (9, 'description' || char(10) || ' 1 arrow_base_number_of_targets_to_pierce' || char(10) || ' 1'
                    || char(10) || '  1 "Arrows Pierce an additional Target"');
            """;
        cmd.ExecuteNonQuery();
    }

    static void BuildSyntheticClientDb(string path)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        db.Open();

        void Exec(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        Exec("""
            CREATE TABLE Characters (_row INTEGER PRIMARY KEY, Id TEXT, Name TEXT, IntegerId INTEGER);
            INSERT INTO Characters VALUES (0, 'Scion', 'Scion', 0), (1, 'Marauder', 'Marauder', 1),
                (2, 'Ranger', 'Ranger', 2), (3, 'Witch', 'Witch', 3), (4, 'Duelist', 'Duelist', 4),
                (5, 'Templar', 'Templar', 5), (6, 'Shadow', 'Shadow', 6);

            CREATE TABLE ExperienceLevels (_row INTEGER PRIMARY KEY, Level INTEGER, Experience INTEGER);
            INSERT INTO ExperienceLevels VALUES (0, 1, 0), (1, 80, 800000000), (2, 90, 1934009687);

            CREATE TABLE Ascendancy (_row INTEGER PRIMARY KEY, Id TEXT, Name TEXT, Character INTEGER);
            INSERT INTO Ascendancy VALUES (0, 'Elementalist', 'Elementalist', 3);

            CREATE TABLE Descendancy (_row INTEGER PRIMARY KEY, Id TEXT, Name TEXT);
            INSERT INTO Descendancy VALUES (0, 'None', 'None');

            CREATE TABLE PantheonPanelLayout (_row INTEGER PRIMARY KEY, Id TEXT, GodName1 TEXT);
            INSERT INTO PantheonPanelLayout VALUES (0, 'TheBrineKing', 'Soul of the Brine King');

            CREATE TABLE Tags (_row INTEGER PRIMARY KEY, Id TEXT);
            INSERT INTO Tags VALUES (0, 'default'), (1, 'armour'), (2, 'body_armour'), (3, 'ring'), (4, 'amulet'), (5, 'life'), (6, 'tincture');

            CREATE TABLE ItemClasses (_row INTEGER PRIMARY KEY, Id TEXT, ItemStance INTEGER);
            INSERT INTO ItemClasses VALUES (0, 'Body Armour', 0), (1, 'Amulet', 0), (2, 'Ring', 0), (3, 'Tincture', 0), (4, 'Active Skill Gem', 0);

            CREATE TABLE ItemVisualIdentity (_row INTEGER PRIMARY KEY, Id TEXT, HASH16 INTEGER, DDSFile TEXT);
            INSERT INTO ItemVisualIdentity VALUES (0, 'BodyVis', 10, 'body.dds'), (1, 'TaliVis', 20, 'tali.dds'),
                (2, 'RingVis', 30, 'ring.dds'), (3, 'TincVis', 40, 'tinc.dds'), (4, 'GemVis', 50, 'gem.dds'), (5, 'GreatwolfArt', 60, 'gw.dds');

            CREATE TABLE Stats (_row INTEGER PRIMARY KEY, Id TEXT, IsLocal BOOLEAN, IsScalable BOOLEAN);
            INSERT INTO Stats VALUES
                (0, 'base_maximum_life', 0, 1),
                (1, 'base_fire_damage_resistance_%', 0, 1),
                (2, 'base_cold_damage_resistance_%', 0, 1),
                (3, 'spell_damage_+%', 0, 1),
                (4, 'local_implicit_stat_magnitude_+%', 1, 0),
                (5, 'grant_focus_skill', 0, 0),
                (6, 'attack_speed_+%_while_focused', 0, 1);

            CREATE TABLE ModType (_row INTEGER PRIMARY KEY, Name TEXT);
            INSERT INTO ModType VALUES (0, 'Life');

            CREATE TABLE Mods (
                _row INTEGER PRIMARY KEY, Id TEXT, HASH16 INTEGER, Name TEXT, Domain INTEGER, GenerationType INTEGER, Level INTEGER,
                StatsKey1 INTEGER, Stat1Min INTEGER, Stat1Max INTEGER,
                StatsKey2 INTEGER, Stat2Min INTEGER, Stat2Max INTEGER,
                StatsKey3 INTEGER, Stat3Min INTEGER, Stat3Max INTEGER,
                StatsKey4 INTEGER, Stat4Min INTEGER, Stat4Max INTEGER,
                Families JSON, SpawnWeight_TagsKeys JSON, SpawnWeight_Values JSON,
                GenerationWeight_TagsKeys JSON, GenerationWeight_Values JSON,
                IsEssenceOnlyModifier BOOLEAN, ModTypeKey INTEGER, BuffTemplate1 INTEGER,
                MonsterOnDeath TEXT, GrantedEffectsPerLevelKeys JSON, IsUnscalable BOOLEAN,
                TagsKeys JSON, ImplicitTagsKeys JSON
            );
            INSERT INTO Mods VALUES
                (0, 'IncreasedLifeRing1', 101, 'Healthy', 1, 1, 1, 0, 40, 70, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[3,0]', '[1000,1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[5]', '[]'),
                (1, 'EldritchExarchLife1', 102, '', 1, 28, 1, 0, 10, 20, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[2]', '[1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[5]', '[]'),
                (2, 'EldritchEaterFireRes1', 103, '', 1, 29, 1, 1, 10, 20, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[2]', '[1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (3, 'JunUnveiledFocus1', 104, 'Jun', 28, 1, 1, 6, 25, 35, 5, 1, 1, NULL, 0, 0, NULL, 0, 0, '[]', '[2]', '[1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (4, 'ColdResBody1', 105, 'Cold', 1, 2, 1, 2, 15, 30, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[2,0]', '[1000,1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (5, 'TalismanEnchantSpellDmg', 106, '', 1, 3, 1, 3, 15, 25, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[4]', '[1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (6, 'DivergentLifeUnique', 107, '', 1, 3, 1, 0, 10, 20, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[4]', '[1000]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[5]', '[]'),
                (7, 'GreatwolfDoubleImplicit', 108, '', 1, 3, 1, 4, 100, 100, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[4]', '[1000]', '[]', '[]', 0, 0, NULL, '', '[]', 1, '[]', '[]');

            CREATE TABLE BaseItemTypes (
                _row INTEGER PRIMARY KEY, Id TEXT, Name TEXT, HASH32 INTEGER, Width INTEGER, Height INTEGER,
                ItemVisualIdentity INTEGER, ItemClassesKey INTEGER, ItemStance INTEGER, DropLevel INTEGER,
                Implicit_ModsKeys JSON, TagsKeys JSON, ModDomain INTEGER
            );
            INSERT INTO BaseItemTypes VALUES
                (0, 'Metadata/Items/Armours/BodyArmours/BodyInt16', 'Vaal Regalia', 1001, 2, 3, 0, 0, 0, 68, '[]', '[1,2]', 1),
                (1, 'Metadata/Items/Amulets/Talisman4', 'Greatwolf Talisman', 5001, 1, 1, 1, 1, 0, 1, '[]', '[4]', 1),
                (2, 'Metadata/Items/Amulets/TalismanGreatwolf', 'Greatwolf Talisman', 5002, 1, 1, 1, 1, 0, 1, '[]', '[4]', 1),
                (3, 'Metadata/Items/Rings/Ring1', 'Iron Ring', 3001, 1, 1, 2, 2, 0, 1, '[]', '[3]', 1),
                (4, 'Metadata/Items/Flasks/Tincture1', 'Prismatic Tincture', 4001, 1, 2, 3, 3, 0, 1, '[]', '[6]', 34),
                (5, 'Metadata/Items/Gems/SkillGemFireball', 'Fireball', 7001, 1, 1, 4, 4, 0, 1, '[]', '[]', 1);

            CREATE TABLE item_types (_row INTEGER PRIMARY KEY, type TEXT, components JSON, read INTEGER, tags JSON);
            INSERT INTO item_types VALUES
                (0, 'Metadata/Items/Armours/BodyArmours/BodyInt16', '["Base","Armour","Mods","Quality","Sockets"]', 5, '["armour","body_armour"]'),
                (1, 'Metadata/Items/Amulets/Talisman4', '["Base","Mods"]', 2, '["amulet"]'),
                (2, 'Metadata/Items/Amulets/TalismanGreatwolf', '["Base","Mods"]', 2, '["amulet"]'),
                (3, 'Metadata/Items/Rings/Ring1', '["Base","Mods","Quality"]', 3, '["ring"]'),
                (4, 'Metadata/Items/Flasks/Tincture1', '["Base","Mods","Quality","Tincture"]', 4, '["tincture"]'),
                (5, 'Metadata/Items/Gems/SkillGemFireball', '["Base","Quality","SkillGem"]', 3, '[]');

            CREATE TABLE Words (_row INTEGER PRIMARY KEY, Text TEXT, Text2 TEXT, HASH32 INTEGER, Wordlist INTEGER);
            INSERT INTO Words VALUES
                (0, 'Dread ', '', 901, 1), (1, 'Shell', '', 902, 2),
                (2, 'Catalysed ', '', 903, 1), (3, 'Band', '', 904, 2),
                (4, 'Eyes of the Greatwolf', '', 905, 6);

            CREATE TABLE UniqueStashLayout (_row INTEGER PRIMARY KEY, WordsKey INTEGER, ItemVisualIdentityKey INTEGER, IsAlternateArt BOOLEAN);
            INSERT INTO UniqueStashLayout VALUES (0, 4, 5, 0);

            CREATE TABLE ModEffectStats (_row INTEGER PRIMARY KEY, TagsKeys JSON, ApplyToExplicit BOOLEAN, ApplyToImplicit BOOLEAN, ApplyToPrefix BOOLEAN, ApplyToSuffix BOOLEAN, ApplyToEnchant BOOLEAN);
            INSERT INTO ModEffectStats VALUES (0, '[5]', 1, 1, 0, 0, 0);

            CREATE TABLE AlternateQualityTypes (_row INTEGER PRIMARY KEY, Id TEXT, Description TEXT, Item INTEGER, ModEffectStat INTEGER, IsCatalyst BOOLEAN);
            INSERT INTO AlternateQualityTypes VALUES (0, 'LifeCatalyst', 'Life Catalyst', 3, 0, 1);

            CREATE TABLE GrantedEffects (_row INTEGER PRIMARY KEY, Id TEXT, IsSupport BOOLEAN, ActiveSkill INTEGER);
            INSERT INTO GrantedEffects VALUES (0, 'Fireball', 0, 1);

            CREATE TABLE GemEffects (_row INTEGER PRIMARY KEY, Id TEXT, Name TEXT, GrantedEffect INTEGER, GrantedEffect2 INTEGER);
            INSERT INTO GemEffects VALUES (0, 'Fireball', 'Fireball', 0, NULL);

            CREATE TABLE ItemExperienceTypes (_row INTEGER PRIMARY KEY, Id TEXT);
            INSERT INTO ItemExperienceTypes VALUES (0, 'NormalGem');

            CREATE TABLE ItemExperiencePerLevel (_row INTEGER PRIMARY KEY, ItemExperienceType INTEGER, ItemCurrentLevel INTEGER, Experience INTEGER);
            INSERT INTO ItemExperiencePerLevel VALUES
                (0, 0, 1, 0), (1, 0, 2, 100), (2, 0, 3, 200), (3, 0, 4, 300), (4, 0, 5, 400),
                (5, 0, 6, 500), (6, 0, 7, 600), (7, 0, 8, 700), (8, 0, 9, 800), (9, 0, 10, 900),
                (10, 0, 11, 1000), (11, 0, 12, 1100), (12, 0, 13, 1200), (13, 0, 14, 1300), (14, 0, 15, 1400),
                (15, 0, 16, 1500), (16, 0, 17, 1600), (17, 0, 18, 1700), (18, 0, 19, 1800), (19, 0, 20, 342051651);

            CREATE TABLE SkillGems (_row INTEGER PRIMARY KEY, BaseItemTypesKey INTEGER, IsSupport BOOLEAN, GemVariants JSON, ItemExperienceType INTEGER, IsVaalVariant BOOLEAN, RegularVariant INTEGER, GemColour INTEGER);
            INSERT INTO SkillGems VALUES (0, 5, 0, '[0]', 0, 0, NULL, 3);

            CREATE TABLE PassiveSkills (
                _row INTEGER PRIMARY KEY, Id TEXT, Name TEXT, PassiveSkillGraphId INTEGER,
                Stats JSON, Stat1Value INTEGER, SkillPointsGranted INTEGER,
                AscendancyKey INTEGER, IsAscendancyStartingNode BOOLEAN, Characters JSON,
                MasteryGroup INTEGER, IsNotable BOOLEAN, IsKeystone BOOLEAN,
                IsExpansion BOOLEAN, IsProxyPassive BOOLEAN, IsAnointmentOnly BOOLEAN,
                IsJewelSocket BOOLEAN, SkillType INTEGER, DescendancyKey INTEGER
            );
            INSERT INTO PassiveSkills VALUES
                (0, 'witch_start', 'Witch Start', 100, '[]', 0, 0, NULL, 0, '[3]', NULL, 0, 0, 0, 0, 0, 0, 0, NULL),
                (1, 'spell_node', 'Spell Node', 101, '[3]', 10, 0, NULL, 0, '[]', NULL, 1, 0, 0, 0, 0, 0, 0, NULL),
                (2, 'life_mastery', 'Life Mastery', 102, '[]', 0, 0, NULL, 0, '[]', 0, 0, 0, 0, 0, 0, 0, 0, NULL),
                (3, 'elem_node', 'Shaper of Flames', 200, '[]', 0, 0, 0, 0, '[]', NULL, 1, 0, 0, 0, 0, 0, 0, NULL);

            CREATE TABLE PassiveSkillMasteryEffects (_row INTEGER PRIMARY KEY, Id TEXT, HASH16 INTEGER, Stats JSON, Stat1Value INTEGER);
            INSERT INTO PassiveSkillMasteryEffects VALUES (0, 'LifeMastery1', 5001, '[0]', 50);

            CREATE TABLE PassiveSkillMasteryGroups (_row INTEGER PRIMARY KEY, MasteryEffects JSON);
            INSERT INTO PassiveSkillMasteryGroups VALUES (0, '[0]');

            CREATE TABLE PassiveJewelSlots (_row INTEGER PRIMARY KEY, Slot INTEGER, ClusterJewelSize INTEGER, ClusterIndex INTEGER, StartIndices JSON, ReplacesSlot INTEGER, __col6 BOOLEAN);
            CREATE TABLE PassiveTreeExpansionJewels (_row INTEGER PRIMARY KEY, PassiveTreeExpansionJewelSizesKey INTEGER, SocketIndices JSON, TotalIndices INTEGER);
            CREATE TABLE PassiveTreeExpansionSkills (_row INTEGER PRIMARY KEY, PassiveSkillsKey INTEGER);
            CREATE TABLE stat_descriptions (_row INTEGER PRIMARY KEY, block TEXT);
            INSERT INTO stat_descriptions VALUES
                (0, 'description' || char(10) || '	1 base_maximum_life' || char(10) || '	1' || char(10) || '		# "{0:+d} to maximum Life"'),
                (1, 'description' || char(10) || '	1 base_fire_damage_resistance_%' || char(10) || '	1' || char(10) || '		# "{0:+d}% to Fire Resistance"'),
                (2, 'description' || char(10) || '	1 base_cold_damage_resistance_%' || char(10) || '	1' || char(10) || '		# "{0:+d}% to Cold Resistance"'),
                (3, 'description' || char(10) || '	1 spell_damage_+%' || char(10) || '	1' || char(10) || '		# "{0}% increased Spell Damage"'),
                (4, 'description' || char(10) || '	1 local_implicit_stat_magnitude_+%' || char(10) || '	1' || char(10) || '		# "{0}% increased Implicit Modifier magnitudes"'),
                (5, 'description' || char(10) || '	1 attack_speed_+%_while_focused' || char(10) || '	1' || char(10) || '		# "{0}% increased Attack Speed while Focused"');
            """);
    }

    static void BuildSyntheticWorldDb(string path, bool useLegacyCatalogEntries)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        db.Open();

        using var cmd = db.CreateCommand();
        if (useLegacyCatalogEntries)
        {
            cmd.CommandText = """
                CREATE TABLE catalog_entries (kind TEXT, key TEXT, payload TEXT, enabled INTEGER);
                INSERT INTO catalog_entries VALUES (
                    'unique_item',
                    'Eyes of the Greatwolf|Metadata/Items/Amulets/TalismanGreatwolf',
                    '{"Name":"Eyes of the Greatwolf","BaseTypeId":"Metadata/Items/Amulets/TalismanGreatwolf","Mods":["GreatwolfDoubleImplicit"],"ItemLevel":86,"Corrupted":false}',
                    1
                );
                """;
        }
        else
        {
            cmd.CommandText = """
                CREATE TABLE unique_items (
                    name TEXT NOT NULL, base_type TEXT NOT NULL, item_level INTEGER NOT NULL DEFAULT 86,
                    corrupted INTEGER NOT NULL DEFAULT 0, own_implicits INTEGER NOT NULL DEFAULT 0,
                    enabled INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (name, base_type)
                );
                CREATE TABLE unique_item_mods (
                    name TEXT NOT NULL, base_type TEXT NOT NULL, implicit INTEGER NOT NULL,
                    ord INTEGER NOT NULL, mod TEXT NOT NULL, PRIMARY KEY (name, base_type, implicit, ord)
                );
                INSERT INTO unique_items (name, base_type, item_level, corrupted, own_implicits, enabled)
                VALUES ('Eyes of the Greatwolf', 'Metadata/Items/Amulets/TalismanGreatwolf', 86, 0, 0, 1);
                INSERT INTO unique_item_mods (name, base_type, implicit, ord, mod)
                VALUES ('Eyes of the Greatwolf', 'Metadata/Items/Amulets/TalismanGreatwolf', 0, 0, 'GreatwolfDoubleImplicit');
                """;
        }
        cmd.ExecuteNonQuery();
    }

    static (string AccountId, string CharId, string DeadCharId) SeedRelationalSplitDb(string repo)
    {
        string dataDir = Path.Combine(repo, "data");
        string authDbPath = Path.Combine(dataDir, "auth.db");
        string charsDbPath = Path.Combine(dataDir, "characters.db");

        string accId = Guid.NewGuid().ToString();
        string charId = Guid.NewGuid().ToString();
        string deadId = Guid.NewGuid().ToString();
        string now = DateTimeOffset.UtcNow.ToString("O");

        using (var auth = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = authDbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
        {
            auth.Open();
            using var cmd = auth.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE accounts (id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, account TEXT NOT NULL);
                INSERT INTO accounts VALUES ($id, 'TestAccount', $json);
                """;
            cmd.Parameters.AddWithValue("$id", accId);
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(new { Id = accId, Name = "TestAccount", CreatedUtc = now }));
            cmd.ExecuteNonQuery();
        }

        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = charsDbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE account_characters (
                    id TEXT PRIMARY KEY, account_id TEXT NOT NULL, name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    class INTEGER NOT NULL, level INTEGER NOT NULL, league TEXT NOT NULL, area_id TEXT NOT NULL,
                    created_utc TEXT NOT NULL, last_played_utc TEXT NOT NULL, last_town TEXT,
                    portrait INTEGER NOT NULL DEFAULT 0, portrait_frame INTEGER NOT NULL DEFAULT 0,
                    hardcore_death_league TEXT, hardcore_death_utc TEXT, hardcore_death_permanent INTEGER
                ) STRICT;
                CREATE TABLE character_saves (
                    id INTEGER PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE, deleted_utc TEXT,
                    has_inventories INTEGER NOT NULL, experience INTEGER, passives TEXT, waypoints TEXT,
                    visited TEXT, quest_flags TEXT, extra_passive_points INTEGER, gold INTEGER,
                    refund_points INTEGER, portal_cosmetic INTEGER, active_auras TEXT, petrified_blood INTEGER,
                    selected_hideout TEXT, life INTEGER, mana INTEGER, vitals_character TEXT,
                    vitals_session TEXT, vitals_retired INTEGER, cluster_passives TEXT, sulphite INTEGER,
                    atlas_passive_presets TEXT, atlas_passive_points INTEGER, selected_atlas_layout TEXT,
                    quest_refunds_credited TEXT, pantheon_major TEXT, pantheon_minor TEXT,
                    attack_in_place_slots INTEGER, skill_bar_mask52 INTEGER, stance TEXT,
                    descendancy INTEGER, descendancy_nodes TEXT, unknown TEXT
                ) STRICT;
                CREATE TABLE character_inventories (save INTEGER NOT NULL REFERENCES character_saves(id), inventory INTEGER NOT NULL, PRIMARY KEY (save, inventory)) STRICT;
                CREATE TABLE character_skill_bar (save INTEGER NOT NULL REFERENCES character_saves(id), slot INTEGER NOT NULL, skill TEXT NOT NULL, PRIMARY KEY (save, slot)) STRICT;
                CREATE TABLE character_masteries (save INTEGER NOT NULL REFERENCES character_saves(id), node INTEGER NOT NULL, effect INTEGER NOT NULL, PRIMARY KEY (save, node)) STRICT;
                CREATE TABLE character_tattoos (save INTEGER NOT NULL REFERENCES character_saves(id), node INTEGER NOT NULL, tattoo TEXT NOT NULL, PRIMARY KEY (save, node)) STRICT;
                CREATE TABLE character_tattoo_keystones (save INTEGER NOT NULL REFERENCES character_saves(id), node INTEGER NOT NULL, keystone INTEGER NOT NULL, PRIMARY KEY (save, node)) STRICT;
                CREATE TABLE character_module_data (save INTEGER NOT NULL REFERENCES character_saves(id), key TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY (save, key)) STRICT;
                CREATE TABLE character_tutorials (save INTEGER PRIMARY KEY REFERENCES character_saves(id), tutorial_id TEXT) STRICT;
                CREATE TABLE character_ascendancies (save INTEGER PRIMARY KEY REFERENCES character_saves(id), family TEXT, ascendancy TEXT, revision TEXT, selection_unknown TEXT, nodes TEXT, awards TEXT, unknown TEXT) STRICT;
                CREATE TABLE items (
                    id INTEGER PRIMARY KEY, character INTEGER REFERENCES character_saves(id), stash INTEGER,
                    inventory INTEGER, role TEXT NOT NULL, parent INTEGER REFERENCES items(id), ord INTEGER NOT NULL,
                    placement INTEGER, x INTEGER, y INTEGER, type INTEGER NOT NULL, item_level INTEGER NOT NULL,
                    quality INTEGER NOT NULL, charges INTEGER NOT NULL, stack_size INTEGER NOT NULL,
                    sockets TEXT, links TEXT, gem_experience INTEGER NOT NULL, rarity INTEGER NOT NULL,
                    identified INTEGER NOT NULL, has_mods INTEGER NOT NULL, name TEXT, gem_variant INTEGER NOT NULL,
                    corrupted INTEGER NOT NULL, fractured INTEGER NOT NULL, mirrored INTEGER NOT NULL,
                    gem_flags INTEGER NOT NULL, visual INTEGER, defence_base_roll INTEGER NOT NULL,
                    influences INTEGER NOT NULL, split INTEGER NOT NULL, synthesised INTEGER NOT NULL,
                    foreseeing INTEGER NOT NULL, foresee_seed INTEGER NOT NULL, alternate_quality_type INTEGER,
                    vestigial INTEGER NOT NULL DEFAULT 0
                ) STRICT;
                CREATE TABLE item_mods (item INTEGER NOT NULL REFERENCES items(id), ord INTEGER NOT NULL, mod TEXT NOT NULL, section INTEGER NOT NULL, stat_values TEXT NOT NULL, PRIMARY KEY (item, ord)) STRICT;

                INSERT INTO account_characters VALUES
                    ($cid, $aid, 'HeroOne', 1, 45, 'Standard', '1_1_town', $now, $now, '1_1_town', 0, 0, NULL, NULL, NULL),
                    ($did, $aid, 'DeadHero', 1, 70, 'Hardcore', '1_1_town', $now, $now, '1_1_town', 0, 0, 'Hardcore', $now, 1);

                INSERT INTO character_saves (id, name, has_inventories, experience, waypoints, gold, active_auras, life, mana, vitals_character)
                VALUES (1, 'HeroOne', 1, 50000, '["1_1_town"]', 12345, '["Hatred"]', 1500, 400, $cid);

                INSERT INTO character_inventories VALUES (1, 0), (1, 1);
                INSERT INTO character_module_data VALUES (1, 'CustomMod.Flag', 'keep-me'), (1, 'Game.Golems', '["Stone"]');
                INSERT INTO character_tutorials VALUES (1, 'intro');

                -- Row 0 MainInventory item (must be preserved!)
                INSERT INTO items (id, character, inventory, role, ord, placement, x, y, type, item_level, quality, charges, stack_size, gem_experience, rarity, identified, has_mods, gem_variant, corrupted, fractured, mirrored, gem_flags, defence_base_roll, influences, split, synthesised, foreseeing, foresee_seed)
                VALUES (10, 1, 0, 'placed', 0, 42, 0, 0, 9999, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

                -- Row 1 old Body Armour (must be replaced!)
                INSERT INTO items (id, character, inventory, role, ord, placement, x, y, type, item_level, quality, charges, stack_size, gem_experience, rarity, identified, has_mods, gem_variant, corrupted, fractured, mirrored, gem_flags, defence_base_roll, influences, split, synthesised, foreseeing, foresee_seed)
                VALUES (11, 1, 1, 'placed', 0, 1, 0, 0, 8888, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
                """;
            cmd.Parameters.AddWithValue("$aid", accId);
            cmd.Parameters.AddWithValue("$cid", charId);
            cmd.Parameters.AddWithValue("$did", deadId);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }

        return (accId, charId, deadId);
    }

    static string SeedLegacyJsonDb(string repo)
    {
        string savesDb = Path.Combine(repo, "data", "saves.db");
        string accId = Guid.NewGuid().ToString();
        string charId = Guid.NewGuid().ToString();
        string now = DateTimeOffset.UtcNow.ToString("O");

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = savesDb, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE accounts (id TEXT PRIMARY KEY, name TEXT NOT NULL, account TEXT NOT NULL);
            CREATE TABLE account_characters (id TEXT PRIMARY KEY, account_id TEXT NOT NULL, name TEXT NOT NULL, created_utc TEXT NOT NULL, character TEXT NOT NULL);
            CREATE TABLE characters (name TEXT PRIMARY KEY, save TEXT NOT NULL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);

            INSERT INTO accounts VALUES ($aid, 'LegacyAcc', $ajson);
            INSERT INTO account_characters VALUES ($cid, $aid, 'LegacyChar', $now, $cjson);
            INSERT INTO characters VALUES ('LegacyChar', $sjson);
            """;
        cmd.Parameters.AddWithValue("$aid", accId);
        cmd.Parameters.AddWithValue("$cid", charId);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$ajson", JsonSerializer.Serialize(new { Id = accId, Name = "LegacyAcc", CreatedUtc = now }));
        cmd.Parameters.AddWithValue("$cjson", JsonSerializer.Serialize(new { Id = charId, AccountId = accId, Name = "LegacyChar", Class = 1, Level = 20, League = "Standard", AreaId = "1_1_town", CreatedUtc = now, LastPlayedUtc = now }));
        cmd.Parameters.AddWithValue("$sjson", """{"Inventories":{"0":[{"Id":5,"X":0,"Y":0,"Item":{"Type":5555}}],"1":[{"Id":6,"X":0,"Y":0,"Item":{"Type":6666}}]},"Gold":777,"ActiveAuras":["Pride"],"ModuleData":{"Custom.Key":"keep-legacy","Game.Golems":"old"}}""");
        cmd.ExecuteNonQuery();
        return charId;
    }
}
