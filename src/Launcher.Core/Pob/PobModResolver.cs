using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Waypoint.Pob;

// ---------------------------------------------------------------------------
// NativeModText (PR #114: stat.Name + fixed global stats without description hidden)
// ---------------------------------------------------------------------------

internal static class NativeModText
{
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    internal static readonly Regex Number = new(@"([+-]?)\((-?\d+(?:\.\d+)?)-(-?\d+(?:\.\d+)?)\)|[+-]?\d+(?:\.\d+)?", RegexOptions.CultureInvariant);
    static readonly Regex Placeholder = new(@"\{(\d*)(?::([^}]+))?\}", RegexOptions.CultureInvariant);

    public sealed record Binding(int Stat, double Scale, double Literal = 0, int? Precision = null);
    public sealed record Condition(int Stat, string Text);

    public sealed record Pattern(string Id, string[] Lines, int[] Defaults, Binding[] Bindings, Condition[] Conditions)
    {
        public int[]? Values(double[] numbers)
        {
            if (numbers.Length != Bindings.Length) return null;
            var values = Defaults.ToArray();
            var assigned = new Dictionary<int, int>();
            for (int n = 0; n < numbers.Length; n++)
            {
                var b = Bindings[n];
                if (b.Stat < 0)
                {
                    if (Math.Abs(numbers[n] - b.Literal) > 1e-6) return null;
                    continue;
                }
                double native = numbers[n] / b.Scale;
                if (!double.IsFinite(native) || native < int.MinValue || native > int.MaxValue) return null;
                if (Math.Abs(native - Math.Round(native)) > 1e-5)
                {
                    if (b.Precision is not int precision) return null;
                    double chosen = Math.Round(native);
                    double tolerance = Math.Pow(10, -precision) / 2 + 1e-9;
                    bool Displays(double value) => Math.Abs(value * b.Scale - numbers[n]) < tolerance;
                    if (!Displays(chosen) || Displays(chosen - 1) || Displays(chosen + 1)) return null;
                    native = chosen;
                }
                int value = checked((int)Math.Round(native));
                if (assigned.TryGetValue(b.Stat, out int previous) && previous != value) return null;
                assigned[b.Stat] = values[b.Stat] = value;
            }
            return Conditions.All(c => Holds(c.Text, c.Stat < 0 ? 0 : values[c.Stat])) ? values : null;
        }
    }

    sealed record Fragment(string Text, Binding[] Bindings);
    sealed record State(int[] Low, int[] High, HashSet<string> Done, List<Fragment> Fragments, List<Condition> Conditions);

    public static IReadOnlyList<Pattern> Build(PobDataContext ctx, IEnumerable<ModCatalog.Mod>? mods = null, bool reflected = false)
    {
        var descriptions = StatDescriptions.Load(ctx);
        if (descriptions.All.Count == 0)
            throw new InvalidDataException("Missing stat descriptions in data/client.db (or data/stat-descriptions.txt).");

        var byStat = descriptions.All.SelectMany(d => d.Stats.Select(s => (Stat: s, Description: d)))
            .ToLookup(p => p.Stat, p => p.Description);
        var result = new List<Pattern>();

        foreach (var mod in mods ?? ctx.Mods.All)
        {
            var positions = mod.Stats.Select((s, i) => (Id: s.Name, i))
                .GroupBy(x => x.Id)
                .ToDictionary(g => g.Key, g => g.Last().i);
            // Reflection can reverse a scalable affix. Include both wording variants from
            // the stat description, while keeping fixed flags and hidden stats intact.
            bool Reversible(ModCatalog.ModStat stat) => stat.Scalable && (stat.Min != stat.Max ||
                byStat[stat.Name].Any(d => d.Stats.Count == 1 && d.Variants.Any(v => Placeholder.IsMatch(v.Text))));
            // A modifier with a "local_display_" stat shows that line on the item; its other stats (the aura or buff
            // it grants, a consumed-gem count) can have lines of their own that the item does not show. Word it both
            // ways.
            bool Display(ModCatalog.ModStat s) => s.Name.StartsWith("local_display_", StringComparison.Ordinal);
            bool[] passes = mod.Stats.Any(Display) && mod.Stats.Any(s => !Display(s) && s.Min == s.Max) ? [false, true] : [false];
            foreach (bool displayOnly in passes)
            {
            var states = new List<State>
            {
                new(mod.Stats.Select(s => Math.Min(s.Min, s.Max)).ToArray(),
                    mod.Stats.Select(s => Math.Max(s.Min, s.Max)).ToArray(), [], [], []),
            };
            if (reflected && mod.GenerationType is 1 or 2 && mod.Domain is 1 or 9 or 28 && mod.Stats.Any(Reversible))
                states.Add(new(mod.Stats.Select(s => Reversible(s) ? -int.MaxValue : Math.Min(s.Min, s.Max)).ToArray(),
                    mod.Stats.Select(s => Reversible(s) ? int.MaxValue : Math.Max(s.Min, s.Max)).ToArray(), [], [], []));

            string? presence = null;
            foreach (var stat in mod.Stats)
            {
                if (displayOnly && !Display(stat) && stat.Min == stat.Max)
                {
                    states = [.. states.Select(s => s with { Done = new HashSet<string>(s.Done) { stat.Name } })];
                    continue;
                }
                // The client wraps the displayed stat with a condition from ClientStrings.
                // Its second, local stat is a fixed flag and has no stat description of its own.
                if (mod.GenerationType is 28 or 29 && stat.Min == 1 && stat.Max == 1 && stat.Name is
                    "local_influence_mod_requires_unique_monster_presence" or "local_influence_mod_requires_celestial_boss_presence")
                {
                    presence = stat.Name == "local_influence_mod_requires_unique_monster_presence"
                        ? "While a Unique Enemy is in your Presence, " : "While a Pinnacle Atlas Boss is in your Presence, ";
                    continue;
                }
                var next = new List<State>();
                foreach (var state in states)
                {
                    if (state.Done.Contains(stat.Name)) { next.Add(state); continue; }
                    int at = positions[stat.Name];
                    if (stat.Name is "local_jewel_effect_base_radius" or "dummy_stat_display_nothing" or "number_of_stackable_unique_jewels"
                        && state.Low[at] == state.High[at])
                    {
                        next.Add(state with { Done = new HashSet<string>(state.Done) { stat.Name } });
                        continue;
                    }
                    // A stat fixed at zero is not on the item, so its own line never shows ("+0 to Level of all Raise
                    // Zombie Gems" beside an elevated "+2 to Level of all Raise Spectre Gems").
                    if (state.Low[at] == 0 && state.High[at] == 0 && byStat[stat.Name].All(d => d.Stats.Count == 1))
                    {
                        next.Add(state with { Done = new HashSet<string>(state.Done) { stat.Name } });
                        continue;
                    }
                    // Fixed global stats with no description (e.g. grant_focus_skill on Jun unveiled mods) are hidden.
                    bool hidden = state.Low[at] == state.High[at] && (stat.Name == "local_jewel_effect_base_radius"
                        || state.Low[at] == 0 || !stat.Local && !byStat[stat.Name].Any());
                    bool rendered = false;
                    foreach (var description in byStat[stat.Name])
                    {
                        foreach (var variant in description.Variants)
                        {
                            int[] low = state.Low.ToArray(), high = state.High.ToArray();
                            var conditions = state.Conditions.ToList();
                            bool valid = true;
                            for (int i = 0; i < description.Stats.Count; i++)
                            {
                                int position = positions.GetValueOrDefault(description.Stats[i], -1);
                                string condition = variant.Conditions[i];
                                if (position < 0) valid &= Holds(condition, 0);
                                else valid &= Restrict(condition, ref low[position], ref high[position]);
                                conditions.Add(new(position, condition));
                            }
                            if (!valid || Render(variant, description.Stats, positions, low, high) is not { } fragment) continue;
                            var done = new HashSet<string>(state.Done);
                            done.UnionWith(description.Stats);
                            next.Add(new(low, high, done, [.. state.Fragments, fragment], conditions));
                            rendered = true;
                        }
                        if (rendered) break;
                    }
                    if (!rendered && hidden)
                        next.Add(state with { Done = new HashSet<string>(state.Done) { stat.Name } });
                }
                states = next;
                if (states.Count == 0) break;
            }

            foreach (var state in states)
            {
                if (state.Fragments.Count == 0) continue;
                var bindings = state.Fragments.SelectMany(f => f.Bindings).ToArray();
                if (Enumerable.Range(0, mod.Stats.Count).Any(i => state.Low[i] != state.High[i] && !bindings.Any(b => b.Stat == i)))
                    continue;
                result.Add(new Pattern(
                    mod.Id,
                    state.Fragments.SelectMany(f => ((presence ?? "") + f.Text).Replace("\\n", "\n").Split('\n')).ToArray(),
                    state.Low,
                    bindings,
                    state.Conditions.ToArray()));
            }
            }
        }
        return result;
    }

