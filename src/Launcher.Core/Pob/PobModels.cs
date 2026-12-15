using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Waypoint.Pob;

public enum PobCharacterClass
{
    Scion = 0,
    Marauder = 1,
    Ranger = 2,
    Witch = 3,
    Duelist = 4,
    Templar = 5,
    Shadow = 6,
}

public sealed record PobItemSummary(
    string Slot,
    string Name,
    string BaseType,
    string Rarity,
    int SocketCount,
    int GemCount,
    bool Corrupted,
    bool Synthesised,
    bool Vestigial,
    IReadOnlyList<string> Warnings);

public sealed record PobSkillSummary(
    string Slot,
    bool Enabled,
    IReadOnlyList<string> Gems,
    string? Source,
    string? ImbuedSupport);

public sealed record PobPreviewResult(
    bool Success,
    string Class,
    string Ascendancy,
    string Bloodline,
    int Level,
    string Bandit,
    string PantheonMajor,
    string PantheonMinor,
    string? TreeVersion,
    int PassiveCount,
    int AscendancyNodeCount,
    int BloodlineNodeCount,
    int MasteryCount,
    int ClusterCount,
    int TreeJewelCount,
    int TattooCount,
    int ExtraPassivePoints,
    int EquippedItemCount,
    int SocketedGemCount,
    IReadOnlyList<PobItemSummary> ItemSummaries,
    IReadOnlyList<PobSkillSummary> SkillSummaries,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Errors,
    string Summary,
    PobPreparedBuild? PreparedBuild);

public sealed record PobPreparedBuild(
    PobCharacterClass Class,
    int Level,
    uint Experience,
    string AscendancyName,
    string? AscendancyId,
    string AscendancyRevision,
    IReadOnlyList<ushort> AscendancyNodes,
    IReadOnlyList<string> AscendancyAwards,
    bool HasAscendancyProgress,
    byte? Descendancy,
    IReadOnlyList<ushort>? DescendancyNodes,
    IReadOnlyList<ushort> Passives,
    IReadOnlyDictionary<ushort, ushort> MasteryEffects,
    IReadOnlyDictionary<ushort, string>? Tattoos,
    IReadOnlyDictionary<ushort, ushort>? TattooKeystones,
    ushort ExtraPassivePoints,
    IReadOnlyList<ushort>? ClusterPassives,
    string? PantheonMajor,
    string? PantheonMinor,
    string? Bandit,
    IReadOnlyDictionary<byte, IReadOnlyList<PobSavedPlacement>> Inventories,
    IReadOnlyDictionary<int, string> SkillBar,
    string SourceCode,
    string Summary,
    IReadOnlyList<string> Warnings);

public sealed record PobCharacterInfo(
    string Id,
    string AccountId,
    string AccountName,
    string Name,
    int Level,
    string Class,
    string Ascendancy,
    string League,
    bool IsHardcoreDead,
    bool HasSave);

public sealed record PobAccountInfo(
    string Id,
    string Name,
    IReadOnlyList<PobCharacterInfo> Characters);

public sealed record PobApplyResult(
    bool Ok,
    string Message,
    string? BackupKey,
    string? DatabasePath,
    bool IsRelational,
    int ImbuesLeftOut = 0);

public sealed record PobBackupResult(
    string BackupDirectory,
    IReadOnlyList<string> FilesBackedUp);

// ---------------------------------------------------------------------------
// Native item & save representation (wire/DB compatible with LocalExile 3.29)
// ---------------------------------------------------------------------------

public enum PobSocketColour : byte { Red = 1, Green = 2, Blue = 3, White = 4, Abyss = 5, Delve = 6 }

[Flags]
public enum PobItemInfluence : byte { None = 0, Shaper = 1, Elder = 2, Crusader = 4, Redeemer = 8, Hunter = 16, Warlord = 32 }

public enum PobItemRarity : byte { Normal = 0, Magic = 1, Rare = 2, Unique = 3 }

public enum PobModSection : byte { Implicit = 4, Explicit = 5, Enchant = 6, Scourge = 10, Hidden = 11 }

public sealed record PobSavedSocket(PobSocketColour Colour, PobSavedItem? Gem = null);

