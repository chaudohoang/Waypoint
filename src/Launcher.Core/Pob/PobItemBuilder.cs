using System.Globalization;
using System.Text.RegularExpressions;

namespace Waypoint.Pob;

internal static class PobItemBuilder
{
    public sealed record Result(
        Dictionary<byte, List<PobSavedPlacement>> Inventories,
        IReadOnlyList<PobItemSummary> ItemSummaries,
        IReadOnlyList<PobSkillSummary> SkillSummaries,
        IReadOnlyList<string> Warnings,
        Dictionary<int, string> SkillBar);

    sealed record Equipped(byte Row, byte X, ItemCatalog.BaseType Type, NativeItem Item, string Slot, string DisplayName, List<string> ItemWarnings);
    sealed record ParsedMod(
        string Text,
        PobModSection Section,
        bool Fractured,
        bool Crafted,
        bool Derived,
        double Range,
        bool Enabled = true,
        bool HasInlineRange = false,
        int? Eldritch = null,
        bool Vestigial = false,
        bool Mutated = false,
        string? Group = null,
        bool Unveiled = false,
        bool Custom = false,
        bool Crucible = false);
    sealed record StatValue(string Id, int Value);

    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    const string LegacyBaseTag = "trade_market_legacy_item";
    static readonly Regex Tags = new(@"\{([^}:]+)(?::([^}]+))?\}", RegexOptions.CultureInvariant);
    static readonly Regex Ranges = new(@"\((-?\d+(?:\.\d+)?)-(-?\d+(?:\.\d+)?)\)", RegexOptions.CultureInvariant);

