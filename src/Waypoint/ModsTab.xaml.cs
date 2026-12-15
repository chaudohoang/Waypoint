using System.Diagnostics;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Launcher.Core.NativeMods;
using Microsoft.Win32;

namespace Waypoint;

/// <summary>The Mods section, laid out like an addon manager. My Mods: the checkout's mods (ModCatalog), each row's check box
/// turning it on or off at once (mod-state.txt, which a running Gateway applies), with Update when a repository has a newer
/// version. Browse: a mod repository's index (the official LocalExile-Mods, and those the player adds), with Install and
/// Update. A row opens the mod's page (Overview, Settings, Versions); right-clicking it shows its actions, Uninstall among
/// them. The rarer tools are in the ⋮ menus.</summary>
public partial class ModsTab : UserControl
{
    Shared _shared = null!;
    ModBrowser _browser = null!;
    ModEntry[] _entries = [];
    IReadOnlyDictionary<string, BrowseItem> _offers = new Dictionary<string, BrowseItem>();
    IReadOnlyList<BrowseItem> _items = [];
    bool _busy, _filling;
    ModSort _sort = ModSort.Name, _browseSort = ModSort.Name;
    bool _descending, _browseDescending;
    // The mod whose page is open (a repository's listing, the installed mod, or both), and the page it was opened from.
    BrowseItem? _pageItem;
    ModEntry? _pageEntry;
    string _pageReadme = "";
    int _pageGeneration;
    ModSettingsForm? _form;
    SettingsEditor? _settingsEditor;
    ModJob? _pageJob;
    Task<bool>? _ensuringLece;
    readonly Dictionary<string, Func<object?>> _inputs = new(StringComparer.Ordinal);

    /// <summary>Gateway log: the window opens the Logs section on that source.</summary>
    internal event Action? ShowGatewayLog;

    public ModsTab() => InitializeComponent();

    RuntimeSnapshot? State => _shared.Workspace.Latest;
    ModSource? Source => SourcePicker.SelectedItem is ComboBoxItem { Tag: ModSource source } ? source : null;
    bool PageOpen => ModPage.Visibility == Visibility.Visible;
    Window? Owner => Window.GetWindow(this);

    internal void Attach(Shared shared)
    {
        _shared = shared;
        _browser = new ModBrowser(shared);
        OutputView.Attach(shared);
        // A release cannot build, and live status needs the client bridge it does not have.
        if (Repo.IsInstall) BuildAllItem.Visibility = CheckModsItem.Visibility = Visibility.Collapsed;
        shared.Workspace.Changed += () => Dispatcher.BeginInvoke(Render);
        _browser.JobsChanged += () => Dispatcher.BeginInvoke(Render);
        _browser.IconsChanged += () => Dispatcher.BeginInvoke(Render);
        NativeModsLaunch.StateChanged += () => Dispatcher.BeginInvoke(Render);
        shared.LiveRunning += running => Dispatcher.BeginInvoke(() =>
        {
            _busy = running;
            Render();
        });
        L.Current.PropertyChanged += (_, _) =>
        {
            FillSources();
            Render();
        };
        IsVisibleChanged += async (_, e) =>
        {
            if (!(bool)e.NewValue) return;
            await shared.Workspace.RefreshAsync();
            await ModBrowser.RefreshClientVersionAsync();
            await _browser.ReadAllAsync(again: false);
            FillSources();
            Render();
        };
        // The Gateway logs a mod it loads, reloads or fails to load: My Mods follows its log while it is shown.
        var watch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        watch.Tick += (_, _) => { if (IsVisible && GatewayMods.Changed(State)) Render(); };
        watch.Start();
        FillSources();
        Render();
        _ = RefreshClientAsync();
    }

    async Task RefreshClientAsync()
    {
        await ModBrowser.RefreshClientVersionAsync();
        Render();
    }

    // ---- Lists ----

    void Render()
    {
        var state = State;
        bool supported = state?.ModEnvironment is { Supported: true };
        string notice = "";
        try { _entries = state is null ? [] : ModCatalog.Read(state); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _entries = [];
            notice = L.Text("Could not inspect mods: ") + ex.Message;
        }
        if (state is not null && supported && !state.ModEnvironment!.Enabled) notice = L.Text("Mods off in launch profile (Game_MODS=0)");
        string conflicts = state is { EditConflicts.Length: > 0 } ? string.Join("\n", state.EditConflicts) : "";
        notice = string.Join("\n", new[] { ModsText.MayNotLoadNotice(), notice, conflicts, ModsText.NativeModsNotice(_entries, _browser.NativeModsEnabled, _browser.NativeModsWarning), ModsText.ChoicesNotice(state), _browser.RestartNotice(state) }.Where(s => s.Length > 0));
        if (Repo.LegacyReleaseMods) notice = L.Text("This release does not declare compatibility with downloadable mods. Use a current source checkout to install or update mods.");
        Notice.Text = notice;
        Notice.Visibility = notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _offers = _browser.Offers(_entries);
        int updates = _entries.Count(e => _offers.GetValueOrDefault(e.Id)?.Offer == ModOffer.Update);
        UpdateCount.Text = updates.ToString();
        UpdateCountBadge.Visibility = updates > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool canUse = CanUse;
        string? blocked = UnavailableReason();
        UpdateAllButton.IsEnabled = canUse && updates > 0;
        UpdateAllButton.ToolTip = canUse ? null : blocked;
        ToolTipService.SetShowOnDisabled(UpdateAllButton, true);
        InstallFolderItem.IsEnabled = canUse;
        BuildAllItem.IsEnabled = canUse && _entries.Any(e => e.Project.Length > 0);
        var gateway = state?.Services.FirstOrDefault(s => s.Name == "Gateway");
        CheckModsItem.IsEnabled = canUse && gateway?.Status == "Ready" && state!.GameRunning;
        OpenModsButton.IsEnabled = supported && Directory.Exists(state!.ModEnvironment!.Folder) && ModCatalog.Physical(state.ModEnvironment.Folder);
        AutoBackupItem.IsChecked = _shared.Settings.AutomaticBackups;
        Filter();
        ShowBrowse();
        if (PageOpen) RefreshPage();
    }