public sealed record PobSavedMod(string Id, PobModSection Section, List<int> Values);

public sealed record PobSavedItem(
    uint Type,
    byte ItemLevel = 1,
    byte Quality = 0,
    int Charges = 0,
    ushort StackSize = 1,
    List<PobSavedSocket>? Sockets = null,
    List<byte>? Links = null,
    int GemExperience = 0,
    PobItemRarity Rarity = PobItemRarity.Normal,
    bool Identified = true,
    List<PobSavedMod>? Mods = null,
    List<uint>? Name = null,
    int GemVariant = 0,
    bool Corrupted = false,
    byte Fractured = 0,
    bool Mirrored = false,
    byte GemFlags = 0,
    ushort? Visual = null,
    byte DefenceBaseRoll = 0,
    PobItemInfluence Influences = PobItemInfluence.None,
    bool Split = false,
    bool Synthesised = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PobSavedItem? OriginalItem = null)
{
    public bool Foulborn { get; init; }
    public byte? AlternateQualityType { get; init; }
    public byte MemoryStrands { get; init; }
    public byte Intangibility { get; init; }
    public byte? RelicStyle { get; init; }
    public bool Vestigial { get; init; }
    public int? RequiredLevel { get; init; }
    /// <summary>A skill gem's imbued support: its IndexableSupportGems index, 0 for none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public ushort SupportGemIndex { get; init; }
}

public sealed record PobSavedPlacement(uint Id, byte X, byte Y, PobSavedItem Item);

// ---------------------------------------------------------------------------
// Internal parser & conversion models
// ---------------------------------------------------------------------------

internal sealed record ItemSocket(PobSocketColour Colour, NativeItem? Gem = null);

internal sealed record ItemMod(PobModSection Section, ushort Hash, IReadOnlyList<int> Values);

internal sealed record NativeItem(uint TypeHash, IReadOnlyList<string> Components, ushort VisualIdentity)
{
    public const byte MaximumDefenceBaseRoll = 31;
    public const byte SpecialDefenceBaseRoll = 32;

    public byte DefenceBaseRoll { get; init; }
    public byte ItemLevel { get; init; } = 1;
    public byte Quality { get; init; }
    public byte MemoryStrands { get; init; }
    public byte Intangibility { get; init; }
    public byte? RelicStyle { get; init; }
    public bool Vestigial { get; init; }

    int? _requiredLevel;
    IReadOnlyList<ItemMod>? _requiredLevelMods;
    IReadOnlyList<ItemSocket>? _requiredLevelSockets;

    public int? RequiredLevel
    {
        get => ReferenceEquals(Mods, _requiredLevelMods) && ReferenceEquals(Sockets, _requiredLevelSockets) ? _requiredLevel : null;
        init
        {
            _requiredLevel = value;
            _requiredLevelMods = Mods;
            _requiredLevelSockets = Sockets;
        }
    }

    public byte? AlternateQualityType { get; init; }
    public int Charges { get; init; }
    public ushort StackSize { get; init; } = 1;
    public IReadOnlyList<ItemSocket> Sockets { get; init; } = [];
    public NativeItem? OriginalItem { get; init; }
    public bool NativeMods { get; init; }
    public bool NativeSockets { get; init; }
    public IReadOnlyList<byte>? Links { get; init; }
    public int GemExperience { get; init; }
    public int GemVariant { get; init; }
    public ushort SupportGemIndex { get; init; }
    public byte GemFlags { get; init; }
    public PobItemRarity Rarity { get; init; }
    public bool Identified { get; init; } = true;
    public bool Corrupted { get; init; }
    public byte FracturedCount { get; init; }
    public bool Mirrored { get; init; }
    public bool Foulborn { get; init; }
    public bool TaggedMutations { get; init; }
    public string? MutationPrefix { get; init; }
    public int? JewelRadius { get; init; }
    public bool Exarch { get; init; }
    public bool Eater { get; init; }
    public PobItemInfluence Influences { get; init; }
    public bool Split { get; init; }
    public bool Synthesised { get; init; }
    public IReadOnlyList<ItemMod> Mods { get; init; } = [];
    public IReadOnlyList<uint> NameWords { get; init; } = [];

