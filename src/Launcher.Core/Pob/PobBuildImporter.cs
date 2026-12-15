using System.Globalization;
using System.Text.RegularExpressions;

namespace Waypoint.Pob;

/// <summary>
/// 100% offline Path of Building (PoE 1, 3.29) build previewer and converter.
/// Safe to invoke while LocalExile servers are running (read-only access to <c>data/client.db</c> and <c>data/world.db</c>).
/// </summary>
public static class PobBuildImporter
{
    const string DefaultAscendancyRevision = "3.29.3c";

    /// <summary>
    /// Checks whether the required offline game data (<c>data/client.db</c> and its tables) is present in <paramref name="repoRoot"/>.
    /// </summary>
    public static bool IsDataAvailable(string repoRoot, out string? missingReason) =>
        PobDataContext.IsDataAvailable(repoRoot, out missingReason);

    /// <summary>
    /// Parses and validates a Path of Building share code or raw XML document against LocalExile 3.29 game data.
    /// Never modifies any save database and never makes any network request.
    /// </summary>
    public static PobPreviewResult Preview(
        string input,
        string repoRoot,
        bool strict = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsDataAvailable(repoRoot, out string? missingReason))
            return Failure(missingReason ?? "Required LocalExile game data is not available.");

        ParsedPobBuild build;
        try
        {
            build = PobParser.Parse(input);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidDataException)
        {
            return Failure(ex.Message);
        }

        ct.ThrowIfCancellationRequested();

        var warnings = new List<string>();
        var errors = new List<string>();

        // In strict mode, enforce 3.29 passive tree version; in normal mode, warn and convert every node/item that matches 3.29.
        if (build.Tree.Version is { Length: > 0 } treeVersion && !IsSupportedTreeVersion(treeVersion))
        {
            if (strict)
            {
                return Failure(
                    $"This build uses passive tree version '{treeVersion}', which does not match LocalExile 3.29. " +
                    "Switch the passive tree version to 3.29 in Path of Building or turn off Strict mode to import compatible nodes and items.",
                    build);
            }
            warnings.Add(
                $"This build uses passive tree version '{treeVersion}' (LocalExile runs 3.29). Any passive nodes, masteries, or items changed between versions will be skipped and listed below.");
        }

        PobDataContext ctx;
        try
        {
            ctx = PobDataContext.ForRepo(repoRoot);
        }
        catch (Exception ex)
        {
            return Failure($"Failed to open game data: {ex.Message}", build);
        }

        try
        {
            return BuildPreview(input.Trim(), build, ctx, strict, warnings, errors, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException or FormatException)
        {
            errors.Add(ex.Message);
            return Failure(errors, warnings, build);
        }
    }

    internal static bool IsSupportedTreeVersion(string version) =>
        version.StartsWith("3_29", StringComparison.OrdinalIgnoreCase)
        || version.StartsWith("3.29", StringComparison.OrdinalIgnoreCase);