    /// <summary>The stats with a description line worded like <paramref name="wording"/> (see <see cref="ModText.Wording"/>),
    /// whatever values the client's modifiers give them.</summary>
    internal static HashSet<string> StatsWorded(PobDataContext ctx, string wording) => [.. StatDescriptions.Load(ctx).All
        .Where(d => d.Variants.Any(v => Placeholder.Replace(v.Text, "0").Replace("\\n", "\n").Split('\n')
            .Any(line => ModText.Wording(line) == wording)))
        .SelectMany(d => d.Stats)];

    static Fragment? Render(StatDescriptions.Variant variant, IReadOnlyList<string> stats,
        Dictionary<string, int> positions, int[] low, int[] high)
    {
        var scales = Enumerable.Repeat(1d, stats.Count).ToArray();
        var precision = new int?[stats.Count];
        foreach (var (name, index) in variant.Handlers)
        {
            if (name == "canonical_stat") continue;
            if (index < 1 || index > scales.Length) return null;
            double? factor = name switch
            {
                "negate" => -1,
                "divide_by_one_hundred" or "divide_by_one_hundred_2dp_if_required" or "divide_by_one_hundred_2dp" => .01,
                "divide_by_one_hundred_and_negate" => -.01,
                "negate_and_double" => -2,
                "per_minute_to_per_second" or "per_minute_to_per_second_2dp" or "per_minute_to_per_second_0dp"
                    or "per_minute_to_per_second_1dp" or "per_minute_to_per_second_2dp_if_required" => 1d / 60,
                "milliseconds_to_seconds" or "milliseconds_to_seconds_2dp" or "milliseconds_to_seconds_2dp_if_required"
                    or "milliseconds_to_seconds_0dp" or "milliseconds_to_seconds_1dp" => .001,
                "divide_by_ten" or "divide_by_ten_0dp" or "divide_by_ten_1dp" or "divide_by_ten_1dp_if_required"
                    or "deciseconds_to_seconds" or "locations_to_metres" or "divide_by_twenty_then_double_0dp" => .1,
                "divide_by_three" => 1d / 3,
                "divide_by_four" => .25,
                "divide_by_twelve" => 1d / 12,
                "divide_by_fifteen_0dp" => 1d / 15,
                "divide_by_twenty" => .05,
                "times_one_point_five" => 1.5,
                "divide_by_two_0dp" => .5,
                "divide_by_five" => .2,
                "divide_by_one_thousand" => .001,
                "double" => 2,
                "times_twenty" => 20,
                _ => null,
            };
            if (factor is null) return null;
            scales[index - 1] *= factor.Value;
            if (name.Contains("2dp", StringComparison.Ordinal)) precision[index - 1] = 2;
            else if (name.Contains("1dp", StringComparison.Ordinal)) precision[index - 1] = 1;
            else if (name.Contains("0dp", StringComparison.Ordinal)) precision[index - 1] = 0;
            else if (name == "per_minute_to_per_second") precision[index - 1] = 2;
        }

        var output = new StringBuilder();
        var bindings = new List<Binding>();

        void Literal(string text)
        {
            output.Append(text);
            foreach (Match number in Number.Matches(text))
                bindings.Add(new(-1, 1, double.Parse(number.Value, NumberStyles.Float, Invariant)));
        }

        int end = 0, automatic = 0;
        foreach (Match placeholder in Placeholder.Matches(variant.Text))
        {
            Literal(variant.Text[end..placeholder.Index]);
            int index = placeholder.Groups[1].Length == 0 ? automatic++ : int.Parse(placeholder.Groups[1].Value, Invariant);
            if (index >= stats.Count) return null;
            int position = positions.GetValueOrDefault(stats[index], -1);
            double lo = position < 0 ? 0 : low[position] * scales[index];
            double hi = position < 0 ? 0 : high[position] * scales[index];
            string Num(double n) => n.ToString("0.########", Invariant);
            string sign = placeholder.Groups[2].Value.Contains('+') && lo >= 0 ? "+" : "";
            output.Append(sign).Append(lo == hi ? Num(lo) : "(" + Num(lo) + "-" + Num(hi) + ")");
            bindings.Add(new(position, scales[index], Precision: precision[index]));
            end = placeholder.Index + placeholder.Length;
        }
        Literal(variant.Text[end..]);
        return output.ToString().Contains('{') ? null : new(output.ToString(), bindings.ToArray());
    }