    /// <summary>Whether a mod operation can start: a checkout with a mod host, no live session, no conflicts. Several can
    /// start; they wait their turn on the checkout.</summary>
    bool CanUse => State is { ModEnvironment.Supported: true, EditConflicts.Length: 0 } && !_busy && !Repo.LegacyReleaseMods;

    /// <summary>Why mod changes are currently disabled, or null when <see cref="CanUse"/> is true.</summary>
    string? UnavailableReason() => Repo.LegacyReleaseMods
        ? L.Text("This release does not declare compatibility with downloadable mods. Use a current source checkout to install or update mods.")
        : _busy ? L.Text("A workspace operation is in progress.")
        : State is null ? L.Text("Choose and check a workspace to see its mods.")
        : State.ModEnvironment is not { Supported: true } ? L.Text("This revision does not have a supported mod host.")
        : State.EditConflicts.Length > 0 ? string.Join("\n", State.EditConflicts)
        : null;

    void Filter()
    {
        string text = Search.Text.Trim();
        var failures = GatewayMods.LoadErrors(State);
        bool nativeDisabled = !_browser.NativeModsEnabled;
        var rows = ModSorting.Sort(_entries.Select(e => new InstalledRow(e, _offers.GetValueOrDefault(e.Id)) { SourceProblem = _browser.SourceProblem(e.Id), Job = _browser.Job(e.Id), LoadError = failures.GetValueOrDefault(e.Id, ""), NativeModsDisabled = nativeDisabled })
            .Where(r => r.SearchText.Contains(text, StringComparison.OrdinalIgnoreCase)), _sort, _descending).ToList();
        ShowHeadings();
        int updates = _entries.Count(e => _offers.GetValueOrDefault(e.Id)?.Offer == ModOffer.Update);
        InstalledCount.Text = text.Length > 0 ? L.Text("{0} of {1} installed mods", rows.Count, _entries.Length)
            : L.Text("{0} installed · {1} updates", _entries.Length, updates);
        ModList.ItemsSource = rows;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = text.Length > 0 ? L.Text("No mods match your search.")
            : State is null ? L.Text("Choose and check a workspace to see its mods.")
            : State.ModEnvironment is not { Supported: true } ? L.Text("This revision does not have a supported mod host.")
            : L.Text("No mods installed yet. Browse lists the official mods to install.");
    }