    static PobPreviewResult BuildPreview(
        string rawInput,
        ParsedPobBuild build,
        PobDataContext ctx,
        bool strict,
        List<string> warnings,
        List<string> errors,
        CancellationToken ct)
    {
        // Strip display-only "Superior " prefix from item text lines.
        build = build with
        {
            Items = [.. build.Items.Select(i => i with { Text = Regex.Replace(i.Text, @"(?m)^Superior (?=\S)", "") })],
        };

        ct.ThrowIfCancellationRequested();

        // 1. Character level, experience, ordinary passives, masteries, tattoos.
        var (experience, passives, masteries, tattoos, tattooKeystones) = PrepareCharacterProgress(build, ctx, strict, warnings);

        ct.ThrowIfCancellationRequested();

        var catalog = ctx.Items;
        var uniques = ctx.Uniques;

        NativeItem FinishUnique(ParsedPobItem definition, ItemCatalog.BaseType type, NativeItem item, List<string> own)
        {
            if (item.NativeMods) return item;
            string title = UniqueCatalog.Title(definition.Text);
            if (uniques.Definition(title, type, item) is not { } unique) return item;
            try
            {
                return UniqueCatalog.Completed(item, type, unique, catalog.Mods);
            }
            catch (ArgumentException ex)
            {
                if (strict) throw;
                own.Add($"Unique '{title}' could not be completed from world.db ({ex.Message}); kept text-parsed modifiers.");
                return item;
            }
        }

        // Separate Abyssal Socket slots before equipment materialization.
        var abyssalSlots = build.Slots.Where(x => x.ItemId != 0 && x.Name.Contains(" Abyssal Socket ", StringComparison.OrdinalIgnoreCase)).ToList();
        var equipmentBuild = build with
        {
            Slots = [.. build.Slots.Where(x => !x.Name.Contains(" Abyssal Socket ", StringComparison.OrdinalIgnoreCase))],
        };

        var equipment = PobItemBuilder.Materialize(equipmentBuild, ctx, strict, FinishUnique);
        warnings.AddRange(equipment.Warnings);

        var itemSummaries = equipment.ItemSummaries.ToList();
        var byId = build.Items.ToDictionary(i => i.Id);

        // Attach Abyss jewels to their host item's Nth Abyss socket.
        foreach (var slot in abyssalSlots)
        {
            var m = Regex.Match(slot.Name, @"^(.+) Abyssal Socket (\d+)$", RegexOptions.IgnoreCase);
            if (!m.Success || !PobItemBuilder.EquipmentRows.TryGetValue(m.Groups[1].Value, out byte row)
                || !byId.TryGetValue(slot.ItemId, out var definition))
            {
                warnings.Add($"Skipped {slot.Name}: unknown host equipment slot or missing item.");
                continue;
            }
            if (build.UseSecondWeaponSet)
                row = row switch { 2 => 14, 3 => 15, 14 => 2, 15 => 3, _ => row };
            if (!equipment.Inventories.TryGetValue(row, out var list) || list.Count == 0)
            {
                warnings.Add($"Skipped {slot.Name}: no host item equipped in {m.Groups[1].Value}.");
                continue;
            }
            try
            {
                var own = new List<string>();
                var (type, item, _) = PobItemBuilder.ParseItem(definition, ctx, own);
                item = FinishUnique(definition, type, item, own);
                warnings.AddRange(own);
                var host = list[0];
                var sockets = host.Item.Sockets ?? [];
                int nth = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                int seen = 0, at = -1;
                for (int k = 0; k < sockets.Count; k++)
                    if (sockets[k].Colour == PobSocketColour.Abyss && ++seen == nth) { at = k; break; }
                if (at < 0)
                {
                    warnings.Add($"Skipped {slot.Name}: host item does not have Abyss socket #{nth}.");
                    continue;
                }
                var changed = sockets.ToList();
                changed[at] = changed[at] with { Gem = PobSaveConverter.ToSaved(item, catalog.Mods) };
                list[0] = host with { Item = host.Item with { Sockets = changed } };
            }
            catch (Exception e)
            {
                warnings.Add($"Skipped {slot.Name}: {e.Message}");
            }
        }

        // Apply passive-hash modifiers (anointments, etc.) on equipped items.
        var textsById = build.Items.ToDictionary(i => i.Id, i => i.Text);
        foreach (var slot in equipmentBuild.Slots.Where(x => x.ItemId != 0 && textsById.ContainsKey(x.ItemId)))
        {
            byte row;
            byte x0 = 0;
            if (PobItemBuilder.EquipmentRows.TryGetValue(slot.Name, out byte r0))
                row = build.UseSecondWeaponSet ? (byte)(r0 switch { 2 => 14, 3 => 15, 14 => 2, 15 => 3, _ => r0 }) : r0;
            else if (Regex.Match(slot.Name, @"^Flask ([1-5])$", RegexOptions.IgnoreCase) is { Success: true } f)
            {
                row = PlayerInventories.Flask;
                x0 = (byte)(f.Groups[1].Value[0] - '1');
            }
            else continue;

            if (!equipment.Inventories.TryGetValue(row, out var list)) continue;
            for (int k = 0; k < list.Count; k++)
                if (list[k].X == x0)
                    list[k] = list[k] with { Item = ApplyPassiveHashMods(list[k].Item, textsById[slot.ItemId], ctx) };
        }

        ct.ThrowIfCancellationRequested();

        // 2. Main Ascendancy
        var ascendancyRows = ctx.Shared("ascendancy-rows", static c =>
        {
            var rows = new Dictionary<ushort, (int Key, bool Start)>();
            foreach (var r in c.Table("PassiveSkills"))
                if (r.IntOrNull("AscendancyKey") is int key && r.Int("PassiveSkillGraphId") is int g and > 0 and <= ushort.MaxValue)
                    rows.TryAdd((ushort)g, (key, r.BoolOrFalse("IsAscendancyStartingNode")));
            return rows;
        });

        string? ascendancyId = null;
        string ascendancyDisplay = "";
        int ascendancyRow = -1;
        if (!string.IsNullOrWhiteSpace(build.Ascendancy) && !build.Ascendancy.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            var ascTable = ctx.Table("Ascendancy");
            for (int i = 0; i < ascTable.Count; i++)
            {
                var r = ascTable[i];
                string? id = r.Text("Id");
                string? name = r.Text("Name");
                if (string.Equals(name, build.Ascendancy, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(id, build.Ascendancy, StringComparison.OrdinalIgnoreCase))
                {
                    ascendancyRow = i;
                    ascendancyId = id;
                    ascendancyDisplay = name ?? id ?? build.Ascendancy;
                    break;
                }
            }
            if (ascendancyRow < 0)
                throw new InvalidDataException($"Unknown native ascendancy '{build.Ascendancy}'.");
        }

        var ascendancyNodes = build.Tree.Nodes
            .Where(id => id <= ushort.MaxValue && ascendancyRows.TryGetValue((ushort)id, out var a) && a.Key == ascendancyRow && !a.Start)
            .Select(id => (ushort)id)
            .ToList();

        // 3. Secondary Ascendancy / Bloodline (Descendancy)
        var descendancyNodes = new List<ushort>();
        int descendancy = build.Tree.SecondaryAscendancyId;
        string bloodlineDisplay = "";
        if (descendancy is < 0 or > 255)
            throw new InvalidDataException($"Invalid secondary ascendancy ID {descendancy}.");

        var secondaryRows = ctx.Shared("secondary-ascendancy-rows", static c =>
        {
            var map = new Dictionary<uint, (int Key, bool Start)>();
            var ps = c.Table("PassiveSkills");
            if (!ps.HasColumn("DescendancyKey")) return map;
            foreach (var r in ps)
                if (r.IntOrNull("DescendancyKey") is int dk)
                    map.TryAdd(r.UInt("PassiveSkillGraphId"), (dk, r.BoolOrFalse("IsAscendancyStartingNode")));
            return map;
        });

        // PoB can export a character's bloodline passives with secondaryAscendClassId="nil" (an import from the game): when
        // the build names none and its bloodline passives all belong to one, that one is the bloodline.
        // An export can also list other bloodlines' starting passives, which grant nothing: the bloodline is the one its other
        // passives belong to, or its only starting passive's.
        bool inferredBloodline = false;
        var bloodlineNodes = build.Tree.Nodes.Where(secondaryRows.ContainsKey).Select(n => secondaryRows[n]).ToList();
        var bloodlineKeys = (bloodlineNodes.Any(r => !r.Start) ? bloodlineNodes.Where(r => !r.Start) : bloodlineNodes)
            .Select(r => r.Key).Distinct().ToList();
        if (descendancy == 0 && bloodlineKeys is [int only and > 0])
        {
            descendancy = only;
            inferredBloodline = true;
        }

        if (ctx.HasTable("Descendancy"))
        {
            var descTable = ctx.Table("Descendancy");
            if (descendancy >= descTable.Count)
                throw new InvalidDataException($"Secondary ascendancy {descendancy} is absent from this client's data.");
            if (descendancy > 0)
                bloodlineDisplay = descTable[descendancy].TextOrNull("Name")
                    ?? descTable[descendancy].TextOrNull("Id")
                    ?? $"Bloodline #{descendancy}";
        }
        else if (descendancy > 0)
        {
            throw new InvalidDataException("Secondary ascendancy table 'Descendancy' is missing from data/client.db.");
        }
        if (inferredBloodline)
            warnings.Add($"The build names no secondary ascendancy; took {(bloodlineDisplay.Length > 0 ? bloodlineDisplay : $"#{descendancy}")} from its passives.");

        foreach (uint node in build.Tree.Nodes)
        {
            if (!secondaryRows.TryGetValue(node, out var row)) continue;
            if (row.Key != descendancy && row.Start) continue;
            if (row.Key != descendancy)
                throw new InvalidDataException($"Passive {node} belongs to a different secondary ascendancy.");
            if (!row.Start)
                descendancyNodes.Add(checked((ushort)node));
        }

        string[] ascendancyAwards = ["normal", "cruel", "merciless", "eternal"];
        bool hasAscendancyProgress = ascendancyId is not null || descendancyNodes.Count > 0;

        // 4. Tree Jewels & Cluster Jewels
        var tree = ctx.PassiveTree;
        var cells = ctx.JewelCells;
        var jewels = new List<(int Cell, PobSavedItem Item, int? ClusterSize, string Text, string DisplayName, PobItemRarity Rarity, bool Corrupted, bool Synthesised, bool Vestigial, List<string> OwnWarnings)>();

        foreach (var socket in build.Tree.Jewels)
        {
            if (!byId.TryGetValue(socket.ItemId, out var definition)) continue;
            if (socket.NodeId > ushort.MaxValue || !cells.ByNode.TryGetValue((ushort)socket.NodeId, out int cell))
            {
                warnings.Add($"Jewel at passive node {socket.NodeId}: socket cell was not found; skipped.");
                continue;
            }
            try
            {
                var own = new List<string>();
                string text = StripClusterMetadata(definition.Text);
                var (type, item, displayName) = PobItemBuilder.ParseItem(definition with { Text = text }, ctx, own);
                item = FinishUnique(definition, type, item, own);
                warnings.AddRange(own);

                int? size = type.Name switch
                {
                    "Small Cluster Jewel" => 0,
                    "Medium Cluster Jewel" => 1,
                    "Large Cluster Jewel" => 2,
                    _ => null,
                };
                var saved = PobSaveConverter.ToSaved(item, catalog.Mods);
                saved = ApplyPassiveHashMods(saved, definition.Text, ctx);

                if (Regex.Match(definition.Text, @"Adds (\d+) Small Passive Skills? which grants? nothing") is { Success: true } voices)
                {
                    string variant = voices.Groups[1].Value switch
                    {
                        "1" => "ExpansionJewelEmptyPassiveUnique__1",
                        "3" => "ExpansionJewelEmptyPassiveUnique__2",
                        "5" => "ExpansionJewelEmptyPassiveUnique_3_",
                        _ => "ExpansionJewelEmptyPassiveUnique__4",
                    };
                    int count = int.Parse(voices.Groups[1].Value, CultureInfo.InvariantCulture);
                    saved = saved with
                    {
                        Mods = [.. (saved.Mods ?? []).Select(m => m.Id.StartsWith("ExpansionJewelEmptyPassiveUnique", StringComparison.Ordinal)
                            ? m with { Id = variant, Values = [count] } : m)],
                    };
                }

                if (size is int clusterSize && item.Rarity != PobItemRarity.Unique && Regex.IsMatch(definition.Text, @"Adds \d+ Passive Skills"))
                    saved = FixClusterEnchant(saved, definition.Text, clusterSize, ctx, warnings);

                jewels.Add((cell, saved, size, definition.Text, displayName, item.Rarity, item.Corrupted, item.Synthesised, item.Vestigial, own));
                itemSummaries.Add(new PobItemSummary(
                    $"Tree Jewel (Node {socket.NodeId})",
                    displayName,
                    type.Name,
                    item.Rarity.ToString(),
                    0,
                    0,
                    item.Corrupted,
                    item.Synthesised,
                    item.Vestigial,
                    own.Distinct().Where(w => !HandledPassiveLine(w, ctx)).ToArray()));
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException)
            {
                warnings.Add($"Jewel '{UniqueCatalog.Title(definition.Text)}' (cell {cell}): {e.Message}");
            }
        }

        // 5. Cluster passives (PoB v1 & v2 hashes >= 0x10000, skipping mastery decoration index 12)
        var templates = ctx.ClusterTemplatesMap;
        var clusterIds = new SortedSet<ushort>();
        var jewelByCell = jewels.ToDictionary(j => j.Cell);

        foreach (uint id in build.Tree.Nodes.Where(n => n >= 0x10000))
        {
            var (index, size, large, medium) = DecodeClusterNodeId(id);
            if (index >= 12) continue; // Mastery decoration node in PoB, not a client node.
            int? at = null;
            int lc = cells.Large.FirstOrDefault(c => cells.Index[c] == large, -1);
            var path = new List<int>();
            if (lc >= 0)
            {
                path.Add(lc);
                int mc = cells.Children(lc).FirstOrDefault(c => cells.Index[c] == medium, -1);
                if (mc >= 0)
                {
                    path.Add(mc);
                    int sc = cells.Children(mc).FirstOrDefault(-1);
                    if (sc >= 0) path.Add(sc);
                }
            }
            foreach (int c in path)
                if (jewelByCell.TryGetValue(c, out var j) && j.ClusterSize == size) { at = c; break; }
            if (at is null)
            {
                warnings.Add($"Cluster passive {id}: no matching cluster jewel found in socket cell; skipped.");
                continue;
            }
            if (!templates.ContainsKey(size))
            {
                warnings.Add($"Cluster passive {id}: cluster template for size {size} is unavailable; skipped.");
                continue;
            }
            clusterIds.Add(ClientClusterId(cells, templates, at.Value, size, index));
        }

        // Sockets inside cluster jewels are ordinary PassiveSkills IDs in PoB; the client counts them as cluster nodes.
        foreach (uint id in build.Tree.Nodes.Where(n => n <= ushort.MaxValue))
        {
            if (!cells.ByNode.TryGetValue((ushort)id, out int cell) || cells.Parent(cell) is not int parent) continue;
            if (!jewelByCell.TryGetValue(parent, out var host) || host.ClusterSize is not int hostSize) continue;
            if (!templates.TryGetValue(hostSize, out var template)) continue;
            int position = -1;
            if (hostSize == 2 && SocketCount(host.Text) == 1)
            {
                position = 6;
            }
            else
            {
                int[] order = [0, 2, 1];
                int k = hostSize < 2 ? 0 : Array.IndexOf(order, cells.Index[cell]);
                if (k >= 0 && k < template.Socket.Length) position = template.Socket[k];
            }
            if (position < 0)
            {
                warnings.Add($"Cluster socket {id}: socket position could not be mapped; skipped.");
                continue;
            }
            clusterIds.Add(ClientClusterId(cells, templates, parent, hostSize, position));
        }

        // 6. Points budget, Bandit, Pantheon
        int ordinary = passives.Count;
        int granted = tree.PointsGranted(passives);
        int extra = Math.Max(0, ordinary + clusterIds.Count - (build.Level - 1) - granted - NativeProgress.AscendancyPoints(build, ctx));
        if (extra > 24)
        {
            string msg = $"The selected tree requires {extra} extra passive points, exceeding the campaign quest budget of 24.";
            if (strict) throw new ArgumentException(msg);
            warnings.Add(msg);
        }

        string? bandit = null;
        if (!string.IsNullOrWhiteSpace(build.Bandit) && !build.Bandit.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            if (build.Bandit is not ("Eramir" or "Alira" or "Kraityn" or "Oak"))
                throw new InvalidDataException($"Unknown bandit choice '{build.Bandit}'.");
            bandit = build.Bandit;
        }

        string? pantheonMajor = ResolvePantheon(ctx, build.PantheonMajor, strict, warnings);
        string? pantheonMinor = ResolvePantheon(ctx, build.PantheonMinor, strict, warnings);

        // Remove warnings for lines already handled by ApplyPassiveHashMods or item-granted skills.
        warnings.RemoveAll(w => HandledPassiveLine(w, ctx));
        warnings.RemoveAll(w => w.Contains("item-granted skill source", StringComparison.Ordinal));
        var distinctWarnings = warnings.Distinct().ToArray();

        if (strict)
        {
            var losses = distinctWarnings.Where(w =>
                w.StartsWith("Skipped", StringComparison.Ordinal)
                || w.StartsWith("Jewel ", StringComparison.Ordinal)
                || w.StartsWith("Cluster ", StringComparison.Ordinal))
                .ToArray();
            if (losses.Length > 0)
                errors.AddRange(losses);
        }

        // Build inventories map (only replaced rows, sequential placement IDs).
        var inventories = new Dictionary<byte, IReadOnlyList<PobSavedPlacement>>();
        uint nextId = 1;
        foreach (var (row, placements) in equipment.Inventories)
            inventories[row] = [.. placements.Select(p => p with { Id = nextId++ })];
        if (jewels.Count > 0)
            inventories[PlayerInventories.PassiveJewels] =
                [.. jewels.OrderBy(j => j.Cell).Select(j => new PobSavedPlacement(nextId++, (byte)j.Cell, 0, j.Item))];

        int equippedCount = equipment.Inventories.Sum(i => i.Value.Count);
        int gemCount = equipment.Inventories.SelectMany(i => i.Value)
            .Sum(i => i.Item.Sockets?.Count(s => s.Gem is not null) ?? 0);

        string classDisplay = ascendancyDisplay.Length > 0 ? $"{build.Class} ({ascendancyDisplay})" : build.Class.ToString();
        string summary = $"{classDisplay}, level {build.Level}; {equippedCount} item(s), {gemCount} gem(s), {ordinary} passive(s)";

        PobPreparedBuild? prepared = errors.Count == 0
            ? new PobPreparedBuild(
                build.Class,
                build.Level,
                experience,
                ascendancyDisplay,
                ascendancyId,
                DefaultAscendancyRevision,
                ascendancyNodes,
                ascendancyAwards,
                hasAscendancyProgress,
                descendancy == 0 ? null : (byte)descendancy,
                descendancyNodes.Count == 0 ? null : descendancyNodes,
                passives,
                masteries,
                tattoos.Count > 0 ? tattoos : null,
                tattooKeystones.Count > 0 ? tattooKeystones : null,
                checked((ushort)extra),
                clusterIds.Count > 0 ? [.. clusterIds] : null,
                pantheonMajor,
                pantheonMinor,
                bandit,
                inventories,
                equipment.SkillBar,
                rawInput,
                summary,
                distinctWarnings)
            : null;

        return new PobPreviewResult(
            Success: errors.Count == 0,
            Class: build.Class.ToString(),
            Ascendancy: ascendancyDisplay,
            Bloodline: bloodlineDisplay,
            Level: build.Level,
            Bandit: bandit ?? "",
            PantheonMajor: pantheonMajor ?? "",
            PantheonMinor: pantheonMinor ?? "",
            TreeVersion: build.Tree.Version,
            PassiveCount: ordinary,
            AscendancyNodeCount: ascendancyNodes.Count,
            BloodlineNodeCount: descendancyNodes.Count,
            MasteryCount: masteries.Count,
            ClusterCount: clusterIds.Count,
            TreeJewelCount: jewels.Count,
            TattooCount: tattoos.Count,
            ExtraPassivePoints: extra,
            EquippedItemCount: equippedCount,
            SocketedGemCount: gemCount,
            ItemSummaries: itemSummaries,
            SkillSummaries: equipment.SkillSummaries,
            Warnings: distinctWarnings,
            Errors: errors,
            Summary: summary,
            PreparedBuild: prepared);
    }

    static (uint Experience, List<ushort> Passives, Dictionary<ushort, ushort> Masteries,
        Dictionary<ushort, string> Tattoos, Dictionary<ushort, ushort> TattooKeystones)
        PrepareCharacterProgress(ParsedPobBuild build, PobDataContext ctx, bool strict, List<string> warnings)
    {
        if (!Enum.IsDefined(build.Class) || build.Level is < 1 or > 100)
            throw new ArgumentException("The build must use a supported character class and a level from 1 to 100.");
        var tree = build.Tree;
        if (tree.ClassId != (int)build.Class)
            throw new ArgumentException("The build's class does not match its selected passive tree.");

        var characters = ctx.Table("Characters");
        int classRow = -1;
        for (int row = 0; row < characters.Count; row++)
            if (characters[row].Int("IntegerId") == (int)build.Class) classRow = row;
        if (classRow < 0)
            throw new ArgumentException($"The Characters table in data/client.db does not contain {build.Class}.");

        uint? xp = null;
        foreach (var entry in ctx.Table("ExperienceLevels"))
            if (entry.Int("Level") == build.Level)
                xp = entry.UInt("Experience");
        if (xp is null || (build.Level > 1 && xp == 0))
            throw new ArgumentException($"The ExperienceLevels table in data/client.db has no valid experience for level {build.Level}.");

        if (string.IsNullOrEmpty(tree.Version))
            warnings.Add("The build does not specify a passive-tree version; all selected node and mastery IDs were validated against 3.29 data.");

        var passiveTree = ctx.PassiveTree;
        var passiveTable = ctx.Table("PassiveSkills");
        var metadata = ctx.Shared("passive-row-index", static c =>
        {
            var nodes = new Dictionary<uint, int>();
            var ps = c.Table("PassiveSkills");
            for (int i = 0; i < ps.Count; i++)
                if (ps[i].UIntOrNull("PassiveSkillGraphId") is uint id && id > 0)
                    nodes.TryAdd(id, i);
            return nodes;
        });

        var passives = new List<ushort>();
        var masteries = new Dictionary<ushort, ushort>();
        var seen = new HashSet<uint>();
        bool hasSkillType = passiveTable.HasColumn("SkillType");
        bool hasDescendancyKey = passiveTable.HasColumn("DescendancyKey");

        foreach (uint id in tree.Nodes)
        {
            if (!seen.Add(id))
                throw new ArgumentException($"Passive {id} occurs more than once in the selected tree.");
            if (id > ushort.MaxValue) continue; // Cluster node IDs handled separately.
            if (!metadata.TryGetValue(id, out int rowIndex) || passiveTree.Find((ushort)id) is not { } node)
                throw new ArgumentException($"Passive {id} is absent from this client's 3.29 passive tree.");
            if (node.IsAscendancy) continue;

            var raw = passiveTable[rowIndex];
            if (raw.BoolOrFalse("IsExpansion") || raw.BoolOrFalse("IsProxyPassive") || raw.BoolOrFalse("IsAnointmentOnly")
                || (hasSkillType && (raw.IntOrNull("SkillType") ?? 0) != 0)
                || (hasDescendancyKey && !raw.IsNull("DescendancyKey")))
                continue;

            if (node.IsStart)
            {
                if (!raw.Ints("Characters").Contains(classRow))
                    throw new ArgumentException($"The selected tree contains another class's starting node ({id}).");
                continue;
            }
            passives.Add((ushort)id);
        }

        foreach (var (nodeId, effectId) in tree.Masteries)
        {
            if (!passives.Contains(nodeId))
                throw new ArgumentException($"Mastery effect {effectId} references unallocated passive {nodeId}.");
            if (passiveTree.Find(nodeId) is not { MasteryGroup: >= 0 })
                throw new ArgumentException($"Mastery effect {effectId} is not valid for passive {nodeId} in 3.29.");
            if (passiveTree.FindEffect(effectId) is not { } effect
                || effect.Hash != effectId
                || !passiveTree.IsEffectFor(nodeId, effect)
                || masteries.ContainsValue(effectId))
                throw new ArgumentException($"Mastery passive {nodeId}: effect {effectId} is unavailable, incompatible, or already selected.");
            masteries.Add(nodeId, effectId);
        }

        bool IsRunegrafted(ushort nodeId) =>
            tree.Overrides.Any(o => o.NodeId == nodeId && o.Name.StartsWith("Runegraft ", StringComparison.Ordinal));
        foreach (ushort nodeId in passives)
        {
            if (passiveTree.Find(nodeId) is { MasteryGroup: >= 0 } && !masteries.ContainsKey(nodeId) && !IsRunegrafted(nodeId))
            {
                string msg = $"Mastery passive {nodeId}: no mastery effect was selected.";
                if (strict) throw new ArgumentException(msg);
                warnings.Add(msg);
            }
        }

        var tattoos = TattooResolver.Prepare(tree.Overrides, passiveTree, ctx, strict, warnings);
        return (xp.Value, passives, masteries, tattoos.Tattoos, tattoos.Keystones);
    }

    // Decodes both PoB v1 and v2 cluster node hashes (>= 0x10000).
    // Bit layout: [0..3] index (0..11; 12 = mastery decoration), [4..5] size (0=Small, 1=Medium, 2=Large),
    // [6..8] large socket index (0..5), [9..10] medium socket index (0..2).
    public static (int Index, int Size, int Large, int Medium) DecodeClusterNodeId(uint id) =>
        ((int)(id & 0xF), (int)((id >> 4) & 3), (int)((id >> 6) & 7), (int)((id >> 9) & 3));

    static ushort ClientClusterId(JewelCells cells, Dictionary<int, ClusterTemplates.Template> templates, int cell, int size, int index)
    {
        var template = templates[size];
        int start = size < cells.Starts[cell].Length ? cells.Starts[cell][size] : 0;
        int position = (index + start) % template.Total;
        return (ushort)(cells.Base(cell) + (cells.Size[cell] == 2 ? position : position / 2));
    }

    static int SocketCount(string text) =>
        Regex.Match(text, @"Adds (\d+) Jewel Socket", RegexOptions.IgnoreCase) is { Success: true } m
            ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 2;

    static string StripClusterMetadata(string text)
    {
        var lines = text.Replace("\r", "").Split('\n');
        bool structure = Regex.IsMatch(text, @"^Cluster Jewel Skill:\s*\S+", RegexOptions.Multiline)
            && Regex.IsMatch(text, @"Adds \d+ Passive Skills");
        var output = new List<string>();
        int remaining = 0, marker = -1, kept = 0;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith("Implicits:", StringComparison.Ordinal) && int.TryParse(line[10..], out int count))
            {
                remaining = count;
                marker = output.Count;
                output.Add(raw);
                continue;
            }
            bool metadata = line.StartsWith("Cluster Jewel Skill:", StringComparison.Ordinal)
                || line.StartsWith("Cluster Jewel Node Count:", StringComparison.Ordinal);
            string plain = Regex.Replace(line, @"^(?:\{[^}]+\})+", "");
            bool remove = metadata || plain.StartsWith("Added Small Passive Skills grant:", StringComparison.Ordinal)
                || (structure && Regex.IsMatch(plain, @"^Adds \d+ Passive Skills$"));
            bool implicitLine = !metadata && remaining > 0 && line.Length > 0;
            if (implicitLine) remaining--;
            if (remove) continue;
            if (implicitLine) kept++;
            output.Add(raw);
        }
        if (marker >= 0) output[marker] = "Implicits: " + kept;
        return string.Join('\n', output);
    }

