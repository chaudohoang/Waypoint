using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Launcher.Core;

public sealed partial class GameSystems
{
    public JsonObject Review { get; }

    // A full inventory prevents stale drafts from accepting changed definitions or a newly conflicting profile.
    public static JsonObject CaptureReview(ContentEnvironment environment)
    {
        var result = new JsonObject { ["choices"] = Hash(environment.Choices) };
        void Add(string category, string root, string file)
        {
            if (!ModCatalog.Physical(file) || new FileInfo(file).Length > 1024 * 1024)
                throw new IOException(L.Text("The existing settings cannot be safely read. Nothing was changed."));
            result[category + Path.GetRelativePath(root, file).Replace('\\', '/')] = Hash(file);
        }
        foreach (var file in Manifests(environment.Modules, "module.json")) Add("module/", environment.Modules, file);
        void AddLeagues(string root, string mod = "")
        {
            string category = "league/" + (mod.Length > 0 ? mod + ":" : "");
            foreach (var manifest in Manifests(root, "league.json"))
            {
                var folder = Path.GetDirectoryName(manifest)!;
                foreach (var name in new[] { "league.json", "modules.json", "settings.json", ".waypoint-league.json" })
                    if (File.Exists(Path.Combine(folder, name))) Add(category, root, Path.Combine(folder, name));
                string source = Path.Combine(folder, "Source");
                if (Directory.Exists(source))
                {
                    if (!ModCatalog.Physical(source)) throw new IOException(L.Text("Redirected module paths are not supported."));
                    // Only flat, physical source is eligible for creation; inventory every file, including unsupported ones.
                    foreach (string file in Directory.GetFiles(source)) Add(category, root, file);
                    if (Directory.GetDirectories(source).Length > 0) result["nested/" + (mod.Length > 0 ? mod + ":" : "") + Path.GetFileName(folder)] = "unsupported";
                }
                if (result.Count > 10000) throw new IOException(L.Text("Settings are too deeply nested or too large."));
            }
        }
        AddLeagues(environment.Leagues);
        // Every mod's manifest, the choices that turn mods on and off, and the leagues the mods bring: which mods are on, and
        // what they are, follows from these. scripts/LeagueData.py takes the same inventory.
        if (environment.Mods.Length > 0 && Directory.Exists(environment.Mods))
        {
            if (!ModCatalog.Physical(environment.Mods)) throw new IOException(L.Text("Redirected module paths are not supported."));
            // No choices file reads as no mods folder: LocalExile creates an empty one at its first start, which changes nothing.
            string choices = Path.Combine(environment.Mods, "mod-state.txt");
            if (File.Exists(choices)) result["mods"] = Hash(choices);
            foreach (string folder in Directory.GetDirectories(environment.Mods).OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).Take(512))
            {
                string id = Path.GetFileName(folder), file = Path.Combine(folder, "mod.json");
                if (!Readable(folder)) continue;
                Add("mod/", environment.Mods, file);
                // A redirected or too deep Leagues/ is not read (GameSystems skips it): not inventoried either.
                try { AddLeagues(Path.Combine(folder, "Leagues"), id); }
                catch (IOException) { foreach (string key in result.Select(p => p.Key).Where(k => k.StartsWith("league/" + id + ":", StringComparison.Ordinal) || k.StartsWith("nested/" + id + ":", StringComparison.Ordinal)).ToArray()) result.Remove(key); }
            }
        }
        return result;
    }

    public bool Rooted(GameLeague league)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (GameLeague? at = league; at is not null; at = Leagues.FirstOrDefault(l => l.Name.Equals(at.Parent, StringComparison.OrdinalIgnoreCase)))
        {
            if (!seen.Add(at.Name)) return false;
            if (at.Parent.Length == 0) return at.Name.Equals("Standard", StringComparison.OrdinalIgnoreCase) || at.Name.Equals("Void", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
    public string SourceFamilyName(GameLeague league)
    {
        if (league.Custom) return Leagues.FirstOrDefault(l => !l.Custom && l.Name.Equals(league.Template, StringComparison.OrdinalIgnoreCase)) is { } template
            ? SourceFamilyName(template) : league.Name;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var at = league; seen.Add(at.Name);)
        {
            // Parent is a migration destination, not inheritance. Only a Hardcore death counterpart implies a mode family.
            string parent = at.EntryOf;
            if (parent.Length == 0 && at.Hardcore && !at.Parent.Equals("Void", StringComparison.OrdinalIgnoreCase)) parent = at.Parent;
            var next = Leagues.FirstOrDefault(l => !l.Custom && l.Name.Equals(parent, StringComparison.OrdinalIgnoreCase));
            if (next is null || parent.Length == 0 || !next.Base.Equals(at.Base, StringComparison.OrdinalIgnoreCase)) return at.Name;
            at = next;
        }
        return league.Name;
    }
    public bool Configurable(GameLeague league) => !league.Ended && Rooted(league) && !league.Name.Equals("Void", StringComparison.OrdinalIgnoreCase)
        && league.BaseSystems.Any(p => Id(p).Equals("Game", StringComparison.OrdinalIgnoreCase));
    public IEnumerable<GameLeague> Profiles(GameLeague league) => Leagues.Where(l => !l.Custom && Configurable(l)
        && SourceFamilyName(l).Equals(SourceFamilyName(league), StringComparison.OrdinalIgnoreCase) && l.Base.Equals(league.Base, StringComparison.OrdinalIgnoreCase));
    static bool SameMode(GameLeague a, GameLeague b) => a.Hardcore == b.Hardcore && a.Ssf == b.Ssf
        && a.Form == b.Form && a.DataSet == b.DataSet;
    /// <summary>A league's modes in words. One with none of the three is Softcore, the word players use for a league that
    /// is not Hardcore; "Normal" is also an item rarity.</summary>
    public string Modes(GameLeague league) => string.Join(" · ", new[] { league.Hardcore ? L.Text("Hardcore") : "",
        league.Ssf ? L.Text("Solo self-found") : "", league.Form.Length > 0 ? L.Text("Ruthless") : "" }.Where(s => s.Length > 0)) is { Length: > 0 } modes
        ? modes : L.Text("Softcore");

    /// <summary>What LocalExile itself will not run a league without: the game, with whatever it depends on. These are the
    /// boxes that stay locked.</summary>
    public IReadOnlySet<string> RequiredModules(GameLeague league)
    {
        var required = league.BaseSystems.Where(p => Id(p).Equals("Game", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        void AddDependencies(string path)
        {
            foreach (var dependency in Systems.FirstOrDefault(s => s.Path.Equals(path, StringComparison.OrdinalIgnoreCase))?.Depends ?? [])
            {
                var system = Systems.FirstOrDefault(s => s.Id.Equals(dependency, StringComparison.OrdinalIgnoreCase));
                if (system is not null && required.Add(system.Path)) AddDependencies(system.Path);
            }
        }
        foreach (var path in required.ToArray()) AddDependencies(path);
        return required;
    }

    /// <summary>The league's own bundle: the modules outside <c>Core/</c> that the list it ships with names, such as
    /// Ruthless in a Ruthless league. LocalExile loads the league without them and keeps its saved data ("Without a
    /// module: its hooks do not run … Saved data stays"), so they can be turned off; the league then no longer has the
    /// rules or content it is named for, which the interface says before it saves (<see cref="BundleLeftOut"/>). An
    /// add-on is never part of a bundle: a league made in Waypoint with an add-on ticked lists it in its own file. Nor is
    /// a listed module that is not installed, nor the rules of a game mode in a league of another mode
    /// (<see cref="RulesOnly"/>): ticked for a league made in Waypoint, they are an extra that unticking takes back.</summary>
    public IReadOnlyList<string> BundleModules(GameLeague league) =>
        [.. league.BaseSystems.Where(p => !p.StartsWith("Core/", StringComparison.OrdinalIgnoreCase) && !Id(p).Equals("Game", StringComparison.OrdinalIgnoreCase)
            && !AddOn(p) && Installed(p) && !(ModeOf(p) is { } form && !league.Form.Equals(form, StringComparison.OrdinalIgnoreCase)))];

    /// <summary>The modules of the league's own bundle that <paramref name="paths"/> leaves out: what its user is told,
    /// by the names the list shows, and asked to confirm.</summary>
    public IReadOnlyList<GameSystem> BundleLeftOut(GameLeague league, IEnumerable<string> paths)
    {
        var chosen = paths.Select(Normal).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. BundleModules(league).Where(p => !chosen.Contains(p)).Select(p => Systems.First(s => s.Path.Equals(p, StringComparison.OrdinalIgnoreCase)))];
    }

    public string? CompositionError(GameLeague league, IEnumerable<string> paths, bool forNewLeague = false)
    {
        try { ValidateComposition(league, paths.ToArray(), forNewLeague); return null; }
        catch (InvalidOperationException e) { return e.Message; }
    }

    bool Installed(string path) => Systems.Any(s => s.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the modules in <paramref name="paths"/> can run together for <paramref name="league"/>, by what
    /// LocalExile itself asks: the game, each module's own dependencies, nothing made for an isolated league in one
    /// that leads to Standard (<see cref="IsolatedModule"/>), and the rules of a game mode only where that mode fits
    /// (<see cref="ModeOf"/>). A module has no knowledge of leagues (LocalExile's
    /// <c>Agents/docs/dev/modules.md</c>), so any other module goes with any league. Turning off a league's own bundle
    /// is allowed too, and is what the interface asks about first (<see cref="BundleLeftOut"/>).
    /// <paramref name="forNewLeague"/>: the modules are for a league made from this one, which is isolated whatever its
    /// template is.</summary>
    public void ValidateComposition(GameLeague league, IReadOnlyCollection<string> paths, bool forNewLeague = false)
    {
        if (!Rooted(league)) throw new InvalidOperationException(L.Text("This league has a missing or cyclic parent chain. Restore its definition before editing."));
        if (!forNewLeague && !Isolated(league) && paths.FirstOrDefault(IsolatedModule) is { } apart)
            throw new InvalidOperationException(L.Text("{0} is made for an isolated league, whose characters and rewards never reach Standard. It can't be turned on in a league that leads to Standard.",
                Systems.FirstOrDefault(s => s.Path.Equals(apart, StringComparison.OrdinalIgnoreCase))?.DisplayTitle ?? apart));
        // The rules of a game mode, where that mode does not fit. One this league already lists (a hand edit) stays until
        // its user unticks it, so that another change still saves; it is not turned on anew.
        if (paths.FirstOrDefault(p => !ModeFits(league, p, forNewLeague) && (forNewLeague || !league.Systems.Contains(p, StringComparer.OrdinalIgnoreCase))) is { } ofMode)
            throw new InvalidOperationException(ModeNote(ofMode));
        // A listed module that is not installed: LocalExile logs it and loads the league without it. One this league
        // already lists stays until its user unticks it; one that is new here is refused.
        if (paths.Any(p => !Installed(p) && !_onMods.Contains(Id(p)) && (forNewLeague || !league.Systems.Contains(p, StringComparer.OrdinalIgnoreCase))))
            throw new InvalidOperationException(L.Text("A selected module is missing."));
        if (Clash(paths) is { } clash) throw new InvalidOperationException(clash);
        var active = paths.Where(Installed).Select(p => Systems.Single(s => s.Path.Equals(p, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (!active.Any(s => s.Id.Equals("Game", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(L.Text("The Game module is required for a playable league."));
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(GameSystem module)
        {
            if (done.Contains(module.Id)) return;
            if (!visiting.Add(module.Id)) throw new InvalidOperationException(L.Text("The selected modules contain a dependency cycle."));
            foreach (string id in module.Depends)
            {
                // A mod of every league that is on: LocalExile loads it in every league.
                if (module.Mod && _onMods.Contains(id) && !Systems.Any(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) continue;
                Visit(active.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException(L.Text("{0} needs {1}. Enable the required module first.", module.DisplayTitle, ModuleDisplayName(id))));
            }
            visiting.Remove(module.Id); done.Add(module.Id);
        }
        foreach (var module in active) Visit(module);
    }
    /// <summary>Why these entries cannot make up one league's list, by what its modules and mods declare, as LocalExile's
    /// ModFolders.Clash asks: nothing beside one it conflicts with, and beside one that names the only ones it allows
    /// ("only"), nothing else but the game. Null when they can.</summary>
    string? Clash(IEnumerable<string> paths)
    {
        string[] ids = [.. paths.Select(Id)];
        foreach (string id in ids)
        {
            if (!_limits.TryGetValue(id, out var own)) continue;
            if (own.Conflicts.FirstOrDefault(c => ids.Contains(c, StringComparer.OrdinalIgnoreCase)) is { } other)
                return L.Text("{0} cannot run with {1}.", ModuleDisplayName(id), ModuleDisplayName(other));
            if (own.Only is { } only && ids.FirstOrDefault(i => !i.Equals(id, StringComparison.OrdinalIgnoreCase)
                && !i.Equals("Game", StringComparison.OrdinalIgnoreCase) && !only.Contains(i, StringComparer.OrdinalIgnoreCase)) is { } extra)
                return L.Text("{0} allows only the modules and mods it names, not {1}.", ModuleDisplayName(id), ModuleDisplayName(extra));
        }
        return null;
    }
    /// <summary>A module that no league LocalExile ships lists: off by default, and made to be listed by its user in the
    /// league they want it in, which is how a league's mod is turned on (the playerbots mod's README:
    /// <c>{"Standard": {"add": ["playerbots"]}}</c> in <c>data/league-modules.json</c>).
    /// A league made in Waypoint does not count as shipping it: its list is its user's. An add-on is never part of a
    /// league's own bundle (<see cref="BundleModules"/>).</summary>
    public bool AddOn(string path) => !Leagues.Any(l => !l.Custom && l.BaseSystems.Contains(path, StringComparer.OrdinalIgnoreCase));

    /// <summary>A league whose characters, stash and gold never reach Standard: its parents lead to Void (LocalExile's
    /// <c>parent</c>: "where its characters go if it ends"). Survivors is one, and so is every league made in Waypoint.</summary>
    public bool Isolated(GameLeague league)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (GameLeague? at = league; at is not null && seen.Add(at.Name); at = Leagues.FirstOrDefault(l => l.Name.Equals(at.Parent, StringComparison.OrdinalIgnoreCase)))
            if (at.Parent.Length == 0) return at.Name.Equals("Void", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    /// <summary>A module or mod LocalExile ships only in isolated leagues: Survivors', whose run starts by itself, refuses
    /// ordinary exits and hands out rewards that its league keeps away from Standard. Such a module stays in isolated
    /// leagues. Every other module is offered for every league.</summary>
    public bool IsolatedModule(string path) =>
        Leagues.Where(l => !l.Custom && l.BaseSystems.Contains(path, StringComparer.OrdinalIgnoreCase)).ToArray() is { Length: > 0 } users && users.All(Isolated);

    /// <summary>The game mode a module goes with, as the leagues LocalExile ships say it: every one of them that lists
    /// the module has that <c>form</c> (the Ruthless module and the form "ruthless"). Such a module gives a league that
    /// mode's rules, whole: LocalExile takes a league's rules from one module and never merges them. Null for a module
    /// of no mode: one listed by leagues of different modes, of none, or by no league. A league made in Waypoint does
    /// not count: its list is its user's. Nothing here names a module or a mode; once a league LocalExile ships in
    /// another mode lists the module, the files say it is no longer one mode's.</summary>
    public string? ModeOf(string path)
    {
        var users = Leagues.Where(l => !l.Custom && l.BaseSystems.Contains(path, StringComparer.OrdinalIgnoreCase)).ToArray();
        return users.Length > 0 && users[0].Form is { Length: > 0 } form && users.All(l => l.Form.Equals(form, StringComparison.OrdinalIgnoreCase)) ? form : null;
    }

    /// <summary>Whether a module of a game mode may be on in <paramref name="league"/>. In a league of that mode it is the
    /// league's own. In another it brings the mode's rules without the rest of the mode (<see cref="RulesOnly"/>), which
    /// is for a league its user made in Waypoint, on a game base LocalExile ships that mode for: the Standard and
    /// Allflame bases have Ruthless leagues, Survivors' own base has none. The leagues LocalExile ships stay as they
    /// are, with their own versions in that mode.</summary>
    bool ModeFits(GameLeague league, string path, bool forNewLeague) =>
        ModeOf(path) is not { } form || league.Form.Equals(form, StringComparison.OrdinalIgnoreCase)
        || (forNewLeague || league.Custom) && Leagues.Any(l => !l.Custom && l.Form.Equals(form, StringComparison.OrdinalIgnoreCase)
            && l.Base.Equals(league.Base, StringComparison.OrdinalIgnoreCase));

    /// <summary>The modules of a game mode among <paramref name="paths"/> that are not of <paramref name="league"/>'s own
    /// mode: there they give the mode's rules alone, for every character of the league. The mode's own versions of
    /// skills, vendors and quest rewards come from the league's definition (<c>dataSet</c>), which a module does not
    /// change, and the game shows the league by its <c>form</c>. What the interface says before it saves.</summary>
    public IReadOnlyList<GameSystem> RulesOnly(GameLeague league, IEnumerable<string> paths) =>
        [.. paths.Select(Normal).Where(p => ModeOf(p) is { } form && !league.Form.Equals(form, StringComparison.OrdinalIgnoreCase))
            .Select(p => Systems.FirstOrDefault(s => s.Path.Equals(p, StringComparison.OrdinalIgnoreCase))).OfType<GameSystem>()];

    /// <summary>The flags a league made in Waypoint can start from to have the rules of this module's mode: those whose
    /// game base LocalExile ships that mode for, and that can be copied. Empty for a module of no mode.</summary>
    public IReadOnlyList<string> ModeStarts(string path) => ModeOf(path) is not { } form ? [] :
        [.. Cards.Where(c => c.IsFlag && !c.Primary.Custom && Configurable(c.Primary) && EmptyTemplate(c.Primary.Folder)
            && Leagues.Any(l => !l.Custom && l.Form.Equals(form, StringComparison.OrdinalIgnoreCase) && l.Base.Equals(c.Primary.Base, StringComparison.OrdinalIgnoreCase)))
            .Select(c => c.Name)];

    /// <summary>Why a module of a game mode is not offered for a league, and where it is: the tooltip of its row and
    /// the refusal of <see cref="ValidateComposition"/>.</summary>
    public string ModeNote(string path)
    {
        string name = Systems.FirstOrDefault(s => s.Path.Equals(path, StringComparison.OrdinalIgnoreCase))?.DisplayTitle ?? path;
        return ModeStarts(path) is { Count: > 0 } starts
            ? L.Text("{0} holds the rules of a game mode. It can be turned on for a league made in Waypoint that starts from one of: {1}.", name, string.Join(", ", starts.Select(LeagueDisplayName)))
            : L.Text("{0} holds the rules of a game mode, and goes with the leagues of that mode.", name);
    }

    /// <summary>Whether <paramref name="path"/> can be turned on for <paramref name="league"/>: any module, but one made
    /// for an isolated league in a league that leads to Standard, and one of a game mode where that mode does not fit
    /// (<see cref="ModeOf"/>). <paramref name="forNewLeague"/>: for a league made from this one, which is isolated and
    /// its user's own.</summary>
    public bool ModuleOffered(GameLeague league, string path, bool forNewLeague = false) =>
        (forNewLeague || !IsolatedModule(path) || Isolated(league)) && ModeFits(league, path, forNewLeague);

    public IReadOnlyList<GameLeague> VisibilityPlan(GameLeague league, bool visible)
    {
        if (!Environment.CanCreate || league.Ended || !Rooted(league)) throw new InvalidOperationException(L.Text("This league cannot change creation visibility."));
        // A release's own leagues are its files: an update writes over them, and would bring a hidden one back.
        if (Environment.ShippedLeaguesFixed && !league.Custom)
            throw new InvalidOperationException(L.Text("A league that came with this release can't be hidden or shown here: an update of LocalExile would undo it."));
        var changes = new List<GameLeague>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(GameLeague item)
        {
            if (!seen.Add(item.Name)) throw new InvalidOperationException(L.Text("The league card links contain a cycle."));
            if (visible)
            {
                if (item.EntryOf.Length > 0)
                {
                    var parent = Leagues.FirstOrDefault(l => l.Name.Equals(item.EntryOf, StringComparison.OrdinalIgnoreCase));
                    if (parent is null || item.EntryKind is not ("ssf" or "hardcore" or "form")) throw new InvalidOperationException(L.Text("A visible mode option needs its parent card."));
                    Visit(parent);
                }
                if (item.Ended || !Rooted(item) || item.Name.Equals("Void", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(L.Text("This league cannot change creation visibility."));
                if (!item.Creatable) changes.Add(item);
            }
            else
            {
                foreach (var child in Leagues.Where(l => l.EntryOf.Equals(item.Name, StringComparison.OrdinalIgnoreCase))) Visit(child);
                if (item.Creatable) changes.Add(item);
            }
        }
        Visit(league);
        // A mod's leagues are the mod's files, which an update of the mod replaces.
        if (changes.Any(l => l.Mod.Length > 0) || league.Mod.Length > 0)
            throw new InvalidOperationException(L.Text("A league that a mod brings can't be hidden or shown here: an update of the mod would undo it."));
        bool Offered(GameLeague item) => (changes.Contains(item) ? visible : item.Creatable) && !item.Ended && Rooted(item);
        if (!Systems.Any(s => s.Id.Equals("Game", StringComparison.OrdinalIgnoreCase)) || !Leagues.Any(l => Offered(l) && !IsOff(l) && l.EntryOf.Length == 0
            && l.BaseSystems.Any(p => Id(p).Equals("Game", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException(L.Text("Keep at least one playable league card available for new characters."));
        foreach (var item in Leagues.Where(l => Offered(l) && l.EntryOf.Length > 0))
            if (!Leagues.Any(l => l.Name.Equals(item.EntryOf, StringComparison.OrdinalIgnoreCase) && Offered(l)))
                throw new InvalidOperationException(L.Text("A visible mode option needs its parent card."));
        return changes;
    }

    public static bool EmptyTemplate(string folder)
    {
        string source = Path.Combine(folder, "Source");
        if (!Directory.Exists(source) || !ModCatalog.Physical(source) || Directory.GetDirectories(source).Length > 0) return false;
        string[] files = Directory.GetFiles(source);
        if (files.Length != 1 || Path.GetExtension(files[0]) != ".cs" || !ModCatalog.Physical(files[0]) || new FileInfo(files[0]).Length > 16384) return false;
        string text = Regex.Replace(File.ReadAllText(files[0]), @"/\*[\s\S]*?\*/|//[^\r\n]*", "");
        return Regex.IsMatch(text, @"\A\s*public\s+sealed\s+class\s+[A-Za-z_][A-Za-z0-9_]*\s*:\s*League\s*\{\s*\}\s*\z");
    }
    public static bool SafeLeagueName(string name) => Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9 _-]{2,47}\z") && name == name.Trim()
        && !Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z", RegexOptions.IgnoreCase);

    public string? NewNameError(string name)
    {
        if (!SafeLeagueName(name)) return L.Text("Use 3–48 English letters, numbers, spaces, underscores or hyphens, starting with a letter.");
        if (Leagues.Any(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(l.Folder).Equals(name, StringComparison.OrdinalIgnoreCase))
            || Choices.Any(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) || Directory.Exists(Path.Combine(Environment.Leagues, name))
            || File.Exists(Path.Combine(Environment.Leagues, name))
            || Environment.Mods.Length > 0 && Directory.Exists(Path.Combine(Environment.Mods, name))) return L.Text("That league name is already in use. Choose a new name.");
        return null;
    }

    public JsonObject PlanCreate(GameLeague template, string name, string description, IEnumerable<string> selected)
    {
        if (!Environment.CanCreate) throw new InvalidOperationException(L.Text("This checkout does not expose supported league creation. Existing leagues remain available for inspection."));
        if (NewNameError(name) is { } nameError) throw new InvalidOperationException(nameError);
        if (template.Custom || !Configurable(template) || !EmptyTemplate(template.Folder))
            throw new InvalidOperationException(L.Text("This league has custom code or no reusable source template. It cannot be safely copied."));
        if (!Leagues.Any(l => l.Name.Equals("Void", StringComparison.OrdinalIgnoreCase) && l.Parent.Length == 0 && !l.Creatable
            && l.BaseSystems.All(p => p.Equals("Core/Game", StringComparison.OrdinalIgnoreCase))
            && (Directory.Exists(Path.Combine(l.Folder, "Source")) || File.Exists(Path.Combine(l.Folder, "Binaries/league.dll")))))
            throw new InvalidOperationException(L.Text("The Void destination is missing. Restore it before creating an isolated league."));
        if (string.IsNullOrWhiteSpace(description) || description.Length > 2000 || description.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidOperationException(L.Text("Enter a description of 1–2000 characters."));
        string[] paths = selected.Select(Normal).ToArray(); ValidateComposition(template, paths, forNewLeague: true);
        return new() { ["template"] = template.Name, ["name"] = name, ["description"] = description,
            ["modules"] = new JsonArray(paths.Select(p => (JsonNode)JsonValue.Create(p)).ToArray()), ["review"] = Review.DeepClone() };
    }
}
