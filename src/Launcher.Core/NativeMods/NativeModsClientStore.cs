using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.Waypoint;

namespace Launcher.Core.NativeMods;

/// <summary>Compact NativeMods metadata surfaced in Waypoint's <see cref="ModEntry"/> and <see cref="ModListing"/>.</summary>
public sealed record NativeClientSummary(
    bool Required,
    string SdkVersionRange = ">=0.1.0-poc <2.0.0",
    bool RawAccess = false,
    string? RawAccessJustification = null,
    int ReplacesCount = 0,
    bool HasClientAssembly = false,
    int DatPatchCount = 0,
    IReadOnlyList<string>? SupportedBuilds = null,
    string? ClientAssembly = null);

/// <summary>Result of rebuilding or cleaning <c>Client/Mods/.merged-cache/</c>.</summary>
public sealed record MergedCacheOutcome(
    bool Rebuilt,
    bool Removed,
    string? Digest,
    string? Diagnostic,
    IReadOnlyList<string> IncludedMods,
    IReadOnlyList<string> MergedTables);

/// <summary>Result of deploying the client half of a dual-side mod into <c>Client/Mods/&lt;id&gt;/</c>.</summary>
public sealed record ClientModDeployResult(
    bool Succeeded,
    string Message,
    InstallAuditReport? Audit,
    MergedCacheOutcome? MergedCache);

/// <summary>
/// Coordinates dual-side mod inspection, validation, split server/client deployment, ledger tracking,
/// and deterministic <c>Client/Mods/.merged-cache/</c> rebuilds for Waypoint.
/// </summary>
public static class NativeModsClientStore
{
    public const string ClientModStateFileName = ".client-mod-state.json";

    public static string GetClientModStatePath(string root) =>
        Path.Combine(WaypointModInstaller.GetClientModsRoot(root), ClientModStateFileName);

    /// <summary>Parses a compact <see cref="NativeClientSummary"/> from a <c>mod.json</c> or <c>mods.json</c> <c>nativeClient</c> object.</summary>
    public static NativeClientSummary? TryReadSummary(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Object) return null;

        bool Bool(string name) => field.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        string Text(string name, string fallback = "") =>
            field.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
        int ArrayCount(string name) =>
            field.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0;
        int Int(string name) =>
            field.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : 0;