    void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_shared is not null) Filter();
    }

    void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != Pages || _shared is null) return;
        ClosePage(this, e);
        if (PageOpen) return;
        bool browse = Pages.SelectedItem == BrowsePage;
        InstalledView.Visibility = browse ? Visibility.Collapsed : Visibility.Visible;
        BrowseView.Visibility = browse ? Visibility.Visible : Visibility.Collapsed;
        if (browse && Source is { } source && _browser.View(source) is null) _ = ReadBrowseAsync(again: false);
    }

    async void RefreshInstalled(object sender, RoutedEventArgs e)
    {
        await _shared.Workspace.RefreshAsync();
        await ModBrowser.RefreshClientVersionAsync();
        await _browser.ReadAllAsync(again: true);
        FillSources();
        Render();
    }

    /// <summary>A click on a row (not on its check box or button) opens the mod's page.</summary>
    void RowClicked(object sender, MouseButtonEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null and not ListBoxItem; node = VisualTreeHelper.GetParent(node))
            if (node is ButtonBase) return;
        switch ((sender as ListBoxItem)?.DataContext)
        {
            case InstalledRow row: OpenPage(row.Offer, row.Entry); break;
            case BrowseItem item: OpenPage(item, item.MatchingInstallation); break;
        }
    }

    void RowMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListBoxItem { ContextMenu: { } menu } row) return;
        var (item, entry) = row.DataContext switch
        {
            InstalledRow r => (r.Offer, r.Entry),
            BrowseItem b => (b, b.MatchingInstallation),
            _ => ((BrowseItem?)null, (ModEntry?)null),
        };
        FillMenu(menu, item, entry, withView: true);
    }

    /// <summary>A mod's actions, for its row's right-click menu and its page's ⋮.</summary>
    void FillMenu(ContextMenu menu, BrowseItem? item, ModEntry? entry, bool withView)
    {
        menu.Items.Clear();
        MenuItem Add(string text, string icon, Action run, bool enabled = true)
        {
            var menuItem = new MenuItem { Header = text, Icon = new MaterialDesignThemes.Wpf.PackIcon { Kind = Enum.Parse<MaterialDesignThemes.Wpf.PackIconKind>(icon) }, IsEnabled = enabled };
            menuItem.Click += (_, _) => run();
            menu.Items.Add(menuItem);
            return menuItem;
        }
        if (item is { CanAct: true }) Add(item.ActionText, "Download", () => _ = InstallItemAsync(item), CanUse);
        else if (item is { Installed: not null, Trust: ModTrust.Ready }) Add(L.Text("Reinstall"), "DownloadOutline", () => _ = InstallItemAsync(item), CanUse && _browser.Job(item.Listing.Id) is null);
        if (withView) Add(L.Text("View mod"), "EyeOutline", () => OpenPage(item, entry));
        if (entry is not null && Directory.Exists(entry.Folder) && ModCatalog.Physical(entry.Folder)) Add(L.Text("Open folder"), "FolderOpenOutline", () => OpenFolder(entry.Folder));
        if (item is not null)
        {
            Add(L.Text("Open on GitHub"), "Github", () => OpenLink(item.Canonical.ModPage(item.Listing)));
            Add(L.Text("Copy mod link"), "LinkVariant", () => Clipboard.SetText(item.Canonical.ModPage(item.Listing)));
        }
        if (entry is not null)
        {
            if (entry.SettingsFile.Length > 0) Add(L.Text("Reset settings"), "CogRefreshOutline", () => _ = ResetSettingsOfAsync(entry), CanUse);
            if (Repo.IsInstall == false && entry.Fingerprint.Length > 0 && CanUse && State?.Services.FirstOrDefault(s => s.Name == "Gateway") is { Status: "Ready" } && State.GameRunning)
                Add(L.Text("Reload mod"), "Reload", () => _ = _shared.Workspace.OperateAsync("ReloadMod", L.Text("Reload mod"), mod: new(entry.Id)));
            if (entry.Project.Length > 0 && !Repo.IsInstall) Add(L.Text("Build mod"), "Hammer", () => _ = BuildAsync(entry), CanUse && _browser.Job(entry.Id) is null);
            menu.Items.Add(new Separator());
            Add(L.Text("Uninstall"), "TrashCanOutline", () => _ = UninstallAsync(entry), CanUse && _browser.Job(entry.Id) is null);
        }
    }

    void OpenMenu(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    // ---- On, off, install, uninstall ----

    void ToggleFromList(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: InstalledRow row }) Toggle(row.Entry, !row.Entry.Enabled);
    }

    void TogglePage(object sender, RoutedEventArgs e)
    {
        if (_pageEntry is { } entry) Toggle(entry, !entry.Enabled);
    }

    /// <summary>Saves a choice under the workspace lock. The notice explains servers that need a restart.</summary>
    async void Toggle(ModEntry entry, bool enabled)
    {
        try
        {
            if (entry.Fingerprint.Length == 0) throw new InvalidOperationException(L.Text("Build or install this mod first; its binary manifest is missing."));
            if (enabled && entry.NativeClient is { } nc && _browser.NeedsLeceSetupOrUpdate(nc))
            {
                var req = new ModSdkRequirement(entry.Id, entry.DisplayTitle, nc.SdkVersionRange, nc.Required);
                if (!await EnsureLeceForModAsync(req)) { Render(); return; }
            }
            if (!await _browser.SetEnabledAsync(entry, enabled))
                Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, L.Text("A workspace operation is in progress."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, ex.Message);
        }
        Render();
    }

    /// <summary>A column's heading: sorts its list by it, and a second click reverses the order.</summary>
    void SortBy(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModSort column } button) return;
        if (button.Parent == BrowseHeadings)
        {
            _browseDescending = _browseSort == column && !_browseDescending;
            _browseSort = column;
            ShowBrowse();
        }
        else
        {
            _descending = _sort == column && !_descending;
            _sort = column;
            Filter();
        }
    }

    void ShowHeadings()
    {
        foreach (var button in InstalledHeadings.Children.OfType<Button>()) button.Content = ModSorting.Heading((ModSort)button.Tag, _sort, _descending);
        foreach (var button in BrowseHeadings.Children.OfType<Button>()) button.Content = ModSorting.Heading((ModSort)button.Tag, _browseSort, _browseDescending);
    }

    void OpenRowDetails(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        e.Handled = true;
        if (button.DataContext is InstalledRow row) OpenPage(row.Offer, row.Entry);
        else if (button.DataContext is BrowseItem item) OpenPage(item, item.MatchingInstallation);
    }

    async void RowAction(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: InstalledRow row }) await ActAsync(row);
    }

    /// <summary>A row's action: Update installs the newer version; Build compiles the source project, or installs the
    /// repository's copy of a mod with no project here.</summary>
    async Task ActAsync(InstalledRow row)
    {
        if (row.Action is Waypoint.RowAction.Update or Waypoint.RowAction.Reinstall && row.Offer is { } update) await InstallItemAsync(update);
        else if (row.Action == Waypoint.RowAction.Build && row.Entry.Project.Length > 0 && !Repo.IsInstall) await BuildAsync(row.Entry);
        else if (row.Action == Waypoint.RowAction.Build && row.Offer is { } listed) await InstallItemAsync(listed);
    }

    /// <summary>Builds a mod's source project (and its LECE client half when present); its row shows the build, and the log opens when it fails.</summary>
    async Task BuildAsync(ModEntry entry)
    {
        if (!CanUse) return;
        if (new InstalledRow(entry, _offers.GetValueOrDefault(entry.Id)).Incompatible
            && !Dialog.Ask(Owner, DialogKind.Warning, entry.DisplayTitle, ModBrowser.IncompatibleQuestion(), L.Text("Build"), L.Text("Cancel"))) return;
        if (entry.NativeClient is { } nc && _browser.NeedsLeceSetupOrUpdate(nc))
        {
            var req = new ModSdkRequirement(entry.Id, entry.DisplayTitle, nc.SdkVersionRange, nc.Required);
            if (!await EnsureLeceForModAsync(req)) return;
        }
        try
        {
            var result = await _browser.BuildAsync(entry, ConfirmNativeAudit, (req, report) => EnsureLeceForModAsync(req, report));
            if (result is { Ok: false, Cancelled: false })
            {
                ShowLog(true);
                if (!string.IsNullOrWhiteSpace(result.FailedStage) && !string.IsNullOrWhiteSpace(result.Message))
                    Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, result.Message);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, ex.Message);
        }
        Render();
    }

    /// <summary>Starts every update at once: they download side by side, then install one after another.</summary>
    async void UpdateAll(object sender, RoutedEventArgs e) =>
        await Task.WhenAll(_entries.Select(m => _offers.GetValueOrDefault(m.Id)).Where(i => i?.Offer == ModOffer.Update).Select(i => InstallItemAsync(i!)).ToList());

    async void InstallFromBrowse(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BrowseItem item }) await InstallItemAsync(item);
    }

    async void InstallVersion(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: VersionRow row }) await InstallItemAsync(row.Item with { Release = row.Release });
    }

    async void PageActionClicked(object sender, RoutedEventArgs e)
    {
        if (_pageItem is { CanAct: true } item) await InstallItemAsync(item);
    }

    /// <summary>Installs or updates one mod, after the warnings it needs (source to build later, a repository other than the
    /// official one). Its row shows the download and install; others can start meanwhile.</summary>
    async Task InstallItemAsync(BrowseItem item)
    {
        if (_browser.Job(item.Listing.Id) is not null) return;
        if (!CanUse)
        {
            Dialog.Tell(Owner, DialogKind.Info, item.Title, UnavailableReason() ?? L.Text("A workspace operation is in progress."));
            return;
        }
        if (item.NeedsChoice)
        {
            if (!Dialog.Ask(Owner, DialogKind.Warning, L.Text("Choose update source"), item.ChoiceQuestion,
                L.Text("Use this source"), L.Text("Cancel"), cancelByDefault: true)) return;
            try
            {
                if (await _browser.ChooseAsync(item) is { Ok: false }) ShowLog(true);
                Render();
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
                or InvalidOperationException or System.Text.Json.JsonException or TaskCanceledException)
            { Dialog.Tell(Owner, DialogKind.Warning, L.Text("Choose update source"), ex.Message); }
            return;
        }
        if (item.Trust != ModTrust.Ready) return;
        if (item.NeedsBuild)
        {
            if (ModBrowser.CannotInstallSource(State) is { } reason) { Dialog.Tell(Owner, DialogKind.Warning, item.Title, reason); return; }
            if (!Dialog.Ask(Owner, DialogKind.Info, L.Text("Install from source"), ModBrowser.SourceWarning(item), L.Text("Install"), L.Text("Cancel"))) return;
        }
        if (item.Publisher?.Official != true && !Dialog.Ask(Owner, DialogKind.Warning, L.Text("Install from {0}", item.Publisher?.Label ?? item.Source.Selection), ModsText.Untrusted(item), L.Text("Install"), L.Text("Cancel"))) return;
        if (item.Incompatible && !Dialog.Ask(Owner, DialogKind.Warning, item.Title, ModBrowser.IncompatibleQuestion(), L.Text("Install"), L.Text("Cancel"))) return;
        if (item.NativeClient is { } nc && _browser.NeedsLeceSetupOrUpdate(nc))
        {
            var req = new ModSdkRequirement(item.Listing.Id, item.Title, nc.SdkVersionRange, nc.Required);
            if (!await EnsureLeceForModAsync(req)) return;
        }
        try
        {
            if (await _browser.InstallAsync(item, ConfirmNativeAudit, (req, report) => EnsureLeceForModAsync(req, report)) is { Ok: false, Cancelled: false }) ShowLog(true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or System.Text.Json.JsonException or TaskCanceledException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("{0} not installed", item.Title), ex.Message);
        }
    }

    async Task UninstallAsync(ModEntry entry)
    {
        if (!CanUse) return;
        if (!Dialog.Ask(Owner, DialogKind.Warning, L.Text("Uninstall {0}", entry.DisplayTitle), ModsText.UninstallQuestion(entry, State), L.Text("Uninstall"), L.Text("Cancel"))) return;
        var result = await _browser.UninstallAsync(entry);
        if (result is { Ok: false }) ShowLog(true);
        if (result?.Ok == true && _pageEntry?.Id == entry.Id && _pageItem is null) ClosePage(this, new RoutedEventArgs());
    }

    async void InstallFolder(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFolderDialog { Title = L.Text("Choose a mod folder (with its mod.json)") };
        if (pick.ShowDialog(Owner) != true) return;
        try
        {
            if (await _browser.InstallFolderAsync(pick.FolderName, ConfirmNativeAudit, (req, report) => EnsureLeceForModAsync(req, report)) is { Ok: false, Cancelled: false }) ShowLog(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("Mod not installed"), ex.Message);
        }
    }

    async Task<bool> EnsureLeceForModAsync(ModSdkRequirement requirement, Action<string>? progress = null)
    {
        if (_ensuringLece is { IsCompleted: false } inFlight)
            await inFlight;
        var task = RunEnsureLeceAsync(requirement, progress);
        _ensuringLece = task;
        return await task;
    }

    async Task<bool> RunEnsureLeceAsync(ModSdkRequirement requirement, Action<string>? progress)
    {
        try
        {
            async Task<bool> RunAsync(Action<string> report)
            {
                var (ready, error) = await NativeModsLaunch.EnsureExtenderReadyAsync(
                    _shared,
                    requirement.ModName,
                    (title, message, primary, cancel) => Dialog.Ask(Owner, DialogKind.Info, title, message, primary, cancel),
                    report,
                    requirement);
                if (!ready && error is not null)
                    Dialog.Tell(Owner, DialogKind.Warning, L.Text("LECE (LocalExile Client Extender)"), error);
                Render();
                return ready;
            }

            if (progress is not null) return await RunAsync(progress);
            return await _browser.RunExtenderSetupAsync(requirement.ModId, RunAsync);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or System.Text.Json.JsonException or TaskCanceledException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("LECE (LocalExile Client Extender)"), ex.Message);
            Render();
            return false;
        }
    }

    bool ConfirmNativeAudit(LocalExile.Client.Waypoint.InstallAuditReport audit)
    {
        var (title, message, details) = ModsText.AuditPrompt(audit, _browser.NativeModsEnabled);
        return Dialog.Ask(Owner, DialogKind.Warning, title, message, L.Text("Install"), L.Text("Cancel"), details: details, cancelByDefault: audit.RawAccessRequested);
    }

    // ---- The ⋮ menu's tools ----

    async void CheckMods(object sender, RoutedEventArgs e) => await _shared.Workspace.OperateAsync("QueryMods", L.Text("Check live status"));

    async void BuildAll(object sender, RoutedEventArgs e)
    {
        if (!CanUse) return;
        try
        {
            var result = await _browser.BuildAllAsync(ConfirmNativeAudit, (req, report) => EnsureLeceForModAsync(req, report));
            if (result is { Ok: false, Cancelled: false })
            {
                ShowLog(true);
                if (!string.IsNullOrWhiteSpace(result.FailedStage) && !string.IsNullOrWhiteSpace(result.Message))
                    Dialog.Tell(Owner, DialogKind.Warning, L.Text("Build all mods"), result.Message);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("Build all mods"), ex.Message);
        }
        Render();
    }

    void GatewayLog(object sender, RoutedEventArgs e) => ShowGatewayLog?.Invoke();

    void ShowLogChanged(object sender, RoutedEventArgs e) => ShowLog(ShowLogItem.IsChecked);

    void ShowLog(bool shown)
    {
        ShowLogItem.IsChecked = shown;
        OutputView.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    }

    void BackupChanged(object sender, RoutedEventArgs e)
    {
        _shared.Settings.AutomaticBackups = AutoBackupItem.IsChecked;
        _shared.Settings.Save();
    }

    void OpenMods(object sender, RoutedEventArgs e)
    {
        if (State?.ModEnvironment is { Supported: true } environment && Directory.Exists(environment.Folder) && ModCatalog.Physical(environment.Folder))
            OpenFolder(environment.Folder);
    }

    static void OpenFolder(string path) => Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = false })?.Dispose();

    static void OpenLink(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();

    // ---- Browse ----

    void FillSources(ModSource? preferred = null)
    {
        string? key = (preferred ?? Source) is { } current ? _browser.ListingKey(current) : null;
        _filling = true;
        SourcePicker.Items.Clear();
        foreach (var source in _browser.Listings) SourcePicker.Items.Add(new ComboBoxItem { Content = ModsText.SourceName(source), Tag = source });
        SourcePicker.SelectedItem = SourcePicker.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is ModSource s && _browser.ListingKey(s) == key) ?? SourcePicker.Items[0];
        _filling = false;
        RemoveRepositoryItem.IsEnabled = Source is { IsOfficial: false };
    }

    async void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_browser is null || _filling || Source is not { } source) return;
        RemoveRepositoryItem.IsEnabled = !source.IsOfficial;
        if (_browser.View(source) is null && BrowseView.Visibility == Visibility.Visible) await ReadBrowseAsync(again: false);
        else ShowBrowse();
    }

    async Task ReadBrowseAsync(bool again)
    {
        if (Source is not { } source) return;
        RefreshButton.IsEnabled = false;
        BrowseStatus.Text = L.Text("Reading {0} …", source.Selection);
        BrowseStatus.Visibility = Visibility.Visible;
        try { await _browser.ReadAsync(source, again); }
        finally { RefreshButton.IsEnabled = true; }
        Render();
    }

    void ShowBrowse()
    {
        if (_browser is null || Source is not { } source) return;
        _items = _browser.Items(source, _entries);
        string text = BrowseSearch.Text.Trim();
        var shown = ModSorting.Sort(_items.Where(i => i.SearchText.Contains(text, StringComparison.OrdinalIgnoreCase)), _browseSort, _browseDescending).ToList();
        ShowHeadings();
        BrowseList.ItemsSource = shown;
        BrowseCount.Text = _browser.View(source) is null ? "" : L.Text("{0} mods", _items.Count);
        string? problem = ModsText.BrowseProblem(_browser, source) ?? UnavailableReason();
        BrowseStatus.Text = problem ?? "";
        BrowseStatus.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        BrowseEmpty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BrowseEmpty.Text = text.Length > 0 ? L.Text("No mods match your search.") : _browser.View(source) is null ? L.Text("Refresh reads the repository's mods.") : L.Text("This repository lists no mods.");
    }

    void BrowseSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_browser is not null) ShowBrowse();
    }

    async void RefreshBrowse(object sender, RoutedEventArgs e) => await ReadBrowseAsync(again: true);

    void OpenRepository(object sender, RoutedEventArgs e)
    {
        if (Source is { } source) OpenLink(source.Page);
    }

    void ShowAddRepository(object sender, RoutedEventArgs e)
    {
        AddRepositoryRow.Visibility = Visibility.Visible;
        RepositoryUrl.Focus();
    }

    void HideAddRepository(object sender, RoutedEventArgs e)
    {
        RepositoryUrl.Clear();
        AddRepositoryRow.Visibility = Visibility.Collapsed;
    }

    async void AddRepository(object sender, RoutedEventArgs e)
    {
        if (!_browser.Add(RepositoryUrl.Text, out var source))
        {
            Dialog.Tell(Owner, DialogKind.Info, L.Text("Add repository"), ModsText.AddRefused(source));
            return;
        }
        HideAddRepository(sender, e);
        FillSources(source);
        await ReadBrowseAsync(again: true);
        // Resolve an alias to the existing listing without leaving an invisible new repository.
        var existing = _browser.Listings.FirstOrDefault(s => _browser.ListingKey(s) == _browser.ListingKey(source!));
        if (existing is not null && existing != source) _browser.Remove(source!, aliases: false);
        FillSources(existing);
        Render();
    }

    void RepositoryUrlKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddRepository(sender, e);
        else if (e.Key == Key.Escape) HideAddRepository(sender, e);
    }

    void RemoveRepository(object sender, RoutedEventArgs e)
    {
        if (Source is not { IsOfficial: false } source) return;
        if (!Dialog.Ask(Owner, DialogKind.Question, L.Text("Remove repository"), L.Text("Remove {0} from Browse? Mods installed from it stay installed.", source.Selection), L.Text("Remove"), L.Text("Cancel"))) return;
        _browser.Remove(source);
        FillSources();
        Render();
    }

    // ---- A mod's page ----

    bool DiscardSettings() => _settingsEditor?.Dirty != true || Dialog.Ask(Owner, DialogKind.Question,
        L.Text("Unsaved changes"), L.Text("Discard the changes you have not saved?"), L.Text("Discard"), L.Text("Cancel"));

    void OpenPage(BrowseItem? item, ModEntry? entry)
    {
        if (item is null && entry is null) return;
        if (!DiscardSettings()) return;
        _settingsEditor = null;
        _pageItem = item;
        _pageEntry = entry;
        _form = null;
        _pageReadme = "";
        _pageGeneration++;
        InstalledView.Visibility = BrowseView.Visibility = Visibility.Collapsed;
        ModPage.Visibility = Visibility.Visible;
        SettingsEditor.Show(ChoiceScopeHint, false);
        PageTabs.SelectedItem = ModOverviewPage;
        PageScroll.ScrollToTop();
        RefreshPage(loadReadme: false);
        if (PageOpen) _ = LoadReadmeAsync(_pageItem, _pageEntry);
    }

    /// <summary>The page scrolls as one: nothing in it keeps the wheel for itself (the README's and the Versions list's own
    /// viewers would, even with nothing to scroll). An open drop-down is a window of its own and keeps its wheel.</summary>
    void PageWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Media.Visual source
            && PresentationSource.FromVisual(source) != PresentationSource.FromVisual(PageScroll)) return;
        PageScroll.ScrollToVerticalOffset(PageScroll.VerticalOffset - e.Delta / 2.5);
        e.Handled = true;
    }

    void PageTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_shared is not null) UpdateSettingsButtons();
    }

    void ClosePage(object sender, RoutedEventArgs e)
    {
        if (!PageOpen) return;
        if (!DiscardSettings()) return;
        _settingsEditor = null;
        ModPage.Visibility = Visibility.Collapsed;
        SettingsEditor.Show(ChoiceScopeHint, true);
        _pageGeneration++;
        _pageItem = null;
        _pageEntry = null;
        _form = null;
        ShowPageJob(null);
        bool browse = Pages.SelectedItem == BrowsePage;
        InstalledView.Visibility = browse ? Visibility.Collapsed : Visibility.Visible;
        BrowseView.Visibility = browse ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Redraws the open page from the latest lists: the installed mod and its offer may have changed under it.</summary>
    void RefreshPage(bool loadReadme = true)
    {
        string id = _pageItem?.Listing.Id ?? _pageEntry!.Id;
        var entry = _entries.FirstOrDefault(e => e.Id == id);
        bool browse = Pages.SelectedItem == BrowsePage && _pageItem is not null;
        var item = !browse ? _offers.GetValueOrDefault(id)
            : _browser.Items(_pageItem!.Source, _entries).FirstOrDefault(i => i.Listing.Id == id) ?? _pageItem with { Installed = entry, Trust = ModTrust.Unavailable };
        if (browse) entry = item?.MatchingInstallation;
        bool sourceChanged = item?.Publisher != _pageItem?.Publisher || item?.Source != _pageItem?.Source;
        if (sourceChanged)
        {
            _pageGeneration++;
            _pageReadme = "";
        }
        _pageItem = item;
        _pageEntry = entry;
        if (item is null && entry is null) { ClosePage(this, new RoutedEventArgs()); return; }
        string title = entry is null ? item!.Title : new InstalledRow(entry, item).Title;
        PageIcon.Kind = ModsText.Icon(id);
        var icon = ModsText.IconImage(entry is null ? item!.IconFile : new InstalledRow(entry, item).IconFile);
        PageImage.Background = icon is null ? null : new System.Windows.Media.ImageBrush(icon) { Stretch = System.Windows.Media.Stretch.Uniform };
        PageIcon.Visibility = icon is null ? Visibility.Visible : Visibility.Collapsed;
        BackText.Text = L.Text(Pages.SelectedItem == BrowsePage ? "Back to Browse" : "Back to My Mods");
        PageTitle.Text = title;
        string author = entry?.Author is { Length: > 0 } a ? a : item?.Author ?? "";
        PageByline.Text = ModsText.PageSource(item, entry, author, _browser.SourceProblem(id));
        PageDescription.Text = entry is null ? item!.Description : new InstalledRow(entry, item).Description;
        PageTags.ItemsSource = ModsText.Tags(item, entry);
        PageStats.Text = ModsText.Stats(item, entry);
        PageEnabled.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
        PageEnabled.IsChecked = entry?.Enabled == true;
        PageEnabled.IsEnabled = entry?.Fingerprint.Length > 0;

        ShowPageJob(_browser.Job(item?.Listing.Id ?? entry!.Id));
        PageAction.IsEnabled = item?.CanAct == true && _pageJob is null && CanUse;
        PageAction.ToolTip = PageAction.IsEnabled ? null : UnavailableReason();
        ToolTipService.SetShowOnDisabled(PageAction, true);
        var history = item is null ? [] : _browser.View(item.Source)?.History.GetValueOrDefault(item.Listing.Id) ?? [];
        VersionList.ItemsSource = history.Select(r => new VersionRow(item!, r)).ToList();
        ModVersionsPage.Visibility = history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsEditor.Show(ModSettingsPage, entry is not null);
        if (PageTabs.SelectedItem is TabItem { Visibility: not Visibility.Visible }) PageTabs.SelectedItem = ModOverviewPage;
        PagePackageStatus.Text = entry is null || item is { Trust: not ModTrust.Ready } ? "" : new InstalledRow(entry, item).PackageStatus;
        SettingsEditor.Show(PagePackageStatus, entry is not null && _pageJob is null);
        string? incompatible = entry is not null ? new InstalledRow(entry, item).IncompatibleTip : item?.IncompatibleTip;
        PageIncompatibleText.Text = incompatible ?? "";
        SettingsEditor.Show(PageIncompatible, incompatible is not null);
        ShowSettings(entry);
        if (_pageReadme.Length == 0) ShowOverview(PageDescription.Text);
        if (loadReadme && sourceChanged) _ = LoadReadmeAsync(_pageItem, _pageEntry);
    }

    /// <summary>The page's button follows the mod's job while one runs: "40%", "Installing…".</summary>
    void ShowPageJob(ModJob? job)
    {
        if (_pageJob != job)
        {
            if (_pageJob is not null) _pageJob.PropertyChanged -= PageJobChanged;
            _pageJob = job;
            if (job is not null) job.PropertyChanged += PageJobChanged;
        }
        PageAction.Content = job?.Text ?? _pageItem?.ActionText ?? "";
        // An Update is green, as in the lists.
        PageAction.Style = (Style)FindResource(_pageItem?.IsUpdate == true ? "Shell.UpdateButton" : "Shell.PrimaryButton");
        SettingsEditor.Show(PageAction, job is not null || _pageItem?.ShowOfferAction == true);
    }

    void PageJobChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender == _pageJob) PageAction.Content = _pageJob!.Text;
    }

    void OpenPageMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom };
        FillMenu(menu, _pageItem, _pageEntry, withView: false);
        menu.IsOpen = true;
    }

    async Task LoadReadmeAsync(BrowseItem? item, ModEntry? entry)
    {
        int generation = _pageGeneration;
        string text = await _browser.ReadmeAsync(item, entry);
        // The player may have opened another mod while it was read.
        if (generation != _pageGeneration || text.Length == 0) return;
        _pageReadme = text;
        ShowOverview(text);
    }

    /// <summary>The Overview: the README, drawn as Markdown (no HTML or images), or the description when there is none.</summary>
    void ShowOverview(string markdown)
    {
        if (markdown.Trim().Length == 0) markdown = L.Text("This mod has no description yet.");
        Overview.Document = MarkdownView.Render(markdown, ModsText.ReadmeBase(_pageItem), OpenLink, FontFamily);
    }

    // ---- Settings ----

    void ShowSettings(ModEntry? entry)
    {
        // Refreshes must not replace a form that still belongs to this installed mod.
        if (!Repo.LegacyReleaseMods && entry is not null && _form?.Id == entry.Id && SettingsPanel.Children.Count > 0)
        { UpdateSettingsButtons(); return; }
        _form = null; _settingsEditor = null; _inputs.Clear(); SettingsPanel.Children.Clear();
        SettingsEditor.Show(SettingsActions, false); SettingsEditor.Show(SettingsFooter, false); SettingsHint.Text = "";
        if (Repo.LegacyReleaseMods)
        {
            SettingsNotice(L.Text("Settings support unavailable"), L.Text("This release does not declare compatibility with downloadable mod settings. Use a compatible source checkout to edit them.")); return;
        }
        if (entry is null)
        { SettingsNotice(L.Text("Settings unavailable before installation"), L.Text("Install this mod to view its settings.")); return; }
        if (entry.SettingsFile.Length == 0)
        {
            SettingsNotice(L.Text("Settings not exposed to Waypoint"), L.Text("The installed mod does not provide a settings declaration for Waypoint. Separate configuration files may still exist.")); return;
        }
        if (State is not { } state)
        { SettingsNotice(L.Text("Settings could not be loaded"), L.Text("Choose and check a workspace to see its mods.")); return; }
        try { _form = ModSettingsForm.Load(entry.Id, entry.SettingsFile, state.Root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            _form = null;
            SettingsNotice(L.Text("Settings could not be loaded"), L.Text("Waypoint found a settings declaration but could not load it. Refresh to try again. Nothing was changed."));
            SettingsPanel.Children.Add(new Expander { Header = L.Text("Error details"), Content = Note(e.Message), Margin = new Thickness(0, 8, 0, 0) });
            return;
        }
        if (_form.Settings.Count == 0)
        { _form = null; SettingsNotice(L.Text("No editable settings"), L.Text("The settings declaration was loaded successfully and contains no editable settings.")); return; }
        _settingsEditor = new SettingsEditor(_form);
        SettingsPanel.Children.Add(_settingsEditor); _settingsEditor.Edited += UpdateSettingsButtons;
        SettingsEditor.Show(SettingsActions, true); UpdateSettingsButtons();
    }
    void SettingsNotice(string heading, string explanation)
    {
        var title = Note(heading); title.FontSize = 14; title.FontWeight = FontWeights.SemiBold;
        title.SetResourceReference(TextBlock.ForegroundProperty, "Shell.Text"); SettingsPanel.Children.Add(title);
        var note = Note(explanation); note.Margin = new Thickness(0, 6, 0, 0); SettingsPanel.Children.Add(note);
    }
    void UpdateSettingsButtons()
    {
        SettingsEditor.Show(SettingsFooter, _settingsEditor is not null && PageTabs.SelectedItem == ModSettingsPage);
        bool dirty = _settingsEditor?.Dirty == true;
        SaveSettingsButton.IsEnabled = CanUse && dirty; ResetSettingsButton.IsEnabled = CanUse && _form is not null;
        DiscardSettingsButton.IsEnabled = dirty;
        if (_settingsEditor is not null) _settingsEditor.IsEnabled = CanUse;
        SettingsHint.Text = !CanUse ? L.Text("Settings cannot be saved while this workspace is unavailable or busy.") : dirty ? L.Text("Unsaved settings") : L.Text("No unsaved changes.");
    }
    void DiscardModSettings(object sender, RoutedEventArgs e)
    {
        if (_settingsEditor?.Dirty != true || !DiscardSettings()) return;
        _form = null; ShowSettings(_pageEntry);
    }

    TextBlock Note(string text) => new() { Text = text, Style = (Style)FindResource("Shell.Secondary"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };

    async void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (_form is null || _pageEntry is not { } entry) return;
        try { if (_settingsEditor is not null) await SaveValuesAsync(entry.Id, _settingsEditor.Values()); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
        { Dialog.Tell(Owner, DialogKind.Warning, L.Text("Settings not saved"), ex.Message); }
    }

    async void ResetSettings(object sender, RoutedEventArgs e)
    {
        if (_form is null || _pageEntry is not { } entry) return;
        if (!Dialog.Ask(Owner, DialogKind.Question, L.Text("Reset to defaults"), L.Text("Put every setting Waypoint edits back to its default?"), L.Text("Reset"), L.Text("Cancel"))) return;
        if (_settingsEditor is not null) await SaveValuesAsync(entry.Id, _settingsEditor.Values(defaults: true));
    }

    /// <summary>Reset settings from a row's menu: the defaults of what Waypoint edits, read from the mod's declarations.</summary>
    async Task ResetSettingsOfAsync(ModEntry entry)
    {
        if (State is not { } state) return;
        if (!Dialog.Ask(Owner, DialogKind.Question, L.Text("Reset to defaults"), L.Text("Put every setting Waypoint edits back to its default?"), L.Text("Reset"), L.Text("Cancel"))) return;
        try
        {
            var form = ModSettingsForm.Load(entry.Id, entry.SettingsFile, state.Root);
            var editable = form.Settings.Where(s => s.Editable).ToDictionary(s => s.Name, s => (Func<object?>)(() => null), StringComparer.Ordinal);
            await SaveValuesAsync(entry.Id, ModsText.Defaults(form, editable), form.UserHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("Settings not saved"), ex.Message);
        }
    }

    async Task SaveValuesAsync(string id, JsonObject values, string? expectedHash = null)
    {
        var result = await _browser.SaveSettingsAsync(id, values, expectedHash ?? _form?.UserHash ?? "missing");
        if (result is { Ok: false }) ShowLog(true);
        if (result?.Ok == true && _pageEntry?.Id == id)
        {
            // Read the file back, so the form shows what the Gateway will.
            SettingsPanel.Children.Clear();
            ShowSettings(_pageEntry);
        }
    }
}