    static bool Restrict(string condition, ref int low, ref int high)
    {
        if (condition == "#") return true;
        if (condition.StartsWith('!'))
        {
            int excluded = int.Parse(condition[1..], Invariant);
            if (low == excluded) low++;
            if (high == excluded) high--;
        }
        else if (condition.Split('|') is { Length: 2 } range)
        {
            if (range[0] != "#") low = Math.Max(low, int.Parse(range[0], Invariant));
            if (range[1] != "#") high = Math.Min(high, int.Parse(range[1], Invariant));
        }
        else
        {
            int exact = int.Parse(condition, Invariant);
            low = Math.Max(low, exact);
            high = Math.Min(high, exact);
        }
        return low <= high;
    }

    static bool Holds(string condition, double value)
    {
        bool Bound(string s, bool lower) =>
            s == "#" || double.TryParse(s, NumberStyles.Float, Invariant, out var n) && (lower ? value >= n : value <= n);
        if (condition == "#") return true;
        if (condition.StartsWith('!'))
            return double.TryParse(condition[1..], NumberStyles.Float, Invariant, out var n) && value != n;
        var range = condition.Split('|');
        return range.Length == 2
            ? Bound(range[0], true) && Bound(range[1], false)
            : double.TryParse(condition, NumberStyles.Float, Invariant, out var exact) && value == exact;
    }
}

// ---------------------------------------------------------------------------
// IndexedMods (PR #114: s.Name + per-context cached tables)
// ---------------------------------------------------------------------------

internal static class IndexedMods
{
    public static (IReadOnlyList<ModText.Line> Lines, int[] Source) ExpandSockets(
        IReadOnlyList<ModText.Line> lines, IReadOnlyDictionary<string, string[]> entries)
    {
        var expanded = new List<ModText.Line>();
        var source = new List<int>();
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var match = Match(line.Text, @"^-(?<count>[2-3]) to maximum Sockets$");
            int copies = 1;
            if (match.Success)
            {
                int count = Number(match, "count");
                int companions = lines.Count(other => other.Section == line.Section && entries.Any(e =>
                    e.Key.StartsWith("DeepwaterTattooEnchant", StringComparison.Ordinal)
                    && e.Value.Length == 2 && e.Value.Contains("-1 to maximum Sockets")
                    && e.Value.Any(text => text != "-1 to maximum Sockets" && string.Equals(text, other.Text, StringComparison.OrdinalIgnoreCase))));
                if (companions == count) copies = count;
            }
            for (int n = 0; n < copies; n++)
            {
                expanded.Add(copies > 1 ? line with { Text = "-1 to maximum Sockets" } : line);
                source.Add(i);
            }
        }
        return (expanded, source.ToArray());
    }

    sealed record IndexTables(
        Dictionary<string, int> Skills,
        Dictionary<string, int> Supports,
        Dictionary<string, int> NonActive);

    static IndexTables LoadTables(PobDataContext ctx) => ctx.Shared("indexed-mod-tables", static c =>
    {
        Dictionary<string, int> Read(string table, string field)
        {
            if (!c.HasTable(table)) return new(StringComparer.OrdinalIgnoreCase);
            return c.Table(table)
                .Where(r => r.TextOrNull(field) is { Length: > 0 })
                .GroupBy(r => r.Text(field)!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Int("Index"), StringComparer.OrdinalIgnoreCase);
        }
        return new IndexTables(
            Read("IndexableSkillGems", "Name1"),
            Read("IndexableSupportGems", "Name"),
            Read("IndexableNonActiveSupportGems", "Name"));
    });

    static Match Match(string line, string pattern) => Regex.Match(line, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static int Number(Match m, string group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

    public static IReadOnlyList<ModText.Found> Resolve(
        IReadOnlyList<ModText.Line> lines, NativeItem item, ModCatalog mods, PobDataContext ctx)
    {
        var tables = LoadTables(ctx);
        var result = new List<ModText.Found>();
        var used = new HashSet<string>();
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (item.Rarity != PobItemRarity.Unique || line.Section != PobModSection.Explicit) continue;
            string? id = null;
            Dictionary<string, int>? values = null;
            var skill = Match(line.Text, @"^(?<level>[+-]\d+) to Level of all (?<name>.+) Gems$");
            var pearl = Match(line.Text, @"^Skills Socketed in your (?<slot>Helmet|Gloves|Boots) are Supported by level (?<level>\d+) (?<name>.+)$");
            var tree = Match(line.Text, @"^Skills granted by your Passive Tree are Supported by level (?<level>\d+) (?<name>.+)$");
            var support = Match(line.Text, @"^Socketed Gems are Supported by Level (?<level>\d+) (?<name>.+)$");

            if (skill.Success && tables.Skills.TryGetValue(skill.Groups["name"].Value, out int skillIndex))
            {
                id = "RandomSkillUnique__1";
                values = new() { ["random_skill_gem_level_+_level"] = Number(skill, "level"), ["random_skill_gem_level_+_index"] = skillIndex };
            }
            else if ((pearl.Success || tree.Success) && tables.NonActive.TryGetValue((pearl.Success ? pearl : tree).Groups["name"].Value, out int pearlIndex))
            {
                var match = pearl.Success ? pearl : tree;
                int slot = !pearl.Success ? 4 : pearl.Groups["slot"].Value.ToLowerInvariant() switch { "helmet" => 1, "gloves" => 2, _ => 3 };
                int n = used.Contains("UniquePearlSupportOne") ? 2 : 1;
                id = n == 1 ? "UniquePearlSupportOne" : "UniquePearlSupportTwo";
                values = new()
                {
                    [$"local_pearl_random_support_gem_{n}_slot_index"] = slot,
                    [$"local_pearl_random_support_gem_{n}_index"] = pearlIndex,
                    [$"local_pearl_random_support_gem_{n}_level"] = Number(match, "level"),
                };
            }
            else if (support.Success && tables.Supports.TryGetValue(support.Groups["name"].Value, out int supportIndex))
            {
                int level = Number(support, "level");
                bool high = level >= 25;
                id = high ? "RandomSupportUnique__2" : "RandomSupportUnique__1";
                string suffix = high ? "_1" : "";
                values = new() { [$"local_random_support_gem_index{suffix}"] = supportIndex, [$"local_random_support_gem_level{suffix}"] = level };
            }

            if (id is null || values is null || used.Contains(id) || mods.ById(id) is not { } mod
                || mod.Stats.Any(s => !values.ContainsKey(s.Name))) continue;
            int[] native = [.. mod.Stats.Select(s => values[s.Name])];
            bool outside = mod.Stats.Where((s, n) => native[n] < Math.Min(s.Min, s.Max) || native[n] > Math.Max(s.Min, s.Max)).Any();
            used.Add(id);
            result.Add(new(new ItemMod(line.Section, mod.Hash, native), [i], outside));
        }
        return result;
    }
}

