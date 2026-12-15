using System.Net.Http;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Waypoint;

namespace Launcher.Core.NativeMods;

/// <summary>One mod's declared LECE SDK version constraint (<c>nativeClient.sdkVersionRange</c>).</summary>
public sealed record ModSdkRequirement(
    string ModId,
    string ModName,
    string SdkVersionRange,
    bool Required);

/// <summary>Result of evaluating the installed LECE version against one or more mods' <c>sdkVersionRange</c> expressions.</summary>
public enum SdkCompatibilityStatus
{
    /// <summary>No enabled/target mods declare a range, or the installed LECE version satisfies all of them.</summary>
    Satisfied,

    /// <summary>LECE is not installed or its recorded version cannot be parsed as SemVer.</summary>
    ExtenderMissingOrUnknown,

    /// <summary>The installed LECE version does not satisfy one or more mods' <c>sdkVersionRange</c> constraints.</summary>
    UpdateRequired,

    /// <summary>One or more mods declare a syntactically invalid <c>sdkVersionRange</c>.</summary>
    InvalidRange,
}

/// <summary>Detailed report returned by <see cref="NativeModsSdkCompatibility.Evaluate"/>.</summary>
public sealed record SdkCompatibilityReport(
    SdkCompatibilityStatus Status,
    SemVer? InstalledVersion,
    string? RawInstalledVersion,
    IReadOnlyList<ModSdkRequirement> AllRequirements,
    IReadOnlyList<ModSdkRequirement> UnsatisfiedRequirements,
    IReadOnlyList<ModSdkRequirement> InvalidRequirements)
{
    public bool IsSatisfied => Status == SdkCompatibilityStatus.Satisfied;
    public bool NeedsUpdate => Status == SdkCompatibilityStatus.UpdateRequired;
}

/// <summary>Outcome of ensuring LECE satisfies all active/incoming mods' <c>sdkVersionRange</c> requirements.</summary>
public enum SdkEnsureOutcome
{
    /// <summary>Installed LECE already satisfies every active requirement (no download performed).</summary>
    AlreadySatisfied,

    /// <summary>LECE was downloaded, verified, and deployed to a compatible release.</summary>
    Updated,

    /// <summary>No published non-prerelease LECE release satisfies all active mods (e.g. conflicting ranges, unreleased SDK, or downgrade required).</summary>
    NoCompatibleRelease,

    /// <summary>GitHub could not be reached or the release download/SHA-256 verification failed.</summary>
    OfflineOrDownloadFailed,

    /// <summary>Deployment of the staged LECE bundle failed (e.g. linked Client, unsupported build, or IO error).</summary>
    InstallFailed,

    /// <summary>One or more mods declare an invalid <c>sdkVersionRange</c>.</summary>
    InvalidRange,
}

/// <summary>Result returned by <see cref="NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync"/>.</summary>
public sealed record SdkEnsureResult(
    SdkEnsureOutcome Outcome,
    string? PreviousVersion,
    string? InstalledVersion,
    string? Message,
    bool MergedCacheRebuilt = false,
    IReadOnlyList<ModSdkRequirement>? ConflictingOrUnsatisfied = null)
{
    public bool Succeeded => Outcome is SdkEnsureOutcome.AlreadySatisfied or SdkEnsureOutcome.Updated;
}

/// <summary>
/// Evaluates mod <c>nativeClient.sdkVersionRange</c> requirements against the installed LECE version and
/// automatically downloads, verifies, and deploys a compatible <c>LocalExile/LocalExile-ClientExtender</c> release
/// when a mod requires a newer SDK version.
/// </summary>
public static class NativeModsSdkCompatibility
{
    /// <summary>
    /// Fast synchronous check whether the installed LECE version in <paramref name="root"/> satisfies
    /// <paramref name="sdkVersionRange"/>. Returns true when no range is declared or when a local dev build
    /// (<c>"local"</c>) is installed.
    /// </summary>
    public static bool IsInstalledVersionSatisfied(string root, string? sdkVersionRange)
    {
        if (string.IsNullOrWhiteSpace(sdkVersionRange)) return true;
        if (!SemVerRange.TryParse(sdkVersionRange, out var range) || range is null) return false;
        if (!NativeModsExtender.IsInstalledOnDisk(root)) return false;

        string? raw = WaypointExtenderManager.ReadState(root)?.ExtenderVersion;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (raw.Equals("local", StringComparison.OrdinalIgnoreCase)) return true;

        return SemVer.TryParse(raw, out var installed) && range.IsSatisfiedBy(installed);
    }