        string? justification = field.TryGetProperty("rawAccessJustification", out var j) && j.ValueKind == JsonValueKind.String
            ? j.GetString()
            : null;
        int replacesCount = field.TryGetProperty("replacesCount", out _) ? Int("replacesCount") : ArrayCount("replaces");
        int datPatchCount = field.TryGetProperty("datPatchesCount", out _) ? Int("datPatchesCount") : ArrayCount("datPatches");
        string rawAsm = Text("assembly");
        string? clientAsm = string.IsNullOrWhiteSpace(rawAsm) ? null : rawAsm;
        bool hasAsm = field.TryGetProperty("hasClientAssembly", out _)
            ? Bool("hasClientAssembly")
            : clientAsm is not null;
        string[] builds = field.TryGetProperty("supportedBuilds", out var b) && b.ValueKind == JsonValueKind.Array
            ? b.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => s.Length > 0).ToArray()
            : ["3.29.3d", "3.29.3c"];

        return new NativeClientSummary(
            Required: Bool("required"),
            SdkVersionRange: Text("sdkVersionRange", ">=0.1.0-poc <2.0.0"),
            RawAccess: Bool("rawAccess"),
            RawAccessJustification: justification,
            ReplacesCount: replacesCount,
            HasClientAssembly: hasAsm,
            DatPatchCount: datPatchCount,
            SupportedBuilds: builds,
            ClientAssembly: clientAsm);
    }

    /// <summary>Returns true if <paramref name="folder"/> contains a <c>mod.json</c> declaring a <c>nativeClient</c> block.</summary>
    public static bool HasNativeClientManifest(string folder) => ReadNativeClientSummary(folder) is not null;

    /// <summary>Returns true if <paramref name="folder"/> contains a <c>mod.json</c> with <c>nativeClient.required == true</c>.</summary>
    public static bool RequiresNativeClient(string folder) => ReadNativeClientSummary(folder)?.Required == true;

    /// <summary>Reads the compact <see cref="NativeClientSummary"/> from <paramref name="folder"/>/mod.json, or null when absent.</summary>
    public static NativeClientSummary? ReadNativeClientSummary(string folder)
    {
        string path = Path.Combine(folder, "mod.json");
        if (!File.Exists(path) || !ModCatalog.Physical(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Name.Equals("nativeClient", StringComparison.OrdinalIgnoreCase))
                    return TryReadSummary(p.Value);
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Runs full manifest, payload, <c>.ui</c> linter, <c>.datpatch.json</c>, closed-table, and cross-mod conflict auditing without modifying disk.</summary>
    public static InstallAuditReport AuditPackage(
        string packageDir,
        string root,
        bool allowRawAccess = false,
        bool allowConflicts = false)
    {
        var installer = new WaypointModInstaller();
        return installer.AuditPackage(packageDir, root, new InstallOptions
        {
            AllowRawAccess = allowRawAccess,
            AllowConflicts = allowConflicts,
            RebuildMergedCache = false,
        });
    }

    /// <summary>
    /// Creates a clean server-only staging folder under <see cref="ModRepository.DownloadsFolder"/> (excluding client-only
    /// <c>payloadDir/</c>, <c>Client/</c>, <c>nativeClient.assembly</c>, and <c>bundleFile</c>) so Waypoint's adapter
    /// <c>ModBridge.ps1 InstallMod</c> deploys only server files into <c>Mods/Binaries/&lt;id&gt;/</c>.
    /// </summary>
    public static string PrepareServerStaging(string fullStagedDir, string id)
    {
        var manifest = DualModManifest.LoadFromFile(Path.Combine(fullStagedDir, "mod.json"));
        string payloadRoot = string.IsNullOrWhiteSpace(manifest.NativeClient?.PayloadDir)
            ? "client"
            : manifest.NativeClient.PayloadDir.Replace('\\', '/').Split('/')[0];
        string? clientAsm = manifest.NativeClient?.Assembly;
        string? bundleFile = manifest.NativeClient?.BundleFile;

        string work = Path.Combine(ModRepository.DownloadsFolder, Guid.NewGuid().ToString("N"));
        string serverFolder = Path.Combine(work, id);
        Directory.CreateDirectory(serverFolder);

        foreach (string file in Directory.EnumerateFiles(fullStagedDir, "*", SearchOption.AllDirectories))
        {
            string rel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(fullStagedDir, file));
            string[] parts = rel.Split('/');
            if (parts.Any(p => p is "bin" or "obj" or ".git" or ".vs")) continue;
            if (parts[0].Equals(payloadRoot, StringComparison.OrdinalIgnoreCase)) continue;
            if (parts[0].Equals("Client", StringComparison.OrdinalIgnoreCase) && parts.Length > 1) continue;
            if (clientAsm is not null && rel.Equals(clientAsm, StringComparison.OrdinalIgnoreCase)) continue;
            if (bundleFile is not null && rel.Equals(bundleFile, StringComparison.OrdinalIgnoreCase)) continue;

            string dest = Path.Combine(serverFolder, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }

        return serverFolder;
    }

    public sealed record ClientSnapshot(string Ledger, string Enabled, bool Present);

    public const string NativeStageFolder = ".waypoint-native";

    // Build the client payload and both metadata files off-line. ModBridge installs these
    // together with the server directory, provided the shared ledger still matches.
    public static ClientSnapshot PrepareClientChanges(string root, string work, string id, string? package, bool rawAccess, string? modFolder = null)
    {
        if (ClientVersions.Layout(root) == ClientLayout.Link)
            throw new IOException(L.Text("Cannot modify LECE in a linked Client folder."));
        string shadow = Path.Combine(work, NativeStageFolder);
        string client = WaypointModInstaller.GetClientModsRoot(shadow);
        Directory.CreateDirectory(client);
        string Copy(string path)
        {
            if (!File.Exists(path)) return "-";
            if (!ModCatalog.Physical(path)) throw new IOException(path);
            string dest = Path.Combine(client, Path.GetFileName(path));
            File.Copy(path, dest);
            using var stream = File.OpenRead(dest);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        var snapshot = new ClientSnapshot(Copy(WaypointModInstaller.GetLedgerPath(root)), Copy(GetClientModStatePath(root)),
            Directory.Exists(Path.Combine(WaypointModInstaller.GetClientModsRoot(root), id)));
        if (package is null)
        {
            OnModUninstalled(shadow, id);
            return snapshot;
        }
        var audit = new WaypointModInstaller().Install(package, shadow, new InstallOptions
        {
            InstalledPatchRoot = root,
            AllowRawAccess = rawAccess, DeployServerFiles = false, UpdateModState = false, RebuildMergedCache = false,
        });
        if (!audit.Succeeded || audit.ModId != id)
            throw new InvalidDataException(audit.FailureReason ?? L.Text("Client mod installation was blocked by validation."));
        bool enabled = ModCatalog.ReadChoices(modFolder ?? Path.Combine(root, "Mods", "Binaries"))
            .GetValueOrDefault(id, DualModManifest.LoadFromFile(Path.Combine(package, "mod.json")).Enabled);
        WriteClientModState(shadow, id, enabled);
        return snapshot;
    }

    /// <summary>
    /// Deploys the client payload of a validated dual-side mod into <c>Client/Mods/&lt;id&gt;/</c>, updates
    /// <c>Client/Mods/.nativemods-ledger.json</c> and <c>.client-mod-state.json</c>, and deterministically rebuilds
    /// <c>Client/Mods/.merged-cache/</c> for all currently enabled <c>datPatches</c> mods.
    /// </summary>
    public static ClientModDeployResult DeployClientHalf(
        string packageDir,
        string root,
        bool? enableOverride = null,
        bool allowRawAccess = false,
        bool allowConflicts = false,
        IDat64Source? dat64Source = null)
    {
        if (ClientVersions.Layout(root) == ClientLayout.Link)
            return new(false, L.Text("Cannot modify LECE in a linked Client folder."), null, null);

        CheckoutIgnores.Ensure(root);
        var installer = new WaypointModInstaller();

        // Install client files + ledger only; ModBridge.ps1 owns Mods/Binaries/<id>/ and mod-state.txt.
        var audit = installer.Install(packageDir, root, new InstallOptions
        {
            AllowRawAccess = allowRawAccess,
            AllowConflicts = allowConflicts,
            EnableOnInstall = enableOverride,
            RebuildMergedCache = false,
            DeployServerFiles = false,
            UpdateModState = false,
        });

        if (!audit.Succeeded)
            return new(false, audit.FailureReason ?? L.Text("Client mod installation was blocked by validation."), audit, null);

        var choices = ModCatalog.ReadChoices(Path.Combine(root, "Mods", "Binaries"));
        var deployedRecord = WaypointModInstaller.ReadLedger(root).Mods
            .FirstOrDefault(m => m.Id.Equals(audit.ModId, StringComparison.OrdinalIgnoreCase));
        bool defaultEnabled = deployedRecord?.Manifest.Enabled ?? true;
        bool isEnabled = enableOverride ?? choices.GetValueOrDefault(audit.ModId, defaultEnabled);
        WriteClientModState(root, audit.ModId, isEnabled);

        MergedCacheOutcome? cache = null;
        if (audit.DatPatches is { Count: > 0 }
            || (deployedRecord is not null && HasMergedCacheContent(deployedRecord))
            || Directory.Exists(WaypointModInstaller.GetMergedCacheDirectory(root)))
            cache = RebuildMergedCacheForEnabledMods(root, dat64Source);

        return new(true, L.Text("Deployed LECE client payload for {0}.", audit.ModName), audit, cache);
    }

    /// <summary>Syncs enable state into <c>Client/Mods/.client-mod-state.json</c> and rebuilds <c>.merged-cache/</c> when a mod with merged-cache patches toggles.</summary>
    public static MergedCacheOutcome? OnModEnabledChanged(string root, string modId, bool enabled, IDat64Source? dat64Source = null, string? modFolder = null)
    {
        if (ClientVersions.Layout(root) == ClientLayout.Link) return null;

        var ledger = WaypointModInstaller.ReadLedger(root);
        var record = ledger.Mods.FirstOrDefault(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase));
        if (record is null) return null;

        WriteClientModState(root, record.Id, enabled);

        if (!HasMergedCacheContent(record)) return null;

        return RebuildMergedCacheForEnabledMods(root, dat64Source, modFolder);
    }

    /// <summary>Updates the ledger, removes client enable state, and rebuilds or cleans <c>Client/Mods/.merged-cache/</c> after uninstall.</summary>
    public static MergedCacheOutcome? OnModUninstalled(string root, string modId, IDat64Source? dat64Source = null, string? modFolder = null)
    {
        if (ClientVersions.Layout(root) == ClientLayout.Link) return null;

        RemoveClientModState(root, modId);
        var ledger = WaypointModInstaller.ReadLedger(root);
        var removed = ledger.Mods.FirstOrDefault(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase));
        if (removed is null) return null;

        var remaining = ledger.Mods.Where(m => !m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase)).ToList();
        WriteLedger(root, new DeploymentLedger(ledger.SchemaVersion, DateTimeOffset.UtcNow, remaining, ledger.MergedCacheDigest, ledger.MergedCacheUpdatedUtc));

        if (!HasMergedCacheContent(removed) && !Directory.Exists(WaypointModInstaller.GetMergedCacheDirectory(root)))
            return null;

        return RebuildMergedCacheForEnabledMods(root, dat64Source, modFolder);
    }

    /// <summary>Whether a mod has a client half installed: a <c>Client/Mods/&lt;id&gt;/</c> folder or a ledger record.</summary>
    public static bool HasClientHalf(string root, string modId) =>
        modId is not ("" or "." or "..") && modId.IndexOfAny(['/', '\\', ':']) < 0
        && ClientVersions.Layout(root) != ClientLayout.Link
        && (Directory.Exists(Path.Combine(WaypointModInstaller.GetClientModsRoot(root), modId))
            || WaypointModInstaller.ReadLedger(root).Mods.Any(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Whether a dual-side mod's client half is deployed in <c>Client/Mods/&lt;id&gt;/</c> with its
    /// <c>mod.json</c> and declared client assembly (if any).</summary>
    public static bool IsClientHalfInstalled(string root, string modId, NativeClientSummary? summary)
    {
        if (summary is null || !ModCatalog.ValidId(modId)) return false;
        string dir = Path.Combine(WaypointModInstaller.GetClientModsRoot(root), modId);
        if (!File.Exists(Path.Combine(dir, "mod.json"))) return false;
        if (!string.IsNullOrWhiteSpace(summary.ClientAssembly))
            return DualModManifest.IsSafeAssemblyFileName(summary.ClientAssembly)
                && File.Exists(Path.Combine(dir, summary.ClientAssembly));
        return true;
    }

    /// <summary>Returns the display names of enabled dual-side mods in the active mod folder whose LECE client half is
    /// not deployed in <c>Client/Mods/&lt;id&gt;/</c>.</summary>
    public static IReadOnlyList<string> FindMissingClientHalves(string root, string? modFolder = null)
    {
        var missing = new List<string>();
        string serverModsRoot = modFolder ?? Path.Combine(root, "Mods", "Binaries");
        if (!Directory.Exists(serverModsRoot) || !ModCatalog.Physical(serverModsRoot)) return missing;

        var choices = ModCatalog.ReadChoices(serverModsRoot);
        foreach (string dir in Directory.EnumerateDirectories(serverModsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            string id = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(id) || id.StartsWith('.') || !ModCatalog.ValidId(id)) continue;
            string manifestPath = Path.Combine(dir, "mod.json");
            if (!File.Exists(manifestPath) || !ModCatalog.Physical(manifestPath)) continue;

            try
            {
                var manifest = DualModManifest.LoadFromFile(manifestPath);
                if (manifest.NativeClient is null) continue;
                if (!choices.GetValueOrDefault(id, manifest.Enabled)) continue;
                var summary = ReadNativeClientSummary(dir);
                if (!IsClientHalfInstalled(root, id, summary))
                    missing.Add(manifest.DisplayName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
        }
        return missing;
    }

    /// <summary>After an install whose <c>mod.json</c> declares no <c>nativeClient</c>: moves an earlier version's
    /// <c>Client/Mods/&lt;id&gt;/</c> into <c>Mods/.replaced/</c> (as ModBridge does on uninstall) and drops its ledger record,
    /// client state and merged-cache rows, so its client half stops loading. Null when the mod had no client half.</summary>
    public static MergedCacheOutcome? RetireClientHalf(string root, string modId)
    {
        if (!HasClientHalf(root, modId)) return null;
        string clientDir = Path.Combine(WaypointModInstaller.GetClientModsRoot(root), modId);
        if (Directory.Exists(clientDir))
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
            string aside = Path.Combine(root, "Mods", ".replaced", stamp, "Client", modId);
            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
            Directory.Move(clientDir, aside);
        }
        return OnModUninstalled(root, modId);
    }

    /// <summary>
    /// Rebuilds <c>Client/Mods/.merged-cache/</c> deterministically from all currently <b>enabled</b> installed mods
    /// that declare <c>nativeClient.datPatches</c>, <c>nativeClient.spritePatches</c>, or <c>nativeClient.textPatches</c>.
    /// </summary>
    public static MergedCacheOutcome RebuildMergedCacheForEnabledMods(string root, IDat64Source? explicitSource = null, string? modFolder = null)
    {
        var ledger = WaypointModInstaller.ReadLedger(root);
        var enabled = EnabledRecords(root, ledger, modFolder);
        var patches = CollectDatPatches(root, enabled);
        var spritePatches = CollectSpritePatches(enabled);
        var textPatches = CollectTextPatches(root, enabled);
        string mergedDir = WaypointModInstaller.GetMergedCacheDirectory(root);

        // The client loads whatever .merged-cache holds, so a cache that does not match the enabled mods is removed.
        MergedCacheOutcome Unbuilt(string? diagnostic)
        {
            bool existed = Directory.Exists(mergedDir);
            if (existed) Directory.Delete(mergedDir, recursive: true);
            File.Delete(GetMergedCacheInputsPath(root));
            WriteLedger(root, new DeploymentLedger(ledger.SchemaVersion, DateTimeOffset.UtcNow, ledger.Mods, null, null));
            return new(Rebuilt: false, Removed: existed, Digest: null, Diagnostic: diagnostic, IncludedMods: [], MergedTables: []);
        }

        if (patches.Count == 0 && spritePatches.Count == 0 && textPatches.Count == 0)
            return Unbuilt(null);

        string inputs = MergedCacheInputs(root, patches, spritePatches, textPatches);
        if (explicitSource is null && IsCurrent(root, inputs, patches.Count > 0, spritePatches.Count > 0, textPatches))
            return new(Rebuilt: false, Removed: false, Digest: ledger.MergedCacheDigest, Diagnostic: null, IncludedMods: [], MergedTables: []);

        string clientDir = WaypointExtenderManager.GetClientDir(root);
        string kind = NativeModsExtender.DetectStockDatSourceKind(clientDir);

        IDat64Source? ownedSource = null;
        IDat64Source? source = explicitSource;
        if (patches.Count > 0 && source is null)
        {
            if (kind is "Bundles2" or "Data")
            {
                ownedSource = new DirectoryDat64Source(clientDir);
                source = ownedSource;
            }
            else if (kind == "StandaloneGgpk")
            {
                return Unbuilt(L.Text("Standalone Content.ggpk client detected: automatic .merged-cache rebuild requires Steam Bundles2/ or extracted Client/Data/*.datc64 tables."));
            }
            else
            {
                return Unbuilt(L.Text("No stock Client/Bundles2 or Client/Data tables found to build Client/Mods/.merged-cache/."));
            }
        }

        try
        {
            string clientRoot = WaypointModInstaller.GetClientModsRoot(root);
            Directory.CreateDirectory(clientRoot);
            string staging = Path.Combine(clientRoot, ".staging-merged-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                var includedMods = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var mergedTables = new List<string>();
                string? datDigest = null;
                var extraDigests = new List<string>();
                bool wroteAnyOutput = false;
                string? missingStockDiag = null;
                string MissingStockDiagnostic() => kind == "StandaloneGgpk"
                    ? L.Text("Standalone Content.ggpk client detected: automatic .merged-cache rebuild requires Steam Bundles2/ or extracted Client/Data/*.datc64 tables.")
                    : L.Text("No stock Client/Bundles2 or Client/Data tables found to build Client/Mods/.merged-cache/.");

                try
                {
                    if (patches.Count > 0 && source is not null)
                    {
                        DatPatchMergeResult merged = DatPatchMerger.Merge(source, patches, outputDirectory: staging);
                        datDigest = merged.RowMap.Digest;
                        foreach (string m in merged.RowMap.Mods) includedMods.Add(m);
                        mergedTables.AddRange(merged.MergedTables.Keys.OrderBy(k => k, StringComparer.Ordinal));
                        wroteAnyOutput = true;
                    }

                    if (spritePatches.Count > 0)
                    {
                        // Never fall back to empty stock bytes — doing so would wipe out all ~19,500 stock PoE UI sprites!
                        byte[]? stockUiImages = TryReadStockAsset(clientDir, SpriteSheetMerger.UiImagesVirtualPath);
                        if (stockUiImages is not null)
                        {
                            SpriteSheetMergeResult spriteResult = SpriteSheetMerger.Merge(
                                stockUiImages,
                                spritePatches,
                                allowOverrideStock: false,
                                outputMergedCacheDir: staging);
                            foreach (ModSpriteSheetPatch sp in spritePatches) includedMods.Add(sp.ModId);
                            extraDigests.Add(spriteResult.Sha256);
                            wroteAnyOutput = true;
                        }
                        else
                        {
                            missingStockDiag ??= MissingStockDiagnostic();
                        }
                    }

                    if (textPatches.Count > 0)
                    {
                        foreach (var group in textPatches.GroupBy(t => DualModPackageValidator.NormalizeVirtualPath(t.TargetPath), StringComparer.OrdinalIgnoreCase))
                        {
                            if (!DualModPackageValidator.IsSafeRelativeVirtualPath(group.Key))
                                continue;

                            byte[]? stockBytes = TryReadStockAsset(clientDir, group.Key);
                            if (stockBytes is null)
                            {
                                missingStockDiag ??= MissingStockDiagnostic();
                                continue;
                            }

                            TextAssetPatchResult txtRes = TextAssetPatcher.Apply(group.Key, stockBytes, group.ToList(), staging);
                            foreach (TextAssetPatchDocument doc in group) includedMods.Add(doc.ModId);
                            extraDigests.Add(txtRes.Sha256);
                            wroteAnyOutput = true;
                        }
                    }
                }
                catch
                {
                    try { Unbuilt(null); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    throw;
                }

                if (!wroteAnyOutput)
                {
                    return Unbuilt(missingStockDiag ?? MissingStockDiagnostic());
                }

                string digest;
                if (datDigest is not null && extraDigests.Count == 0)
                    digest = datDigest;
                else if (datDigest is null && extraDigests.Count == 1)
                    digest = extraDigests[0];
                else
                {
                    var parts = new List<string>();
                    if (datDigest is not null) parts.Add(datDigest);
                    parts.AddRange(extraDigests);
                    digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))));
                }

                SwapDirectoryAtomically(staging, mergedDir);
                File.WriteAllText(GetMergedCacheInputsPath(root), inputs, new UTF8Encoding(false));
                WriteLedger(root, new DeploymentLedger(ledger.SchemaVersion, DateTimeOffset.UtcNow, ledger.Mods, digest, DateTimeOffset.UtcNow));
                return new(
                    Rebuilt: true,
                    Removed: false,
                    Digest: digest,
                    Diagnostic: missingStockDiag,
                    IncludedMods: includedMods.ToArray(),
                    MergedTables: mergedTables.ToArray());
            }
            finally
            {
                if (Directory.Exists(staging))
                    try { Directory.Delete(staging, recursive: true); } catch { }
            }
        }
        finally
        {
            if (ownedSource is IDisposable disposable)
                disposable.Dispose();
        }
    }

    internal static bool HasMergedCacheContent(InstalledDualModRecord record) =>
        (record.DatPatches is { Count: > 0 })
        || (record.Manifest.NativeClient?.DatPatches.Count > 0)
        || (record.Manifest.NativeClient?.SpritePatches.Count > 0)
        || (record.Manifest.NativeClient?.TextPatches.Count > 0);

    static string GetMergedCacheInputsPath(string root) => Path.Combine(WaypointModInstaller.GetClientModsRoot(root), ".merged-cache.inputs");

    // The client ledger is shared across server mod folders. A missing server half must not
    // turn on a parked client mod just because its manifest defaults to enabled.
    internal static Dictionary<string, bool> ActiveChoices(string folder, DeploymentLedger ledger)
    {
        var choices = ModCatalog.ReadChoices(folder);
        foreach (var mod in ledger.Mods)
            if (!ModCatalog.ValidId(mod.Id) || !HasNativeClientManifest(Path.Combine(folder, mod.Id)))
                choices[mod.Id] = false;
        return choices;
    }

    static List<InstalledDualModRecord> EnabledRecords(string root, DeploymentLedger ledger, string? modFolder = null)
    {
        var choices = ActiveChoices(modFolder ?? Path.Combine(root, "Mods", "Binaries"), ledger);
        return ledger.Mods
            .Where(m => choices.GetValueOrDefault(m.Id, m.Manifest.Enabled))
            .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // What a cache is built from: the enabled patches, the stock client build and this merger. Any change makes it stale.
    static string MergedCacheInputs(
        string root,
        List<DatPatchDocument> patches,
        List<ModSpriteSheetPatch> spritePatches,
        List<TextAssetPatchDocument> textPatches)
    {
        var text = new StringBuilder();
        text.AppendLine(typeof(DatPatchMerger).Assembly.ManifestModule.ModuleVersionId.ToString());
        string clientDir = WaypointExtenderManager.GetClientDir(root);
        text.AppendLine(ClientLocator.BuildOf(clientDir) ?? "");
        // The stock tables themselves, for a build the locator does not know or loose Data/ tables replaced under the same exe.
        var index = new FileInfo(Path.Combine(clientDir, "Bundles2", "_.index.bin"));
        if (index.Exists) text.AppendLine($"{index.Length}:{index.LastWriteTimeUtc.Ticks}");
        string data = Path.Combine(clientDir, "Data");
        if (Directory.Exists(data))
            foreach (var table in new DirectoryInfo(data).EnumerateFiles("*.datc64").OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                text.AppendLine($"{table.Name}:{table.Length}:{table.LastWriteTimeUtc.Ticks}");
        if (spritePatches.Count > 0)
        {
            string? looseUi = ResolveLooseStockAssetPath(clientDir, SpriteSheetMerger.UiImagesVirtualPath);
            if (looseUi is not null)
            {
                var fi = new FileInfo(looseUi);
                text.AppendLine($"sprite-stock:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}");
            }
        }
        foreach (var patch in patches) text.AppendLine(patch.ToJson());
        foreach (var sp in spritePatches)
        {
            text.AppendLine($"sprites:{sp.ModId}");
            foreach (var e in sp.Sprites)
                text.AppendLine($"{e.Name}|{e.TexturePath}|{e.X1},{e.Y1},{e.X2},{e.Y2}");
        }
        foreach (var tp in textPatches)
        {
            string? looseTarget = ResolveLooseStockAssetPath(clientDir, tp.TargetPath);
            if (looseTarget is not null)
            {
                var fi = new FileInfo(looseTarget);
                text.AppendLine($"text-stock:{tp.TargetPath}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}");
            }
            text.AppendLine($"textpatch:{tp.ModId}:{tp.TargetPath}:{JsonSerializer.Serialize(tp.Operations)}");
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    static bool IsCurrent(
        string root,
        string inputs,
        bool hasDatPatches,
        bool hasSpritePatches,
        IReadOnlyList<TextAssetPatchDocument> textPatches)
    {
        string mergedDir = WaypointModInstaller.GetMergedCacheDirectory(root);
        string path = GetMergedCacheInputsPath(root);
        if (!Directory.Exists(mergedDir) || !File.Exists(path) || File.ReadAllText(path).Trim() != inputs)
            return false;
        if (hasDatPatches && !File.Exists(Path.Combine(mergedDir, "content-row-map.json")))
            return false;
        if (hasSpritePatches && !File.Exists(Path.Combine(mergedDir, "art", "uiimages1.txt")))
            return false;
        foreach (string target in textPatches
            .Select(t => DualModPackageValidator.NormalizeVirtualPath(t.TargetPath))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (DualModPackageValidator.IsSafeRelativeVirtualPath(target)
                && !File.Exists(Path.Combine(mergedDir, Path.Combine(target.Split('/')))))
                return false;
        }
        return true;
    }

    /// <summary>Whether <c>Client/Mods/.merged-cache/</c> is exactly what the enabled mods build: none when no enabled mod has
    /// merged-cache patches, else one built from the same patches, client build and merger.</summary>
    public static bool IsMergedCacheCurrent(string root, string? modFolder = null)
    {
        var enabled = EnabledRecords(root, WaypointModInstaller.ReadLedger(root), modFolder);
        // Preflight checks the cache before SyncClientHalves restores newly enabled files.
        if (enabled.Any(m => HasMergedCacheContent(m)
            && Directory.Exists(Path.Combine(WaypointModInstaller.GetClientModsRoot(root), m.Id, "files.off"))))
            return false;
        var patches = CollectDatPatches(root, enabled);
        var spritePatches = CollectSpritePatches(enabled);
        var textPatches = CollectTextPatches(root, enabled);
        return patches.Count == 0 && spritePatches.Count == 0 && textPatches.Count == 0
            ? !Directory.Exists(WaypointModInstaller.GetMergedCacheDirectory(root))
            : IsCurrent(root, MergedCacheInputs(root, patches, spritePatches, textPatches), patches.Count > 0, spritePatches.Count > 0, textPatches);
    }

    public static Dictionary<string, bool> ReadClientModStates(string root)
    {
        string path = GetClientModStatePath(root);
        if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(path))
                ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void WriteClientModState(string root, string modId, bool enabled)
    {
        var map = ReadClientModStates(root);
        map[modId] = enabled;
        SaveClientModStates(root, map);
        ApplyClientEnabled(root, modId, enabled);
    }

    /// <summary>Makes every client half follow its mod's choice in <c>mod-state.txt</c>, which the server also changes
    /// (<c>/mod_disable</c>): run before the client starts. Returns what could not be changed.</summary>
    public static IReadOnlyList<string> SyncClientHalves(string root, string? modFolder = null)
    {
        var failed = new List<string>();
        if (ClientVersions.Layout(root) == ClientLayout.Link) return failed;
        var ledger = WaypointModInstaller.ReadLedger(root);
        var on = EnabledRecords(root, ledger, modFolder).Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in ledger.Mods)
        {
            try { ApplyClientEnabled(root, mod.Id, on.Contains(mod.Id)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { failed.Add($"{mod.Id}: {e.Message}"); }
        }
        return failed;
    }

    // LECE loads a client half by "enabled" in its own mod.json, and mounts its files folder whatever that says: a mod that
    // is off has it set aside.
    private static void ApplyClientEnabled(string root, string modId, bool enabled)
    {
        string dir = Path.Combine(WaypointModInstaller.GetClientModsRoot(root), modId);
        string manifest = Path.Combine(dir, "mod.json");
        if (!File.Exists(manifest)) return;

        var json = JsonNode.Parse(File.ReadAllText(manifest),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        string key = json?.Select(pair => pair.Key).FirstOrDefault(k => k.Equals("enabled", StringComparison.OrdinalIgnoreCase)) ?? "enabled";
        if (json is not null && (json[key] is JsonValue value && value.TryGetValue(out bool now) ? now : true) != enabled)
        {
            json[key] = enabled;
            string tmp = manifest + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, manifest, overwrite: true);
        }

        string files = Path.Combine(dir, "files"), off = Path.Combine(dir, "files.off");
        var (from, to) = enabled ? (off, files) : (files, off);
        if (Directory.Exists(from) && !Directory.Exists(to)) Directory.Move(from, to);
    }

    private static void RemoveClientModState(string root, string modId)
    {
        string path = GetClientModStatePath(root);
        if (!File.Exists(path)) return;
        var map = ReadClientModStates(root);
        if (map.Remove(modId)) SaveClientModStates(root, map);
    }

    private static void SaveClientModStates(string root, Dictionary<string, bool> map)
    {
        string path = GetClientModStatePath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static List<DatPatchDocument> CollectDatPatches(string root, IReadOnlyList<InstalledDualModRecord> mods)
    {
        var result = new List<DatPatchDocument>();
        foreach (var mod in mods)
        {
            IReadOnlyList<string> paths = mod.DatPatches is { Count: > 0 } ? mod.DatPatches : (mod.Manifest.NativeClient?.DatPatches ?? []);
            if (paths.Count == 0) continue;

            string clientModDir = !string.IsNullOrWhiteSpace(mod.ClientDir)
                ? Path.Combine(root, Path.Combine(mod.ClientDir.Replace('\\', '/').Split('/')))
                : Path.Combine(WaypointModInstaller.GetClientModsRoot(root), mod.Id);
            string filesDir = Path.Combine(clientModDir, "files");

            var docs = new List<DatPatchDocument>();
            foreach (string raw in paths)
            {
                string norm = DualModPackageValidator.NormalizeVirtualPath(raw);
                string exact = Path.Combine(filesDir, Path.Combine(norm.Split('/')));
                string lower = Path.Combine(filesDir, Path.Combine(norm.ToLowerInvariant().Split('/')));
                string? found = File.Exists(exact) ? exact : File.Exists(lower) ? lower : null;
                if (found is null) continue;
                try { docs.Add(DatPatchDocument.LoadFromFile(found)); }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { }
            }

            if (docs.Count == 0) continue;
            if (docs.Count == 1)
            {
                result.Add(docs[0]);
                continue;
            }

            var depends = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string d in mod.Manifest.Depends.Concat(docs.SelectMany(x => x.Depends)))
                if (!string.IsNullOrWhiteSpace(d) && !d.Equals("Game", StringComparison.OrdinalIgnoreCase) && !d.Equals(mod.Id, StringComparison.OrdinalIgnoreCase))
                    depends.Add(d.Trim());

            var tables = new Dictionary<string, (List<DatAppendEntry> Appends, List<DatModifyEntry> Modifies)>(StringComparer.OrdinalIgnoreCase);
            var deadStats = new List<DeadStatAllocationSpec>();
            var statDescriptions = new List<MultiStatDescriptionSpec>();
            var voiceLines = new List<VoiceLineSpec>();
            foreach (var doc in docs)
            {
                foreach (var (name, tp) in doc.Tables)
                {
                    if (tp is null) continue;
                    if (!tables.TryGetValue(name, out var lists)) tables[name] = lists = ([], []);
                    lists.Appends.AddRange(tp.Append);
                    lists.Modifies.AddRange(tp.Modify);
                }
                deadStats.AddRange(doc.AllocateDeadStat);
                statDescriptions.AddRange(doc.StatDescriptions);
                voiceLines.AddRange(doc.VoiceLines);
            }

            var finalTables = tables.ToDictionary(
                kv => kv.Key,
                kv => new DatTablePatch { Append = kv.Value.Appends, Modify = kv.Value.Modifies },
                StringComparer.OrdinalIgnoreCase);

            result.Add(new DatPatchDocument
            {
                SchemaVersion = DatPatchDocument.CurrentSchemaVersion,
                ModId = mod.Id,
                Depends = depends.ToList(),
                Tables = finalTables,
                AllocateDeadStat = deadStats,
                StatDescriptions = statDescriptions,
                VoiceLines = voiceLines,
            });
        }
        return result;
    }

    private static List<ModSpriteSheetPatch> CollectSpritePatches(IReadOnlyList<InstalledDualModRecord> mods)
    {
        var result = new List<ModSpriteSheetPatch>();
        foreach (var mod in mods)
        {
            IReadOnlyList<SpritePatchDeclaration>? decls = mod.Manifest.NativeClient?.SpritePatches;
            if (decls is { Count: > 0 })
            {
                result.Add(new ModSpriteSheetPatch(
                    mod.Id,
                    decls.Select(d => new SpriteSheetEntry(d.Name, d.Texture, d.X1, d.Y1, d.X2, d.Y2)).ToArray()));
            }
        }
        return result;
    }

    private static List<TextAssetPatchDocument> CollectTextPatches(string root, IReadOnlyList<InstalledDualModRecord> mods)
    {
        var docs = new List<TextAssetPatchDocument>();
        foreach (var mod in mods)
        {
            IReadOnlyList<string>? paths = mod.Manifest.NativeClient?.TextPatches;
            if (paths is not { Count: > 0 }) continue;

            string clientModDir = !string.IsNullOrWhiteSpace(mod.ClientDir)
                ? Path.Combine(root, Path.Combine(mod.ClientDir.Replace('\\', '/').Split('/')))
                : Path.Combine(WaypointModInstaller.GetClientModsRoot(root), mod.Id);
            string filesDir = Path.Combine(clientModDir, "files");

            foreach (string raw in paths)
            {
                string norm = DualModPackageValidator.NormalizeVirtualPath(raw);
                string exact = Path.Combine(filesDir, Path.Combine(norm.Split('/')));
                string lower = Path.Combine(filesDir, Path.Combine(norm.ToLowerInvariant().Split('/')));
                string? found = File.Exists(exact) ? exact : File.Exists(lower) ? lower : null;
                if (found is null) continue;
                try { docs.Add(TextAssetPatchDocument.LoadFromFile(found)); }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { }
            }
        }
        return docs;
    }

    private static string? ResolveLooseStockAssetPath(string stockClientDir, string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(stockClientDir) || !Directory.Exists(stockClientDir))
            return null;

        string normalized = DualModPackageValidator.NormalizeVirtualPath(virtualPath);
        if (!DualModPackageValidator.IsSafeRelativeVirtualPath(normalized))
            return null;

        string[] parts = normalized.Split('/');
        string directPath = Path.Combine(stockClientDir, Path.Combine(parts));
        if (File.Exists(directPath))
            return directPath;

        string lowerPath = Path.Combine(stockClientDir, Path.Combine(normalized.ToLowerInvariant().Split('/')));
        if (File.Exists(lowerPath))
            return lowerPath;

        // Case-insensitive directory walk for Linux loose files (e.g. Client/Art/UIImages1.txt).
        string current = stockClientDir;
        for (int i = 0; i < parts.Length; i++)
        {
            bool last = i == parts.Length - 1;
            string? match = last
                ? Directory.EnumerateFiles(current).FirstOrDefault(f => Path.GetFileName(f).Equals(parts[i], StringComparison.OrdinalIgnoreCase))
                : Directory.EnumerateDirectories(current).FirstOrDefault(d => Path.GetFileName(d).Equals(parts[i], StringComparison.OrdinalIgnoreCase));
            if (match is null)
                return null;
            current = match;
        }
        return current;
    }

    private static byte[]? TryReadStockAsset(string stockClientDir, string virtualPath)
    {
        string? loose = ResolveLooseStockAssetPath(stockClientDir, virtualPath);
        if (loose is not null)
            return File.ReadAllBytes(loose);

        string normalized = DualModPackageValidator.NormalizeVirtualPath(virtualPath);
        if (!DualModPackageValidator.IsSafeRelativeVirtualPath(normalized))
            return null;

        string indexPath = Path.Combine(stockClientDir, "Bundles2", "_.index.bin");
        if (File.Exists(indexPath))
        {
            try
            {
                using Bundles2Reader bundles = Bundles2Reader.Open(stockClientDir);
                if (bundles.TryReadFile(normalized, out byte[] data))
                    return data;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
            {
            }
        }

        return null;
    }

    private static void WriteLedger(string root, DeploymentLedger ledger)
    {
        string path = WaypointModInstaller.GetLedgerPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(ledger, DualModManifest.SerializerOptions), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void SwapDirectoryAtomically(string stagingDir, string targetDir)
    {
        string? backupDir = null;
        if (Directory.Exists(targetDir))
        {
            backupDir = targetDir + ".old-" + Guid.NewGuid().ToString("N");
            Directory.Move(targetDir, backupDir);
        }
        try
        {
            Directory.Move(stagingDir, targetDir);
        }
        catch
        {
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
                Directory.Move(backupDir, targetDir);
            throw;
        }
        if (backupDir is not null && Directory.Exists(backupDir))
            Directory.Delete(backupDir, recursive: true);
    }
}