    internal static readonly Dictionary<string, byte> EquipmentRows = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Body Armour"] = 1,
        ["Weapon 1"] = 2,
        ["Weapon 2"] = 3,
        ["Helmet"] = 4,
        ["Amulet"] = 5,
        ["Ring 1"] = 6,
        ["Ring 2"] = 7,
        ["Ring 3"] = 102,
        ["Gloves"] = 8,
        ["Boots"] = 9,
        ["Belt"] = 10,
        ["Weapon 1 Swap"] = 14,
        ["Weapon 2 Swap"] = 15,
    };

    public static Result Materialize(
        ParsedPobBuild build,
        PobDataContext ctx,
        bool strict,
        Func<ParsedPobItem, ItemCatalog.BaseType, NativeItem, List<string>, NativeItem>? finish = null)
    {
        var catalog = ctx.Items;
        if (catalog.Error is { } unavailable)
            throw new ArgumentException(unavailable);

        var errors = new List<string>();
        var warnings = new List<string>();
        var equipped = new Dictionary<string, Equipped>(StringComparer.OrdinalIgnoreCase);
        var definitions = build.Items.ToDictionary(i => i.Id);

        foreach (var slot in build.Slots.Where(s => s.ItemId != 0))
        {
            // 3.29 Graft 1 / Graft 2 slots: warn & skip cleanly unless strict.
            if (slot.Name.Equals("Graft 1", StringComparison.OrdinalIgnoreCase) ||
                slot.Name.Equals("Graft 2", StringComparison.OrdinalIgnoreCase))
            {
                string msg = $"Skipped {slot.Name}: Graft equipment slots are not supported by LocalExile yet.";
                if (strict) errors.Add(msg);
                else warnings.Add(msg);
                continue;
            }

            try
            {
                if (!definitions.TryGetValue(slot.ItemId, out var definition))
                    throw new ArgumentException($"item ID {slot.ItemId} is missing");

                byte row, x = 0;
                if (EquipmentRows.TryGetValue(slot.Name, out byte equipment)) row = equipment;
                else if (Regex.Match(slot.Name, @"^Flask ([1-5])$", RegexOptions.IgnoreCase) is { Success: true } flask)
                {
                    row = PlayerInventories.Flask;
                    x = (byte)(flask.Groups[1].Value[0] - '1');
                }
                else
                {
                    throw new PobUnsupportedException($"equipment slot '{slot.Name}' is not implemented by the server");
                }

                var own = new List<string>();
                var (type, item, displayName) = ParseItem(definition, ctx, own);
                if (finish is not null) item = finish(definition, type, item, own);
                warnings.AddRange(own);

                if (!PlayerInventories.Accepts(row, type.Class))
                    throw new ArgumentException($"{type.Name} ({type.Class}) cannot be equipped in {slot.Name}");
                if (!equipped.TryAdd(slot.Name, new Equipped(row, x, type, item, slot.Name, displayName, own)))
                    throw new ArgumentException($"the selected item set repeats slot '{slot.Name}'");
            }
            catch (PobUnsupportedException e)
            {
                warnings.Add($"Skipped item in {slot.Name}: {e.Message}.");
            }
            catch (ArgumentException e)
            {
                errors.Add($"{slot.Name}: {e.Message}");
            }
        }

        ValidateHands(equipped, errors);

        var skillBar = new Dictionary<int, string> { [0] = "Action/Move" };
        var effectIds = LoadEffectIds(ctx);
        var offsets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var skillSummaries = new List<PobSkillSummary>();
        int key = 1;
        // A 3.28 (Mirage league) export: its imbued supports are written as ordinary level 1 supports.
        bool mirage = build.Tree.Version?.StartsWith("3_28", StringComparison.Ordinal) == true;

        foreach (var group in build.Skills)
        {
            string slotDisplay = group.Slot ?? "Unspecified";
            skillSummaries.Add(new PobSkillSummary(
                slotDisplay,
                group.Enabled,
                [.. group.Gems.Select(g => g.Name.Length > 0 ? $"{g.Name} (Lv {g.Level}/{g.Quality}%)" : g.GemId ?? g.SkillId ?? "Gem")],
                group.Source,
                group.ImbuedSupport));

            int offset = group.Slot is { } slot ? offsets.GetValueOrDefault(slot) : 0;

            if (group.Gems.Count == 0) continue;

            try
            {
                if (!string.IsNullOrWhiteSpace(group.Source))
                    throw new PobUnsupportedException($"item-granted skill source '{group.Source}' cannot be imported as socketed gems");
                if (group.Slot is not { Length: > 0 } slotName || !equipped.TryGetValue(slotName, out var host))
                    throw new PobUnsupportedException("its equipment slot is unspecified, unsupported, or was skipped");

                // Path of Building can write the quality a gem shows rather than its own: 30% for a 20% gem with the +10%
                // of a socket of its colour, or more with Enhance. Past 3.29's quality, 10% is taken off when that fits;
                // otherwise the gem gets the uncorrupted maximum. Strict refuses it (CreateGem).
                ParsedPobGem FitQuality(ParsedPobGem g)
                {
                    if (strict || g.Quality <= MaxGemQuality) return g;
                    int own = g.Quality - SameColourSocketQuality <= MaxGemQuality
                        ? g.Quality - SameColourSocketQuality : MaxUncorruptedGemQuality;
                    warnings.Add($"{slotName}: {g.Name} has {g.Quality}% quality, more than a gem holds ({MaxGemQuality}%); imported at {own}%.");
                    return g with { Quality = own };
                }

                // A skipped gem takes no socket.
                var resolved = group.Gems.Select(g =>
                {
                    try { return (Parsed: g, Gem: (NativeItem?)CreateGem(FitQuality(g), ctx)); }
                    catch (PobUnsupportedException e)
                    {
                        warnings.Add($"Skipped gem '{g.Name}' in {slotName}: {e.Message}.");
                        return (Parsed: g, Gem: null);
                    }
                }).Where(x => x.Gem is not null).ToList();

                static bool IsSupport(ParsedPobGem g) =>
                    (g.GemId ?? "").Contains("/SupportGem", StringComparison.OrdinalIgnoreCase)
                    || (g.SkillId ?? "").StartsWith("Support", StringComparison.Ordinal);
                static bool LooksImbued(ParsedPobGem g) => IsSupport(g) && g.Level <= 1 && g.Quality == 0;

                // Imbued supports: the 3.29 imbuedSupport attribute names one; a 3.28 (Mirage) build writes it as one more
                // support at level 1 and quality 0 (a Cast when Damage Taken group keeps its level 1 supports: there they
                // are socketed on purpose). Each is imbued into the group's skill gems in order (SupportGemIndex, an
                // IndexableSupportGems index) and takes no socket.
                var imbues = new List<(string Name, string? GemId)>();
                if (group.ImbuedSupport is { Length: > 0 } attribute)
                {
                    string? imbuedId = ImbuedGemId(attribute, ctx);
                    imbues.Add((attribute, imbuedId));
                    // The group can list the imbued support as a disabled gem too; that one is the imbue and takes no socket.
                    resolved = [.. resolved.Where(x => x.Parsed.Enabled || !IsSupport(x.Parsed)
                        || !(imbuedId is not null && string.Equals(x.Parsed.GemId, imbuedId, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(x.Parsed.SkillId, attribute, StringComparison.Ordinal)
                            || string.Equals(x.Parsed.Name, attribute, StringComparison.OrdinalIgnoreCase)))];
                }
                if (mirage && !resolved.Any(x => (x.Parsed.GemId ?? "").EndsWith("/SupportGemCastOnDamageTaken", StringComparison.OrdinalIgnoreCase)))
                {
                    var indexes = LoadImbueIndexes(ctx);
                    var levelOneIndices = Enumerable.Range(0, resolved.Count)
                        .Where(i => LooksImbued(resolved[i].Parsed)
                            && resolved[i].Parsed.GemId is { Length: > 0 } id && indexes.ContainsKey(id))
                        .ToHashSet();
                    if (levelOneIndices.Count > 0 && levelOneIndices.Count < resolved.Count)
                    {
                        foreach (int i in levelOneIndices.Order())
                            imbues.Add((resolved[i].Parsed.Name, resolved[i].Parsed.GemId));
                        resolved = [.. resolved.Where((_, i) => !levelOneIndices.Contains(i))];
                    }
                }
                if (imbues.Count > 0)
                {
                    var indexes = LoadImbueIndexes(ctx);
                    var targets = Enumerable.Range(0, resolved.Count).Where(i => !IsSupport(resolved[i].Parsed)).ToList();
                    int nextTarget = 0;
                    foreach (var (name, gemId) in imbues)
                    {
                        if (gemId is null || !indexes.TryGetValue(gemId, out int index))
                            warnings.Add($"{slotName}: left out the imbued support {name}: this client cannot imbue it.");
                        else if (nextTarget >= targets.Count)
                            warnings.Add($"{slotName}: left out the imbued support {name}: the group has no skill gem to imbue it into.");
                        else
                        {
                            int at = targets[nextTarget++];
                            resolved[at] = resolved[at] with { Gem = resolved[at].Gem! with { SupportGemIndex = (ushort)index } };
                        }
                    }
                }

                if (resolved.Count == 0) continue;

                var sockets = host.Item.Sockets.ToArray();
                if (offset >= sockets.Length)
                    throw new PobUnsupportedException($"{host.Type.Name} has no free socket for this group");
                int free = sockets.Length - offset;
                if (resolved.Count > free)
                {
                    // More gems than sockets: keep the enabled active gems, then the enabled supports, then the disabled
                    // ones, each in order, as many as fit, and name the ones left out. Match by index so duplicate
                    // identical gems never overflow the socket array.
                    var keep = Enumerable.Range(0, resolved.Count)
                        .OrderBy(i => (resolved[i].Parsed.Enabled ? 0 : 2) + (IsSupport(resolved[i].Parsed) ? 1 : 0))
                        .ThenBy(i => i).Take(free).ToHashSet();
                    var dropped = Enumerable.Range(0, resolved.Count).Where(i => !keep.Contains(i)).Select(i => resolved[i].Parsed.Name).ToArray();
                    int total = resolved.Count;
                    resolved = [.. resolved.Where((_, i) => keep.Contains(i))];
                    warnings.Add($"{slotName}: {host.Type.Name} has {free} free socket(s) for {total} gems; left out {string.Join(", ", dropped)}.");
                }
                var gems = resolved.Select(x => x.Gem!).ToArray();

                for (int i = 0; i < gems.Length; i++)
                {
                    if (sockets[offset + i].Colour == PobSocketColour.Abyss)
                        throw new ArgumentException("a skill gem cannot be placed in an Abyss socket");
                    sockets[offset + i] = sockets[offset + i] with { Gem = gems[i] };
                }

                equipped[slotName] = host with { Item = host.Item with { Sockets = sockets } };
                offsets[slotName] = offset + gems.Length;

                bool inactiveWeapon = host.Row is 14 or 15;
                if (build.UseSecondWeaponSet) inactiveWeapon = host.Row is 2 or 3;
                if (!inactiveWeapon && group.Enabled)
                {
                    foreach (var gem in gems.OfType<NativeItem>())
                        foreach (int effect in catalog.GemEffects(gem))
                            if (key <= 12 && effect >= 0 && effect < effectIds.Length && effectIds[effect] is { Length: > 0 } id
                                && !skillBar.ContainsValue(id))
                                skillBar[key++] = id;
                }
            }
            catch (PobUnsupportedException e)
            {
                warnings.Add($"Skipped skill group in {slotDisplay}: {e.Message}.");
            }
            catch (ArgumentException e)
            {
                errors.Add($"Skills ({slotDisplay}): {e.Message}");
            }
        }

        if (errors.Count > 0)
            throw new ArgumentException("PoB import contains invalid item or gem data:\n" + string.Join("\n", errors.Select(e => "- " + e)));

        var inventories = new Dictionary<byte, List<PobSavedPlacement>>();
        var summaries = new List<PobItemSummary>();
        uint next = 1;
        foreach (var entry in equipped.Values)
        {
            byte row = entry.Row;
            if (build.UseSecondWeaponSet)
                row = row switch { 2 => 14, 3 => 15, 14 => 2, 15 => 3, _ => row };
            if (!inventories.TryGetValue(row, out var placements))
                inventories[row] = placements = [];
            placements.Add(new PobSavedPlacement(next++, entry.X, 0, PobSaveConverter.ToSaved(entry.Item, catalog.Mods)));

            summaries.Add(new PobItemSummary(
                entry.Slot,
                entry.DisplayName,
                entry.Type.Name,
                entry.Item.Rarity.ToString(),
                entry.Item.Sockets.Count,
                entry.Item.Sockets.Count(s => s.Gem is not null),
                entry.Item.Corrupted,
                entry.Item.Synthesised,
                entry.Item.Vestigial,
                entry.ItemWarnings.Distinct().ToArray()));
        }

        return new Result(inventories, summaries, skillSummaries, warnings.Distinct().ToArray(), skillBar);
    }

    /// <summary>The support gems the client can imbue, by base type id: IndexableSupportGems' Index (1-based) for its
    /// SkillGems row.</summary>
    static Dictionary<string, int> LoadImbueIndexes(PobDataContext ctx) => ctx.Shared("imbue-indexes", static c =>
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!c.HasTable("IndexableSupportGems") || !c.HasTable("SkillGems") || !c.HasTable("BaseItemTypes")) return result;
        var gems = c.Table("SkillGems");
        var bases = c.Table("BaseItemTypes");
        foreach (var row in c.Table("IndexableSupportGems"))
            if (row.IntOrNull("SupportGem") is int gem && gem >= 0 && gem < gems.Count
                && gems[gem].IntOrNull("BaseItemTypesKey") is int b && b >= 0 && b < bases.Count
                && bases[b].Text("Id") is { Length: > 0 } id && row.IntOrNull("Index") is int index and > 0 and <= ushort.MaxValue)
                result.TryAdd(id, index);
        return result;
    });

    /// <summary>The support gem a 3.29 imbuedSupport attribute names: by its skill id (SupportSwiftAffliction) or its name.</summary>
    static string? ImbuedGemId(string value, PobDataContext ctx)
    {
        var effects = LoadEffectIds(ctx);
        foreach (var (type, variant) in ctx.Items.ObtainableGems)
            if (string.Equals(variant.Name, value, StringComparison.OrdinalIgnoreCase)
                || string.Equals(variant.Name, value + " Support", StringComparison.OrdinalIgnoreCase)
                || new[] { variant.Effect, variant.Effect2 }.Any(e => e >= 0 && e < effects.Length && effects[e] == value))
                return type.Id;
        return null;
    }

    static string[] LoadEffectIds(PobDataContext ctx) => ctx.Shared<string[]>("granted-effect-ids", static c =>
        c.HasTable("GrantedEffects")
            ? [.. c.Table("GrantedEffects").Select(r => r.Text("Id") ?? "")]
            : []);

    static void ValidateHands(Dictionary<string, Equipped> items, List<string> errors)
    {
        foreach (string suffix in new[] { "", " Swap" })
        {
            items.TryGetValue("Weapon 1" + suffix, out var main);
            items.TryGetValue("Weapon 2" + suffix, out var off);
            if (off is null) continue;
            bool twoHand = main?.Type.Class is "Staff" or "Warstaff" or "Two Hand Sword" or "Two Hand Axe" or "Two Hand Mace" or "FishingRod";
            if (twoHand || main?.Type.Class == "Bow" && off.Type.Class != "Quiver"
                || off.Type.Class == "Quiver" && main is not null && main.Type.Class != "Bow")
                errors.Add($"Weapon set{suffix}: {main?.Type.Name ?? "empty main hand"} and {off.Type.Name} cannot be equipped together");
        }
    }

    /// <summary>3.29's gem quality: 20% at most, 23% on a corrupted gem.</summary>
    internal const int MaxUncorruptedGemQuality = 20, MaxGemQuality = 23;

    /// <summary>The quality a socket of the gem's own colour adds to it.</summary>
    const int SameColourSocketQuality = 10;

    internal static NativeItem CreateGem(ParsedPobGem gem, PobDataContext ctx)
    {
        var catalog = ctx.Items;
        var matches = catalog.ObtainableGems
            .Where(x => string.IsNullOrWhiteSpace(gem.Name)
                || string.Equals(x.Variant.Name, gem.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.Variant.Name, gem.Name + " Support", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        bool renamed = false;
        if (gem.GemId is { Length: > 0 } id)
        {
            var byId = matches.Where(x => string.Equals(x.Type.Id, id, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (byId.Length == 0 && !string.IsNullOrWhiteSpace(gem.Name))
            {
                // A gem the client renamed keeps its metadata id (3.29: Minion Pact is Communion Support).
                byId = [.. catalog.ObtainableGems.Where(x => string.Equals(x.Type.Id, id, StringComparison.OrdinalIgnoreCase))];
                renamed = byId.Length > 0;
            }
            if (byId.Length == 0)
                throw new PobUnsupportedException($"gem '{gem.Name}' does not match '{id}' in this client's obtainable gem catalogue");
            matches = byId;
        }
        if (gem.VariantId is { Length: > 0 } variantId)
            matches = matches.Where(x => x.Variant.Id == variantId).ToArray();

        var effects = LoadEffectIds(ctx);
        if (gem.SkillId is { Length: > 0 } requiredSkill)
        {
            var bySkill = matches.Where(x => new[] { x.Variant.Effect, x.Variant.Effect2 }
                .Any(e => e >= 0 && e < effects.Length && effects[e] == requiredSkill)).ToArray();
            // A renamed gem's effect may be renamed too: its metadata id already chose it.
            if (bySkill.Length > 0 || !renamed) matches = bySkill;
        }

        if (matches.Length == 0)
            throw new PobUnsupportedException($"gem '{gem.Name}' is unavailable in this client's obtainable gem catalogue");

        var match = matches[0];
        var type = catalog.Gem(match.Type)!;
        if (gem.QualityId is { Length: > 0 } qualityId && qualityId != "Default")
            throw new PobUnsupportedException($"{gem.Name} uses unsupported historical quality '{qualityId}'");
        if (gem.Level < 1 || gem.Level > type.MaxLevel + 1)
            throw new ArgumentException($"{gem.Name} level {gem.Level} is outside the representable range 1..{type.MaxLevel + 1}");
        if (gem.Quality is < 0 or > MaxGemQuality)
            throw new ArgumentException($"{gem.Name} quality {gem.Quality} is outside the representable range 0..{MaxGemQuality}");

        return ItemCatalog.Create(match.Type, defenceBaseRoll: 0) with
        {
            GemVariant = match.Variant.Index,
            GemExperience = gem.Level > type.MaxLevel ? -1 : type.ExperienceFor(gem.Level),
            Quality = (byte)gem.Quality,
            Corrupted = type.IsVaal || gem.Level > type.MaxLevel || gem.Quality > MaxUncorruptedGemQuality,
        };
    }

    internal static (ItemCatalog.BaseType Type, NativeItem Item, string DisplayName) ParseItem(
        ParsedPobItem definition, PobDataContext ctx, List<string> warnings)
    {
        var catalog = ctx.Items;
        if (definition.HasAlternateVariants)
            throw new PobUnsupportedException("alternate item variants are not supported");

        var lines = definition.Text.Replace("\r", "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l != "--------")
            .ToArray();

        int pos = lines.FirstOrDefault()?.StartsWith("Item Class:", StringComparison.Ordinal) == true ? 1 : 0;
        bool relicItem = pos < lines.Length && lines[pos] == "Rarity: RELIC";
        if (pos >= lines.Length || !lines[pos].StartsWith("Rarity: ", StringComparison.Ordinal)
            || !Enum.TryParse<PobItemRarity>(relicItem ? "Unique" : lines[pos][8..], true, out var rarity)
            || !Enum.IsDefined(rarity))
            throw new ArgumentException("item text must start with a supported Rarity: NORMAL, MAGIC, RARE, or UNIQUE header");
        pos++;

        if (pos >= lines.Length) throw new ArgumentException("the item has no base name");
        string? title = rarity is PobItemRarity.Rare or PobItemRarity.Unique ? lines[pos++] : null;
        if (pos >= lines.Length) throw new ArgumentException("the item has no base name");
        string baseName = lines[pos++];

        if (baseName.StartsWith("Vestigial ", StringComparison.Ordinal))
            baseName = baseName["Vestigial ".Length..];

        var ordinary = catalog.OrdinaryBases;
        var bases = catalog.BasesNamed(baseName);
        if (bases.Length == 0 && Regex.Match(baseName, @"^(.+?) \([^)]*\)$") is { Success: true } plainBase)
            bases = ordinary.Where(t => string.Equals(t.Name, plainBase.Groups[1].Value, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (baseName is "Energy Blade One Handed" or "Energy Blade Two Handed")
            bases = ordinary.Where(t => t.Id.EndsWith(baseName == "Energy Blade One Handed" ? "/StormBladeOneHand" : "/StormBladeTwoHand", StringComparison.Ordinal)).ToArray();
        if (bases.Length == 0)
            bases = ordinary.Where(t => string.Equals(Plain(t.Name), Plain(baseName), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (bases.Length == 0 && rarity == PobItemRarity.Magic)
        {
            // A magic name is "<prefix> <base> of <suffix>": the base is never inside the suffix ("Cobalt Jewel of the
            // Leviathan" is no "The Leviathan" card).
            static bool InMagicName(string name, string baseType)
            {
                int at = name.IndexOf(baseType, StringComparison.OrdinalIgnoreCase);
                if (at < 0 || at > 0 && name[at - 1] != ' ') return false;
                string before = name[..at].TrimEnd(), after = name[(at + baseType.Length)..];
                return (after.Length == 0 || after.StartsWith(" of ", StringComparison.OrdinalIgnoreCase))
                    && !before.EndsWith(" of", StringComparison.OrdinalIgnoreCase) && !before.Equals("of", StringComparison.OrdinalIgnoreCase);
            }
            bases = ordinary.Where(t => InMagicName(baseName, t.Name)).ToArray();
            if (bases.Length > 0) bases = bases.Where(t => t.Name.Length == bases.Max(b => b.Name.Length)).ToArray();
        }
        if (bases.Length == 0)
            throw new PobUnsupportedException($"base '{baseName}' is unknown or unsupported in this client's data");

        if (bases.Length > 1 && bases.All(b => b.Class == "Tincture"))
        {
            var usable = ctx.Shared("tincture-base-rows", static c => c.HasTable("Tinctures")
                ? c.Table("Tinctures").Select(r => r.Int("BaseItem")).ToHashSet() : new HashSet<int>());
            bases = bases.Where(b => usable.Contains(b.Row)).ToArray();
            if (bases.Length != 1)
                throw new PobUnsupportedException($"{baseName}: the tincture catalogue does not identify a single usable base");
        }

        if (bases.Length > 1)
        {
            // PR #114: disambiguate shared base names (e.g. Greatwolf Talisman) via world.db unique_items.
            if (rarity == PobItemRarity.Unique && title is not null && ctx.Uniques.UniqueBases(title) is { Count: > 0 } named
                && bases.Where(b => named.Contains(b.Id)).ToArray() is { Length: > 0 } owned)
                bases = owned;

            // Disambiguate Two-Toned Boots and similar shared names using exported defence lines if present.
            if (bases.Length > 1)
            {
                bool hasArmour = lines.Skip(pos).Any(l => l.StartsWith("Armour:", StringComparison.Ordinal));
                bool hasEvasion = lines.Skip(pos).Any(l => l.StartsWith("Evasion:", StringComparison.Ordinal));
                bool hasEs = lines.Skip(pos).Any(l => l.StartsWith("Energy Shield:", StringComparison.Ordinal) || l.StartsWith("EnergyShield:", StringComparison.Ordinal));
                if (hasArmour || hasEvasion || hasEs)
                {
                    var matching = bases.Where(b => catalog.Defences(b) is { } d
                        && (!hasArmour || d.ArmourMax > 0)
                        && (!hasEvasion || d.EvasionMax > 0)
                        && (!hasEs || d.EnergyShieldMax > 0)).ToArray();
                    if (matching.Length > 0) bases = matching;
                }
            }

        }

        if (bases.Length == 1 && bases[0].Components.Contains("Transformed"))
            throw new PobUnsupportedException("transformed Energy Blade weapons omit calculated damage in PoB text and cannot be reconstructed offline");

        var item = new NativeItem(0, [], 0)
        {
            DefenceBaseRoll = NativeItem.MaximumDefenceBaseRoll,
            Rarity = rarity,
            RelicStyle = relicItem ? (byte)0 : null,
        };


        var rawMods = new List<ParsedMod>();
        var directMods = new List<(ItemMod Mod, bool Fractured, ModCatalog.Mod Source)>();
        // Affixes the export gives several independent rolls: their values are read from the item's own line instead.
        var fromText = new HashSet<string>(StringComparer.Ordinal);
        int implicitLines = 0, selectedVariant = definition.Variant ?? 1;
        string? catalyst = null;
        int? catalystQuality = null;
        bool hasImplicitMarker = false;
        int? exportedLevelRequirement = null;
        var percentile = new List<double>();
        var defenceDisplay = new Dictionary<string, int>();

        foreach (string raw in lines.Skip(pos))
        {
            if (definition.Variant is null && raw.StartsWith("Selected Variant: ", StringComparison.Ordinal))
            {
                selectedVariant = Number(raw[18..], "selected variant", 1, 10000);
                continue;
            }
        }

        foreach (string raw in lines.Skip(pos))
        {
            // Unique variants can carry the item flags too: "{variant:2}Corrupted" applies only to variant 2.
            if (raw.StartsWith('{') && ReadTags(raw, selectedVariant) is { Text: "Corrupted" or "Mirrored" } flagLine)
            {
                if (!flagLine.Flags.Contains("excluded"))
                    item = flagLine.Text == "Corrupted" ? item with { Corrupted = true } : item with { Mirrored = true };
                continue;
            }
            // Display-only lines: the catalyst's effect (its identity comes from Catalyst/CatalystQuality), the
            // Abyss jewel class tag, a tincture's base properties (written with the exporter's decimal separator) and a
            // flask's (duration, charges used and held).
            // Path of Building numbers them with the modifiers, so each keeps a disabled place for ModRange ids.
            if (raw == "Abyss" || DisplayOnly.IsMatch(raw))
            {
                rawMods.Add(new ParsedMod("", PobModSection.Explicit, false, false, false, 1, Enabled: false));
                continue;
            }
            if (raw == "Corrupted") { item = item with { Corrupted = true }; continue; }
            if (raw == "Mirrored") { item = item with { Mirrored = true }; continue; }
            if (raw.StartsWith("Requires Class ", StringComparison.Ordinal))
            {
                var allocated = Regex.Match(definition.Text, @"Allocates (.+?) if you have the matching modifier on Forbidden (?:Flame|Flesh)");
                if (title is not ("Forbidden Flame" or "Forbidden Flesh") || !allocated.Success)
                    throw new ArgumentException("a class restriction needs a native Forbidden jewel allocation");
                var classes = ctx.Shared("forbidden-class-restrictions", static c =>
                {
                    var chars = c.Table("Characters").Select(r => r.Text("Name") ?? "").ToArray();
                    var asc = c.Table("Ascendancy").Select(r => chars[r.Int("Character")]).ToArray();
                    return c.Table("PassiveSkills")
                        .Where(r => !r.IsNull("AscendancyKey"))
                        .GroupBy(r => r.Text("Name") ?? "")
                        .ToDictionary(g => g.Key, g => g.Select(r => asc[r.Int("AscendancyKey")]).ToHashSet());
                });
                if (!classes.TryGetValue(allocated.Groups[1].Value, out var allowed) || !allowed.Contains(raw[15..]))
                    throw new ArgumentException("the exported class restriction disagrees with its native ascendancy notable");
                continue;
            }
            if (raw is "Split" or "Fractured Item") continue;
            if (raw == "Synthesised Item") { item = item with { Synthesised = true }; continue; }
            if (raw.StartsWith("Rarity:", StringComparison.Ordinal))
                throw new ArgumentException("multiple item records in one item definition");

            int colon = raw.IndexOf(':');
            string field = colon < 0 ? "" : raw[..colon];
            string value = colon < 0 ? "" : raw[(colon + 1)..].Trim();

            if (field == "Item Level") { item = item with { ItemLevel = (byte)Number(value, field, 1, 100) }; continue; }
            if (field == "Radius")
            {
                string label = Regex.Match(value, @"^[A-Za-z ]+").Value.Replace(" ", "");
                int? radius = ctx.TableOrNull("PassiveJewelRadii")?.Where(r =>
                    string.Equals(r.Text("ID"), label, StringComparison.OrdinalIgnoreCase))
                    .Select(r => (int?)r.Int("Radius")).FirstOrDefault();
                if (radius.HasValue) item = item with { JewelRadius = radius };
                else if (!label.Equals("Variable", StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"{baseName}: unknown jewel radius '{value}'.");
                continue;
            }
            if (field == "Quality") { item = item with { Quality = (byte)Number(value.TrimEnd('%'), field, 0, 255) }; continue; }
            if (field is "LevelReq" or "Requires Level") { exportedLevelRequirement = Number(value, field, 0, 100); continue; }
            if (field == "Sockets")
            {
                if (!Regex.IsMatch(value, @"^[RGBWA](?:-[RGBWA])*(?: +[RGBWA](?:-[RGBWA])*)*$", RegexOptions.CultureInvariant))
                    throw new ArgumentException("socket groups must be colour letters separated by single links, for example R-G-B W-W");
                var colours = new List<PobSocketColour>();
                var links = new List<byte>();
                foreach (string word in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    int n = 0;
                    foreach (char c in word)
                    {
                        if (c == '-') continue;
                        colours.Add(c switch
                        {
                            'R' => PobSocketColour.Red,
                            'G' => PobSocketColour.Green,
                            'B' => PobSocketColour.Blue,
                            'W' => PobSocketColour.White,
                            'A' => PobSocketColour.Abyss,
                            _ => throw new ArgumentException($"unknown socket colour '{c}'"),
                        });
                        n++;
                    }
                    if (n > 0) links.Add((byte)n);
                }
                item = item with { Sockets = [.. colours.Select(c => new ItemSocket(c))], Links = links };
                continue;
            }
            if (field is "ArmourBasePercentile" or "EvasionBasePercentile" or "EnergyShieldBasePercentile" or "WardBasePercentile")
            {
                if (!double.TryParse(value, NumberStyles.Float, Invariant, out double p) || !double.IsFinite(p) || p < 0 || p > 1)
                    throw new ArgumentException($"invalid {field}");
                percentile.Add(p);
                continue;
            }
            if (field == "Implicits")
            {
                implicitLines = Number(value, field, 0, 255);
                hasImplicitMarker = true;
                continue;
            }
            if (field is "Prefix" or "Suffix")
            {
                var (text, flags, ranges) = ReadTags(value, selectedVariant);
                if (flags.Contains("excluded")) continue;
                if (flags.Any(f => f is not ("fractured" or "unscalable" or "unveiled" or "mutated")))
                    throw new PobUnsupportedException($"unsupported affix flags in '{raw}'");
                if (text == "None") continue;
                var mod = catalog.Mods.ById(text) ?? throw new PobUnsupportedException($"modifier '{text}' is absent from this client");
                if (mod.GenerationType != (field == "Prefix" ? 1 : 2))
                    throw new ArgumentException($"{text} is not a {field.ToLowerInvariant()}");
                if (ranges.Length > 1 && ranges.Any(r => r != ranges[0]))
                {
                    fromText.Add(text);
                    continue;
                }
                double range = ranges.Length == 0 ? 0.5 : FitRoll(ranges[0], text, warnings);
                directMods.Add((new ItemMod(PobModSection.Explicit, mod.Hash,
                    [.. mod.Stats.Select(s => checked((int)Math.Floor(s.Min + (s.Max - (double)s.Min) * range + 0.5)))]),
                    flags.Contains("fractured"), mod));
                continue;
            }
            if (field is "Unique ID" or "League" or "Crafted" or "Variant" or "Selected Variant" or "Source" or "Upgrade"
                or "Requirements" or "Item Class" or "Limited to")
                continue;
            if (field is "Intangibility" or "Memory Strands")
            {
                byte amount = checked((byte)Number(value.TrimEnd('%'), field, 0, field == "Intangibility" ? 100 : 255));
                item = field == "Intangibility" ? item with { Intangibility = amount } : item with { MemoryStrands = amount };
                continue;
            }
            if (raw.StartsWith("Foil Unique (", StringComparison.Ordinal) && raw.EndsWith(')'))
            {
                string style = raw[13..^1];
                var styles = ctx.Shared("relic-styles", static c =>
                {
                    var result = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
                    if (!c.HasTable("RelicItemEffectVariations")) return result;
                    var rows = c.Table("RelicItemEffectVariations");
                    for (int i = 0; i < rows.Count; i++)
                    {
                        var r = rows[i];
                        if (r.TextOrNull("Id") is { Length: > 0 } sid) result.TryAdd(sid, checked((byte)i));
                        if (r.TextOrNull("Description") is { Length: > 0 } desc) result.TryAdd(desc, checked((byte)i));
                    }
                    if (result.TryGetValue("Default_Foil", out byte defFoil))
                        result.TryAdd("Rainbow", defFoil);
                    return result;
                });
                if (!styles.TryGetValue(style, out byte variant))
                    throw new ArgumentException($"unknown native foil style '{style}'");
                item = item with { RelicStyle = variant };
                continue;
            }
            if (raw.EndsWith(" Item", StringComparison.Ordinal)
                && Enum.TryParse<PobItemInfluence>(raw[..^5], out var influence)
                && influence != PobItemInfluence.None)
            {
                item = item with { Influences = item.Influences | influence };
                continue;
            }
            if (raw == "Searing Exarch Item") { item = item with { Exarch = true }; continue; }
            if (raw == "Eater of Worlds Item") { item = item with { Eater = true }; continue; }
            if (field == "Catalyst") { catalyst = value; continue; }
            if (field == "CatalystQuality") { catalystQuality = Number(value, field, 0, 255); continue; }
            if (field is "Armour" or "Evasion" or "Energy Shield" or "EnergyShield" or "Ward")
            {
                defenceDisplay[field.Replace(" ", "")] = Number(value, field, 0, int.MaxValue);
                continue;
            }
            if (field is "Version" or "Selected Version"
                or "Cluster Jewel Skill" or "Cluster Jewel Node Count" or "Unreleased"
                || raw.Contains(" Alt Variant", StringComparison.Ordinal)
                || raw.StartsWith("Selected Variant Group", StringComparison.Ordinal))
                throw new PobUnsupportedException($"unsupported item property '{raw}'");

            // Newer Path of Building data can write the item's class ("Rune Dagger") as a line of its own. It still counts
            // in the export's modifier numbering.
            if (implicitLines <= 0 && ctx.Shared("item-class-names", static c => c.HasTable("ItemClasses")
                    ? c.Table("ItemClasses").SelectMany(r => new[] { r.TextOrNull("Id"), r.TextOrNull("Name") })
                        .OfType<string>().Where(n => n.Contains(' ')).ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal)).Contains(raw))
            {
                rawMods.Add(new ParsedMod("", PobModSection.Explicit, false, false, false, 1, Enabled: false));
                continue;
            }
            var (line, tags, rangeValues) = ReadTags(raw, selectedVariant);
            bool implicitSection = implicitLines-- > 0;
            if (tags.Contains("excluded"))
            {
                rawMods.Add(new ParsedMod("", Section(tags, implicitSection), false, false, false, 1, Enabled: false));
                continue;
            }
            // A custom modifier is one the build's author typed into Path of Building. It is imported when this client has
            // a modifier worded so (That Which Was Taken's charm modifiers are custom lines), and left out otherwise.
            bool custom = tags.Contains("custom");
            if (tags.Any(t => t is not ("crafted" or "fractured" or "implicit" or "enchant" or "scourge" or "prefix" or "suffix" or "custom"
                or "exarch" or "eater" or "modGroup" or "mutated" or "crucible" or "vestigial" or "unscalable" or "unveiled" or "synthesis")))
                throw new PobUnsupportedException($"unsupported modifier flags in '{raw}'");
            if (rangeValues.Length > 1)
                throw new ArgumentException($"multiple independent ranges in '{raw}'");

            double lineRange = rangeValues.Length == 0 ? 1 : FitRoll(rangeValues[0], line, warnings);
            PobModSection section = Section(tags, implicitSection);
            rawMods.Add(new ParsedMod(
                line,
                section,
                tags.Contains("fractured"),
                tags.Contains("crafted"),
                !custom && (tags.Contains("prefix") || tags.Contains("suffix")),
                lineRange,
                HasInlineRange: rangeValues.Length > 0,
                Eldritch: tags.Contains("exarch") ? 28 : tags.Contains("eater") ? 29 : null,
                Vestigial: tags.Contains("vestigial"),
                Mutated: tags.Contains("mutated") && rarity == PobItemRarity.Unique,
                Group: Tags.Matches(raw).FirstOrDefault(t => t.Groups[1].Value == "modGroup")?.Groups[2].Value,
                Unveiled: tags.Contains("unveiled"),
                Custom: custom,
                Crucible: tags.Contains("crucible")));

            if (tags.Contains("mutated") && rarity == PobItemRarity.Unique) item = item with { Foulborn = true, TaggedMutations = true };

            if (tags.Contains("vestigial")) item = item with { Vestigial = true };
            if (tags.Contains("synthesis")) item = item with { Synthesised = true };
        }

        if (implicitLines > 0)
            throw new ArgumentException("the Implicits count exceeds the modifier lines");

        var orderedMods = rawMods.OrderBy(m => m.Section switch
            { PobModSection.Enchant => 0, PobModSection.Scourge => 1, PobModSection.Implicit => 2, _ => 3 }).ToArray();
        var type = bases.Length == 1 ? bases[0] : ResolveLegacyBase(bases, orderedMods, definition, item, ctx, title, warnings);
        item = item with { TypeHash = type.Hash, Components = type.Components, VisualIdentity = type.VisualIdentity, Charges = type.MaxCharges };
        if (title is not null) item = NativeNames.WithName(item, title, ctx, warnings);
        var unique = title is null ? null : ctx.Uniques.Definition(title, type, item);
        item = item with
        {
            Foulborn = item.Foulborn || rarity == PobItemRarity.Unique && title!.StartsWith("Foulborn ", StringComparison.Ordinal),
            Mirrored = item.Mirrored || unique?.Mirrored == true,
        };

        if (bases.Length > 1 && type.Components.Contains("Transformed"))
            throw new PobUnsupportedException("transformed Energy Blade weapons omit calculated damage in PoB text and cannot be reconstructed offline");
        if (item.Sockets.Count > CurrencyEffects.SocketCapacity(item, type)
            && !(type.Class is "Quiver" or "Ring" or "Amulet" or "Belt" && type.Components.Contains("Sockets") && item.Sockets.Count <= 3))
        {
            if (type.Class is "Quiver" or "Ring" or "Amulet" or "Belt")
                throw new PobUnsupportedException($"special sockets on {type.Name} are not supported");
            throw new ArgumentException($"{type.Name} cannot hold the exported {item.Sockets.Count} sockets");
        }
        // Crafted (9), fossil (16, Delve: Hollow Fossil's abyssal socket) and Eldritch (28) affixes go on any item.
        foreach (var (_, _, mod) in directMods)
            if (mod.Domain != type.ModDomain && mod.Domain is not (9 or 16 or 28))
                throw new ArgumentException($"{mod.Id} is not an item modifier for {type.Name}");


        var catalysts = ctx.Shared("catalyst-quality-types", static c =>
        {
            var map = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            if (!c.HasTable("AlternateQualityTypes") || !c.HasTable("BaseItemTypes")) return map;
            var basesTable = c.Table("BaseItemTypes");
            var qualTable = c.Table("AlternateQualityTypes");
            for (int i = 0; i < qualTable.Count; i++)
            {
                var r = qualTable[i];
                if (!r.BoolOrFalse("IsCatalyst")) continue;
                int itemRow = r.IntOrNull("Item") ?? -1;
                if (itemRow >= 0 && itemRow < basesTable.Count && basesTable[itemRow].TextOrNull("Name") is { Length: > 0 } bName)
                    map.TryAdd(bName, checked((byte)i));
                if (r.TextOrNull("Description") is { Length: > 0 } desc)
                    map.TryAdd(desc, checked((byte)i));
            }
            return map;
        });
        // A catalyst this client lacks (a newer league's, such as Dextral) is treated as one the export does not name.
        if (catalyst is not null && catalystQuality is not null && !catalysts.ContainsKey(catalyst + " Catalyst"))
        {
            warnings.Add($"{type.Name}: this client has no {catalyst} Catalyst.");
            catalyst = null;
        }

        // PoB writes no "Catalyst:" line for a catalyst it cannot name. The rolls tell which one it is (below).
        int? unnamedCatalystQuality = catalyst is null ? catalystQuality : null;
        if (unnamedCatalystQuality is not null) catalystQuality = null;
        if (catalyst is not null || catalystQuality is not null)
        {
            byte? typeFromName = catalyst is not null && catalysts.TryGetValue(catalyst + " Catalyst", out byte named) ? named : null;
            if (catalyst is not null && typeFromName is null)
                throw new PobUnsupportedException($"unknown native catalyst '{catalyst}'");
            if (typeFromName is not byte qualityType || catalystQuality is null)
                throw new PobUnsupportedException($"{type.Name}: catalyst identity and quality must both map to this client's quality table");
            item = item with { Quality = checked((byte)catalystQuality.Value), AlternateQualityType = qualityType };
        }

        var baseMagnitudes = type.Class is "Ring" or "Amulet"
            ? ExplicitMagnitudes.FromBase(type) : default;
        var catalystDisplay = HeistModifierMagnitudes.For(item, catalog.Mods, ctx);
        var mods = directMods.Select(m => (m.Mod, m.Fractured)).ToList();
        var tinctureLines = new List<PobTinctures.Line>();
        var active = new List<ParsedMod>();
        int anoints = 0;
        var beyond = new List<(ItemMod Mod, string Text)>();
        int modIndex = 0;

        foreach (var rawMod in orderedMods)
        {
            double roll = definition.ModRanges.GetValueOrDefault(++modIndex, rawMod.Range);
            if (!rawMod.Enabled) continue;

            if (type.Components.Contains("Flask") && type.Class is not ("LifeFlask" or "ManaFlask" or "HybridFlask")
                && definition.ModRanges.Count > 0 && Ranges.IsMatch(rawMod.Text))
            {
                if (!rawMod.HasInlineRange)
                {
                    warnings.Add($"Skipped modifier on {type.Name}: legacy utility-flask roll needs an explicit range tag in its export.");
                    continue;
                }
                roll = rawMod.Range;
            }

            var line = rawMod with { Text = RollText(rawMod.Text, roll) };
            // Path of Building words the anointable flag of some uniques its own way.
            if (line.Text == "This item can be anointed by Cassia") line = line with { Text = "Can be Anointed" };
            if (OlderWording(line.Text, ctx.ModText) is { } older) line = line with { Text = older };
            if (line.Derived && directMods.Count > 0 && !ctx.ModText.IdsWithLine(line.Text).Any(fromText.Contains)) continue;
            if (line.Section == PobModSection.Enchant && line.Text.StartsWith("Allocates ", StringComparison.Ordinal))
            {
                string passive = line.Text["Allocates ".Length..];
                string id = anoints == 0 ? "GrantedPassive" : $"GrantedPassive{anoints + 1}";
                if (PobBuildImporter.GraphIdByName(ctx, passive, ascendancy: false, notable: true) is int graphId
                    && catalog.Mods.ById(id) is { } granted)
                {
                    mods.Add((new ItemMod(PobModSection.Enchant, granted.Hash, [graphId]), false));
                    anoints++;
                }
                else warnings.Add($"{type.Name}: could not import anointment '{passive}'.");
                continue;
            }
            if (type.Class == "Tincture")
            {
                tinctureLines.Add(new(line.Section, line.Text, line.Fractured, Ranges.Match(rawMod.Text)));
                continue;
            }
            active.Add(line);
        }

        if (type.Class == "Tincture")
        {
            if (type.Implicits is { Count: > 0 } && (!hasImplicitMarker
                || !item.Corrupted && !item.Synthesised && !tinctureLines.Any(l => l.Section == PobModSection.Implicit)))
                throw new PobUnsupportedException($"{type.Name}: missing tincture implicit values");
            mods.AddRange(PobTinctures.Resolve(type, item, title ?? baseName, tinctureLines,
                [.. directMods.Select(d => (d.Mod, d.Fractured))], catalog.Mods, unique));
        }

        // The Hungry Loop shows each consumed support only as its support line; the client's modifier for it also has
        // a "Has Consumed 1 Gem" line, so it never matches as worded. Its values are fixed.
        if (unique is not null && unique.Mods.Contains("ConsumesSupportGemsUnique"))
            foreach (var line in active.ToArray())
                if (line.Section == PobModSection.Explicit && ctx.ModText.IdsWithLine(line.Text)
                        .Where(id => id.StartsWith("HungryLoopSupportedBy", StringComparison.Ordinal))
                        .Select(catalog.Mods.ById).OfType<ModCatalog.Mod>().ToArray() is [var consumed])
                {
                    mods.Add((new ItemMod(PobModSection.Explicit, consumed.Hash, [.. consumed.Stats.Select(s => s.Min)]), false));
                    active.Remove(line);
                }

        // Subsume the Source keeps one modifier of each abyss jewel it consumed, up to four, and scales them.
        var consumedJewelMods = new List<ItemMod>();
        if (unique is not null && directMods.Count == 0 && unique.Mods.Contains("ConsumeAbyssJewelUnique__1"))
        {
            var explicitLines = active.Where(l => l.Section == PobModSection.Explicit);
            long magnitude = explicitLines.Select(l => Regex.Match(l.Text, @"^(\d+)% increased Explicit Modifier magnitudes$"))
                .Where(m => m.Success).Sum(m => (long)Number(m.Groups[1].Value, "explicit modifier magnitude", 0, int.MaxValue));
            var retained = explicitLines.Where(l => !l.Crafted && !l.Unveiled && !l.Mutated)
                .Select(l => (Line: l, Affixes: ctx.ModText.AbyssJewelAffixes(l.Text, catalog.Mods)))
                .Where(l => l.Affixes.Count > 0).ToArray();
            for (int i = 0; i < retained.Length; i++)
            {
                int limit = 4 - consumedJewelMods.Count - (retained.Length - 1 - i);
                if (ConsumedJewelMods(retained[i].Affixes, magnitude, limit) is not { } consumed) continue;
                consumedJewelMods.AddRange(consumed);
                mods.AddRange(consumed.Select(m => (m, false)));
                active.Remove(retained[i].Line);
            }
        }

        if (item.Influences != PobItemInfluence.None && ctx.HasTable("InfluenceTags"))
        {
            var influenceTags = ctx.Shared("item-influence-tags", static c =>
            {
                var tags = c.Table("Tags");
                return c.Table("InfluenceTags").Where(r => r.Int("Influence") is >= 0 and < 6)
                    .ToLookup(r => r.Int("ItemClass"), r => (Flag: (PobItemInfluence)(1 << r.Int("Influence")),
                        Tag: tags[r.Int("Tag")].Text("Id")!));
            });
            type = type with { Tags = type.Tags.Concat(influenceTags[type.ClassRow]
                .Where(t => item.Influences.HasFlag(t.Flag)).Select(t => t.Tag)).ToHashSet(StringComparer.Ordinal) };
        }

        // An older export can leave out "Searing Exarch Item" / "Eater of Worlds Item" and the {exarch}/{eater} tags. An
        // implicit line that only an Eldritch implicit words makes the item Eldritch; then its other implicit lines take
        // the Eldritch implicit worded like them too.
        // Eldritch implicits are only on helmets, body armours, gloves and boots.
        if (!item.Exarch && !item.Eater && rarity != PobItemRarity.Unique && type.Class is "Helmet" or "Body Armour" or "Gloves" or "Boots")
        {
            // Only what could be this item's implicit counts (a synthesis implicit too: exports leave that mark out as
            // well); an affix or another item's modifier worded alike does not.
            bool CouldBeImplicit(ModCatalog.Mod m) => m.GenerationType is 28 or 29 || type.Implicits?.Contains(m) == true
                || item.Corrupted && m.GenerationType == 5 || m.Id.StartsWith("SynthesisImplicit", StringComparison.Ordinal);
            var implicitGenerations = active.Where(l => l.Section == PobModSection.Implicit && l.Eldritch is null)
                .Select(l => ctx.ModText.IdsWithLine(l.Text).Select(catalog.Mods.ById).OfType<ModCatalog.Mod>()
                    .Where(CouldBeImplicit).Select(m => m.GenerationType).ToHashSet()).ToArray();
            if (implicitGenerations.Any(g => g.Count > 0 && g.All(x => x is 28 or 29)))
            {
                item = item with
                {
                    Exarch = implicitGenerations.Any(g => g.Contains(28)),
                    Eater = implicitGenerations.Any(g => g.Contains(29)),
                };
                warnings.Add($"{type.Name}: its implicits are Eldritch " +
                    $"({(item.Exarch ? "Searing Exarch" : "")}{(item.Exarch && item.Eater ? ", " : "")}{(item.Eater ? "Eater of Worlds" : "")}), " +
                    "which the export does not mark; imported as such.");
            }
        }

        var texts = active.Select(l => new ModText.Line(l.Section, l.Text, l.Eldritch, l.Vestigial,
            l.Crafted, l.Fractured, l.Mutated, l.Group, l.Unveiled, l.Crucible)).ToArray();
        bool canBeReflected = rarity == PobItemRarity.Rare && type.Class is "Ring" or "Amulet";
        bool reflected = canBeReflected && item.Mirrored;
        // Trust an exported flag. Only infer a missing one on a plausible Mist target.
        bool inferReflection = canBeReflected && !reflected && !item.NativeMods && directMods.Count == 0
            && item.Influences == PobItemInfluence.None && !item.Exarch && !item.Eater && !item.Corrupted && !item.Synthesised;
        var modText = reflected ? ctx.ReflectedModText : ctx.ModText;
        long unveiledMagnitude = 0;
        IReadOnlyList<ModText.Found> found = texts.Length == 0 ? [] : modText.Resolve(texts, type, item, catalog.Mods, unique,
            reflected || baseMagnitudes != default || catalystDisplay is not null ? ScoreNativeRoll : null);
        // An unnamed catalyst is told by the matched rolls; then match again on native rolls.
        if (unnamedCatalystQuality is int unnamedQuality && found.Count > 0)
        {
            var inferred = WithInferredCatalyst(item with { Mods = [.. mods.Select(m => m.Mod), .. found.Select(f => f.Mod)] },
                unnamedQuality, type, catalog, ctx, baseMagnitudes, directMods.Select(d => d.Mod), warnings,
                reflected || inferReflection && found.Any(f => f.OutsideRoll && IsReversedAffix(f.Mod)));
            if (inferred.AlternateQualityType is not null)
            {
                item = item with { Quality = inferred.Quality, AlternateQualityType = inferred.AlternateQualityType };
                catalystDisplay = HeistModifierMagnitudes.For(item, catalog.Mods, ctx);
                found = modText.Resolve(texts, type, item, catalog.Mods, unique, ScoreNativeRoll);
            }
        }
        // A Heist or talisman enchantment that scales modifier magnitudes is only known once the lines are matched.
        // Match again on native rolls, or a scaled roll can pick a tier that never had that value.
        if (catalystDisplay is null && found.Count > 0
            && HeistModifierMagnitudes.For(item with { Mods = [.. found.Select(f => f.Mod)] }, catalog.Mods, ctx) is { } scaled)
        {
            catalystDisplay = scaled;
            found = modText.Resolve(texts, type, item, catalog.Mods, unique, ScoreNativeRoll);
        }
        // Cane of Kulemak scales its own unveiled modifiers: match again on their native rolls.
        unveiledMagnitude = item.Rarity == PobItemRarity.Unique && directMods.Count == 0
            ? found.Sum(f => catalog.Mods.ByHash(f.Mod.Hash) is { } row
                ? row.Stats.Select((s, i) => s.Name == "unveiled_mod_effect_+%" ? (long)f.Mod.Values[i] : 0).Sum() : 0)
            : 0;
        if (unveiledMagnitude != 0)
            found = modText.Resolve(texts, type, item, catalog.Mods, unique, ScoreNativeRoll, scaledUnveils: true);
        if (inferReflection)
        {
            var ordinaryLines = found.Where(f => !f.OutsideRoll).SelectMany(f => f.Lines).ToHashSet();
            bool NeedsReflection(int i) => texts[i].Section == PobModSection.Explicit && !ordinaryLines.Contains(i);
            if (Enumerable.Range(0, texts.Length).Any(NeedsReflection))
            {
                var reflectedMatches = ctx.ReflectedModText.Resolve(texts, type, item, catalog.Mods, unique, ScoreReflectedRoll);
                if (reflectedMatches.Any(f => f.Lines.All(NeedsReflection) && IsReversedAffix(f.Mod))
                    || item.Sockets.Count == 0 && HasThreeAmplifiedAffixes(ordinaryLines))
                {
                    item = item with { Mirrored = true };
                    reflected = true;
                    found = reflectedMatches;
                }
            }
        }
        var covered = found.SelectMany(f => f.Lines).ToHashSet();
        // What the strict match left: a crafted modifier without its tag, the base's implicit among the explicit lines,
        // a line newer Path of Building data words with another value.
        int[] left = [.. Enumerable.Range(0, active.Count).Where(i => !covered.Contains(i))];
        var loose = left.Length == 0 ? [] : modText.ResolveLoose([.. left.Select(i => texts[i])], type, item, catalog.Mods, unique)
            .Select(f => f with { Lines = [.. f.Lines.Select(i => left[i])] }).ToArray();
        foreach (var match in loose)
        {
            covered.UnionWith(match.Lines);
            string worded = string.Join(", ", match.Lines.Select(i => texts[i].Text));
            if (match.Added is { Count: > 0 } added)
                warnings.Add($"{type.Name}: imported '{worded}' as {catalog.Mods.ByHash(match.Mod.Hash)?.Id}, which in this client " +
                    $"also grants {string.Join(", ", added.Select(a => $"'{a}'"))} (at its lowest roll; the export does not show it).");
            else if (!match.Lines.All(i => active[i].Custom))
                warnings.Add($"{type.Name}: imported '{worded}' as {catalog.Mods.ByHash(match.Mod.Hash)?.Id}, " +
                    (match.Mod.Section == PobModSection.Implicit && match.Lines.All(i => active[i].Section == PobModSection.Explicit)
                        ? "an implicit modifier the export lists among the explicit ones." : "the closest modifier this client has."));
        }
        foreach (var match in found.Concat(loose))
        {
            mods.Add((match.Mod, active[match.Lines[0]].Fractured));
            if (match.OutsideRoll)
                beyond.Add((match.Mod, string.Join(", ", match.Lines.Select(i => texts[i].Text))));
            foreach (int i in match.Lines.Where(i => active[i].Custom))
                warnings.Add($"Imported the custom modifier '{texts[i].Text}' as {catalog.Mods.ByHash(match.Mod.Hash)?.Id}: " +
                    "the build's author added it in Path of Building.");
        }
        for (int i = 0; i < active.Count; i++)
        {
            if (covered.Contains(i)) continue;
            if (active[i].Custom)
            {
                warnings.Add($"Left out the custom modifier '{texts[i].Text}': the build's author added it in Path of Building, " +
                    "and this client has no modifier worded so.");
                continue;
            }
            try { mods.Add((ResolveMod(active[i], type, item, catalog, texts[i], unique), active[i].Fractured)); }
            catch (PobUnsupportedException e) { warnings.Add($"Skipped modifier on {type.Name}: {e.Message}."); }
        }

        if (!hasImplicitMarker && type.Implicits is { Count: > 0 })
            throw new ArgumentException("the export omits its implicit modifier values; re-save the item in PoB");

        if (baseMagnitudes != default && type.Implicits is { } implicits)
            foreach (var implicitMod in implicits.Where(ExplicitMagnitudes.IsFixedBaseModifier))
                if (!mods.Any(m => m.Mod.Section == PobModSection.Implicit && m.Mod.Hash == implicitMod.Hash))
                    mods.Add((new ItemMod(PobModSection.Implicit, implicitMod.Hash, [.. implicitMod.Stats.Select(s => s.Min)]), false));

        item = item with
        {
            Mods = [.. mods.Where(m => m.Fractured).Concat(mods.Where(m => !m.Fractured)).Select(m => m.Mod)],
            FracturedCount = checked((byte)mods.Count(m => m.Fractured && m.Mod.Section == PobModSection.Explicit)),
        };
        // PR #114: invert catalyst quality and Heist/talisman enchantment/implicit magnitude scaling.
        var nativeRolls = new Dictionary<ItemMod, ItemMod>(ReferenceEqualityComparer.Instance);
        var shown = HeistModifierMagnitudes.For(item, catalog.Mods, ctx);
        // Pairs are reconstructed in display units, so a Heist base's own magnitude is part of the display.
        var splitDisplay = SplitDisplay(shown);
        var reconstructed = new HashSet<ItemMod>(consumedJewelMods, ReferenceEqualityComparer.Instance);
        if (item.Rarity == PobItemRarity.Rare && !reflected && directMods.Count == 0)
        {
            var natural = found.Where(IsNatural).ToArray();
            foreach (var match in natural.Where(f => f.OutsideRoll))
            {
                if (!item.Mods.Any(m => ReferenceEquals(m, match.Mod))) continue;
                // Try the hybrid alone first. Two hybrids with one shared stat can leave
                // a separate companion line, represented by another provisional affix.
                var companions = natural.Select(f => f.Mod).Where(m => !ReferenceEquals(m, match.Mod)
                    && item.Mods.Any(current => ReferenceEquals(current, m))).Cast<ItemMod?>().Prepend(null);
                foreach (var other in companions)
                {
                    if (SplitAffixes(item, type, catalog.Mods, match.Mod, other, splitDisplay) is not { } pair) continue;
                    item = item with { Mods = [.. item.Mods.Where(m => !ReferenceEquals(m, other)).SelectMany(m =>
                        ReferenceEquals(m, match.Mod) ? new[] { pair.First, pair.Second } : [m])] };
                    reconstructed.Add(pair.First);
                    reconstructed.Add(pair.Second);
                    beyond.RemoveAll(entry => ReferenceEquals(entry.Mod, match.Mod) || ReferenceEquals(entry.Mod, other));
                    warnings.Add($"{type.Name}: reconstructed {catalog.Mods.ByHash(pair.First.Hash)!.Id} and {catalog.Mods.ByHash(pair.Second.Hash)!.Id} from the exported totals. The original individual rolls are unknown.");
                    break;
                }
                if (shown is null && item.Mods.Any(m => ReferenceEquals(m, match.Mod))
                    && ExactAffixTier(match.Mod, item.ItemLevel, catalog.Mods, type) is { } tier)
                {
                    item = item with { Mods = [.. item.Mods.Select(m => ReferenceEquals(m, match.Mod)
                        ? m with { Hash = tier.Hash } : m)] };
                    beyond.RemoveAll(entry => ReferenceEquals(entry.Mod, match.Mod));
                }
            }
        }
        // A unique such as Subsume the Source scales its other explicit modifiers itself.
        long ownMagnitude = baseMagnitudes == default && item.Rarity == PobItemRarity.Unique && directMods.Count == 0
            ? item.Mods.Where(m => m.Section == PobModSection.Explicit).Sum(m => catalog.Mods.ByHash(m.Hash) is { } row
                ? row.Stats.Select((s, i) => s.Name == ExplicitMagnitudes.ExplicitEffect && i < m.Values.Count ? (long)m.Values[i] : 0).Sum()
                : 0)
            : 0;
        if (!item.NativeMods && (shown is not null || baseMagnitudes != default || ownMagnitude != 0 || unveiledMagnitude != 0))
        {
            var exact = new HashSet<ItemMod>(directMods.Select(d => d.Mod), ReferenceEqualityComparer.Instance);
            foreach (var mod in item.Mods)
                if (!exact.Contains(mod) && !reconstructed.Contains(mod) && catalog.Mods.ByHash(mod.Hash) is { } row)
                {
                    long effect = AffixEffect(mod, row);
                    if (mod.Section == PobModSection.Explicit && !ExplicitMagnitudes.IsMagnitudeModifier(row)) effect += ownMagnitude;
                    nativeRolls[mod] = NativeRoll(mod, row, shown, effect, type.Name, warnings);
                }
            item = item with { Mods = [.. item.Mods.Select(m => nativeRolls.GetValueOrDefault(m, m))] };
        }

        foreach (var (mod, text) in beyond)
        {
            if (catalog.Mods.ByHash(mod.Hash) is not { } row
                // A cluster jewel's passive count is rewritten from its enchantment afterwards (FixClusterEnchant).
                || row.Stats.Any(s => s.Name == "local_jewel_expansion_passive_node_count"))
                continue;

            var native = nativeRolls.GetValueOrDefault(mod, mod);
            bool volatileVaal = item.Corrupted && item.Rarity == PobItemRarity.Unique && mod.Section == PobModSection.Explicit;
            if (RollDistance(native, row, reflected, volatileVaal) > 0)
                warnings.Add(reflected && CanReflectAffix(mod, row)
                    ? $"{type.Name}: kept a value beyond the Reflecting Mist roll of '{text}'."
                    : $"{type.Name}: kept a value beyond the native roll of '{text}'.");
        }

        if (baseMagnitudes == default && ownMagnitude == 0 && !item.NativeMods && directMods.Count == 0 && item.Mods.Any(m => catalog.Mods.ByHash(m.Hash) is { } row
            && row.Stats.Select((s, i) => (Id: s.Name, Value: m.Values[i])).Any(s => s.Value != 0
                && s.Id is "local_explicit_mod_effect_+%" or "local_prefix_mod_effect_+%" or "local_suffix_mod_effect_+%")))
            throw new PobUnsupportedException($"{type.Name}: the export shows already-scaled affixes; original rolls cannot be recovered safely from PoB text without applying modifier magnitudes twice");

        item = WithHiddenDefenceMod(item, type, title, catalog.Mods);

        if (percentile.Count > 0)
            item = item with { DefenceBaseRoll = (byte)Math.Floor(percentile.Average() * NativeItem.MaximumDefenceBaseRoll + 0.5) };

        if (defenceDisplay.Count > 0)
        {
            var expectedDefences = new Dictionary<string, int>(defenceDisplay);
            var ownDefences = ItemModStats.Local(item, catalog.Mods, ctx);
            if (ownDefences.GetValueOrDefault("local_no_energy_shield") != 0
                || ownDefences.GetValueOrDefault("local_unique_tabula_rasa_no_requirement_or_energy_shield") != 0)
                expectedDefences["EnergyShield"] = 0;

            if (catalog.Defences(type) is not { } defences)
                throw new ArgumentException($"{type.Name} exports defences but its native armour data is unavailable");

            bool Matches(byte roll)
            {
                var values = ItemDefences.Calculate(item, defences, catalog.Mods, ctx, roll);
                return expectedDefences.All(kv => kv.Value == (kv.Key == "Armour" ? values.Armour
                    : kv.Key == "Evasion" ? values.Evasion
                    : kv.Key == "Ward" ? ItemDefences.Ward(item, defences, catalog.Mods, ctx, roll)
                    : values.EnergyShield));
            }

            var possible = Enumerable.Range(0, NativeItem.MaximumDefenceBaseRoll + 1)
                .Select(n => (byte)n)
                .Where(Matches)
                .OrderBy(n => Math.Abs(n - item.DefenceBaseRoll))
                .ToArray();
            if (possible.Length > 0)
                item = item with { DefenceBaseRoll = possible[0] };
            else
                warnings.Add($"{type.Name}: exported defence totals could not be matched to a single base roll; kept base roll {item.DefenceBaseRoll}.");
        }


        if (exportedLevelRequirement is int required) item = item with { RequiredLevel = required };

        string displayName = string.IsNullOrWhiteSpace(title) ? type.Name : title;
        return (type, item, displayName);

        bool IsNatural(ModText.Found f) => f.Mod.Section == PobModSection.Explicit && f.Lines.All(i =>
            !active[i].Crafted && !active[i].Unveiled && !active[i].Fractured && active[i].Group is null)
            && catalog.Mods.ByHash(f.Mod.Hash) is { Domain: not 9 } row
            // A companion line can match a non-affix until we reconstruct the hybrid.
            && (row.GenerationType is 1 or 2 || f.OutsideRoll);

        ItemModStats.ModifierValueRule? SplitDisplay(ItemModStats.ModifierValueRule? display) =>
            baseMagnitudes == default ? display
                : (m, row, i, _) => DisplayValue(m, row, i, display, baseMagnitudes.For(PobModSection.Explicit, row));

        bool HasThreeAmplifiedAffixes(IReadOnlySet<int> ordinaryLines)
        {
            var oversized = found.Where(f => f.OutsideRoll && !f.Lines.Any(ordinaryLines.Contains)
                && catalog.Mods.ByHash(f.Mod.Hash) is { } row && IsReflectionEvidence(f.Mod, row)
                && NativeAffixRoll(f.Mod, row).Values.Zip(row.Stats).Any(pair => pair.Second.Scalable
                    && Math.Min(pair.Second.Min, pair.Second.Max) > 0 && pair.First > Math.Max(pair.Second.Min, pair.Second.Max)))
                .DistinctBy(f => f.Mod.Hash).ToArray();
            if (oversized.Length < 3) return false;

            // A reflected item skips ordinary reconstruction below. First exclude totals
            // that a pair of natural affixes or an exact tier can already explain.
            var candidate = item with { Mods = [.. found.Select(f => f.Mod)] };
            var display = SplitDisplay(catalystDisplay);
            var natural = found.Where(IsNatural).Select(f => f.Mod).ToArray();
            bool Explained(ModText.Found f) => IsNatural(f) &&
                (catalystDisplay is null && ExactAffixTier(f.Mod, item.ItemLevel, catalog.Mods, type) is not null
                || natural.Where(m => !ReferenceEquals(m, f.Mod)).Cast<ItemMod?>().Prepend(null)
                    .Any(other => SplitAffixes(candidate, type, catalog.Mods, f.Mod, other, display) is not null));
            return oversized.Where(f => !Explained(f)).Take(3).Count() == 3;
        }

        bool IsReversedAffix(ItemMod mod)
        {
            if (catalog.Mods.ByHash(mod.Hash) is not { } row || !IsReflectionEvidence(mod, row))
                return false;

            return row.Stats.Zip(mod.Values).Any(pair => pair.First.Scalable
                && (pair.First.Min > 0 && pair.First.Max > 0 && pair.Second < 0
                    || pair.First.Min < 0 && pair.First.Max < 0 && pair.Second > 0));
        }

        bool IsReflectionEvidence(ItemMod mod, ModCatalog.Mod row) =>
            CanReflectAffix(mod, row)
            && (row.FitsCraft(type.ClassRow) || (row.Domain == type.ModDomain || row.Domain == 28)
                && (row.EssenceOnly ? modText.EssenceMods(type).Contains(row.Row) : row.FitsAffixTags(type.Tags)))
            && (item.ItemLevel == 1 || row.Level <= item.ItemLevel);

        long AffixEffect(ItemMod mod, ModCatalog.Mod row) => baseMagnitudes.For(mod.Section, row)
            + (mod.Section == PobModSection.Explicit && row.Domain == 28 ? unveiledMagnitude : 0);

        ItemMod NativeAffixRoll(ItemMod mod, ModCatalog.Mod row) =>
            NativeRoll(mod, row, catalystDisplay, AffixEffect(mod, row), type.Name, warnings: null);

        (bool Outside, double Distance) ScoreNativeRoll(ItemMod mod, ModCatalog.Mod row) => ScoreRoll(mod, row, reflected);
        (bool Outside, double Distance) ScoreReflectedRoll(ItemMod mod, ModCatalog.Mod row) => ScoreRoll(mod, row, allowReflection: true);

        (bool Outside, double Distance) ScoreRoll(ItemMod mod, ModCatalog.Mod row, bool allowReflection)
        {
            long effect = AffixEffect(mod, row);
            var native = NativeAffixRoll(mod, row);
            double outsideBy = RollDistance(native, row, allowReflection);
            double distance = outsideBy;
            for (int i = 0; i < native.Values.Count && i < row.Stats.Count; i++)
            {
                int roll = native.Values[i];
                distance += Math.Abs((long)(DisplayValue(native, row, i, catalystDisplay, effect) ?? roll) - mod.Values[i]);
            }
            return (outsideBy != 0, distance);
        }
    }

    static bool CanReflectAffix(ItemMod mod, ModCatalog.Mod row) =>
        mod.Section == PobModSection.Explicit && row is
            { GenerationType: 1 or 2, Domain: 1 or 9 or 28, Unscalable: false, GrantedEffects: 0 }
        && row.Stats.Any(stat => stat.Scalable);

    static double RollDistance(ItemMod mod, ModCatalog.Mod row, bool allowReflection, bool volatileVaal = false)
    {
        double ordinary = Distance(scale: false, invert: false);
        if (ordinary == 0 || !allowReflection || !CanReflectAffix(mod, row)) return ordinary;
        return Math.Min(Distance(scale: true, invert: false), Distance(scale: true, invert: true));

        double Distance(bool scale, bool invert)
        {
            double distance = 0;
            for (int i = 0; i < mod.Values.Count && i < row.Stats.Count; i++)
            {
                var stat = row.Stats[i];
                if (volatileVaal && VolatileVaalRoll(row, i, mod.Values[i])) continue;
                long low = Math.Min(stat.Min, stat.Max), high = Math.Max(stat.Min, stat.Max);
                if (scale && stat.Scalable)
                {
                    // Reported 3.29 currency ceiling. The export does not identify the original
                    // tier's roll or the exact multiplier, so use the native range as the lower bound.
                    const decimal maximumReflectionMultiplier = 1.596m;
                    if (low < 0) low = (long)decimal.Ceiling(low * maximumReflectionMultiplier);
                    if (high > 0) high = (long)decimal.Floor(high * maximumReflectionMultiplier);
                    if (invert) (low, high) = (-high, -low);
                }
                distance += Math.Max(0, Math.Max(low - mod.Values[i], mod.Values[i] - high));
            }
            return distance;
        }
    }

    // PoB's character export sums identical stats across natural affixes. A companion
    // line (e.g. stun recovery) can identify a hybrid without identifying its exact rolls.
    // PoB can export a tier that does not normally roll on this base. Only use it
    // when the unscaled value identifies one tier in the same natural affix family.
    static ModCatalog.Mod? ExactAffixTier(ItemMod mod, int itemLevel, ModCatalog mods, ItemCatalog.BaseType type)
    {
        if (mods.ByHash(mod.Hash) is not { Stats.Count: 1, Families.Count: 1, Influence: PobItemInfluence.None } source
            || source.Domain != type.ModDomain || source.EssenceOnly || source.WeightFor(type.Tags) <= 0)
            return null;

        int value = mod.Values[0];
        var matches = mods.All.Where(m => m.Domain == source.Domain && m.GenerationType == source.GenerationType
            && m.Influence == source.Influence && m.ModType == source.ModType && m.Level <= itemLevel
            && m.Families.Count == 1 && m.Families[0] == source.Families[0]
            && m.Stats.Count == 1 && m.Stats[0].Id == source.Stats[0].Id
            && value >= Math.Min(m.Stats[0].Min, m.Stats[0].Max) && value <= Math.Max(m.Stats[0].Min, m.Stats[0].Max))
            .Take(2).ToArray();
        return matches is [var tier] && !tier.EssenceOnly && tier.SpawnWeights.Any(w => w.Weight > 0) ? tier : null;
    }

    static (ItemMod First, ItemMod Second)? SplitAffixes(NativeItem item, ItemCatalog.BaseType type,
        ModCatalog mods, ItemMod merged, ItemMod? companion, ItemModStats.ModifierValueRule? shown)
    {
        if (mods.ByHash(merged.Hash) is not { GenerationType: 1 or 2 } original) return null;
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        bool Read(ItemMod mod)
        {
            if (mods.ByHash(mod.Hash) is not { } row || row.Stats.Count != mod.Values.Count) return false;
            for (int i = 0; i < row.Stats.Count; i++)
                if (!totals.TryAdd(row.Stats[i].Name, mod.Values[i])) return false;
            return true;
        }
        // Identical stats on distinct exported lines already have separate rolls.
        if (!Read(merged) || companion is not null && !Read(companion)) return null;

        var occupied = item.Mods.Where(m => m.Section == PobModSection.Explicit
            && !ReferenceEquals(m, merged) && !ReferenceEquals(m, companion))
            .Select(m => mods.ByHash(m.Hash)).OfType<ModCatalog.Mod>().ToArray();
        int Free(int generation)
        {
            string affix = generation == 1 ? "prefixes" : "suffixes";
            int limit = type.Class is "Jewel" or "AbyssJewel" ? 2 : 3;
            foreach (var mod in item.Mods)
            {
                if (mods.ByHash(mod.Hash) is not { } row) continue;
                for (int i = 0; i < row.Stats.Count; i++)
                    if (row.Stats[i].Name == $"local_maximum_{affix}_allowed_+" || row.Stats[i].Name == $"local_hidden_maximum_{affix}_allowed_+")
                        limit += mod.Values[i];
            }
            return limit - occupied.Count(m => m.GenerationType == generation);
        }
        int prefixes = Free(1), suffixes = Free(2);
        var eligible = mods.All.Where(m => (m.Domain == type.ModDomain || m.Domain == 28) && m.GenerationType is 1 or 2
            && m.Level <= item.ItemLevel && m.FitsAffixTags(type.Tags) && item.Influences.HasFlag(m.Influence)
            && m.Stats.Count > 0 && m.Stats.All(s => totals.ContainsKey(s.Name))
            && m.Stats.DistinctBy(s => s.Name).Count() == m.Stats.Count
            && !occupied.Any(other => other.Id == m.Id || other.Families.Intersect(m.Families).Any()))
            .OrderByDescending(m => m.Id == original.Id)
            .ThenByDescending(m => m.Families.Intersect(original.Families).Any())
            .ThenByDescending(m => m.Stats.Count).ThenBy(m => m.ElevatedInfluenceTags is not null)
            .ThenByDescending(m => m.Level).ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToArray();

        int Display(ModCatalog.Mod row, int i, int value)
        {
            if (shown is null) return value;
            var values = new int[row.Stats.Count];
            values[i] = value;
            return shown(new ItemMod(PobModSection.Explicit, row.Hash, values), row, i, 0) ?? value;
        }
        int? Roll(ModCatalog.Mod row, int i, long target)
        {
            var stat = row.Stats[i];
            int lo = Math.Min(stat.Min, stat.Max), hi = Math.Max(stat.Min, stat.Max);
            if (shown is null) return target >= lo && target <= hi ? (int)target : null;
            bool increasing = Display(row, i, lo) <= Display(row, i, hi);
            while (lo < hi)
            {
                int mid = (int)(lo + ((long)hi - lo) / 2);
                int value = Display(row, i, mid);
                if (increasing ? value < target : value > target) lo = mid + 1;
                else hi = mid;
            }
            return Display(row, i, lo) == target ? lo : null;
        }

        // Test in display units: a catalyst or a Heist enchant can by itself
        // explain an apparently oversized native roll.
        bool FitsSingle(ModCatalog.Mod row) => row.Stats.Count == original.Stats.Count
            && row.Stats.Select((s, i) => original.Stats.Any(o => o.Name == s.Name) && Roll(row, i, totals[s.Name]).HasValue).All(x => x);
        if (FitsSingle(original) || eligible.Any(FitsSingle)) return null;

        // Prefer ordinary pairs. Both the Mist check and reconstruction use the same fallback.
        return FindPair(withUnveil: false) ?? (eligible.Any(m => m.Domain == 28) ? FindPair(withUnveil: true) : null);

        (ItemMod First, ItemMod Second)? FindPair(bool withUnveil)
        {
            for (int a = 0; a < eligible.Length; a++)
            for (int b = a + 1; b < eligible.Length; b++)
            {
                var left = eligible[a];
                var right = eligible[b];
                if ((left.Domain == 28 || right.Domain == 28) != withUnveil) continue;
                int neededPrefixes = (left.GenerationType == 1 ? 1 : 0) + (right.GenerationType == 1 ? 1 : 0);
                if (neededPrefixes > prefixes || 2 - neededPrefixes > suffixes || left.Families.Intersect(right.Families).Any()) continue;
                if (TryPair(left, right) is { } pair) return pair;
            }
            return null;
        }

        static int IndexOf(ModCatalog.Mod row, string name)
        {
            for (int i = 0; i < row.Stats.Count; i++)
                if (row.Stats[i].Name == name) return i;
            return -1;
        }

        (ItemMod First, ItemMod Second)? TryPair(ModCatalog.Mod left, ModCatalog.Mod right)
        {
            var leftValues = new int[left.Stats.Count];
            var rightValues = new int[right.Stats.Count];
            bool overlap = false;
            foreach (var (name, value) in totals)
            {
                int i = IndexOf(left, name), j = IndexOf(right, name);
                if (i < 0 && j < 0) return null;
                if (i < 0)
                {
                    if (Roll(right, j, value) is not int roll) return null;
                    rightValues[j] = roll;
                }
                else if (j < 0)
                {
                    if (Roll(left, i, value) is not int roll) return null;
                    leftValues[i] = roll;
                }
                else
                {
                    if (!left.Stats[i].Scalable || !right.Stats[j].Scalable) return null;
                    var shared = left.Stats[i];
                    long roll = Math.Min(shared.Min, shared.Max);
                    long maximum = Math.Max(shared.Min, shared.Max);
                    for (; roll <= maximum; roll++)
                    {
                        if (Roll(right, j, (long)value - Display(left, i, (int)roll)) is not int remainder) continue;
                        leftValues[i] = (int)roll;
                        rightValues[j] = remainder;
                        break;
                    }
                    if (roll > maximum) return null;
                    overlap = true;
                }
            }
            if (!overlap) return null;
            return (new(PobModSection.Explicit, left.Hash, leftValues), new(PobModSection.Explicit, right.Hash, rightValues));
        }
    }

    /// <summary>Whether a Volatile Vaal Orb can give a unique's explicit modifier this value: it multiplies the native
    /// roll by 0.78 to 1.22 and rounds to the nearest integer.</summary>
    static bool VolatileVaalRoll(ModCatalog.Mod row, int index, int value)
    {
        var stat = row.Stats[index];
        if (row.Unscalable || !stat.Scalable) return false;
        decimal[] ends = [stat.Min * 0.78m, stat.Min * 1.22m, stat.Max * 0.78m, stat.Max * 1.22m];
        return value >= decimal.Round(ends.Min(), MidpointRounding.AwayFromZero)
            && value <= decimal.Round(ends.Max(), MidpointRounding.AwayFromZero);
    }

    /// <summary>The fewest affixes (the same one can repeat) whose scaled rolls add up to the values a line shows, or
    /// null when <paramref name="limit"/> affixes cannot.</summary>
    static List<ItemMod>? ConsumedJewelMods(IReadOnlyList<(ModCatalog.Mod Mod, int[] Values)> affixes, long magnitude, int limit)
    {
        int Shown(ModCatalog.Mod mod, int stat, int roll) => mod.Unscalable || !mod.Stats[stat].Scalable ? roll
            : (int)Math.Clamp(decimal.Truncate((decimal)roll * (100 + magnitude) / 100), int.MinValue, int.MaxValue);

        // One roll per affix for this stat, or null when no choice of rolls shows the total.
        int[]? Rolls(IReadOnlyList<ModCatalog.Mod> chosen, int stat, int total)
        {
            long remainingMin = chosen.Sum(m => (long)Shown(m, stat, Math.Min(m.Stats[stat].Min, m.Stats[stat].Max)));
            long remainingMax = chosen.Sum(m => (long)Shown(m, stat, Math.Max(m.Stats[stat].Min, m.Stats[stat].Max)));
            if (total < remainingMin || total > remainingMax) return null;
            var sums = new Dictionary<long, int[]> { [0] = [] };
            foreach (var mod in chosen)
            {
                var next = new Dictionary<long, int[]>();
                int low = Math.Min(mod.Stats[stat].Min, mod.Stats[stat].Max), high = Math.Max(mod.Stats[stat].Min, mod.Stats[stat].Max);
                remainingMin -= Shown(mod, stat, low);
                remainingMax -= Shown(mod, stat, high);
                for (long roll = high; roll >= low; roll--)
                {
                    int displayed = Shown(mod, stat, (int)roll);
                    foreach (var (sum, rolls) in sums)
                    {
                        long combined = sum + displayed;
                        if (total - combined < remainingMin || total - combined > remainingMax || next.ContainsKey(combined)) continue;
                        next.Add(combined, [.. rolls, (int)roll]);
                    }
                }
                if (next.Count == 0) return null;
                sums = next;
            }
            return sums.GetValueOrDefault(total);
        }

        List<ItemMod>? Choose(List<int> picks, int count)
        {
            if (picks.Count < count)
            {
                for (int next = picks.Count == 0 ? 0 : picks[^1]; next < affixes.Count; next++)
                    if (Choose([.. picks, next], count) is { } found) return found;
                return null;
            }
            var chosen = picks.Select(p => affixes[p].Mod).ToArray();
            int[] total = affixes[picks[0]].Values;
            // Affixes of one wording add up only when they have the same stats and show the same values.
            if (picks.Any(p => !affixes[p].Values.SequenceEqual(total)
                || !affixes[p].Mod.Stats.Select(s => s.Id).SequenceEqual(chosen[0].Stats.Select(s => s.Id)))) return null;
            var rolls = new int[total.Length][];
            for (int s = 0; s < total.Length; s++)
            {
                if (Rolls(chosen, s, total[s]) is not { } found) return null;
                rolls[s] = found;
            }
            return [.. chosen.Select((mod, n) => new ItemMod(PobModSection.Explicit, mod.Hash, [.. rolls.Select(r => r[n])]))];
        }

        for (int count = 1; count <= limit; count++)
            if (Choose([], count) is { } result) return result;
        return null;
    }

    readonly record struct ExplicitMagnitudes(long All, long Prefix, long Suffix)
    {
        public const string ExplicitEffect = "local_explicit_mod_effect_+%";
        const string PrefixEffect = "local_prefix_mod_effect_+%";
        const string SuffixEffect = "local_suffix_mod_effect_+%";

        public static bool IsMagnitudeModifier(ModCatalog.Mod mod) =>
            mod.Stats.Any(s => s.Name is ExplicitEffect or PrefixEffect or SuffixEffect);

        public static bool IsFixedBaseModifier(ModCatalog.Mod mod) =>
            mod.Stats.All(s => s.Min == s.Max)
            && mod.Stats.Any(s => s.Name is ExplicitEffect or PrefixEffect or SuffixEffect);

        public static ExplicitMagnitudes FromBase(ItemCatalog.BaseType type)
        {
            var stats = type.Implicits?.Where(IsFixedBaseModifier).SelectMany(mod => mod.Stats) ?? [];
            long Sum(string name) => stats.Where(stat => stat.Name == name).Sum(stat => (long)stat.Min);
            return new(Sum(ExplicitEffect), Sum(PrefixEffect), Sum(SuffixEffect));
        }

        public long For(PobModSection section, ModCatalog.Mod row) => section == PobModSection.Explicit
            ? All + (row.GenerationType == 1 ? Prefix : row.GenerationType == 2 ? Suffix : 0) : 0;
    }

    static int? DisplayValue(ItemMod mod, ModCatalog.Mod row, int index, ItemModStats.ModifierValueRule? shown, long ordinaryEffect)
        => shown?.Invoke(mod, row, index, ordinaryEffect)
            // The game scales an unveiled modifier's rolls even when it also grants a skill (36% attack speed with Blood Rage).
            ?? (ordinaryEffect != 0 && !row.Unscalable && (row.GrantedEffects == 0 || row.Domain == 28) && row.Stats[index].Scalable
                // Toward zero, as catalyst and Heist scaling rounds: -217 at 150% shows as -325.
                ? (int)Math.Clamp(decimal.Truncate((decimal)mod.Values[index] * (100 + ordinaryEffect) / 100), int.MinValue, int.MaxValue)
                : (int?)null);

    static ItemMod NativeRoll(ItemMod mod, ModCatalog.Mod row, ItemModStats.ModifierValueRule? shown,
        long ordinaryEffect, string name, List<string>? warnings)
    {
        var values = mod.Values.ToArray();
        for (int i = 0; i < values.Length && i < row.Stats.Count; i++)
        {
            int displayed = values[i];
            int? Shown(int roll)
            {
                var copy = values.ToArray();
                copy[i] = roll;
                return DisplayValue(mod with { Values = copy }, row, i, shown, ordinaryEffect);
            }
            if (Shown(displayed) is null) continue;
            const int probe = 1_000_000;
            double factor = Shown(probe)!.Value / (double)probe;
            if (Math.Abs(factor) < 1e-3)
            {
                warnings?.Add($"{name}: no native roll of {row.Id} displays as {displayed}; kept the exported value.");
                continue;
            }
            double quotient = displayed / factor;
            int width = (int)Math.Ceiling(1 / Math.Abs(factor)) + 2;
            int low = Math.Min(row.Stats[i].Min, row.Stats[i].Max);
            int high = Math.Max(row.Stats[i].Min, row.Stats[i].Max);
            var best = Enumerable.Range((int)Math.Floor(quotient) - width, 2 * width + 2)
                .Select(r => (Roll: r, Shown: Shown(r)!.Value))
                .OrderBy(r => Math.Abs((long)r.Shown - displayed))
                .ThenBy(r => r.Roll < low || r.Roll > high)
                .ThenBy(r => Math.Abs(r.Roll - quotient))
                .First();
            if (best.Shown != displayed)
                warnings?.Add($"{name}: no native roll of {row.Id} displays exactly as {displayed}; stored {best.Roll} (displays as {best.Shown}).");
            values[i] = best.Roll;
        }
        return mod with { Values = values };
    }

    /// <summary>Picks the catalyst whose quality brings the most explicit rolls back into their ranges, for an export
    /// that gives the quality but not the catalyst. Without one that helps, the item keeps no catalyst quality.</summary>
    static NativeItem WithInferredCatalyst(NativeItem item, int quality, ItemCatalog.BaseType type, ItemCatalog catalog,
        PobDataContext ctx, ExplicitMagnitudes baseMagnitudes, IEnumerable<ItemMod> direct, List<string> warnings, bool reflected)
    {
        var exact = new HashSet<ItemMod>(direct, ReferenceEqualityComparer.Instance);
        // A roll can fit both ranges. Break a tie in favour of the ordinary tier, as on an unmirrored item.
        (int Total, int Ordinary) Fitting(NativeItem candidate)
        {
            var display = HeistModifierMagnitudes.For(candidate, catalog.Mods, ctx);
            int mist = 0, ordinary = 0;
            foreach (var mod in candidate.Mods)
            {
                if (mod.Section != PobModSection.Explicit || exact.Contains(mod) || catalog.Mods.ByHash(mod.Hash) is not { } row) continue;
                var native = NativeRoll(mod, row, display, baseMagnitudes.For(mod.Section, row), type.Name, warnings: null);
                if (RollDistance(native, row, allowReflection: false) == 0) ordinary++;
                else if (reflected && RollDistance(native, row, allowReflection: true) == 0) mist++;
            }
            return (ordinary + mist, ordinary);
        }

        var types = ctx.TableOrEmpty("AlternateQualityTypes");
        var baseline = Fitting(item);
        var best = Enumerable.Range(0, types.Count).Where(i => types[i].BoolOrFalse("IsCatalyst") && i <= byte.MaxValue)
            .Select(i => item with { Quality = checked((byte)quality), AlternateQualityType = (byte)i })
            .Select(candidate => (Item: candidate, Fitting: Fitting(candidate)))
            .OrderByDescending(c => c.Fitting).ThenBy(c => c.Item.AlternateQualityType).FirstOrDefault();
        if (best.Item is not null && best.Fitting.CompareTo(baseline) > 0)
        {
            warnings.Add($"{type.Name}: the export names no catalyst for its {quality}% catalyst quality; " +
                $"the rolls fit {types[best.Item.AlternateQualityType!.Value].TextOrNull("Description") ?? "one"}, which was used.");
            return best.Item;
        }
        warnings.Add($"{type.Name}: the export names no catalyst for its {quality}% catalyst quality; imported without it.");
        return item;
    }

    static ItemCatalog.BaseType ResolveLegacyBase(ItemCatalog.BaseType[] bases, ParsedMod[] mods,
        ParsedPobItem definition, NativeItem item, PobDataContext ctx, string? title, List<string> warnings)
    {
        var baseModIds = bases.SelectMany(b => b.Implicits ?? []).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var lines = mods
            .Select((mod, index) => (Mod: mod, Index: index + 1))
            .Where(x => !item.Synthesised && x.Mod.Enabled && x.Mod.Section == PobModSection.Implicit)
            .Select(x => new ModText.Line(x.Mod.Section,
                RollText(x.Mod.Text, definition.ModRanges.GetValueOrDefault(x.Index, x.Mod.Range)), x.Mod.Eldritch, x.Mod.Vestigial))
            .ToArray();
        var matches = lines.Length == 0 || baseModIds.Count == 0
            ? new HashSet<string>()
            : ctx.ModText.MatchingBaseImplicits(lines, baseModIds, ctx.Mods);
        var matchingBases = bases.Where(b => b.Implicits?.Any(m => matches.Contains(m.Id)) == true).ToArray();
        // Catalyst quality or a Heist base can push the shown implicit past its roll range: tell the bases apart by
        // wording alone when the ranges fit none.
        if (matchingBases.Length == 0 && lines.Length > 0 && baseModIds.Count > 0)
        {
            var worded = ctx.ModText.MatchingBaseImplicits(lines, baseModIds, ctx.Mods, ignoreRange: true);
            matchingBases = bases.Where(b => b.Implicits?.Any(m => worded.Contains(m.Id)) == true).ToArray();
        }
        if (matchingBases.Length == 1) return matchingBases[0];

        string name = title is null ? bases[0].Name : $"{title} ({bases[0].Name})";
        // Bases of one name that differ by implicit (Two-Stone Ring) are told apart above. When the implicit cannot
        // tell them apart (a legacy and a current base with the same implicit, or a replaced implicit), the one
        // current base is the item's.
        var candidates = matchingBases.Length > 0 ? matchingBases : bases;
        if (candidates.Where(b => !b.Tags.Contains(LegacyBaseTag)).ToArray() is [var current])
        {
            warnings.Add(matchingBases.Length == 0
                ? $"{name}: no original implicit identifies the base. Selected the current base ({current.Id})."
                : $"{name}: the implicit fits several bases. Selected the current base ({current.Id}).");
            return current;
        }
        throw new PobUnsupportedException($"{name}: the native base is ambiguous ({string.Join(", ", bases.Select(b => b.Id))})");
    }

    static readonly Regex DisplayOnly = new(@"^(?:Quality \([A-Za-z ]+ Modifiers\): \+\d+%"
        + @"|Inflicts Mana Burn every \d+(?:[.,]\d+)? Seconds?"
        + @"|\d+(?:[.,]\d+)? Seconds? Cooldown when Deactivated"
        + @"|Lasts \d+(?:[.,]\d+)? Seconds?|Consumes \d+ of \d+ Charges on use|Currently has \d+ Charges?)$", RegexOptions.CultureInvariant);

    // A leading "+" belongs to the rolled value: "+(-80--70)%" rolls to "-71%", never "+-71%".
    static readonly Regex SignedRanges = new(@"(\+?)\((-?\d+(?:\.\d+)?)-(-?\d+(?:\.\d+)?)\)", RegexOptions.CultureInvariant);

    static string RollText(string text, double roll) => SignedRanges.Replace(text, m =>
    {
        double min = double.Parse(m.Groups[2].Value, Invariant), max = double.Parse(m.Groups[3].Value, Invariant);
        double value = Math.Floor(min + (max - min) * roll + 0.5);
        return (value < 0 ? "" : m.Groups[1].Value) + value.ToString(Invariant);
    });

    // PR #114: {crafted} inside Implicits: N is an enchantment (e.g. 3.29 talisman enchantments).
    static PobModSection Section(HashSet<string> tags, bool implicitSection) =>
        tags.Contains("enchant") || implicitSection && tags.Contains("crafted") ? PobModSection.Enchant
        : tags.Contains("scourge") ? PobModSection.Scourge
        : implicitSection || tags.Contains("implicit") || tags.Contains("exarch") || tags.Contains("eater") ? PobModSection.Implicit
        : PobModSection.Explicit;

    static (string Text, HashSet<string> Flags, double[] Ranges) ReadTags(string raw, int selectedVariant)
    {
        var flags = new HashSet<string>(StringComparer.Ordinal);
        double[] ranges = [];
        foreach (Match tag in Tags.Matches(raw))
        {
            string name = tag.Groups[1].Value, value = tag.Groups[2].Value;
            if (name == "range")
            {
                // Path of Building keeps a roll outside its data's range extrapolated ({range:-1}): FitRoll brings it back.
                ranges = value.Split(',').Select(v =>
                    double.TryParse(v, NumberStyles.Float, Invariant, out double r) && double.IsFinite(r)
                        ? r : throw new ArgumentException($"invalid roll range '{value}'")).ToArray();
            }
            else if (name == "variant")
            {
                if (!value.Split(',').Any(v => int.TryParse(v, out int variant) && variant == selectedVariant))
                    flags.Add("excluded");
            }
            else if (name == "disabled")
            {
                flags.Add("excluded");
            }
            else if (name != "tags")
            {
                flags.Add(name);
            }
        }
        return (Tags.Replace(raw, "").Trim(), flags, ranges);
    }

    static readonly Regex WithinMetres = new(@"\b(Enemies|Allies) within \d+(?:\.\d+)? metres\b", RegexOptions.CultureInvariant);

    /// <summary>A line no modifier of this client words so, in the wording 3.29 gives it, when one does: newer Path of
    /// Building data drops "Skill" from "Grants Level N Skill-name Skill" and words "nearby Enemies" as "Enemies within N
    /// metres". Null when the line matches as it is or its older wording matches nothing either.</summary>
    static string? OlderWording(string text, ModText modText)
    {
        if (modText.IdsWithLine(text).Any()) return null;
        string older = text == "Reflects your other Ring" ? "Reflects opposite Ring"
            : text.StartsWith("Passives in Radius ", StringComparison.Ordinal) ? "Passive Skills in Radius " + text["Passives in Radius ".Length..]
            : text.StartsWith("Grants Level ", StringComparison.Ordinal) && !text.EndsWith(" Skill", StringComparison.Ordinal)
            ? text + " Skill"
            : WithinMetres.Replace(text, m => "nearby " + m.Groups[1].Value);
        return older != text && modText.IdsWithLine(older).Any() ? older : null;
    }

    /// <summary>A roll Path of Building extrapolated past its data's range (a legacy roll, or one from a newer league's data),
    /// brought to the nearest end of this client's range.</summary>
    static double FitRoll(double range, string what, List<string> warnings)
    {
        if (range is >= 0 and <= 1) return range;
        double fitted = Math.Clamp(range, 0, 1);
        warnings.Add($"{what}: the export's roll ({range.ToString(Invariant)}) is outside this client's range; imported at its {(fitted == 0 ? "lowest" : "highest")} roll.");
        return fitted;
    }

    static int Number(string value, string field, int min, int max) =>
        int.TryParse(value, NumberStyles.Integer, Invariant, out int n) && n >= min && n <= max
            ? n : throw new ArgumentException($"{field} must be {min}..{max}, got '{value}'");

    static NativeItem WithHiddenDefenceMod(NativeItem item, ItemCatalog.BaseType type, string? title, ModCatalog mods)
    {
        if (item.Rarity != PobItemRarity.Unique) return item;
        var identity = title switch
        {
            "Tabula Rasa" => (Base: "BodyInt1", Mod: "RemoveStatsFromTabulaRasa"),
            "Skin of the Loyal" or "Skin of the Lords" => (Base: "BodyInt1", Mod: "RemoveStatsUnique__1"),
            "The Apostate" => (Base: "BodyInt7", Mod: "RemoveStatsUnique__2"),
            _ => default,
        };
        if (identity.Mod is null) return item;
        if (type.Id != "Metadata/Items/Armours/BodyArmours/" + identity.Base)
            throw new ArgumentException($"unique '{title}' does not match this native base");
        var mod = mods.ById(identity.Mod);
        if (mod is null || mod.Stats.Count != 1
            || mod.Stats[0].Name != "local_unique_tabula_rasa_no_requirement_or_energy_shield"
            || mod.Stats[0].Min != 1 || mod.Stats[0].Max != 1)
            throw new ArgumentException($"the hidden defence modifier for '{title}' is unavailable in this client's data");
        return item.Mods.Any(m => m.Hash == mod.Hash) ? item
            : item with { Mods = [.. item.Mods, new ItemMod(PobModSection.Hidden, mod.Hash, [1])] };
    }

    static string Plain(string text) => string.Concat(text.Select(c =>
        "àáâãäåèéêëìíîïòóôõöùúûüñçýÀÁÂÃÄÅÈÉÊËÌÍÎÏÒÓÔÕÖÙÚÛÜÑÇÝ".IndexOf(c) is int i and >= 0
            ? "aaaaaaeeeeiiiiooooouuuuncyAAAAAAEEEEIIIIOOOOOUUUUNCY"[i] : c));

    static ItemMod ResolveMod(ParsedMod line, ItemCatalog.BaseType type, NativeItem item, ItemCatalog catalog,
        ModText.Line source, UniqueCatalog.UniqueDefinition? unique)
    {
        var values = Translate(line.Text, type);
        if (values is null)
            throw new PobUnsupportedException($"unsupported {line.Section.ToString().ToLowerInvariant()} modifier '{line.Text}'");

        IEnumerable<ModCatalog.Mod> pool;
        if (line.Eldritch is int eldritch)
            pool = catalog.Mods.All.Where(m => m.Domain == type.ModDomain && m.GenerationType == eldritch);
        else if (line.Vestigial)
            pool = catalog.Mods.All.Where(m => m.Domain == type.ModDomain && m.Vestigial);
        else if (line.Section == PobModSection.Implicit && (item.Corrupted || item.Exarch || item.Eater))
            pool = catalog.Mods.All.Where(m => type.Implicits?.Contains(m) == true || m.GenerationType is 5 or 28 or 29);
        else if (line.Section == PobModSection.Implicit && type.Implicits is { Count: > 0 })
            pool = type.Implicits;
        else
            pool = catalog.Mods.All.Where(m =>
                line.Section == PobModSection.Enchant ? m.GenerationType == 10 || m.TalismanEnchantment && type.Class == "Amulet"
                : line.Crafted ? m.Domain == 9 && m.GenerationType is 1 or 2
                : line.Unveiled ? m.Domain == 28 && m.GenerationType is 1 or 2
                : item.Rarity == PobItemRarity.Unique ? m.Domain == type.ModDomain && m.GenerationType == 3
                : line.Section == PobModSection.Implicit ? m.Domain == type.ModDomain && m.GenerationType == 3
                : m.Domain == type.ModDomain && m.GenerationType is 1 or 2 && m.Level <= item.ItemLevel && m.FitsAffixTags(type.Tags));

        var candidates = pool
            .Where(m => ModText.Accepts(source, m, type, item, catalog.Mods)
                && (!source.Mutated || m.BelongsToMutation(item.MutationPrefix) || m.Id == source.Group)
                && m.Stats.Count == values.Count
                && m.Stats.All(s => values.Any(v => v.Id == s.Name && v.Value >= Math.Min(s.Min, s.Max) && v.Value <= Math.Max(s.Min, s.Max))))
            .OrderByDescending(m => ModText.OriginFit(source, m, type, item, unique))
            .ThenBy(m => m.ElevatedInfluenceTags is not null)
            .ThenBy(m => m.Stats.Sum(s => (long)Math.Abs(s.Max - s.Min)))
            .ThenByDescending(m => m.Level)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToArray();

        if (candidates.Length == 0)
            throw new PobUnsupportedException($"no native modifier with matching stats and rolls for '{line.Text}' on {type.Name} at item level {item.ItemLevel}");

        var chosen = candidates[0];
        return new ItemMod(line.Section, chosen.Hash, [.. chosen.Stats.Select(s => values.Single(v => v.Id == s.Name).Value)]);
    }

    static IReadOnlyList<StatValue>? Translate(string text, ItemCatalog.BaseType type)
    {
        bool weapon = type.Components.Contains("Weapon");
        bool armour = type.Components.Contains("Armour");
        bool flask = type.Components.Contains("Flask");
        Match Match(string pattern) => Regex.Match(text, "^" + pattern + "$", RegexOptions.CultureInvariant);
        IReadOnlyList<StatValue> One(string key, Match m) => [new(key, int.Parse(m.Groups[1].Value, Invariant))];

        if (armour && text.Equals("Has no Energy Shield", StringComparison.OrdinalIgnoreCase))
            return [new("local_no_energy_shield", 1)];
        if (Match(@"(?i:(\d+)% increased maximum Energy Shield if Corrupted)") is { Success: true } conditionalEs)
            return One("local_maximum_energy_shield_+%_if_item_corrupted", conditionalEs);
        if (text.Equals("Gain Maximum Life instead of Maximum Energy Shield from Equipped Armour Items", StringComparison.OrdinalIgnoreCase))
            return [new("gain_maximum_life_instead_of_maximum_es_from_armour", 1)];
        if (Match(@"(?i:Gain Maximum Life instead of Maximum Energy Shield from Equipped Armour Items at (\d+)% of (?:the|its) value)") is { Success: true } conversion)
            return One("gain_maximum_life_instead_of_maximum_es_from_armour_at_x%_of_the_value", conversion);

        var flat = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["maximum Life"] = "base_maximum_life",
            ["maximum Mana"] = "base_maximum_mana",
            ["Strength"] = "additional_strength",
            ["Dexterity"] = "additional_dexterity",
            ["Intelligence"] = "additional_intelligence",
            ["all Attributes"] = "additional_all_attributes",
            ["Accuracy Rating"] = weapon ? "local_accuracy_rating" : "accuracy_rating",
            ["Armour"] = armour ? "local_base_physical_damage_reduction_rating" : "base_physical_damage_reduction_rating",
            ["Evasion Rating"] = armour ? "local_base_evasion_rating" : "base_evasion_rating",
            ["maximum Energy Shield"] = armour ? "local_energy_shield" : "base_maximum_energy_shield",
        };
        foreach (var (label, stat) in flat)
            if (Match(@"\+?(-?\d+) to " + Regex.Escape(label)) is { Success: true } m) return One(stat, m);

        var increased = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["maximum Life"] = "maximum_life_+%",
            ["maximum Mana"] = "maximum_mana_+%",
            ["Spell Damage"] = "spell_damage_+%",
            ["Physical Damage"] = weapon ? "local_physical_damage_+%" : "physical_damage_+%",
            ["Fire Damage"] = "fire_damage_+%",
            ["Cold Damage"] = "cold_damage_+%",
            ["Lightning Damage"] = "lightning_damage_+%",
            ["Chaos Damage"] = "chaos_damage_+%",
            ["Elemental Damage"] = "elemental_damage_+%",
            ["Attack Speed"] = weapon ? "local_attack_speed_+%" : "attack_speed_+%",
            ["Cast Speed"] = "base_cast_speed_+%",
            ["Movement Speed"] = "base_movement_velocity_+%",
            ["Critical Strike Chance"] = weapon ? "local_critical_strike_chance_+%" : "critical_strike_chance_+%",
            ["Global Critical Strike Chance"] = "critical_strike_chance_+%",
            ["Critical Strike Chance for Spells"] = "spell_critical_strike_chance_+%",
            ["Armour"] = armour ? "local_physical_damage_reduction_rating_+%" : "physical_damage_reduction_rating_+%",
            ["Evasion Rating"] = armour ? "local_evasion_rating_+%" : "evasion_rating_+%",
            ["Energy Shield"] = armour ? "local_energy_shield_+%" : "maximum_energy_shield_+%",
            ["Armour and Evasion"] = armour ? "local_armour_and_evasion_+%" : "armour_and_evasion_+%",
            ["Armour and Energy Shield"] = armour ? "local_armour_and_energy_shield_+%" : "armour_and_energy_shield_+%",
            ["Evasion and Energy Shield"] = armour ? "local_evasion_and_energy_shield_+%" : "evasion_and_energy_shield_+%",
            ["Flask Charges gained"] = "flask_charges_gained_+%",
            ["Flask Effect Duration"] = "flask_duration_+%",
        };
        foreach (var (label, stat) in increased)
            if (Match(@"(-?\d+)% increased " + Regex.Escape(label)) is { Success: true } m) return One(stat, m);

        if (flask)
        {
            var flaskStats = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Charge Recovery"] = "local_charges_added_+%",
                ["Charges per use"] = "local_charges_used_+%",
                ["Duration"] = "local_flask_duration_+%",
                ["Amount Recovered"] = "local_flask_amount_to_recover_+%",
                ["Recovery rate"] = "local_flask_recovery_speed_+%",
                ["effect"] = "local_flask_effect_+%",
            };
            foreach (var (label, stat) in flaskStats)
            {
                if (Match(@"(\d+)% increased " + Regex.Escape(label)) is { Success: true } inc) return One(stat, inc);
                if (Match(@"(\d+)% reduced " + Regex.Escape(label)) is { Success: true } dec)
                    return [new(stat, -int.Parse(dec.Groups[1].Value, Invariant))];
            }
            if (Match(@"\+(\d+) to Maximum Charges") is { Success: true } charges) return One("local_extra_max_charges", charges);
            if (text == "Instant Recovery") return [new("local_flask_recovers_instantly", 1)];
            if (Match(@"(\d+)% of Recovery applied Instantly") is { Success: true } instant)
                return One("local_flask_recovery_amount_%_to_recover_instantly", instant);
        }

        foreach (string element in new[] { "Fire", "Cold", "Lightning", "Chaos" })
            if (Match(@"\+?(-?\d+)% to " + element + " Resistance") is { Success: true } m)
                return One("base_" + element.ToLowerInvariant() + "_damage_resistance_%", m);
        if (Match(@"\+?(-?\d+)% to all Elemental Resistances") is { Success: true } all)
            return One("base_resist_all_elements_%", all);
        if (Match(@"\+?(-?\d+)% to Global Critical Strike Multiplier") is { Success: true } crit)
            return One("base_critical_strike_multiplier_+", crit);

        foreach (string element in new[] { "Physical", "Fire", "Cold", "Lightning", "Chaos" })
        {
            bool spells = text.EndsWith(" to Spells", StringComparison.Ordinal);
            if (Match(@"Adds (\d+) to (\d+) " + element + " Damage" + (spells ? " to Spells" : "")) is not { Success: true } m) continue;
            string prefix = spells ? "spell_" : weapon ? "local_" : "";
            string damage = element.ToLowerInvariant();
            return
            [
                new(prefix + "minimum_added_" + damage + "_damage", int.Parse(m.Groups[1].Value, Invariant)),
                new(prefix + "maximum_added_" + damage + "_damage", int.Parse(m.Groups[2].Value, Invariant)),
            ];
        }

        return null;
    }
}