// ---------------------------------------------------------------------------
// ModText (PR #114: Eldritch/Vestigial tags, TagsAgree, ImplicitFit, Domain 28, Enchantment)
// ---------------------------------------------------------------------------

internal sealed class ModText
{
    internal sealed record Line(PobModSection Section, string Text, int? Eldritch = null, bool Vestigial = false,
        bool Crafted = false, bool Fractured = false, bool Mutated = false, string? Group = null, bool Unveiled = false,
        bool Crucible = false);
    /// <param name="Added">Lines of the modifier the export does not show, added at their lowest roll (see <see cref="ResolveLoose"/>).</param>
    internal sealed record Found(ItemMod Mod, IReadOnlyList<int> Lines, bool OutsideRoll, IReadOnlyList<string>? Added = null);

    sealed record Entry(NativeModText.Pattern Pattern)
    {
        public string Id => Pattern.Id;
        public string[] Lines => Pattern.Lines;
    }

    sealed record Token(double Low, double High)
    {
        public double Distance(double value) => Math.Max(0, Math.Max(Math.Min(Low, High) - value, value - Math.Max(Low, High)));
    }

    sealed record Candidate(Entry Entry, ModCatalog.Mod Mod, PobModSection Section, int[] Lines, int[] Values, bool Outside, double Distance);

    static readonly Regex Number = new(@"([+-]?)\((-?\d+(?:\.\d+)?)-(-?\d+(?:\.\d+)?)\)|[+-]?\d+(?:\.\d+)?", RegexOptions.CultureInvariant);

    readonly PobDataContext _ctx;
    readonly IReadOnlyDictionary<string, string[]> _entries;
    readonly Lazy<ILookup<string, Entry>> _byWording;

    public ModText(IReadOnlyList<NativeModText.Pattern> patterns, PobDataContext ctx)
    {
        _ctx = ctx;
        // The client ends a few jewel descriptions with a "Passage" line (Thread of Hope, Impossible Escape) that Path of
        // Building never writes: such a modifier matches without it too.
        patterns = [.. patterns.SelectMany(p => p.Lines.Length > 1 && p.Lines[^1] == "Passage"
            ? new[] { p, p with { Lines = p.Lines[..^1] } } : [p])];
        _entries = patterns.Select((p, i) => (p, i)).ToDictionary(x => x.p.Id + "#" + x.i, x => x.p.Lines);
        _byWording = new(() => patterns
            .Select(e => new Entry(e))
            .SelectMany(e => e.Lines.Select(l => (Wording: Wording(l), Entry: e)))
            .ToLookup(p => p.Wording, p => p.Entry));
    }

    static string Canonical(string line)
    {
        const string mana = " Mana per Enemy Killed", curse = "% reduced Curse Duration";
        if (line.StartsWith("Lose ", StringComparison.OrdinalIgnoreCase) && line.EndsWith(mana, StringComparison.OrdinalIgnoreCase)
            && Number.Match(line[5..^mana.Length]) is { Success: true } amount && amount.Value == line[5..^mana.Length])
            return "Gain -" + amount.Value + mana;
        if (line.EndsWith(curse, StringComparison.OrdinalIgnoreCase)
            && Number.Match(line[..^curse.Length]) is { Success: true } duration && duration.Value == line[..^curse.Length])
            return "-" + duration.Value + "% increased Curse Duration";
        return line;
    }

    internal static string Wording(string line) => Number.Replace(Canonical(line), "#").ToLowerInvariant();
    static double Parse(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    static IEnumerable<Token> Tokens(string line) => Number.Matches(Canonical(line)).Select(m =>
    {
        if (!m.Groups[2].Success) { double value = Parse(m.Value); return new Token(value, value); }
        int sign = m.Groups[1].Value == "-" ? -1 : 1;
        return new Token(sign * Parse(m.Groups[2].Value), sign * Parse(m.Groups[3].Value));
    });

    static IEnumerable<double> Values(string line) => Number.Matches(Canonical(line)).Select(m => Parse(m.Value));

    public IReadOnlyList<Found> Resolve(IReadOnlyList<Line> lines, ItemCatalog.BaseType type, NativeItem item, ModCatalog mods,
        UniqueCatalog.UniqueDefinition? unique = null, Func<ItemMod, ModCatalog.Mod, (bool Outside, double Distance)>? scoreExplicit = null,
        bool scaledUnveils = false)
    {
        var classLines = new List<Line>();
        var classSources = new List<int>();
        int header = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Text == "While your Passive Skill Tree connects to a class' starting location, you gain:")
            {
                header = i;
                continue;
            }
            int colon = line.Text.IndexOf(": ", StringComparison.Ordinal);
            string cls = colon > 0 ? line.Text[..colon] : "";
            if (header >= 0 && cls is "Marauder" or "Duelist" or "Ranger" or "Shadow" or "Witch" or "Templar" or "Scion")
            {
                classLines.Add(line with { Text = $"While your Passive Skill Tree connects to the {cls}'s starting location, you gain:" });
                classSources.Add(header);
                classLines.Add(line with { Text = line.Text[(colon + 2)..] });
                classSources.Add(i);
                continue;
            }
            if (header >= 0 && !classSources.Contains(header))
            {
                classLines.Add(lines[header]);
                classSources.Add(header);
            }
            header = -1;
            classLines.Add(line);
            classSources.Add(i);
        }
        if (header >= 0 && !classSources.Contains(header))
        {
            classLines.Add(lines[header]);
            classSources.Add(header);
        }

