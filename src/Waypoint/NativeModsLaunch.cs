using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;

namespace Waypoint;

/// <summary>Result of pre-launch NativeMods validation and environment preparation.</summary>
/// <remarks><paramref name="Warning"/>: the launch goes ahead, but the player should see why the mods may not work.</remarks>
sealed record NativeModsLaunchPlan(bool Ok, IReadOnlyDictionary<string, string?> Environment, string? Error = null, string? Warning = null);

/// <summary>
/// Coordinates NativeMods pre-launch checks and environment variable injection for both source checkouts
/// (<c>live.ps1</c>) and release installs (<c>LocalExile.exe --json</c>), on both Windows and Linux/Proton.
/// </summary>
static class NativeModsLaunch
{
    /// <summary>Raised after LECE or its client mods change so both Settings and Mods tabs stay in sync.</summary>
    public static event Action? StateChanged;

    internal static void NotifyStateChanged() => StateChanged?.Invoke();

    public static Task<NativeModsLaunchPlan> PrepareAsync(
        string root,
        Settings settings,
        bool isReleaseInstall,
        Action<string>? log = null,
        string? modFolder = null) =>
        PrepareAsync(root, settings, isReleaseInstall, log, patcher: null, listReleases: null, downloadAndStage: null, modFolder: modFolder);