    /// <summary>
    /// Collects <c>nativeClient.sdkVersionRange</c> requirements across all currently enabled dual-side and client mods
    /// (from <c>.nativemods-ledger.json</c>, <c>Client/Mods/*/mod.json</c>, and <c>Mods/Binaries/*/mod.json</c>),
    /// optionally merged with an <paramref name="incomingMod"/> being installed, updated, or enabled.
    /// </summary>
    public static IReadOnlyList<ModSdkRequirement> CollectEnabledRequirements(string root, ModSdkRequirement? incomingMod = null, string? modFolder = null)
    {
        var requirements = new Dictionary<string, ModSdkRequirement>(StringComparer.OrdinalIgnoreCase);
        string serverModsRoot = modFolder ?? Path.Combine(root, "Mods", "Binaries");
        var ledger = WaypointModInstaller.ReadLedger(root);
        var choices = NativeModsClientStore.ActiveChoices(serverModsRoot, ledger);

        // 1. Live client mod manifests under Client/Mods/<id>/mod.json
        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(root);
        CollectFromModDirectories(clientModsRoot, choices, requirements);

        // 2. Deployed dual-side mods recorded in Client/Mods/.nativemods-ledger.json (fallback when not already collected)
        foreach (var mod in ledger.Mods)
        {
            if (requirements.ContainsKey(mod.Id)) continue;
            if (!choices.GetValueOrDefault(mod.Id, mod.Manifest.Enabled)) continue;
            if (mod.Manifest.NativeClient is not { } nc) continue;
            requirements[mod.Id] = new ModSdkRequirement(
                mod.Id,
                string.IsNullOrWhiteSpace(mod.Name) ? mod.Id : mod.Name,
                nc.SdkVersionRange,
                nc.Required);
        }

        // 3. Enabled dual-side mods in the active mod folder not yet deployed to Client/Mods/
        CollectFromModDirectories(serverModsRoot, choices, requirements);

        // 4. Incoming mod (install / update / enable) overrides any older installed requirement for the same ID
        if (incomingMod is not null)
            requirements[incomingMod.ModId] = incomingMod;

        return requirements.Values
            .OrderBy(r => r.ModId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Evaluates <paramref name="installedVersionText"/> against every requirement in <paramref name="requirements"/>.</summary>
    public static SdkCompatibilityReport Evaluate(string? installedVersionText, IEnumerable<ModSdkRequirement> requirements)
    {
        var all = requirements as IReadOnlyList<ModSdkRequirement> ?? requirements.ToArray();
        if (all.Count == 0)
        {
            SemVer? parsed = SemVer.TryParse(installedVersionText, out var v) ? v : null;
            return new SdkCompatibilityReport(SdkCompatibilityStatus.Satisfied, parsed, installedVersionText, all, [], []);
        }

        var invalid = new List<ModSdkRequirement>();
        var parsedRanges = new List<(ModSdkRequirement Req, SemVerRange Range)>(all.Count);
        foreach (var req in all)
        {
            if (!SemVerRange.TryParse(req.SdkVersionRange, out var range) || range is null)
                invalid.Add(req);
            else
                parsedRanges.Add((req, range));
        }

        if (invalid.Count > 0)
        {
            SemVer? parsed = SemVer.TryParse(installedVersionText, out var v) ? v : null;
            return new SdkCompatibilityReport(SdkCompatibilityStatus.InvalidRange, parsed, installedVersionText, all, invalid, invalid);
        }

        if (string.IsNullOrWhiteSpace(installedVersionText) || !SemVer.TryParse(installedVersionText, out var installed))
        {
            return new SdkCompatibilityReport(SdkCompatibilityStatus.ExtenderMissingOrUnknown, null, installedVersionText, all, all, []);
        }

        var unsatisfied = parsedRanges
            .Where(x => !x.Range.IsSatisfiedBy(installed))
            .Select(x => x.Req)
            .ToArray();

        if (unsatisfied.Length == 0)
            return new SdkCompatibilityReport(SdkCompatibilityStatus.Satisfied, installed, installedVersionText, all, [], []);

        return new SdkCompatibilityReport(SdkCompatibilityStatus.UpdateRequired, installed, installedVersionText, all, unsatisfied, []);
    }

    /// <summary>
    /// Ensures the installed LECE extender in <paramref name="root"/> satisfies every enabled mod's (and optional
    /// <paramref name="incomingMod"/>'s) <c>sdkVersionRange</c>. When a newer SDK is required, queries GitHub releases
    /// for <see cref="NativeModsReleases.Repository"/>, selects the latest non-prerelease release satisfying all active
    /// mods, verifies SHA-256, deploys it via <see cref="NativeModsExtender.InstallAsync"/>, and rebuilds
    /// <c>Client/Mods/.merged-cache/</c> when stale.
    /// </summary>
    public static async Task<SdkEnsureResult> EnsureCompatibleExtenderAsync(
        string root,
        ExtenderInstallMode mode,
        bool optedIn,
        bool isReleaseInstall,
        HttpClient http,
        ModSdkRequirement? incomingMod = null,
        Action<string>? progress = null,
        Action<string>? log = null,
        IPePatcherBridge? patcher = null,
        Func<CancellationToken, Task<IReadOnlyList<NativeModsReleaseInfo>>>? listReleases = null,
        Func<NativeModsReleaseInfo, Action<long, long>?, CancellationToken, Task<StagedExtenderBundle>>? downloadAndStage = null,
        IDat64Source? dat64Source = null,
        CancellationToken stop = default,
        string? modFolder = null)
    {
        var requirements = CollectEnabledRequirements(root, incomingMod, modFolder);
        bool installedOnDisk = NativeModsExtender.IsInstalledOnDisk(root);
        string? rawInstalled = installedOnDisk ? WaypointExtenderManager.ReadState(root)?.ExtenderVersion : null;

        if (requirements.Count == 0)
            return new SdkEnsureResult(SdkEnsureOutcome.AlreadySatisfied, rawInstalled, rawInstalled, null);

        // Preserve developer local builds (staged without version.txt) instead of clobbering them with a GitHub release.
        if (installedOnDisk && string.Equals(rawInstalled, "local", StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke("[nativemods] installed LECE version is 'local'; skipping automatic SDK version update.");
            return new SdkEnsureResult(SdkEnsureOutcome.AlreadySatisfied, rawInstalled, rawInstalled, null);
        }

        var report = Evaluate(rawInstalled, requirements);
        if (report.Status == SdkCompatibilityStatus.InvalidRange)
        {
            string summary = FormatRequirements(report.InvalidRequirements);
            return new SdkEnsureResult(
                SdkEnsureOutcome.InvalidRange,
                rawInstalled,
                rawInstalled,
                L.Text("Invalid LECE sdkVersionRange declared by: {0}.", summary),
                ConflictingOrUnsatisfied: report.InvalidRequirements);
        }

        if (report.IsSatisfied)
            return new SdkEnsureResult(SdkEnsureOutcome.AlreadySatisfied, rawInstalled, rawInstalled, null);

        // Guard hardware/layout constraints before hitting the network.
        if (ClientVersions.Layout(root) == ClientLayout.Link)
        {
            return new SdkEnsureResult(
                SdkEnsureOutcome.InstallFailed,
                rawInstalled,
                rawInstalled,
                L.Text("Cannot install LECE into a linked Client folder. Make a copy of the game client first."),
                ConflictingOrUnsatisfied: report.UnsatisfiedRequirements);
        }

        if (isReleaseInstall && mode == ExtenderInstallMode.ImportTable)
        {
            return new SdkEnsureResult(
                SdkEnsureOutcome.InstallFailed,
                rawInstalled,
                rawInstalled,
                L.Text("Import patch (.nmimp) mode is not supported on release installs because LocalExile.exe checks Game.patched.exe file size and resets it. Use Proxy (version.dll) mode instead."),
                ConflictingOrUnsatisfied: report.UnsatisfiedRequirements);
        }

        string unsatisfiedSummary = FormatRequirements(report.UnsatisfiedRequirements);
        progress?.Invoke(L.Text("Checking GitHub for a compatible LECE release…"));
        log?.Invoke(rawInstalled is { Length: > 0 }
            ? $"[nativemods] installed LECE v{rawInstalled} does not satisfy {unsatisfiedSummary}; checking GitHub releases…"
            : $"[nativemods] checking GitHub releases for LECE compatible with {unsatisfiedSummary}…");

        IReadOnlyList<NativeModsReleaseInfo> releases;
        try
        {
            releases = listReleases is not null
                ? await listReleases(stop)
                : await NativeModsReleases.ListAsync(http, stop);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            string message = rawInstalled is { Length: > 0 }
                ? L.Text("Installed LECE {0} does not satisfy {1}, and GitHub could not be reached to update it: {2}", rawInstalled, unsatisfiedSummary, ex.Message)
                : L.Text("Could not reach GitHub to download a compatible LECE release for {0}: {1}", unsatisfiedSummary, ex.Message);
            log?.Invoke($"[nativemods] {message}");
            return new SdkEnsureResult(
                SdkEnsureOutcome.OfflineOrDownloadFailed,
                rawInstalled,
                rawInstalled,
                message,
                ConflictingOrUnsatisfied: report.UnsatisfiedRequirements);
        }

        var parsedRanges = report.AllRequirements
            .Select(r => (Req: r, Range: SemVerRange.Parse(r.SdkVersionRange)))
            .ToArray();

        var candidate = NativeModsReleases.SelectLatestCompatible(releases, parsedRanges.Select(x => x.Range), includePrereleases: false);
        if (candidate is null)
        {
            string message = DiagnoseNoCompatibleRelease(releases, parsedRanges, report.UnsatisfiedRequirements);
            log?.Invoke($"[nativemods] {message}");
            return new SdkEnsureResult(
                SdkEnsureOutcome.NoCompatibleRelease,
                rawInstalled,
                rawInstalled,
                message,
                ConflictingOrUnsatisfied: report.AllRequirements.Count > 1 ? report.AllRequirements : report.UnsatisfiedRequirements);
        }

        // Never silently downgrade an installed LECE release when a mod's upper bound is older than what is installed.
        if (report.InstalledVersion is { } currentVer &&
            SemVer.TryParse(candidate.Version, out var candidateVer) &&
            candidateVer < currentVer)
        {
            string message = L.Text("Installed LECE {0} is newer than what {1} supports; automatic downgrade is not performed.", currentVer.ToString(), unsatisfiedSummary);
            log?.Invoke($"[nativemods] {message}");
            return new SdkEnsureResult(
                SdkEnsureOutcome.NoCompatibleRelease,
                rawInstalled,
                rawInstalled,
                message,
                ConflictingOrUnsatisfied: report.UnsatisfiedRequirements);
        }

        progress?.Invoke(L.Text("Updating LECE to {0}…", candidate.Tag));
        log?.Invoke(rawInstalled is { Length: > 0 }
            ? $"[nativemods] updating LECE from v{rawInstalled} to v{candidate.Version} for {unsatisfiedSummary}."
            : $"[nativemods] downloading LECE v{candidate.Version} for {unsatisfiedSummary}.");

        StagedExtenderBundle staged;
        try
        {
            void OnProgress(long done, long total)
            {
                if (total > 0)
                    progress?.Invoke(L.Text("Updating LECE to {0} ({1:P0})…", candidate.Tag, (double)done / total));
            }

            staged = downloadAndStage is not null
                ? await downloadAndStage(candidate, OnProgress, stop)
                : await NativeModsReleases.DownloadAndStageAsync(http, candidate, OnProgress, stop);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or InvalidOperationException or IOException)
        {
            string message = L.Text("Could not download LECE {0}: {1}", candidate.Tag, ex.Message);
            log?.Invoke($"[nativemods] {message}");
            return new SdkEnsureResult(
                SdkEnsureOutcome.OfflineOrDownloadFailed,
                rawInstalled,
                rawInstalled,
                message,
                ConflictingOrUnsatisfied: report.UnsatisfiedRequirements);
        }

        try
        {
            progress?.Invoke(L.Text("Installing LECE {0}…", staged.Version));
            var installed = await NativeModsExtender.InstallAsync(root, staged, mode, optedIn, isReleaseInstall, patcher, stop);
            if (!installed.Succeeded)
            {
                log?.Invoke($"[nativemods] failed to install LECE v{staged.Version}: {installed.Message}");
                return new SdkEnsureResult(
                    SdkEnsureOutcome.InstallFailed,
                    rawInstalled,
                    rawInstalled,
                    installed.Message,
                    ConflictingOrUnsatisfied: report.UnsatisfiedRequirements);
            }

            bool cacheRebuilt = false;
            try
            {
                if (!NativeModsClientStore.IsMergedCacheCurrent(root, modFolder))
                {
                    var cache = NativeModsClientStore.RebuildMergedCacheForEnabledMods(root, dat64Source, modFolder);
                    cacheRebuilt = cache.Rebuilt;
                    if (cache.Rebuilt)
                        log?.Invoke($"[nativemods] rebuilt Client/Mods/.merged-cache ({cache.MergedTables.Count} tables, digest {cache.Digest}).");
                    else if (!string.IsNullOrWhiteSpace(cache.Diagnostic))
                        log?.Invoke($"[nativemods] {cache.Diagnostic}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
            {
                log?.Invoke($"[nativemods] could not rebuild .merged-cache after LECE update: {ex.Message}");
            }

            string doneMessage = rawInstalled is { Length: > 0 }
                ? L.Text("Updated LECE from {0} to {1}.", rawInstalled, staged.Version)
                : L.Text("Installed LECE {0} ({1}).", staged.Version, NativeModsExtender.ModeLabel(mode));
            log?.Invoke($"[nativemods] {doneMessage}");
            return new SdkEnsureResult(SdkEnsureOutcome.Updated, rawInstalled, staged.Version, doneMessage, cacheRebuilt);
        }
        finally
        {
            NativeModsReleases.Discard(staged);
        }
    }

    public static string FormatRequirements(IEnumerable<ModSdkRequirement> requirements) =>
        string.Join(", ", requirements.Select(r => $"{r.ModName} ({r.SdkVersionRange})"));

    private static string DiagnoseNoCompatibleRelease(
        IReadOnlyList<NativeModsReleaseInfo> releases,
        IReadOnlyList<(ModSdkRequirement Req, SemVerRange Range)> parsedRanges,
        IReadOnlyList<ModSdkRequirement> unsatisfied)
    {
        if (releases.Count == 0)
            return L.Text("No compatible LECE release was found on GitHub ({0}).", NativeModsReleases.Repository);

        var latestPublished = NativeModsReleases.SelectLatestCompatible(releases, [], includePrereleases: false);
        if (latestPublished is null)
            return L.Text("No compatible LECE release was found on GitHub ({0}).", NativeModsReleases.Repository);

        if (parsedRanges.Count > 1)
        {
            bool eachIndividuallySatisfiable = parsedRanges.All(x =>
                NativeModsReleases.SelectLatestCompatible(releases, [x.Range], includePrereleases: false) is not null);
            if (eachIndividuallySatisfiable)
            {
                string allSummary = FormatRequirements(parsedRanges.Select(x => x.Req));
                return L.Text("Enabled mods require incompatible LECE SDK versions ({0}). No published LECE release satisfies all of them.", allSummary);
            }
        }

        string neededSummary = FormatRequirements(unsatisfied.Count > 0 ? unsatisfied : parsedRanges.Select(x => x.Req));
        return L.Text("No published LECE release satisfies {0} (latest published: {1}).", neededSummary, latestPublished.Version);
    }

    private static void CollectFromModDirectories(
        string parentDir,
        IReadOnlyDictionary<string, bool> choices,
        Dictionary<string, ModSdkRequirement> requirements)
    {
        if (!Directory.Exists(parentDir)) return;

        foreach (string dir in Directory.EnumerateDirectories(parentDir))
        {
            string folderName = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(folderName) || folderName.StartsWith('.')) continue;

            string manifestPath = Path.Combine(dir, "mod.json");
            if (!File.Exists(manifestPath) || !ModCatalog.Physical(manifestPath)) continue;

            try
            {
                using var doc = JsonDocument.Parse(
                    File.ReadAllText(manifestPath),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                string id = folderName;
                string name = folderName;
                bool manifestEnabled = true;
                NativeClientSummary? nc = null;

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } rawId)
                        id = rawId;
                    else if (prop.Name.Equals("name", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } rawName)
                        name = rawName;
                    else if (prop.Name.Equals("enabled", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        manifestEnabled = prop.Value.GetBoolean();
                    else if (prop.Name.Equals("nativeClient", StringComparison.OrdinalIgnoreCase))
                        nc = NativeModsClientStore.TryReadSummary(prop.Value);
                }

                if (nc is null) continue;
                if (requirements.ContainsKey(id)) continue;
                if (!choices.GetValueOrDefault(id, manifestEnabled)) continue;

                requirements[id] = new ModSdkRequirement(id, name, nc.SdkVersionRange, nc.Required);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Ignore unreadable or malformed manifests here; validation reports them elsewhere.
            }
        }
    }
}