    static readonly HashSet<string> SupportedComponents =
    [
        "Transformed", "Tincture", "LocalStats", "AttributeRequirements", "Weapon", "Usable", "Flask",
        "Quest", "Shield", "RenderItem", "Base", "Mods", "Armour", "Quality", "Sockets", "Charges",
        "Stack", "SkillGem", "Map", "MapKey",
    ];

    public static bool CanSerialize(IEnumerable<string> components) => components.All(SupportedComponents.Contains);
}

internal sealed record ParsedPobBuild(
    PobCharacterClass Class,
    int Level,
    ParsedPobTree Tree,
    IReadOnlyList<ParsedPobItem> Items,
    IReadOnlyList<ParsedPobSlot> Slots,
    IReadOnlyList<ParsedPobSkillGroup> Skills,
    string? Ascendancy,
    bool UseSecondWeaponSet = false,
    string? Bandit = null,
    string? PantheonMajor = null,
    string? PantheonMinor = null);

internal sealed record ParsedPobTree(
    int ClassId,
    int AscendancyId,
    string? Version,
    IReadOnlyList<uint> Nodes,
    IReadOnlyDictionary<ushort, ushort> Masteries,
    IReadOnlyList<ParsedPobJewelSocket> Jewels,
    IReadOnlyList<ParsedPobOverride> Overrides,
    int SecondaryAscendancyId = 0);

internal sealed record ParsedPobJewelSocket(uint NodeId, int ItemId);

internal sealed record ParsedPobOverride(uint NodeId, string Name, IReadOnlyList<string> Lines);

internal sealed record ParsedPobItem(
    int Id,
    string Text,
    int? Variant,
    bool HasAlternateVariants = false,
    bool HasLegacyModRanges = false)
{
    public IReadOnlyDictionary<int, double> ModRanges { get; init; } =
        new ReadOnlyDictionary<int, double>(new Dictionary<int, double>());
}

internal sealed record ParsedPobSlot(string Name, int ItemId);

internal sealed record ParsedPobSkillGroup(
    string? Slot,
    bool Enabled,
    IReadOnlyList<ParsedPobGem> Gems,
    string? Source,
    string? ImbuedSupport = null);

internal sealed record ParsedPobGem(
    string Name,
    string? GemId,
    string? SkillId,
    string? VariantId,
    int Level,
    int Quality,
    bool Enabled,
    string? QualityId = null);

internal sealed class PobUnsupportedException(string message) : ArgumentException(message);

internal static class PobSaveConverter
{
    public static PobSavedItem ToSaved(NativeItem item, ModCatalog mods) =>
        new(
            item.TypeHash,
            item.ItemLevel,
            item.Quality,
            item.Charges,
            item.StackSize,
            [.. item.Sockets.Select(s => new PobSavedSocket(s.Colour, s.Gem is null ? null : ToSaved(s.Gem, mods)))],
            item.Links is null ? null : [.. item.Links],
            item.GemExperience,
            item.Rarity,
            item.Identified,
            [.. item.Mods.Select(m => new PobSavedMod(mods.ByHash(m.Hash)?.Id ?? throw new ArgumentException("Unknown native modifier."), m.Section, [.. m.Values]))],
            [.. item.NameWords],
            item.GemVariant,
            item.Corrupted,
            item.FracturedCount,
            item.Mirrored,
            item.GemFlags,
            item.Rarity == PobItemRarity.Unique ? item.VisualIdentity : null,
            item.DefenceBaseRoll,
            item.Influences,
            item.Split,
            item.Synthesised,
            item.OriginalItem is null ? null : ToSaved(item.OriginalItem, mods))
        {
            AlternateQualityType = item.AlternateQualityType,
            MemoryStrands = item.MemoryStrands,
            Intangibility = item.Intangibility,
            RequiredLevel = item.RequiredLevel,
            RelicStyle = item.RelicStyle,
            Vestigial = item.Vestigial,
            Foulborn = item.Foulborn,
            SupportGemIndex = item.SupportGemIndex,
        };
}