    static PobSavedItem FixClusterEnchant(PobSavedItem item, string text, int size, PobDataContext ctx, List<string> warnings)
    {
        string title = UniqueCatalog.Title(text);
        string? skill = Regex.Match(text, @"^Cluster Jewel Skill:\s*(\S+)", RegexOptions.Multiline) is { Success: true } s
            ? s.Groups[1].Value : null;
        int count = Regex.Match(text, @"Adds (\d+) Passive Skills") is { Success: true } a
            ? int.Parse(a.Groups[1].Value, CultureInfo.InvariantCulture)
            : Regex.Match(text, @"^Cluster Jewel Node Count:\s*(\d+)", RegexOptions.Multiline) is { Success: true } n
                ? int.Parse(n.Groups[1].Value, CultureInfo.InvariantCulture) : 0;

        int theme = -1;
        if (skill is not null && ctx.HasTable("PassiveTreeExpansionSkills"))
        {
            var themes = ctx.Shared("cluster-themes", static c =>
            {
                var names = c.Table("PassiveSkills").Select(r => r.Text("Id") ?? "").ToArray();
                var ex = c.Table("PassiveTreeExpansionSkills");
                var map = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < ex.Count; i++)
                {
                    int key = ex[i].Int("PassiveSkillsKey");
                    if (key >= 0 && key < names.Length)
                        map.TryAdd(names[key], i);
                }
                return map;
            });
            theme = themes.GetValueOrDefault(skill, -1);
        }