    internal static Task<NativeModsLaunchPlan> PrepareAsync(
        string root,
        Settings settings,
        bool isReleaseInstall,
        Action<string>? log,
        IPePatcherBridge? patcher,
        Func<CancellationToken, Task<IReadOnlyList<NativeModsReleaseInfo>>>? listReleases,
        Func<NativeModsReleaseInfo, Action<long, long>?, CancellationToken, Task<StagedExtenderBundle>>? downloadAndStage,
        string? modFolder = null)
    {
        var pref = settings.NativeModsFor(root);
        var mode = NativeModsExtender.ParseMode(pref.Mode);
        bool isLinux = OperatingSystem.IsLinux();
        string? existingWineOverrides = isLinux ? Environment.GetEnvironmentVariable("WINEDLLOVERRIDES") : null;

        return Task.Run(async () =>
        {
            if (!pref.Enabled)
            {
                // Opt-out guarantee: ensure neither Client/version.dll nor .nmimp remains active on disk so stock runs stay 100% vanilla.
                // Only touch what NativeMods recorded installing here: a version.dll of another tool, or a linked client, is left alone.
                bool ours = WaypointExtenderManager.ReadState(root) is not null && ClientVersions.Layout(root) != ClientLayout.Link;
                bool proxyPresent = ours && File.Exists(WaypointExtenderManager.GetProxyDllPath(root));
                string patchedExe = WaypointExtenderManager.GetPatchedExePath(root);
                bool needsDeactivate = proxyPresent;
                if (ours && !needsDeactivate && File.Exists(patchedExe) && File.Exists(WaypointExtenderManager.GetNativeShimPath(root)))
                {
                    var health = await NativeModsExtender.GetHealthAsync(root, optedIn: false, isReleaseInstall, mode, patcher);
                    needsDeactivate = health.PeImportVerified;
                }

                if (needsDeactivate)
                {
                    var deactivated = await NativeModsExtender.SetEnabledAsync(root, enabled: false, mode, isReleaseInstall, patcher);
                    if (!deactivated.Succeeded)
                        return new NativeModsLaunchPlan(false, new Dictionary<string, string?>(), deactivated.Message);
                    log?.Invoke("[nativemods] opted-out: deactivated extender entry point for vanilla launch.");
                }

                return new NativeModsLaunchPlan(true, NativeModsExtender.BuildLaunchEnvironment(root, optedIn: false, mode, isLinux, existingWineOverrides));
            }

            // Opt-in ON: verify extender installation, build compatibility, SDK compatibility, entry point, and .merged-cache freshness.
            var status = await NativeModsExtender.GetHealthAsync(root, optedIn: true, isReleaseInstall, mode, patcher, modFolder: modFolder);
            if (!status.IsInstalled)
                return new NativeModsLaunchPlan(false, new Dictionary<string, string?>(), L.Text("LECE is enabled in Settings, but the extender is not installed. Install it in Settings or turn LECE off."));

            if (status.ClientIsLink)
                return new NativeModsLaunchPlan(false, new Dictionary<string, string?>(), L.Text("Cannot run LECE with a linked Client folder. Make a copy of the game client or turn LECE off in Settings."));

            if (status.ClientBuild is not null && !status.BuildSupported)
                return new NativeModsLaunchPlan(false, new Dictionary<string, string?>(), L.Text("Client build {0} is not supported by LECE (supported: 3.29.3c, 3.29.3d).", status.ClientBuild));

            if (isReleaseInstall && mode == ExtenderInstallMode.ImportTable)
                return new NativeModsLaunchPlan(false, new Dictionary<string, string?>(), L.Text("Import patch (.nmimp) mode is not supported on release installs because LocalExile.exe checks Game.patched.exe file size and resets it. Switch to Proxy (version.dll) mode in Settings."));

            if (!status.RuntimeIntegrityOk || !status.NativeShimPresent)
                return new NativeModsLaunchPlan(false, new Dictionary<string, string?>(), L.Text("LECE runtime files are incomplete. Reinstall or verify LECE in Settings."));

            var warnings = new List<string>();

            // Auto-update LECE when any enabled mod's sdkVersionRange requires a newer SDK than currently installed.
            var sdkRequirements = NativeModsSdkCompatibility.CollectEnabledRequirements(root, modFolder: modFolder);
            if (sdkRequirements.Count > 0 && !string.Equals(status.ExtenderVersion, "local", StringComparison.OrdinalIgnoreCase))
            {
                var sdkReport = NativeModsSdkCompatibility.Evaluate(status.ExtenderVersion, sdkRequirements);
                if (sdkReport.Status == SdkCompatibilityStatus.InvalidRange)
                {
                    string invalidMsg = L.Text("Invalid LECE sdkVersionRange declared by: {0}.",
                        NativeModsSdkCompatibility.FormatRequirements(sdkReport.InvalidRequirements));
                    log?.Invoke($"[nativemods] {invalidMsg}");
                    warnings.Add(invalidMsg);
                }
                else if (sdkReport.NeedsUpdate)
                {
                    using var http = Updates.Client();
                    var ensured = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(
                        root,
                        mode,
                        optedIn: true,
                        isReleaseInstall,
                        http,
                        incomingMod: null,
                        progress: line => log?.Invoke($"[nativemods] {line}"),
                        log: log,
                        patcher: patcher,
                        listReleases: listReleases,
                        downloadAndStage: downloadAndStage,
                        modFolder: modFolder);

                    if (ensured.Outcome == SdkEnsureOutcome.Updated)
                    {
                        status = await NativeModsExtender.GetHealthAsync(root, optedIn: true, isReleaseInstall, mode, patcher, modFolder: modFolder);
                        NotifyStateChanged();
                    }
                    else if (!ensured.Succeeded)
                    {
                        var after = await NativeModsExtender.GetHealthAsync(root, optedIn: true, isReleaseInstall, mode, patcher, modFolder: modFolder);
                        if (!IsExtenderIntact(after))
                            return new NativeModsLaunchPlan(false, new Dictionary<string, string?>(),
                                ensured.Message ?? L.Text("LECE runtime files are incomplete. Reinstall or verify LECE in Settings."));
                        if (!string.IsNullOrWhiteSpace(ensured.Message))
                            warnings.Add(ensured.Message);
                    }
                }
            }

            // Ensure the chosen entry point (version.dll or .nmimp) is active on disk before starting the client.
            bool entryReady = mode == ExtenderInstallMode.ProxyVersionDll ? status.ProxyDllPresent : status.PeImportVerified;
            if (!entryReady)
            {
                var activated = await NativeModsExtender.SetEnabledAsync(root, enabled: true, mode, isReleaseInstall, patcher);
                if (!activated.Succeeded)
                    return new NativeModsLaunchPlan(false, new Dictionary<string, string?>(), activated.Message);
                log?.Invoke($"[nativemods] activated {mode} entry point.");
            }

            foreach (string failed in NativeModsClientStore.SyncClientHalves(root, modFolder))
                log?.Invoke($"[nativemods] could not turn a client half on or off: {failed}");

            var missingClientHalves = NativeModsClientStore.FindMissingClientHalves(root, modFolder);
            if (missingClientHalves.Count > 0)
            {
                string missingList = string.Join(", ", missingClientHalves);
                log?.Invoke($"[nativemods] missing LECE client half for enabled mod(s): {missingList}.");
                warnings.Add(L.Text("Some enabled LECE mods have no client half installed ({0}). Build or reinstall them in Mods so LECE can load them.", missingList));
            }

            if (status.MergedCacheStale)
            {
                MergedCacheOutcome rebuilt;
                try
                {
                    rebuilt = NativeModsClientStore.RebuildMergedCacheForEnabledMods(root, modFolder: modFolder);
                }
                catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException
                                              or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    rebuilt = new(false, false, null, e.Message, [], []);
                }
                if (rebuilt.Rebuilt)
                    log?.Invoke($"[nativemods] rebuilt Client/Mods/.merged-cache ({rebuilt.MergedTables.Count} tables, digest {rebuilt.Digest}).");
                // The client starts with stock tables (a mismatched cache was removed), so the mods' rows are missing: say so, launch anyway.
                if (!NativeModsClientStore.IsMergedCacheCurrent(root, modFolder))
                    warnings.Add(L.Text("The enabled mods' game data could not be built, so they may be missing or wrong in the game: {0}", rebuilt.Diagnostic ?? "?"));
            }

            string? warning = warnings.Count == 0 ? null : string.Join("\n", warnings);
            var env = NativeModsExtender.BuildLaunchEnvironment(root, optedIn: true, mode, isLinux, existingWineOverrides);
            log?.Invoke($"[nativemods] launching with extender v{status.ExtenderVersion ?? "?"} ({mode}).");
            return new NativeModsLaunchPlan(true, env, Warning: warning);
        });
    }

    /// <summary>Merges two optional environment override dictionaries (later entries win).</summary>
    public static IReadOnlyDictionary<string, string?>? MergeEnvironment(
        IReadOnlyDictionary<string, string?>? first,
        IReadOnlyDictionary<string, string?>? second)
    {
        if (first is null or { Count: 0 }) return second;
        if (second is null or { Count: 0 }) return first;
        var merged = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (k, v) in first) merged[k] = v;
        foreach (var (k, v) in second) merged[k] = v;
        return merged;
    }

    /// <summary>Formats a concise single-line summary and theme brush key for the NativeMods Settings card.</summary>
    public static (string Summary, string BrushKey, string Details) DescribeHealth(NativeModsHealth health)
    {
        string buildPart = health.ClientBuild is { Length: > 0 } b ? L.Text("Client {0}", b) : L.Text("Client build unknown");
        if (!health.IsInstalled)
        {
            string summary = health.OptedIn
                ? L.Text("Not installed · {0}", buildPart)
                : L.Text("Not installed (off by default) · {0}", buildPart);
            return (summary, health.OptedIn ? "Shell.Warning" : "Shell.TextSecondary", string.Join("\n", health.Diagnostics));
        }

        string ver = health.ExtenderVersion ?? "local";
        string state = !health.OptedIn
            ? L.Text("Installed v{0} (disabled) · {1}", ver, buildPart)
            : health.IsHealthy
                ? L.Text("Active v{0} ({1}) · {2} · {3} client mod(s)", ver, NativeModsExtender.ModeLabel(health.Mode), buildPart, health.InstalledClientModCount)
                : L.Text("Installed v{0} (attention needed) · {1}", ver, buildPart);

        string brush = !health.OptedIn ? "Shell.TextSecondary" : health.IsHealthy ? "Shell.Good" : "Shell.Warning";
        if (health.Diagnostics.Count > 0 && health.OptedIn && !health.IsHealthy) brush = "Shell.Error";
        return (state, brush, string.Join("\n", health.Diagnostics));
    }

    /// <summary>Returns an error message if LECE files cannot be mutated right now (busy or game running); null when safe.</summary>
    public static string? CannotMutateNow(Shared shared)
    {
        if (shared.IsLiveRunning)
            return L.Text("{0} is still running. Wait for it to finish first.", shared.BusyWith);
        if (shared.Monitor.Latest.Any(s => s.Service == Service.Client && s.Running))
            return L.Text("Close Path of Exile before changing LECE.");
        return null;
    }

    /// <summary>Downloads and installs the latest LECE GitHub release under <see cref="Shared.RunExclusiveAsync"/>.</summary>
    public static async Task<NativeModsOperationResult?> InstallFromGitHubAsync(Shared shared, Action<string> progress)
    {
        string root = Environment.CurrentDirectory;
        var pref = shared.Settings.NativeModsFor(root);
        bool isRelease = Repo.IsInstall;
        var mode = isRelease ? ExtenderInstallMode.ProxyVersionDll : NativeModsExtender.ParseMode(pref.Mode);
        NativeModsOperationResult? outcome = null;
        bool ran = await shared.RunExclusiveAsync(L.Text("Install LECE"), async () =>
        {
            outcome = await Task.Run(async () =>
            {
                progress(L.Text("Checking GitHub for the latest LECE release…"));
                using var http = Updates.Client();
                var release = await NativeModsReleases.LatestAsync(http);
                if (release is null)
                {
                    var health = await NativeModsExtender.GetHealthAsync(root, pref.Enabled, isRelease, mode);
                    return new NativeModsOperationResult(false, L.Text("No LECE release was found on GitHub ({0}).", NativeModsReleases.Repository), health);
                }
                progress(L.Text("Downloading LECE {0}…", release.Tag));
                var staged = await NativeModsReleases.DownloadAndStageAsync(http, release, (done, total) =>
                {
                    if (total > 0) progress(L.Text("Downloading LECE {0} ({1:P0})…", release.Tag, (double)done / total));
                }, CancellationToken.None);
                try
                {
                    progress(L.Text("Installing LECE {0}…", staged.Version));
                    var installed = await NativeModsExtender.InstallAsync(root, staged, mode, pref.Enabled, isRelease);
                    shared.Logs.Write($"[nativemods] {installed.Message}", installed.Succeeded ? Severity.Info : Severity.Warning);
                    return installed;
                }
                finally { NativeModsReleases.Discard(staged); }
            });
        });
        if (ran && outcome?.Succeeded == true) StateChanged?.Invoke();
        return ran ? outcome : null;
    }

    /// <summary>Installs LECE from a local <c>.zip</c> or <c>dist/win-x64/</c> directory under <see cref="Shared.RunExclusiveAsync"/>.</summary>
    public static async Task<NativeModsOperationResult?> InstallFromLocalAsync(Shared shared, string path, bool isZip, Action<string> progress)
    {
        string root = Environment.CurrentDirectory;
        var pref = shared.Settings.NativeModsFor(root);
        bool isRelease = Repo.IsInstall;
        var mode = isRelease ? ExtenderInstallMode.ProxyVersionDll : NativeModsExtender.ParseMode(pref.Mode);
        NativeModsOperationResult? outcome = null;
        bool ran = await shared.RunExclusiveAsync(L.Text("Install LECE"), async () =>
        {
            outcome = await Task.Run(async () =>
            {
                progress(L.Text("Validating LECE bundle…"));
                var staged = isZip ? NativeModsReleases.StageLocalZip(path) : NativeModsReleases.StageLocalDirectory(path);
                try
                {
                    progress(L.Text("Installing LECE {0}…", staged.Version));
                    var installed = await NativeModsExtender.InstallAsync(root, staged, mode, pref.Enabled, isRelease);
                    shared.Logs.Write($"[nativemods] {installed.Message}", installed.Succeeded ? Severity.Info : Severity.Warning);
                    return installed;
                }
                finally { NativeModsReleases.Discard(staged); }
            });
        });
        if (ran && outcome?.Succeeded == true) StateChanged?.Invoke();
        return ran ? outcome : null;
    }

    /// <summary>Applies a change to the opt-in toggle or injection mode under <see cref="Shared.RunExclusiveAsync"/> and persists Settings on success.</summary>
    public static async Task<NativeModsOperationResult?> ApplyPreferenceAsync(Shared shared, bool enabled, ExtenderInstallMode mode)
    {
        string root = Environment.CurrentDirectory;
        bool isRelease = Repo.IsInstall;
        NativeModsOperationResult? outcome = null;
        bool ran = await shared.RunExclusiveAsync(L.Text("Update LECE"), async () =>
        {
            var current = await Task.Run(() => NativeModsExtender.GetHealthAsync(root, enabled, isRelease, mode));
            if (!current.IsInstalled)
            {
                // Save preference without failing when turning OFF or switching mode before install; refuse enabling until installed.
                if (enabled)
                {
                    outcome = new(false, L.Text("Install LECE first before enabling it."), current);
                    return;
                }
                shared.Settings.SetNativeMods(new NativeModsPreference(false, mode.ToString()), root);
                shared.Settings.Save();
                outcome = new(true, L.Text("LECE preference saved."), current);
                return;
            }

            outcome = await Task.Run(() => NativeModsExtender.SetEnabledAsync(root, enabled, mode, isRelease));
            if (outcome.Succeeded)
            {
                shared.Settings.SetNativeMods(new NativeModsPreference(enabled, mode.ToString()), root);
                shared.Settings.Save();
                shared.Logs.Write($"[nativemods] {outcome.Message}", Severity.Info);
            }
        });
        if (ran && outcome?.Succeeded == true) StateChanged?.Invoke();
        return ran ? outcome : null;
    }

    /// <summary>Uninstalls the extender under <see cref="Shared.RunExclusiveAsync"/> and turns opt-in OFF in Settings.</summary>
    public static async Task<NativeModsOperationResult?> UninstallAsync(Shared shared, bool removeClientMods)
    {
        string root = Environment.CurrentDirectory;
        bool isRelease = Repo.IsInstall;
        NativeModsOperationResult? outcome = null;
        bool ran = await shared.RunExclusiveAsync(L.Text("Uninstall LECE"), async () =>
        {
            outcome = await Task.Run(() => NativeModsExtender.UninstallAsync(root, removeClientMods, isRelease));
            if (outcome.Succeeded)
            {
                var pref = shared.Settings.NativeModsFor(root);
                shared.Settings.SetNativeMods(pref with { Enabled = false }, root);
                shared.Settings.Save();
                shared.Logs.Write($"[nativemods] {outcome.Message}", Severity.Info);
            }
        });
        if (ran && outcome?.Succeeded == true) StateChanged?.Invoke();
        return ran ? outcome : null;
    }

    /// <summary>
    /// Checks all enabled mods (plus an optional <paramref name="incomingMod"/>) against the installed LECE version and,
    /// when a newer SDK is required, downloads, verifies, and installs the latest compatible non-prerelease LECE release
    /// under <see cref="Shared.RunExclusiveAsync"/>.
    /// </summary>
    public static async Task<SdkEnsureResult?> EnsureSdkCompatibleAsync(
        Shared shared,
        ModSdkRequirement? incomingMod,
        Action<string>? progress = null)
    {
        string root = Environment.CurrentDirectory;
        var pref = shared.Settings.NativeModsFor(root);
        bool isRelease = Repo.IsInstall;
        var mode = isRelease ? ExtenderInstallMode.ProxyVersionDll : NativeModsExtender.ParseMode(pref.Mode);
        SdkEnsureResult? outcome = null;
        bool ran = await shared.RunExclusiveAsync(L.Text("Update LECE"), async () =>
        {
            outcome = await Task.Run(async () =>
            {
                using var http = Updates.Client();
                return await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(
                    root,
                    mode,
                    pref.Enabled,
                    isRelease,
                    http,
                    incomingMod,
                    progress,
                    line => shared.Logs.Write(line, Severity.Info),
                    modFolder: shared.Workspace.Latest?.ModEnvironment?.Folder);
            });
        });
        if (ran && outcome?.Outcome == SdkEnsureOutcome.Updated) StateChanged?.Invoke();
        return ran ? outcome : null;
    }

    /// <summary>Whether the extender's shim and managed runtime are intact on disk (a lone state record or empty folder is not).</summary>
    internal static bool IsExtenderIntact(NativeModsHealth health) =>
        health.NativeShimPresent && health.RuntimeIntegrityOk;

    /// <summary>
    /// Ensures LECE is installed, enabled, and satisfies <paramref name="requirement"/>'s <c>sdkVersionRange</c>
    /// (together with all other enabled mods) before installing or enabling a mod.
    /// Prompts the user via <paramref name="confirm"/> when LECE needs to be installed or enabled for the first time,
    /// and automatically updates an already-installed and enabled LECE when a newer SDK version is required.
    /// Returns <c>(true, null)</c> when LECE is ready, <c>(false, null)</c> when the user declined, or <c>(false, error)</c> on failure.
    /// </summary>
    public static async Task<(bool Ready, string? Error)> EnsureExtenderReadyAsync(
        Shared shared,
        string modTitle,
        Func<string, string, string, string, bool> confirm,
        Action<string>? progress = null,
        ModSdkRequirement? requirement = null)
    {
        string root = Environment.CurrentDirectory;
        var pref = shared.Settings.NativeModsFor(root);
        bool isRelease = Repo.IsInstall;
        var mode = isRelease ? ExtenderInstallMode.ProxyVersionDll : NativeModsExtender.ParseMode(pref.Mode);
        var health = await Task.Run(() => NativeModsExtender.GetHealthAsync(root, pref.Enabled, isRelease, mode, modFolder: shared.Workspace.Latest?.ModEnvironment?.Folder));
        bool installedOnDisk = IsExtenderIntact(health);
        bool required = requirement is null || requirement.Required;

        if (installedOnDisk && pref.Enabled)
        {
            if (requirement is null || string.Equals(health.ExtenderVersion, "local", StringComparison.OrdinalIgnoreCase))
                return (true, null);

            var reqs = NativeModsSdkCompatibility.CollectEnabledRequirements(root, requirement, shared.Workspace.Latest?.ModEnvironment?.Folder);
            var report = NativeModsSdkCompatibility.Evaluate(health.ExtenderVersion, reqs);
            if (report.IsSatisfied)
                return (true, null);

            if (report.Status == SdkCompatibilityStatus.InvalidRange)
                return (false, L.Text("Invalid LECE sdkVersionRange declared by: {0}.",
                    NativeModsSdkCompatibility.FormatRequirements(report.InvalidRequirements)));

            if (CannotMutateNow(shared) is { } blockedUpdate)
                return (false, blockedUpdate);

            var ensured = await EnsureSdkCompatibleAsync(shared, requirement, progress);
            if (ensured is null) return (false, L.Text("A workspace operation is in progress."));
            if (ensured.Succeeded) return (true, null);
            if (!required && ensured.Outcome == SdkEnsureOutcome.OfflineOrDownloadFailed)
            {
                shared.Logs.Write($"[nativemods] {ensured.Message}", Severity.Warning);
                return (true, null);
            }
            return (false, ensured.Message);
        }

        // Optional dual-side mod when LECE is not installed or off: no need to prompt or install LECE.
        if (!required)
            return (true, null);

        if (health.ClientIsLink)
            return (false, L.Text("{0} requires LECE (LocalExile Client Extender), which cannot be installed into a linked Client folder. Make a local copy of the game client first.", modTitle));

        if (health.ClientBuild is not null && !health.BuildSupported)
            return (false, L.Text("{0} requires LECE (LocalExile Client Extender), which does not support client build {1} (supported: 3.29.3c, 3.29.3d).", modTitle, health.ClientBuild));

        if (!installedOnDisk)
        {
            bool approved = confirm(
                L.Text("LECE required for {0}", modTitle),
                L.Text("{0} requires LECE (LocalExile Client Extender) before it can be installed or enabled. Download, install, and enable LECE now?", modTitle),
                L.Text("Install & enable LECE"),
                L.Text("Cancel"));
            if (!approved) return (false, null);

            if (CannotMutateNow(shared) is { } blocked) return (false, blocked);

            if (requirement is not null)
            {
                var installed = await EnsureSdkCompatibleAsync(shared, requirement, progress);
                if (installed is null) return (false, L.Text("A workspace operation is in progress."));
                if (!installed.Succeeded) return (false, installed.Message);
            }
            else
            {
                var installed = await InstallFromGitHubAsync(shared, p => progress?.Invoke(p));
                if (installed is null) return (false, L.Text("A workspace operation is in progress."));
                if (!installed.Succeeded) return (false, installed.Message);
            }

            var enabled = await ApplyPreferenceAsync(shared, enabled: true, mode);
            if (enabled is null) return (false, L.Text("A workspace operation is in progress."));
            if (!enabled.Succeeded) return (false, enabled.Message);
            return (true, null);
        }

        // Installed on disk, but currently off in Settings.
        bool enableApproved = confirm(
            L.Text("LECE required for {0}", modTitle),
            L.Text("{0} requires LECE (LocalExile Client Extender), which is currently off in Settings. Enable LECE now?", modTitle),
            L.Text("Enable LECE"),
            L.Text("Cancel"));
        if (!enableApproved) return (false, null);

        if (CannotMutateNow(shared) is { } busy) return (false, busy);

        var activated = await ApplyPreferenceAsync(shared, enabled: true, mode);
        if (activated is null) return (false, L.Text("A workspace operation is in progress."));
        if (!activated.Succeeded) return (false, activated.Message);

        if (requirement is not null)
        {
            var ensured = await EnsureSdkCompatibleAsync(shared, requirement, progress);
            if (ensured is null) return (false, L.Text("A workspace operation is in progress."));
            if (!ensured.Succeeded) return (false, ensured.Message);
        }

        return (true, null);
    }
}
