using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Waypoint;

namespace Waypoint.Tests;

[Collection("Mod release presentation")]
public sealed class ModOriginTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "waypoint-origin-" + Guid.NewGuid().ToString("N"));
    readonly string _data = SettingsStore.DataDirectory;
    static readonly ModPublisher Manual = new(9007199254740993, 8000000001, new("alice", "mods"));
    static readonly ModPublisher Official = new(1449354012, 349515513, ModSource.Official);
    static readonly ModListing Listing = new("zoom", "Zoom", "", "Same credit", "2.0.0", "script", false, "mods/zoom", ["other"], false);
    static readonly ModRelease Old = new("zoom", ReleaseVersion.Parse("1.0.0")!, "zoom-v1.0.0", "", "zoom-1.0.0.zip",
        "https://github.com/alice/mods/releases/download/zoom-v1.0.0/zoom-1.0.0.zip", 20, new string('a', 64), null)
        { ReleaseId = 5000000001, AssetId = 5000000002 };
    static readonly ModRelease Latest = Old with { Version = ReleaseVersion.Parse("2.0.0")!, Tag = "zoom-v2.0.0", ReleaseId = 6, AssetId = 7 };
    string Data => Path.Combine(_root, "regular");
    string Binaries => Path.Combine(_root, "Mods", "Binaries");
    string Folder => Path.Combine(Binaries, Listing.Id);
    string Marker => Path.Combine(Folder, ModOrigins.Marker);
    ModOrigin Receipt => new(1, ModOrigins.ServerKey(_root), Listing.Id, "1.0.0", "Binaries", "manual", Manual, ReleaseEvidence.From(Old));
    ModEntry Entry => new(Listing.Id, "1.0.0", "script", ["other"], true, "Dependency blocked", "", Folder, "", "fingerprint");
    RuntimeSnapshot Snapshot => new(_root, "", "", "", "", "", [], [], [], ModEnvironment: new(true, Binaries, true));

    [Fact]
    public void UninstallNamesTheActiveServerArchiveAndSeparateClientArchive()
    {
        string expectedDefault = $"Uninstall {Entry.DisplayTitle}? Waypoint keeps your settings and archives removed files in Mods/.replaced/.";
        Assert.Equal(expectedDefault, ModsText.UninstallQuestion(Entry, Snapshot));
        Assert.Equal(expectedDefault, ModsText.UninstallQuestion(Entry, Snapshot with { ModEnvironment = new(true, Binaries + Path.DirectorySeparatorChar, true) }));
        Assert.Equal(expectedDefault, ModsText.UninstallQuestion(Entry, null));

        string custom = Path.Combine(_root, "custom mods");
        string customArchive = Path.Combine(custom, ".replaced");
        var state = Snapshot with { ModEnvironment = new(true, custom, true) };
        string customServerOnly = ModsText.UninstallQuestion(Entry, state);
        Assert.Equal($"Uninstall {Entry.DisplayTitle}? Waypoint keeps your settings and archives removed files in {customArchive}.", customServerOnly);
        Assert.DoesNotContain("Mods/.replaced/", customServerOnly);

        string clientMod = Path.Combine(_root, "Client", "Mods", Entry.Id);
        Directory.CreateDirectory(clientMod);
        string customWithClient = ModsText.UninstallQuestion(Entry, state);
        Assert.Equal($"Uninstall {Entry.DisplayTitle}? Waypoint keeps your settings and archives removed server files in {customArchive} and removed client files in Mods/.replaced/.", customWithClient);
        Directory.Delete(Path.Combine(_root, "Client"), true);

        string sharedClient = Path.Combine(_root, "shared-client");
        string linkedClient = Path.Combine(_root, "Client");
        Directory.CreateDirectory(Path.Combine(sharedClient, "Mods", Entry.Id));
        var linkInfo = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (string arg in new[] { "/c", "mklink", "/J", linkedClient, sharedClient }) linkInfo.ArgumentList.Add(arg);
        using (var process = System.Diagnostics.Process.Start(linkInfo)!)
        {
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        try
        {
            string linkedQuestion = ModsText.UninstallQuestion(Entry, state);
            Assert.Equal($"Uninstall {Entry.DisplayTitle}? Waypoint keeps your settings and archives removed files in {customArchive}.", linkedQuestion);
            Assert.DoesNotContain("Mods/.replaced/", linkedQuestion);
        }
        finally
        {
            Directory.Delete(linkedClient);
        }
    }

    public ModOriginTests()
    {
        SettingsStore.DataDirectory = Data;
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "mod.json"), """{"id":"zoom","version":"1.0.0","depends":["other"]}""");
        File.WriteAllText(Path.Combine(Folder, "inert.cs"), "// fixture");
    }

    public void Dispose()
    {
        SettingsStore.DataDirectory = _data;
        Directory.Delete(_root, true);
    }

    static ModRepositoryView View(ModPublisher publisher, params ModRelease[] history) =>
        new(publisher.Source, [Listing], new Dictionary<string, IReadOnlyList<ModRelease>> { ["zoom"] = history }, DateTimeOffset.Now)
        { Publisher = publisher };

    static BrowseItem Item(ModRepositoryView view, ModEntry? installed) => ModBrowser.Resolve(view.Source, view, Listing, installed);

    [Fact]
    public void Official_first_cannot_steal_a_manual_slot_or_supply_an_ambiguous_dependency()
    {
        File.WriteAllText(Marker, ModOrigins.Prepare(Data, Receipt));
        var installed = Assert.Single(ModCatalog.Read(Snapshot));
        Assert.Equal(Receipt, installed.Origin);
        Assert.Equal("Dependency blocked", installed.Status);
        var official = Item(View(Official, Latest), installed);
        var other = Item(View(new(20, 30, new("bob", "mods")), Latest), installed);
        var manual = Item(View(Manual, Latest, Old), installed);
        Assert.Equal(ModOffer.Update, manual.Offer);
        Assert.Equal(Manual, Assert.Single(ModBrowser.UpdatesFor([official, other, manual, manual])).Value.Publisher);
        Assert.Empty(ModBrowser.UpdatesFor([official, other]));
        foreach (var conflict in new[] { official, other })
        {
            Assert.False(conflict.CanAct);
            Assert.Null(conflict.MatchingInstallation);
            Assert.Contains("other", ModsText.PageSource(conflict, conflict.MatchingInstallation, ""));
            Assert.Equal(installed, manual.MatchingInstallation);
            Assert.False(new VersionRow(conflict, Latest).CanAct);
            Assert.Equal(ModTrust.Conflict, conflict.Trust);
            Assert.Throws<InvalidDataException>(() => ModBrowser.CheckOffer(View(conflict.Publisher!, Latest), conflict, false));
        }
        Assert.Throws<InvalidDataException>(() => ModBrowser.CheckOffer(View(Official, Latest), manual, false));
        Assert.Throws<InvalidDataException>(() => ModBrowser.CheckOffer(View(Manual, Latest with { AssetId = 100 }, Old), manual, false));
        Assert.Equal(ModTrust.Conflict, Item(View(Manual, Latest), installed with
            { Origin = Receipt with { Publisher = Official, Kind = "official" } }).Trust);
    }

    [Fact]
    public void Legacy_chooses_a_publisher_without_reinstalling_and_offline_never_falls_back()
    {
        var view = View(Manual, Latest, Old);
        var unknown = Item(view, Entry);
        Assert.Equal(ModTrust.Choose, unknown.Trust);
        Assert.Contains(Manual.Details, unknown.ChoiceQuestion);
        Assert.Empty(ModBrowser.UpdatesFor([unknown, Item(View(Official, Latest), Entry)]));
        ModBrowser.CheckOffer(view, unknown, true);
        Assert.Throws<InvalidDataException>(() => ModBrowser.CheckOffer(view, unknown, false));
        var chosen = Entry with { Origin = Receipt with { Selected = true } };
        ModBrowser.CheckOffer(view, Item(view, chosen), false);
        var offline = ModBrowser.Resolve(Manual.Source, view, Listing, chosen, false);
        Assert.False(offline.CanAct);
        Assert.Empty(ModBrowser.UpdatesFor([offline, Item(View(Official, Latest), chosen)]));
        Assert.Equal(ModTrust.Unavailable, Item(View(Manual) with { Publisher = null }, chosen).Trust);
        Assert.Equal(ModTrust.Unavailable, Item(View(Manual) with { ReleasesError = "offline" }, chosen).Trust);
        Assert.True(new InstalledRow(chosen, null).CanToggle);
    }

    [Fact]
    public void Branch_case_is_significant_and_stable_identity_follows_only_same_owner_renames()
    {
        var sources = ModBrowser.Configured(["ALICE/mods", "https://github.com/alice/mods.git", "alice/mods/tree/dev",
            "alice/mods/tree/Dev", "LocalExile/LocalExile-Mods", "LocalExile/LocalExile-Mods/tree/test"]);
        Assert.Equal(["main", "main", "dev", "Dev", "test"], sources.Select(s => s.Branch));
        Assert.False(sources[^1].IsOfficial);
        var installed = Entry with { Origin = Receipt };
        var renamed = Manual with { Source = new("alice", "new-name") };
        Assert.Equal(ModTrust.Ready, Item(View(renamed, Latest, Old), installed).Trust);
        Assert.Equal(ModTrust.PublisherChanged, Item(View(renamed with { OwnerId = 99 }, Latest), installed).Trust);
        Assert.Equal(ModTrust.PublisherChanged, Item(View(Manual with { RepositoryId = 100 }, Latest), installed).Trust);
        Assert.Equal(ModTrust.Conflict, Item(View(Manual with { Source = sources[2] }), installed).Trust);
    }

    [Fact]
    public void Replaced_or_missing_installed_release_blocks_even_a_newer_version()
    {
        var installed = Entry with { Origin = Receipt };
        foreach (var prior in new[] { Old with { ReleaseId = 8 }, Old with { AssetId = 9 }, Old with { Sha256 = new string('b', 64) } })
        {
            var view = View(Manual, Latest, prior);
            var item = Item(view, installed);
            Assert.Equal(ModTrust.ReleaseChanged, item.Trust);
            Assert.Empty(ModBrowser.UpdatesFor([item]));
            Assert.Throws<InvalidDataException>(() => ModBrowser.CheckOffer(view, item, false));
        }
        Assert.Equal(ModTrust.ReleaseChanged, Item(View(Manual, Latest), installed).Trust);
        Assert.Equal(ModTrust.Unavailable, Item(View(Manual, Latest with { AssetId = 0 }, Old), installed).Trust);
    }

    [Fact]
    public void Receipts_are_inert_until_activated_and_isolated_by_server_profile_version_and_slot()
    {
        string key = ModOrigins.Prepare(Data, Receipt);
        Assert.Null(ModOrigins.Read(Data, _root, Entry));
        File.WriteAllText(Marker, key);
        Assert.Equal(Receipt, ModOrigins.Read(Data, _root, Entry));
        Assert.Null(ModOrigins.Read(Path.Combine(_root, "portable"), _root, Entry));
        Assert.Null(ModOrigins.Read(Data, _root + "-other", Entry));
        Assert.Null(ModOrigins.Read(Data, _root, Entry with { Version = "2.0.0" }));
        Assert.Null(ModOrigins.Read(Data, _root, Entry with { Id = "other" }));
        string aside = Path.Combine(_root, "replaced");
        Directory.Move(Folder, aside);
        Directory.CreateDirectory(Folder);
        Assert.Null(ModOrigins.Read(Data, _root, Entry));
        Directory.Delete(Folder);
        Directory.Move(aside, Folder);
        Assert.Equal(Receipt, ModOrigins.Read(Data, _root, Entry));
        File.WriteAllText(Path.Combine(Data, "mod-origins", key + ".json"), "{");
        Assert.Null(ModOrigins.Read(Data, _root, Entry));
        File.WriteAllText(Marker, "../other");
        Assert.Null(ModOrigins.Read(Data, _root, Entry));
        Assert.Throws<InvalidDataException>(() => ModOrigins.Prepare(Data, Receipt with { Publisher = Manual with { OwnerId = 0 } }));
    }

    [Fact]
    public void Failed_persistence_stale_origin_and_unconfirmed_folder_overwrite_leave_files_untouched()
    {
        string key = ModOrigins.Prepare(Data, Receipt);
        File.WriteAllText(Marker, key);
        var staged = Directory.CreateDirectory(Path.Combine(_root, "work", Listing.Id)).FullName;
        var next = Receipt with { Version = "2.0.0", Release = ReleaseEvidence.From(Latest) };
        Assert.Throws<IOException>(() => ModOrigins.Prepare(Marker, next));
        Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, staged, next, null));
        Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, staged, next, Entry));
        var installed = Assert.Single(ModCatalog.Read(Snapshot));
        Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, staged,
            next with { Publisher = Official, Kind = "official" }, installed));
        ModOrigins.Stage(Data, _root, Binaries, staged, next, installed);
        Assert.Equal(key, File.ReadAllText(Marker));
        Assert.Equal(Receipt, ModOrigins.Read(Data, _root, Entry));
    }

    [Fact]
    public void Review_cannot_accept_a_second_asset_change_behind_an_unchanged_latest_release()
    {
        var installed = Entry with { Origin = Receipt };
        var replacement = Old with { AssetId = 8001 };
        var view = View(Manual, Latest, replacement);
        var review = Item(view, installed);
        Assert.Contains("8001", review.ChoiceQuestion);
        Assert.Contains(Old.AssetId.ToString(), review.ChoiceQuestion);
        ModBrowser.CheckOffer(view, review, true);
        Assert.Throws<InvalidDataException>(() => ModBrowser.CheckOffer(View(Manual, Latest, replacement with { AssetId = 8002 }), review, true));
        Assert.Throws<InvalidDataException>(() => ModBrowser.CheckOffer(View(Manual, Latest), review, true));
        Assert.Throws<InvalidDataException>(() => ModBrowser.CheckOffer(view, Item(View(Manual, Latest), installed), true));
    }

    [Fact]
    public void An_old_confirmation_cannot_overwrite_a_newer_install_or_a_changed_manifest()
    {
        var legacy = Assert.Single(ModCatalog.Read(Snapshot));
        var stage = Directory.CreateDirectory(Path.Combine(_root, "work", Listing.Id)).FullName;
        var selected = Receipt with { Selected = true };
        File.WriteAllText(Path.Combine(Folder, "mod.json"), """{"id":"zoom","version":"2.0.0"}""");
        Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, stage, selected, legacy, choose: true));
        string key = ModOrigins.Prepare(Data, Receipt with { Version = "2.0.0", Release = ReleaseEvidence.From(Latest) });
        File.WriteAllText(Marker, key);
        Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, stage, selected, legacy, choose: true));
        Assert.Equal(key, File.ReadAllText(Marker));
    }

    [Fact]
    public void Explicit_main_source_and_default_releases_are_separate_choices()
    {
        var sources = ModBrowser.Configured(["alice/mods", "alice/mods/tree/main", "ALICE/mods/tree/main/"]);
        Assert.Equal(3, sources.Length);
        Assert.True(sources[2].SourceOnly);
        Assert.Equal("alice/mods/tree/main", sources[2].Selection);
        var branch = Manual with { Source = sources[2] };
        Assert.Equal(ModTrust.Conflict, Item(View(branch), Entry with { Origin = Receipt }).Trust);
        var selected = Receipt with { Publisher = branch, Release = null };
        File.WriteAllText(Marker, ModOrigins.Prepare(Data, selected));
        Assert.Equal(selected, Assert.Single(ModCatalog.Read(Snapshot)).Origin);
    }

    [Fact]
    public void Folder_reimport_never_inherits_a_marker_or_occupied_slot()
    {
        File.WriteAllText(Marker, ModOrigins.Prepare(Data, Receipt));
        var stage = ModRepository.StageFolder(Folder);
        try
        {
            Assert.False(File.Exists(Path.Combine(stage.Folder, ModOrigins.Marker)));
            var folder = Receipt with { Kind = "folder", Publisher = null, Release = null };
            var error = Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, stage.Folder, folder, null));
            Assert.Contains("zoom", error.Message);
        }
        finally { ModRepository.Discard(stage); }
    }

    [Fact]
    public void Source_trust_survives_build_output_but_a_stale_update_cannot_replace_a_new_build()
    {
        Directory.Delete(Folder, true);
        string source = Directory.CreateDirectory(Path.Combine(_root, "Mods", "Source", Listing.Id)).FullName;
        File.WriteAllText(Path.Combine(source, "zoom.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(source, "mod.json"), """{"id":"zoom","version":"1.0.0"}""");
        var origin = Receipt with { Target = "Source", Release = null };
        File.WriteAllText(Path.Combine(source, ModOrigins.Marker), ModOrigins.Prepare(Data, origin));
        var unbuilt = Assert.Single(ModCatalog.Read(Snapshot));
        Assert.Equal(origin, unbuilt.Origin);
        Directory.CreateDirectory(Folder);
        File.Copy(Path.Combine(source, "mod.json"), Path.Combine(Folder, "mod.json"));
        File.WriteAllText(Path.Combine(Folder, "zoom.dll"), "fixture");
        var built = Assert.Single(ModCatalog.Read(Snapshot));
        Assert.Equal(origin, built.Origin);
        var stage = Directory.CreateDirectory(Path.Combine(_root, "work", Listing.Id)).FullName;
        Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, stage, origin, unbuilt));
        ModOrigins.Stage(Data, _root, Binaries, stage, origin, built);
    }

    [Fact]
    public void Only_digest_pinned_downloads_can_reuse_a_concurrent_verification()
    {
        var item = Item(View(Manual, Latest), null);
        Assert.True(ModBrowser.CanShareVerification(item));
        Assert.False(ModBrowser.CanShareVerification(item with { Release = Latest with { Sha256 = null, HashAssetId = 38 } }));
        Assert.False(ModBrowser.CanShareVerification(item with { Release = null }));
    }

    sealed class Reply(Func<string, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(response(request.RequestUri!.AbsoluteUri));
        }
    }

    [Fact]
    public async Task Branch_downloads_follow_the_canonical_name_without_reading_unrelated_releases()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new Reply(url =>
        {
            requests.Add(url);
            return new(HttpStatusCode.OK) { Content = new StringContent(url.Contains("api.github.com")
                ? """{"id":9007199254740993,"owner":{"id":8000000001,"login":"alice"},"full_name":"alice/new","private":false}"""
                : """{"version":1,"mods":[{"id":"zoom","path":"mods/zoom"}]}""") };
        }));
        var view = await ModRepository.ReadAsync(client, new("alice", "old", "dev/Case"));
        Assert.Equal(Manual.RepositoryId, view.Publisher!.RepositoryId);
        Assert.Equal(2, requests.Count);
        Assert.EndsWith("/alice/new/dev/Case/mods.json", requests[1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ModRepository.ReadAsync(client, ModSource.Official));
    }

    [Fact]
    public async Task Cancellation_failed_integrity_and_failed_extraction_never_change_an_install()
    {
        File.WriteAllText(Marker, ModOrigins.Prepare(Data, Receipt));
        byte[] invalid = [1, 2, 3];
        using var client = new HttpClient(new Reply(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(invalid) }));
        Task<StagedMod> Download(ModRelease release, CancellationToken stop = default) =>
            ModRepository.DownloadReleaseAsync(client, release, null, stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Download(Old, new(true)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Download(Old));
        await Assert.ThrowsAsync<InvalidDataException>(() => Download(Old with { Sha256 = Convert.ToHexStringLower(SHA256.HashData(invalid)) }));
        Assert.Empty(Directory.EnumerateDirectories(ModRepository.DownloadsFolder));
        Assert.Equal(Receipt, ModOrigins.Read(Data, _root, Entry));
    }

    [Fact]
    public void Source_project_never_confers_trust_on_an_unrelated_or_custom_folder_binary()
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "Mods", "Source", Listing.Id)).FullName;
        File.WriteAllText(Path.Combine(source, "zoom.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(source, "mod.json"), """{"id":"zoom","version":"1.0.0","depends":["other"]}""");
        var sourceOrigin = Receipt with { Target = "Source", Release = null };
        File.WriteAllText(Path.Combine(source, ModOrigins.Marker), ModOrigins.Prepare(Data, sourceOrigin));

        // 1. Default Mods/Binaries with an independently marked binary from another publisher must NOT inherit source trust.
        var competingOrigin = Receipt with { Publisher = Official, Kind = "official" };
        File.WriteAllText(Marker, ModOrigins.Prepare(Data, competingOrigin));
        var conflicted = Assert.Single(ModCatalog.Read(Snapshot));
        Assert.Null(conflicted.Origin);
        var stage = Directory.CreateDirectory(Path.Combine(_root, "work-conflict", Listing.Id)).FullName;
        Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, stage, sourceOrigin with { Selected = true }, conflicted, choose: true));

        // 2. Default Mods/Binaries with an unmarked binary whose mod.json differs from the source project must NOT inherit source trust.
        File.Delete(Marker);
        File.WriteAllText(Path.Combine(Folder, "mod.json"), """{"id":"zoom","version":"1.0.0","author":"Other"}""");
        Assert.Null(Assert.Single(ModCatalog.Read(Snapshot)).Origin);

        // 3. Custom Game_MODS_FOLDER binary stays isolated from Mods/Source/<id> whether marked or legacy.
        string customBinaries = Path.Combine(_root, "custom-mods");
        string customFolder = Directory.CreateDirectory(Path.Combine(customBinaries, Listing.Id)).FullName;
        File.WriteAllText(Path.Combine(customFolder, "mod.json"), """{"id":"zoom","version":"1.0.0","depends":["other"]}""");
        File.WriteAllText(Path.Combine(customFolder, "inert.cs"), "// custom");
        var customSnapshot = Snapshot with { ModEnvironment = new(true, customBinaries, true) };
        var legacyCustom = Assert.Single(ModCatalog.Read(customSnapshot));
        Assert.Empty(legacyCustom.Project);
        Assert.Null(legacyCustom.Origin);
        File.WriteAllText(Path.Combine(customFolder, ModOrigins.Marker), ModOrigins.Prepare(Data, competingOrigin));
        var markedCustom = Assert.Single(ModCatalog.Read(customSnapshot));
        Assert.Equal(competingOrigin, markedCustom.Origin);
        Assert.Equal("Binaries", ModOrigins.TargetOf(_root, markedCustom));
        Assert.NotNull(ModBrowser.CannotInstallSource(customSnapshot));
        Assert.Null(ModBrowser.CannotInstallSource(Snapshot));
        string srcStage = Directory.CreateDirectory(Path.Combine(_root, "work-custom-src", "freshsrc")).FullName;
        var srcOrigin = new ModOrigin(1, ModOrigins.ServerKey(_root), "freshsrc", "1.0.0", "Source", "manual", Manual, null);
        Assert.Throws<InvalidOperationException>(() => ModOrigins.Stage(Data, _root, customBinaries, srcStage, srcOrigin, null));
    }

    [Fact]
    public void Folder_or_fresh_install_cannot_bypass_a_source_project_under_another_directory_name()
    {
        Directory.Delete(Folder, true);
        string altSource = Directory.CreateDirectory(Path.Combine(_root, "Mods", "Source", "ZoomProject")).FullName;
        File.WriteAllText(Path.Combine(altSource, "ZoomProject.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(altSource, "mod.json"), """{"id":"zoom","version":"1.0.0"}""");
        Assert.True(ModOrigins.HasSourceSlot(_root, "zoom"));
        var staged = Directory.CreateDirectory(Path.Combine(_root, "work-alt", Listing.Id)).FullName;
        var folderOrigin = Receipt with { Kind = "folder", Publisher = null, Release = null };
        Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, staged, folderOrigin, null));
        var freshOrigin = Receipt with { Version = "2.0.0", Release = ReleaseEvidence.From(Latest) };
        Assert.Throws<InvalidDataException>(() => ModOrigins.Stage(Data, _root, Binaries, staged, freshOrigin, null));
    }

    static byte[] ZipOf(params (string Name, string Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        return stream.ToArray();
    }

    [Fact]
    public async Task Loose_script_packages_without_mod_json_install_and_retain_release_evidence()
    {
        byte[] releaseZip = ZipOf(("zoom/hello.cs", "// script"));
        string releaseSha = Convert.ToHexStringLower(SHA256.HashData(releaseZip));
        byte[] sourceZip = ZipOf(("mods-main/mods/zoom/hello.cs", "// script"));
        byte[] mismatchZip = ZipOf(("mods-main/mods/zoom/mod.json", """{"id":"zoom","version":"9.9.9"}"""), ("mods-main/mods/zoom/hello.cs", "// script"));
        var release = Old with { Sha256 = releaseSha, ZipBytes = releaseZip.Length };

        using var client = new HttpClient(new Reply(url => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(url.Contains("releases/download") ? releaseZip : url.Contains("mismatch") ? mismatchZip : sourceZip)
        }));

        var stagedRelease = await ModRepository.DownloadReleaseAsync(client, release, null, default);
        try
        {
            Assert.Equal("0", stagedRelease.Version);
            Assert.Equal(releaseSha, stagedRelease.Sha256);
            Directory.Delete(Folder, true);
            Directory.Move(stagedRelease.Folder, Folder);
            var origin = new ModOrigin(1, ModOrigins.ServerKey(_root), Listing.Id, stagedRelease.Version, "Binaries", "manual", Manual, ReleaseEvidence.From(release, stagedRelease.Sha256));
            File.WriteAllText(Marker, ModOrigins.Prepare(Data, origin));
            var installed = Assert.Single(ModCatalog.Read(Snapshot));
            Assert.Equal(origin, installed.Origin);
            var upToDate = Item(View(Manual, release), installed);
            Assert.Equal(ModTrust.Ready, upToDate.Trust);
            Assert.Equal(ModOffer.Installed, upToDate.Offer);
            Assert.False(upToDate.CanAct);
            Assert.False(new InstalledRow(installed, upToDate).HasUpdate);
            var installedRow = new VersionRow(upToDate, release);
            Assert.True(installedRow.IsInstalled);
            Assert.False(installedRow.CanAct);

            var update = Item(View(Manual, Latest, release), installed);
            Assert.Equal(ModTrust.Ready, update.Trust);
            Assert.Equal(ModOffer.Update, update.Offer);
            Assert.True(new InstalledRow(installed, update).HasUpdate);
            Assert.Equal("1.0.0 → 2.0.0", update.VersionText);

            var changed = Item(View(Manual, Latest, release with { AssetId = 9999 }), installed);
            Assert.Equal(ModTrust.ReleaseChanged, changed.Trust);
            Assert.Empty(ModBrowser.UpdatesFor([changed]));
        }
        finally { ModRepository.Discard(stagedRelease); }

        var stagedSource = await ModRepository.DownloadSourceAsync(client, Manual.Source, Listing, null, default);
        try { Assert.Equal("0", stagedSource.Version); }
        finally { ModRepository.Discard(stagedSource); }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ModRepository.DownloadSourceAsync(client, new("alice", "mods", "mismatch"), Listing, null, default));
    }

    [Fact]
    public void Valid_mod_ids_never_collide_with_staging_files_and_reserved_device_names_are_rejected()
    {
        foreach (string bad in new[] { "con", "PRN", "aux", "nul", "com1", "lpt9.mod", "mod-state.txt", "trailing." })
            Assert.False(ModOrigins.ValidSlot(bad));
        foreach (string ok in new[] { "install.json", "native" })
        {
            Assert.True(ModOrigins.ValidSlot(ok));
            string work = Path.Combine(_root, "stage-" + ok);
            string staged = Directory.CreateDirectory(Path.Combine(work, ok)).FullName;
            File.WriteAllText(Path.Combine(staged, "mod.json"), $$"""{"id":"{{ok}}","version":"1.0.0"}""");
            var origin = new ModOrigin(1, ModOrigins.ServerKey(_root), ok, "1.0.0", "Binaries", "folder", null, null);
            ModOrigins.Stage(Data, _root, Binaries, staged, origin, null);
            Assert.True(File.Exists(Path.Combine(work, ModOrigins.InstallPlan)));
            Assert.True(Directory.Exists(staged));
        }
    }

    [Fact]
    public void Removing_a_deduplicated_repository_drops_all_aliases_while_single_removal_keeps_existing()
    {
        var oldAlias = new ModSource("alice", "old");
        var newAlias = new ModSource("alice", "new");
        var branch = new ModSource("alice", "old", "dev") { SourceOnly = true };
        ModSource[] configured = [ModSource.Official, oldAlias, newAlias, branch];
        string Key(ModSource s) => s == oldAlias || s == newAlias ? "42:7:releases" : s.CacheKey;

        var removedAll = ModBrowser.RemovalKeys(oldAlias, configured, Key, aliases: true);
        Assert.Equal([newAlias.CacheKey, oldAlias.CacheKey], removedAll.Order(StringComparer.Ordinal));

        var removedSingle = ModBrowser.RemovalKeys(newAlias, configured, Key, aliases: false);
        Assert.Equal([newAlias.CacheKey], removedSingle);

        Assert.Empty(ModBrowser.RemovalKeys(ModSource.Official, configured, Key, aliases: true));
    }

    [Fact]
    public async Task Releases_channel_rename_reads_index_and_releases_from_canonical_name()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new Reply(url =>
        {
            requests.Add(url);
            string body = url.EndsWith("/repos/alice/old", StringComparison.Ordinal)
                ? """{"id":9007199254740993,"owner":{"id":8000000001,"login":"alice"},"full_name":"alice/new","private":false}"""
                : url.EndsWith("/mods.json", StringComparison.Ordinal)
                    ? """{"version":1,"mods":[{"id":"zoom","path":"mods/zoom"}]}"""
                    : """[{"id":5000000001,"tag_name":"zoom-v1.0.0","draft":false,"prerelease":false,"assets":[{"id":5000000002,"name":"zoom-1.0.0.zip","browser_download_url":"https://github.com/alice/new/releases/download/zoom-v1.0.0/zoom-1.0.0.zip","size":20,"digest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}]}]""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }));

        var view = await ModRepository.ReadAsync(client, new("alice", "old"));
        Assert.Equal("alice/new", view.Publisher!.Source.Key);
        Assert.Equal(3, requests.Count);
        Assert.EndsWith("/alice/new/main/mods.json", requests[1]);
        Assert.EndsWith("/repos/alice/new/releases?per_page=100", requests[2]);
        Assert.Single(view.Releases);
    }
}