        if (theme < 0)
        {
            var wording = Regex.Matches(text, @"Added Small Passive Skills grant:[ \t]*([^\r\n]+)")
                .Select(m => ThemeWording(m.Groups[1].Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (wording.Count > 0 && ctx.HasTable("PassiveTreeExpansionSkills"))
            {
                var matchingThemes = ctx.Shared("cluster-theme-wording", ClusterThemeWording)
                    .Where(t => t.Size == size && wording.SetEquals(t.Lines.Select(ThemeWording)))
                    .Select(t => t.Index).Distinct().Take(2).ToArray();
                if (matchingThemes.Length == 1) theme = matchingThemes[0];
            }
        }

        if (theme < 0)
        {
            warnings.Add($"Cluster jewel '{title}': theme '{skill ?? "unknown"}' was not found.");
            theme = 0;
        }
        if (count <= 0)
            warnings.Add($"Cluster jewel '{title}': passive node count was not found.");

        // The text parser can resolve the count line to a different mod with the same count stat.
        var mods = (item.Mods ?? []).Where(m => m.Id != "JewelExpansionPassiveNodes"
            && ctx.Mods.ById(m.Id)?.Stats.Any(s => s.Name == "local_jewel_expansion_passive_node_count") != true).ToList();
        mods.Insert(0, new PobSavedMod("JewelExpansionPassiveNodes", PobModSection.Enchant, [theme + 1, count]));
        return item with { Mods = mods };
    }

    // Path of Building drops the client's "Global" ("12% increased Global Physical Damage") from a theme's line.
    static string ThemeWording(string line) => line.Trim().Replace("Global ", "", StringComparison.Ordinal);

    static (int Index, int Size, string[] Lines)[] ClusterThemeWording(PobDataContext ctx)
    {
        var passives = ctx.Table("PassiveSkills");
        var stats = ctx.Table("Stats");
        var themes = ctx.Table("PassiveTreeExpansionSkills");
        var modifiers = new List<ModCatalog.Mod>();
        foreach (var theme in themes)
        {
            if (theme.IntOrNull("PassiveSkillsKey") is not int key || (uint)key >= (uint)passives.Count) continue;
            var passive = passives[key];
            var values = new List<ModCatalog.ModStat>();
            var statKeys = passive.Ints("Stats");
            for (int i = 0; i < statKeys.Length; i++)
            {
                if ((uint)statKeys[i] >= (uint)stats.Count || stats[statKeys[i]].Text("Id") is not { } name) continue;
                string column = $"Stat{i + 1}Value";
                if (!passives.HasColumn(column) || passive.IntOrNull(column) is not int value) continue;
                values.Add(new((uint)statKeys[i], name, value, value));
            }
            if (values.Count > 0)
                modifiers.Add(new(theme.Index, theme.Index.ToString(CultureInfo.InvariantCulture), 0, "", 0, 0, 0, values));
        }
        return [.. NativeModText.Build(ctx, modifiers).Select(pattern =>
        {
            int index = int.Parse(pattern.Id, CultureInfo.InvariantCulture);
            int size = themes.HasColumn("PassiveTreeExpansionJewelSizesKey")
                ? themes[index].IntOrNull("PassiveTreeExpansionJewelSizesKey") ?? -1 : -1;
            return (index, size, pattern.Lines);
        })];
    }

    static PobSavedItem ApplyPassiveHashMods(PobSavedItem item, string text, PobDataContext ctx)
    {
        var added = new List<PobSavedMod>();
        if (Regex.Match(text, @"Passive Skills in Radius of (.+?) can be Allocated", RegexOptions.IgnoreCase) is { Success: true } escape
            && GraphIdByName(ctx, escape.Groups[1].Value.Trim(), ascendancy: false) is int keystone)
            added.Add(new PobSavedMod("JewelUniqueAllocateDisconnectedPassivesAroundKeystone", PobModSection.Explicit, [keystone, 800]));

        foreach (Match forbidden in Regex.Matches(text, @"Allocates (.+?) if you have the matching modifier on Forbidden (Flame|Flesh)"))
            if (GraphIdByName(ctx, forbidden.Groups[1].Value.Trim(), ascendancy: true) is int notable)
                added.Add(new PobSavedMod(
                    forbidden.Groups[2].Value == "Flesh" ? "PuzzlePieceCleansingFireUnique__1" : "PuzzlePieceGreatTangleUnique__1",
                    PobModSection.Explicit,
                    [notable]));

        if (added.Count == 0) return item;
        var ids = added.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        return item with { Mods = [.. (item.Mods ?? []).Where(m => !ids.Contains(m.Id)), .. added] };
    }

    static bool HandledPassiveLine(string warning, PobDataContext ctx)
    {
        if (Regex.Match(warning, @"modifier '(.*)'") is not { Success: true } quoted) return false;
        string line = quoted.Groups[1].Value;
        if (Regex.Match(line, @"^Passive Skills in Radius of (.+?) can be Allocated", RegexOptions.IgnoreCase) is { Success: true } escape)
            return GraphIdByName(ctx, escape.Groups[1].Value.Trim(), ascendancy: false) is not null;
        if (Regex.Match(line, @"^Allocates (.+?) if you have the matching modifier on Forbidden (?:Flame|Flesh)") is { Success: true } forbidden)
            return GraphIdByName(ctx, forbidden.Groups[1].Value.Trim(), ascendancy: true) is not null;
        return line.StartsWith("without being connected to your tree", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("Passage", StringComparison.Ordinal);
    }

    internal static int? GraphIdByName(PobDataContext ctx, string name, bool ascendancy, bool notable = false)
    {
        var map = ctx.Shared("passive-graph-by-name", static c =>
        {
            var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in c.Table("PassiveSkills"))
            {
                string n = r.Text("Name") ?? "";
                if (n.Length == 0) continue;
                bool asc = !r.IsNull("AscendancyKey");
                bool keystone = r.BoolOrFalse("IsKeystone");
                bool isNotable = r.BoolOrFalse("IsNotable");
                int graph = r.Int("PassiveSkillGraphId");
                if (asc || keystone) dict.TryAdd(n + (asc ? "|a" : "|k"), graph);
                if (isNotable && !asc) dict.TryAdd(n + "|n", graph);
            }
            return dict;
        });
        return map.TryGetValue(name + (notable ? "|n" : ascendancy ? "|a" : "|k"), out int found) ? found : null;
    }

    static string? ResolvePantheon(PobDataContext ctx, string? god, bool strict, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(god) || god.Equals("None", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!ctx.HasTable("PantheonPanelLayout"))
        {
            if (strict) throw new InvalidDataException($"Pantheon table is missing; cannot resolve '{god}'.");
            warnings.Add($"Skipped Pantheon '{god}': PantheonPanelLayout table is missing from data/client.db.");
            return null;
        }
        foreach (var row in ctx.Table("PantheonPanelLayout"))
        {
            string id = row.Text("Id") ?? "";
            string godName = row.TextOrNull("GodName1") ?? "";
            if (string.Equals(id, god, StringComparison.OrdinalIgnoreCase)
                || godName.EndsWith(" " + god, StringComparison.OrdinalIgnoreCase)
                || string.Equals(godName, god, StringComparison.OrdinalIgnoreCase))
                return id;
        }
        if (strict) throw new InvalidDataException($"Unknown native Pantheon selection '{god}'.");
        warnings.Add($"Skipped unknown Pantheon selection '{god}'.");
        return null;
    }

    static PobPreviewResult Failure(string error, ParsedPobBuild? build = null) =>
        Failure([error], [], build);

    static PobPreviewResult Failure(IReadOnlyList<string> errors, IReadOnlyList<string> warnings, ParsedPobBuild? build) =>
        new(
            Success: false,
            Class: build?.Class.ToString() ?? "",
            Ascendancy: build?.Ascendancy is { Length: > 0 } a && !a.Equals("None", StringComparison.OrdinalIgnoreCase) ? a : "",
            Bloodline: "",
            Level: build?.Level ?? 0,
            Bandit: build?.Bandit is { Length: > 0 } b && !b.Equals("None", StringComparison.OrdinalIgnoreCase) ? b : "",
            PantheonMajor: build?.PantheonMajor is { Length: > 0 } pm && !pm.Equals("None", StringComparison.OrdinalIgnoreCase) ? pm : "",
            PantheonMinor: build?.PantheonMinor is { Length: > 0 } pn && !pn.Equals("None", StringComparison.OrdinalIgnoreCase) ? pn : "",
            TreeVersion: build?.Tree.Version,
            PassiveCount: build?.Tree.Nodes.Count ?? 0,
            AscendancyNodeCount: 0,
            BloodlineNodeCount: 0,
            MasteryCount: build?.Tree.Masteries.Count ?? 0,
            ClusterCount: 0,
            TreeJewelCount: build?.Tree.Jewels.Count ?? 0,
            TattooCount: build?.Tree.Overrides.Count ?? 0,
            ExtraPassivePoints: 0,
            EquippedItemCount: 0,
            SocketedGemCount: 0,
            ItemSummaries: [],
            SkillSummaries: [],
            Warnings: warnings,
            Errors: errors,
            Summary: errors.FirstOrDefault() ?? "PoB import failed.",
            PreparedBuild: null);
}