        // PoB tags only the first physical line of a wrapped vestigial, Foulborn or unveiled modifier.
        // Carry the tag across the exact continuation in the native description.
        for (int i = 0; i < classLines.Count; i++)
        {
            var first = classLines[i];
            if (!first.Vestigial && !first.Mutated && !first.Unveiled) continue;
            foreach (var entry in _byWording.Value[Wording(first.Text)].Where(e => e.Lines.Length > 1
                && mods.ById(e.Id) is { } wrapped && (first.Vestigial ? wrapped.Vestigial : first.Unveiled ? wrapped.Domain == 28 : wrapped.IsMutation)
                && i + e.Lines.Length <= classLines.Count))
            {
                if (!entry.Lines.Select((part, n) => Wording(part) == Wording(classLines[i + n].Text)
                    && (classLines[i + n] with { Text = "", Vestigial = first.Vestigial, Mutated = first.Mutated, Unveiled = first.Unveiled })
                        == (first with { Text = "" })).All(v => v))
                    continue;
                for (int n = 1; n < entry.Lines.Length; n++)
                    classLines[i + n] = classLines[i + n] with { Vestigial = first.Vestigial, Mutated = first.Mutated, Unveiled = first.Unveiled };
                break;
            }
        }

        var (expanded, socketSources) = IndexedMods.ExpandSockets(classLines, _entries);
        int[] source = [.. socketSources.Select(i => classSources[i])];
        return ResolveCore(expanded, type, item, mods, unique, scoreExplicit, scaledUnveils)
            .Select(f => f with { Lines = f.Lines.Select(i => source[i]).Distinct().ToArray() })
            .ToArray();
    }

    /// <summary>The abyss jewel affixes whose whole description is worded like <paramref name="text"/>, with the values
    /// the line shows, highest tier first.</summary>
    public IReadOnlyList<(ModCatalog.Mod Mod, int[] Values)> AbyssJewelAffixes(string text, ModCatalog mods)
    {
        Line[] lines = [new(PobModSection.Explicit, text)];
        return [.. _byWording.Value[Wording(text)].Distinct()
            .Select(e => mods.ById(e.Id) is { Domain: 13, GenerationType: 1 or 2 } mod && mod.SpawnWeights.Any(w => w.Weight > 0)
                ? Match(e, mod, PobModSection.Explicit, lines, [0], new HashSet<int>(), null) : null)
            .OfType<Candidate>().Select(c => (c.Mod, c.Values))
            .DistinctBy(c => c.Mod.Id).OrderByDescending(c => c.Mod.Level)];
    }

    /// <summary>
    /// A second pass over the lines <see cref="Resolve"/> left. It takes what an export words or tags differently from the
    /// item: a crafted modifier without its crafted tag, the base's own implicit listed among the explicit lines, and a
    /// line that newer Path of Building data words with a value this client's modifier does not roll (the value is kept,
    /// outside the roll).
    /// </summary>
    public IReadOnlyList<Found> ResolveLoose(IReadOnlyList<Line> lines, ItemCatalog.BaseType type, NativeItem item, ModCatalog mods,
        UniqueCatalog.UniqueDefinition? unique)
    {
        var candidates = new List<(Candidate Candidate, int Fit)>();
        foreach (var group in Enumerable.Range(0, lines.Count).GroupBy(i => lines[i] with { Text = "", Crafted = false }))
        {
            var indices = group.ToArray();
            var entries = indices.SelectMany(i => _byWording.Value[Wording(lines[i].Text)])
                .Concat(indices.SelectMany(i => Widened(Wording(lines[i].Text), mods))).Distinct();
            foreach (var entry in entries)
            {
                if (mods.ById(entry.Id) is not { } mod) continue;
                // The base's own implicit, or a synthesis implicit, listed among the explicit lines.
                bool baseImplicit = group.Key.Section == PobModSection.Explicit && (type.Implicits?.Contains(mod) == true
                    || item.Rarity != PobItemRarity.Unique && mod.Id.StartsWith("SynthesisImplicit", StringComparison.Ordinal));
                var line = group.Key with { Section = baseImplicit ? PobModSection.Implicit : group.Key.Section, Crafted = mod.Domain == 9 };
                if (!baseImplicit && !(mod.Domain == 9 ? line.Section == PobModSection.Explicit && mod.GenerationType is 1 or 2
                        : (mod.Domain is 1 or 16 or 28 || mod.Domain == type.ModDomain || item.Rarity == PobItemRarity.Unique)
                            && Accepts(line, mod, type, item, mods)))
                    continue;
                int fit = baseImplicit ? 8 : OriginFit(line, mod, type, item, unique);
                var excluded = new HashSet<int>();
                while (Match(entry, mod, line.Section, lines, indices, excluded, null) is { } candidate)
                {
                    candidates.Add((candidate, fit));
                    excluded.UnionWith(candidate.Lines);
                }
            }
        }

        var used = new HashSet<int>();
        var result = new List<Found>();
        foreach (var (candidate, _) in candidates
            .OrderByDescending(c => c.Candidate.Lines.Length)
            .ThenBy(c => c.Candidate.Outside)
            .ThenByDescending(c => c.Fit)
            .ThenByDescending(c => DomainFit(c.Candidate.Mod, type))
            .ThenBy(c => c.Candidate.Distance)
            .ThenBy(c => c.Candidate.Mod.Id, StringComparer.Ordinal))
        {
            if (candidate.Lines.Any(used.Contains)) continue;
            used.UnionWith(candidate.Lines);
            result.Add(new Found(new ItemMod(candidate.Section, candidate.Mod.Hash, candidate.Values), candidate.Lines, candidate.Outside));
        }

        // A crafted or unveiled modifier newer data shows with fewer lines (the Jun Shatter craft without its Critical
        // Strike Chance line) is the client's craft, its missing lines at their lowest roll.
        for (int i = 0; i < lines.Count; i++)
        {
            if (used.Contains(i) || lines[i].Section != PobModSection.Explicit) continue;
            string wording = Wording(lines[i].Text);
            var best = _byWording.Value[wording].Concat(Widened(wording, mods)).Distinct()
                .Where(e => e.Lines.Length > 1 && e.Lines.Count(l => Wording(l) == wording) == 1)
                .Select(e => (Entry: e, Mod: mods.ById(e.Id)))
                .Where(e => e.Mod is { Domain: 9 or 28, GenerationType: 1 or 2 })
                .Select(e =>
                {
                    var added = e.Entry.Lines.Where(l => Wording(l) != wording).Select(Lowest).ToArray();
                    List<Line> all = [.. lines, .. added.Select(text => lines[i] with { Text = text })];
                    int[] indices = [i, .. Enumerable.Range(lines.Count, added.Length)];
                    return (Candidate: Match(e.Entry, e.Mod!, PobModSection.Explicit, all, indices, new HashSet<int>(), null), Added: added);
                })
                .Where(c => c.Candidate is not null)
                .OrderBy(c => c.Candidate!.Distance).ThenBy(c => c.Candidate!.Mod.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (best.Candidate is not { } found) continue;
            used.Add(i);
            result.Add(new Found(new ItemMod(PobModSection.Explicit, found.Mod.Hash, found.Values), [i], found.Outside, best.Added));
        }
        return result;
    }

    // A description line at the low end of each of its ranges: "(12-13)% increased Critical Strike Chance" → "12% …".
    static string Lowest(string line) => Number.Replace(line, m => m.Groups[2].Success ? m.Groups[1].Value + m.Groups[2].Value : m.Value);

    readonly Dictionary<string, Entry[]> _widened = new(StringComparer.Ordinal);

    // Every description line of the modifiers whose stats a line is worded for, at any value the description words.
    Entry[] Widened(string wording, ModCatalog mods)
    {
        lock (_widened)
        {
            if (_widened.TryGetValue(wording, out var cached)) return cached;
            var stats = NativeModText.StatsWorded(_ctx, wording);
            var wide = stats.Count == 0 ? [] : mods.All.Where(m => m.Stats.Any(s => stats.Contains(s.Name)))
                .Select(m => m with { Stats = [.. m.Stats.Select(s => stats.Contains(s.Name) ? s with { Min = -1_000_000, Max = 1_000_000 } : s)] })
                .ToArray();
            return _widened[wording] = wide.Length == 0 ? [] : [.. NativeModText.Build(_ctx, wide)
                .Where(p => p.Lines.Any(l => Wording(l) == wording)).Select(p => new Entry(p))];
        }
    }

    /// <summary>The modifiers whose description has a line worded like <paramref name="text"/>.</summary>
    public IEnumerable<string> IdsWithLine(string text) => _byWording.Value[Wording(text)].Select(e => e.Id).Distinct();

    public HashSet<string> MatchingBaseImplicits(IReadOnlyList<Line> lines, IReadOnlySet<string> baseModIds, ModCatalog mods,
        bool ignoreRange = false)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in Enumerable.Range(0, lines.Count).GroupBy(i => lines[i] with { Text = "" }))
        {
            var indices = group.ToArray();
            foreach (var entry in indices.SelectMany(i => _byWording.Value[Wording(lines[i].Text)]).Distinct())
                if (baseModIds.Contains(entry.Id) && mods.ById(entry.Id) is { } mod
                    && Match(entry, mod, group.Key.Section, lines, indices, new HashSet<int>(), null) is { } matched
                    && (ignoreRange || !matched.Outside))
                    found.Add(entry.Id);
        }
        return found;
    }

    IReadOnlyList<Found> ResolveCore(IReadOnlyList<Line> lines, ItemCatalog.BaseType type, NativeItem item, ModCatalog mods,
        UniqueCatalog.UniqueDefinition? unique, Func<ItemMod, ModCatalog.Mod, (bool Outside, double Distance)>? scoreExplicit,
        bool scaledUnveils)
    {
        var candidates = new List<Candidate>();
        // Two similarly worded lines can belong to a craft and a natural affix, or
        // to different modGroup records. Never use one to complete the other.
        foreach (var group in Enumerable.Range(0, lines.Count).GroupBy(i => lines[i] with { Text = "" }))
        {
            var source = group.Key;
            var indices = group.ToArray();
            var entries = indices.SelectMany(i => _byWording.Value[Wording(lines[i].Text)]).Distinct();
            foreach (var entry in entries)
            {
                if (mods.ById(entry.Id) is not { } mod || !Accepts(source, mod, type, item, mods)) continue;
                var excluded = new HashSet<int>();
                while (Match(entry, mod, source.Section, lines, indices, excluded, scoreExplicit) is { } candidate)
                {
                    candidates.Add(candidate);
                    excluded.UnionWith(candidate.Lines);
                }
            }
        }

        // A few native mutation IDs do not share the item's artwork prefix.
        // An explicitly tagged export can still identify one by unique wording.
        if (item.TaggedMutations)
        {
            var possible = candidates.Where(c => lines[c.Lines[0]].Mutated)
                .SelectMany(c => c.Lines.Select(i => (Line: i, c.Mod.Id)))
                .ToLookup(x => x.Line, x => x.Id);
            candidates.RemoveAll(c => lines[c.Lines[0]].Mutated && !c.Mod.BelongsToMutation(item.MutationPrefix)
                && lines[c.Lines[0]].Group != c.Mod.Id
                && c.Lines.Any(i => possible[i].Distinct().Skip(1).Any()));
        }

        var essence = EssenceMods(type);
        var result = type.Name == "Great Crown" ? IndexedMods.Resolve(lines, item, mods, _ctx).ToList() : new List<Found>();
        var used = result.SelectMany(f => f.Lines).ToHashSet();
        var eldritchOrigins = new HashSet<int>();

        foreach (var candidate in candidates
            .OrderByDescending(c => OriginFit(lines[c.Lines[0]], c.Mod, type, item, unique, c.Outside ? null : essence, c.Outside, scaledUnveils))
            .ThenByDescending(c => SectionFits(c.Mod, c.Section, item))
            .ThenByDescending(c => DomainFit(c.Mod, type) > 0 && !c.Outside ? c.Lines.Length : 0)
            .ThenByDescending(c => DomainFit(c.Mod, type))
            .ThenByDescending(c => c.Lines.Length)
            .ThenByDescending(c => LocalFit(c.Mod, type))
            .ThenBy(c => c.Outside)
            .ThenBy(c => c.Distance)
            // An affix that rolls on the base first, then an essence tier the Essences table names, then a special one.
            .ThenBy(c => c.Section != PobModSection.Explicit || c.Mod.FitsAffixTags(type.Tags) ? 0 : c.Mod.EssenceOnly ? 1 : SpecialAffix(c.Mod) ? 2 : 0)
            .ThenBy(c => c.Mod.ElevatedInfluenceTags is not null)
            .ThenByDescending(c => c.Mod.FitsCraft(type.ClassRow) && c.Mod.CraftingClasses.Contains(type.ClassRow))
            .ThenBy(c => c.Mod.Stats.Sum(s => (long)Math.Abs(s.Max - s.Min)))
            .ThenByDescending(c => c.Mod.WeightFor(type.Tags) > 0)
            .ThenByDescending(c => c.Mod.Level)
            .ThenBy(c => c.Mod.Id, StringComparer.Ordinal))
        {
            var available = candidate;
            if (candidate.Lines.Any(used.Contains))
            {
                var source = lines[candidate.Lines[0]] with { Text = "" };
                if (candidate.Mod.Domain != 42
                    || Match(candidate.Entry, candidate.Mod, candidate.Section, lines,
                        Enumerable.Range(0, lines.Count).Where(i => (lines[i] with { Text = "" }) == source), used, scoreExplicit) is not { } retry)
                    continue;
                available = retry;
            }
            if (available.Mod.GenerationType is 28 or 29 && !eldritchOrigins.Add(available.Mod.GenerationType)) continue;
            used.UnionWith(available.Lines);
            result.Add(new Found(new ItemMod(available.Section, available.Mod.Hash, available.Values), available.Lines, available.Outside));
        }

        result.AddRange(IndexedMods.Resolve(lines, item, mods, _ctx).Where(f => !f.Lines.Any(used.Contains)));
        return result;
    }

    // Domain 9 = crafting bench, Domain 28 = Jun unveiled modifiers, Domain 41/42 = special/socket mods.
    static int DomainFit(ModCatalog.Mod mod, ItemCatalog.BaseType type) =>
        mod.Domain == 42 && mod.Stats.Any(s => s.Name == "local_maximum_sockets_+") ? 3
        : mod.Domain == type.ModDomain ? 2
        : mod.Domain is 9 or 28 or 41 ? 1 : 0;

    static int LocalFit(ModCatalog.Mod mod, ItemCatalog.BaseType type)
    {
        int local = mod.Stats.Count(s => s.Local);
        return type.Components.Contains("Armour") || type.Components.Contains("Weapon") || type.Components.Contains("Flask") ? local : -local;
    }

    static bool SectionFits(ModCatalog.Mod mod, PobModSection section, NativeItem item) => section switch
    {
        PobModSection.Enchant => mod.Enchantment,
        PobModSection.Implicit => mod.GenerationType is not (1 or 2),
        PobModSection.Explicit => item.Rarity == PobItemRarity.Unique || mod.GenerationType is 1 or 2,
        _ => true,
    };

    internal static bool Accepts(Line line, ModCatalog.Mod mod, ItemCatalog.BaseType type, NativeItem item, ModCatalog mods)
    {
        // Jewel (10) and abyss jewel (13) modifiers never appear on equipment (cluster jewels are jewels and take them),
        // and talisman enchantments only on talismans.
        if (mod.Domain == 10 && mod.Domain != type.ModDomain && type.Class != "Jewel") return false;
        if (mod.Domain == 13 && mod.Domain != type.ModDomain && type.Class != "AbyssJewel") return false;
        if (mod.Id.StartsWith("TalismanEnchant", StringComparison.Ordinal) && !type.Tags.Contains("talisman")
            && !type.Name.EndsWith(" Talisman", StringComparison.Ordinal)) return false;
        // Unique-only modifiers are never explicit affixes of a normal, magic or rare item.
        if (item.Rarity != PobItemRarity.Unique && line.Section == PobModSection.Explicit && mod.GenerationType == 3) return false;
        if (line.Group is { } group && mods.ById(group) is { } named && named.Id != mod.Id) return false;
        if (mod.ElevatedInfluenceTags is not null && line.Group != mod.Id &&
            (line.Section != PobModSection.Explicit || !mod.FitsAffixTags(type.Tags))) return false;
        if (line.Section == PobModSection.Explicit && mod.GenerationType is 1 or 2
            && mod.Influence != PobItemInfluence.None && !item.Influences.HasFlag(mod.Influence)
            && line.Group != mod.Id) return false;
        if (line.Vestigial != mod.Vestigial) return false;
        if (line.Eldritch is int generation && mod.GenerationType != generation) return false;
        if (mod.GenerationType is 28 or 29)
            return line.Section == PobModSection.Implicit && (line.Eldritch == mod.GenerationType
                || (mod.GenerationType == 28 ? item.Exarch : item.Eater));
        if (item.Rarity == PobItemRarity.Unique && (line.Mutated || mod.IsMutation))
            return line.Section == PobModSection.Explicit && item.Foulborn && mod.IsMutation
                && (line.Mutated || !item.TaggedMutations)
                && (line.Mutated || mod.BelongsToMutation(item.MutationPrefix));
        if (line.Section == PobModSection.Explicit && line.Unveiled && !line.Crafted)
            return mod.Domain == 28 && mod.GenerationType is 1 or 2;
        if (line.Section == PobModSection.Explicit && (line.Crafted || mod.Domain == 9))
            return line.Crafted && mod.FitsCraft(type.ClassRow);
        if (line.Section == PobModSection.Implicit && mod.GenerationType is 1 or 2) return false;
        if (line.Section == PobModSection.Explicit && mod.GenerationType == 5) return false;
        return true;
    }

    // Essence-only affixes have no spawn weights; the Essences table names the ones each item class can have.
    internal IReadOnlySet<int> EssenceMods(ItemCatalog.BaseType type)
    {
        var byClass = _ctx.Shared("essence-mods-by-class", static ctx =>
        {
            var map = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            if (!ctx.HasTable("Essences")) return map;
            var essences = ctx.Table("Essences");
            string[] columns = ["Helmet", "BodyArmour", "Boots", "Gloves", "Bow", "Wand", "Staff", "TwoHandSword", "TwoHandAxe",
                "TwoHandMace", "Claw", "Dagger", "OneHandSword", "OneHandThrustingSword", "OneHandAxe", "OneHandMace", "Sceptre",
                "Belt", "Amulet", "Ring", "Display_Quiver", "Display_Shield"];
            foreach (string column in columns.Select(c => c + "_ModsKey").Where(essences.HasColumn))
            {
                string key = column[..^"_ModsKey".Length];
                if (!map.TryGetValue(key, out var rows)) map[key] = rows = [];
                foreach (var row in essences)
                    if (row.IntOrNull(column) is int mod and >= 0) rows.Add(mod);
            }
            return map;
        });
        string key = type.Class switch
        {
            "Thrusting One Hand Sword" => "OneHandThrustingSword",
            "Warstaff" => "Staff",
            "Rune Dagger" => "Dagger",
            "Quiver" => "Display_Quiver",
            "Shield" => "Display_Shield",
            _ => type.Class.Replace(" ", ""),
        };
        return byClass.TryGetValue(key, out var found) ? found : new HashSet<int>();
    }

    // An affix that never rolls (no spawn weight anywhere, not an influence or essence tier), such as the "Enhanced"
    // ailment hybrids, only comes from a special craft. It counts as natural only when its roll fits (see the caller).
    static bool SpecialAffix(ModCatalog.Mod mod) => !mod.EssenceOnly && mod.ElevatedInfluenceTags is null
        && mod.Influence == PobItemInfluence.None && mod.SpawnWeights.All(w => w.Weight <= 0);

    internal static int OriginFit(Line line, ModCatalog.Mod mod, ItemCatalog.BaseType type, NativeItem item, UniqueCatalog.UniqueDefinition? unique,
        IReadOnlySet<int>? essence = null, bool outside = true, bool scaledUnveils = false)
    {
        // A {crucible} line is a node of the item's crucible passive tree (generation 31), before any other origin.
        if (line.Crucible) return mod.GenerationType == 31 ? 9 : -1;
        if (line.Section == PobModSection.Implicit)
        {
            if (mod.GenerationType is 28 or 29) return mod.WeightFor(type.Tags) > 0 ? 6 : 5;
            if (unique?.Implicits?.Contains(mod.Id) == true || type.Implicits?.Contains(mod) == true) return 4;
            if (item.Corrupted && mod.GenerationType == 5) return mod.WeightFor(type.Tags) > 0 ? 4 : 3;
            // A synthesis implicit has no spawn weights and is in the equipment domain even on a jewel, so a unique
            // jewel's own modifier of the same wording would win. It is the likelier one when the value fits its roll.
            if (!outside && mod.Id.StartsWith("SynthesisImplicit", StringComparison.Ordinal)
                && Regex.IsMatch(mod.Id, @"Jewel\d*_*$") == (type.Class is "Jewel" or "AbyssJewel")) return 2;
        }
        if (line.Section == PobModSection.Explicit && item.Rarity != PobItemRarity.Unique
            && (mod.Domain == type.ModDomain || mod.Domain == 28) && mod.GenerationType is 1 or 2
            && (mod.FitsAffixTags(type.Tags) || essence is not null && (mod.EssenceOnly ? essence.Contains(mod.Row) : SpecialAffix(mod)))
            && (item.ItemLevel == 1 || mod.Level <= item.ItemLevel || mod.ElevatedInfluenceTags is not null || SpecialAffix(mod))) return 1;
        if (line.Section == PobModSection.Explicit && item.Rarity == PobItemRarity.Unique)
        {
            if (item.JewelRadius is int radius && mod.Stats.Any(s => s.Name == "local_jewel_effect_base_radius"))
                return mod.Stats.Any(s => s.Name == "local_jewel_effect_base_radius" && s.Min == radius && s.Max == radius) ? 7 : -1;
            if (mod.BelongsToMutation(item.MutationPrefix) && item.Foulborn) return 6;
            if (unique?.Jewel is { } jewel && (jewel.Conversion == mod.Id || jewel.Variants.Contains(mod.Id))) return 5;
            if (unique?.Mods.Contains(mod.Id) == true || unique?.RollOptions?.Contains(mod.Id) == true) return 5;
            // A unique that scales unveils can predate the optional roll catalogue.
            if (scaledUnveils && !outside && mod.Domain == 28) return 2;
            if (mod.GenerationType == 3) return 1;
        }
        return 0;
    }

    static Candidate? Match(Entry entry, ModCatalog.Mod mod, PobModSection section, IReadOnlyList<Line> lines, IEnumerable<int> indices,
        IReadOnlySet<int> excluded, Func<ItemMod, ModCatalog.Mod, (bool Outside, double Distance)>? scoreExplicit)
    {
        var chosen = new List<int>();
        foreach (string text in entry.Lines)
        {
            string wording = Wording(text);
            var ranges = Tokens(text).ToArray();
            int index = indices.Where(i => !chosen.Contains(i) && !excluded.Contains(i) && Wording(lines[i].Text) == wording)
                .OrderBy(i => ranges.Zip(Values(lines[i].Text), (r, v) => r.Distance(v)).Sum())
                .FirstOrDefault(-1);
            if (index < 0) return null;
            if (text == "-1 to maximum Sockets" && lines[index].Text != text) return null;
            chosen.Add(index);
        }
        var tokens = entry.Lines.SelectMany(Tokens).ToArray();
        var numbers = chosen.SelectMany(i => Values(lines[i].Text)).ToArray();
        if (tokens.Length != numbers.Length) return null;

        int offset = 0;
        foreach (string text in entry.Lines)
        {
            int count = Number.Matches(text).Count;
            if (Canonical(text) != text)
                for (int n = 0; n < count; n++) numbers[offset + n] = -numbers[offset + n];
            offset += count;
        }

        if (entry.Pattern.Values(numbers) is not { } values) return null;
        var (outside, distance) = section == PobModSection.Explicit && scoreExplicit is not null
            ? scoreExplicit(new ItemMod(section, mod.Hash, values), mod)
            : (mod.Stats.Where((s, i) => values[i] < Math.Min(s.Min, s.Max) || values[i] > Math.Max(s.Min, s.Max)).Any(),
                mod.Stats.Select((s, i) => new Token(s.Min, s.Max).Distance(values[i])).Sum());
        return new Candidate(entry, mod, section, [.. chosen], values, outside, distance);
    }
}
