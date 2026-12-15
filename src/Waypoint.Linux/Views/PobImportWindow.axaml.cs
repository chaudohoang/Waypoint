using System.Net.Http;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Material.Icons;
using Waypoint.Pob;

namespace Waypoint;

/// <summary>
/// One-click Path of Building (PoE 1, 3.29) build importer. The Linux copy of src/Waypoint/PobImportWindow.xaml.cs, in Avalonia.
/// </summary>
partial class PobImportWindow : FormWindow
{
    sealed record IssueRow(string Tag, string Message, MaterialIconKind Icon, IBrush Foreground, IBrush Background);
    sealed record CharacterChoice(PobCharacterInfo? Info, string Label)
    {
        public bool IsNew => Info is null;
        public override string ToString() => Label;
    }

    static readonly IBrush ErrorTextBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35));
    static readonly IBrush ErrorBgBrush = new SolidColorBrush(Color.FromArgb(0x20, 0xE5, 0x39, 0x35));
    static readonly IBrush WarningTextBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x8A, 0x00));
    static readonly IBrush WarningBgBrush = new SolidColorBrush(Color.FromArgb(0x20, 0xE0, 0x8A, 0x00));
    static readonly IBrush SuccessTextBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x9E, 0x4F));
    static readonly IBrush SuccessBgBrush = new SolidColorBrush(Color.FromArgb(0x20, 0x2E, 0x9E, 0x4F));

    readonly Shared _shared;
    CancellationTokenSource? _importCts;
    IReadOnlyList<PobAccountInfo> _accounts = [];
    string? _loadedFileStem;
    bool _updatingCharacter;
    bool _busy;

    internal PobImportWindow(Shared shared)
    {
        _shared = shared;
        InitializeComponent();
        ShowInTaskbar = true;
        _shared.Workspace.Changed += OnWorkspaceChanged;
        _shared.Monitor.Exited += OnMonitorExited;
        _shared.LiveRunning += OnLiveRunning;
        Opened += (_, _) =>
        {
            ResetForm();
            _ = _shared.Workspace.RefreshAsync();
        };
        Activated += (_, _) =>
        {
            if (!_busy && !AreServicesStopped(out _, out _))
                _ = _shared.Workspace.RefreshAsync();
        };
        Closed += (_, _) =>
        {
            _importCts?.Cancel();
            _importCts?.Dispose();
            _shared.Workspace.Changed -= OnWorkspaceChanged;
            _shared.Monitor.Exited -= OnMonitorExited;
            _shared.LiveRunning -= OnLiveRunning;
        };
    }

    string RepoRoot => Environment.CurrentDirectory;
    CharacterChoice? SelectedCharacter => CharacterCombo.SelectedItem as CharacterChoice;
    bool IsCreateMode => SelectedCharacter is null or { IsNew: true };

    /// <summary>Clears input, toast, warnings/errors, and resets Character to "New character..." with an empty Name box.</summary>
    internal void ResetForm()
    {
        _importCts?.Cancel();
        SourceBox.Text = "";
        _loadedFileStem = null;
        ToastBanner.IsVisible = false;
        SetIssues([], L.Text("Warnings and errors from the import will appear here."));
        ReloadCharacters(resetToNew: true);
        UpdateImportAvailability();
    }

    void OnWorkspaceChanged() => Dispatcher.UIThread.Post(() =>
    {
        ReloadCharacters(resetToNew: false);
        UpdateImportAvailability();
    });

    void OnMonitorExited(Service service, int _)
    {
        if (service.Kind != ServiceKind.Recorder)
            Dispatcher.UIThread.Post(async () => await _shared.Workspace.RefreshAfterRuntimeStopAsync());
    }

    void OnLiveRunning(bool running) => Dispatcher.UIThread.Post(async () =>
    {
        UpdateImportAvailability();
        if (!running) await _shared.Workspace.RefreshAfterRuntimeStopAsync();
    });

    void SourceChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_busy) UpdateImportAvailability();
    }

    void NameChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_busy && !_updatingCharacter) UpdateImportAvailability();
    }

    void DismissToastClicked(object? sender, RoutedEventArgs e) => ToastBanner.IsVisible = false;

    void ClearClicked(object? sender, RoutedEventArgs e) => ResetForm();

    async void LoadFileClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.Text("Open Path of Building build file"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Path of Building") { Patterns = ["*.xml", "*.txt"] },
                FilePickerFileTypes.All,
            ],
        });
        if (files.Count == 0) return;
        try
        {
            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            SourceBox.Text = await reader.ReadToEndAsync();
            _loadedFileStem = Path.GetFileNameWithoutExtension(files[0].Name);
            UpdateImportAvailability();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast(L.Text("Could not read file"), ex.Message, ToastKind.Error);
        }
    }

    void ReloadCharacters(bool resetToNew)
    {
        string? prevAcc = (AccountCombo.SelectedItem as PobAccountInfo)?.Name;
        string? prevChar = resetToNew ? null : SelectedCharacter?.Info?.Name;
        string? prevLeague = LeagueCombo.SelectedItem as string;
        try
        {
            _accounts = PobSaveApplier.ListAccountsAndCharacters(RepoRoot);
            AccountCombo.ItemsSource = _accounts;
            var pickedAcc = _accounts.FirstOrDefault(a => string.Equals(a.Name, prevAcc, StringComparison.OrdinalIgnoreCase))
                ?? _accounts.FirstOrDefault();
            AccountCombo.SelectedItem = pickedAcc;
            PopulateCharacters(pickedAcc, prevChar, resetToNew);

            var leagues = PobSaveApplier.ListLeagues(RepoRoot);
            LeagueCombo.ItemsSource = leagues;
            LeagueCombo.SelectedItem = leagues.FirstOrDefault(l => string.Equals(l, prevLeague, StringComparison.OrdinalIgnoreCase))
                ?? leagues.FirstOrDefault();
        }
        catch (Exception ex)
        {
            _accounts = [];
            AccountCombo.ItemsSource = null;
            CharacterCombo.ItemsSource = null;
            ShowStatus(L.Text("Could not read save database: {0}", ex.Message), MaterialIconKind.AlertCircleOutline, ErrorTextBrush);
        }
    }

    void AccountChanged(object? sender, SelectionChangedEventArgs e)
    {
        PopulateCharacters(AccountCombo.SelectedItem as PobAccountInfo, null, resetToNew: true);
        UpdateImportAvailability();
    }

    void CharacterChanged(object? sender, SelectionChangedEventArgs e)
    {
        SyncNameFromCharacterSelection();
        UpdateImportAvailability();
    }

    void PopulateCharacters(PobAccountInfo? account, string? preferredName, bool resetToNew)
    {
        var choices = new List<CharacterChoice> { new(null, L.Text("New character...")) };
        foreach (var c in account?.Characters ?? [])
        {
            string role = string.IsNullOrWhiteSpace(c.Ascendancy) ? c.Class : $"{c.Class} ({c.Ascendancy})";
            string dead = c.IsHardcoreDead ? " [Dead HC]" : "";
            choices.Add(new CharacterChoice(c, $"{c.Name} — Lv {c.Level} {role} [{c.League}]{dead}"));
        }

        _updatingCharacter = true;
        try
        {
            CharacterCombo.ItemsSource = choices;
            CharacterCombo.SelectedItem = !resetToNew && preferredName is not null
                ? choices.FirstOrDefault(c => c.Info is not null && string.Equals(c.Info.Name, preferredName, StringComparison.OrdinalIgnoreCase)) ?? choices[0]
                : choices[0];
        }
        finally
        {
            _updatingCharacter = false;
        }
        SyncNameFromCharacterSelection(preserveTypedName: !resetToNew);
    }

    void SyncNameFromCharacterSelection(bool preserveTypedName = false)
    {
        var choice = SelectedCharacter;
        _updatingCharacter = true;
        try
        {
            if (choice is { Info: { } existing })
            {
                NameBox.Text = existing.Name;
                NameBox.IsReadOnly = true;
                LeaguePanel.IsVisible = false;
            }
            else
            {
                if (!preserveTypedName) NameBox.Text = "";
                NameBox.IsReadOnly = false;
                LeaguePanel.IsVisible = true;
            }
        }
        finally
        {
            _updatingCharacter = false;
        }
    }

    bool AreServicesStopped(out string reason, out bool checking)
    {
        checking = false;
        var state = _shared.Workspace.Latest;
        if (_shared.IsLiveRunning)
        {
            reason = L.Text("Wait until {0} finishes before modifying character saves.", _shared.BusyWith);
            return false;
        }
        if (state is null)
        {
            checking = true;
            reason = L.Text("Checking server status…");
            return false;
        }
        if (state.AccountWriteBlockedReason is { Length: > 0 } blocked)
        {
            reason = L.Text("Read-only: {0}", L.Describe(blocked.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0]));
            return false;
        }
        if (state.HasServers || state.GameRunning || state.EditConflicts.Length > 0)
        {
            reason = L.Text("Stop the game and all LocalExile servers before importing a build into a character.");
            return false;
        }
        reason = "";
        return true;
    }

    void UpdateImportAvailability()
    {
        if (!AreServicesStopped(out string stopReason, out bool checking))
        {
            ImportButton.IsEnabled = false;
            ShowStatus(stopReason,
                checking ? MaterialIconKind.ProgressClock : MaterialIconKind.AlertOutline,
                checking ? ResourceBrush("Shell.TextSecondary") : WarningTextBrush);
            return;
        }
        if (AccountCombo.SelectedItem is not PobAccountInfo)
        {
            ImportButton.IsEnabled = false;
            ShowStatus(L.Text("Register an account in LocalExile first."), MaterialIconKind.InformationOutline, ResourceBrush("Shell.TextSecondary"));
            return;
        }

        if (IsCreateMode)
        {
            string typedName = (NameBox.Text ?? "").Trim();
            if (typedName.Length > 0)
            {
                if (!PobSaveApplier.IsValidCharacterName(typedName, out string? nameError))
                {
                    ImportButton.IsEnabled = false;
                    ShowStatus(nameError ?? L.Text("Enter a valid character name (3-23 letters, digits, _ or -)."), MaterialIconKind.AlertOutline, WarningTextBrush);
                    return;
                }
                if (_accounts.SelectMany(a => a.Characters).Any(c => string.Equals(c.Name, typedName, StringComparison.OrdinalIgnoreCase)))
                {
                    ImportButton.IsEnabled = false;
                    ShowStatus(L.Text("A character named '{0}' already exists. Pick a different name or select it in the Character dropdown.", typedName), MaterialIconKind.AlertOutline, WarningTextBrush);
                    return;
                }
            }
        }
        else if (SelectedCharacter?.Info is { IsHardcoreDead: true })
        {
            ImportButton.IsEnabled = false;
            ShowStatus(L.Text("Cannot import into a dead Hardcore character."), MaterialIconKind.AlertCircleOutline, ErrorTextBrush);
            return;
        }

        HideStatus();
        ImportButton.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(SourceBox.Text);
    }

    async void ImportClicked(object? sender, RoutedEventArgs e)
    {
        string input = (SourceBox.Text ?? "").Trim();
        if (input.Length == 0) return;
        if (AccountCombo.SelectedItem is not PobAccountInfo account) return;
        if (!AreServicesStopped(out string stopReason, out _))
        {
            ShowToast(L.Text("Import failed"), stopReason, ToastKind.Error);
            return;
        }

        bool create = IsCreateMode;
        string typedName = (NameBox.Text ?? "").Trim();
        string targetLeague = LeagueCombo.SelectedItem as string ?? "Standard";
        PobCharacterInfo? existingTarget = create ? null : SelectedCharacter?.Info;
        if (!create && (existingTarget is null || existingTarget.IsHardcoreDead)) return;

        _importCts?.Cancel();
        _importCts?.Dispose();
        var cts = _importCts = new CancellationTokenSource();
        bool strict = StrictBox.IsChecked == true;
        string root = RepoRoot;

        SetBusy(true);
        try
        {
            string buildInput = input;
            if (PobUrlFetcher.IsUrl(input))
            {
                ShowToast(L.Text("Fetching build from URL…"), input, ToastKind.Working);
                buildInput = await PobUrlFetcher.FetchAsync(input, cts.Token);
                if (cts.IsCancellationRequested || !IsVisible) return;
            }

            ShowToast(L.Text("Converting build offline…"), "", ToastKind.Working);
            var preview = await Task.Run(() => PobBuildImporter.Preview(buildInput, root, strict, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || !IsVisible) return;

            var issues = BuildIssueRows(preview.Errors, preview.Warnings);
            SetIssues(issues, L.Text("No warnings or errors."));

            if (!preview.Success || preview.PreparedBuild is not { } prepared)
            {
                string firstError = preview.Errors.Count > 0 ? preview.Errors[0] : L.Text("Build could not be converted.");
                ShowToast(L.Text("Import failed"), firstError, ToastKind.Error);
                return;
            }

            string targetCharName = create
                ? (typedName.Length > 0 ? typedName : DeriveCharacterName(preview, _loadedFileStem))
                : existingTarget!.Name;

            ShowToast(L.Text("Backing up saves…"), "", ToastKind.Working);
            var backup = await _shared.Workspace.OperateAsync("Backup", L.Text("Back up now"), quiet: true);
            if (backup is not { Ok: true })
            {
                string fallbackDir = Path.Combine(root, "data", "backups", $"pob-import-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
                await Task.Run(() => PobSaveApplier.CreateSqliteBackup(root, fallbackDir), cts.Token);
            }

            ShowToast(L.Text("Writing character save…"), targetCharName, ToastKind.Working);
            await _shared.Workspace.RefreshAsync();
            PobApplyResult? applyResult = null;
            string? applyError = null;
            bool ran = await _shared.RunExclusiveAsync(L.Text("Import PoB build"), async () =>
            {
                var latest = _shared.Workspace.Latest;
                if (latest is { HasServers: true } or { GameRunning: true } or { EditConflicts.Length: > 0 } or { AccountWriteBlockedReason.Length: > 0 })
                {
                    applyError = L.Text("The game or a LocalExile server started before the import could run. Stop them and try again.");
                    return;
                }
                applyResult = await Task.Run(() => create
                    ? PobSaveApplier.CreateAndApply(root, account.Name, targetCharName, targetLeague, prepared)
                    : PobSaveApplier.Apply(root, account.Name, targetCharName, prepared));
            });

            if (!IsVisible) return;
            if (!ran)
            {
                ShowToast(L.Text("Import failed"), L.Text("Another Waypoint operation is already running."), ToastKind.Error);
                return;
            }
            if (applyError is not null)
            {
                ShowToast(L.Text("Import failed"), applyError, ToastKind.Error);
                return;
            }
            if (applyResult is not { Ok: true })
            {
                string msg = applyResult?.Message ?? L.Text("The build could not be written to the save database.");
                ShowToast(L.Text("Import failed"), msg, ToastKind.Error);
                return;
            }

            _shared.Logs.Write($"PoB import applied to {account.Name}/{targetCharName}: {prepared.Summary}", Severity.Info);
            ReloadCharacters(resetToNew: create);
            await _shared.Workspace.ReadAccountsAsync();

            string role = string.IsNullOrWhiteSpace(preview.Ascendancy) ? preview.Class : $"{preview.Class} ({preview.Ascendancy})";
            string title = create
                ? L.Text("Imported as new character '{0}'", targetCharName)
                : L.Text("Imported into '{0}'", targetCharName);
            string detail = preview.Warnings.Count > 0
                ? L.Text("Level {0} {1} · {2} items · {3} gems · {4} passives · {5} warning(s). Backup saved.",
                    preview.Level, role, preview.EquippedItemCount, preview.SocketedGemCount, preview.PassiveCount, preview.Warnings.Count)
                : L.Text("Level {0} {1} · {2} items · {3} gems · {4} passives. Backup saved.",
                    preview.Level, role, preview.EquippedItemCount, preview.SocketedGemCount, preview.PassiveCount);
            if (applyResult.ImbuesLeftOut > 0)
            {
                string lost = L.Text("{0} imbued support(s) were left out: this save can't hold them until LocalExile has started once. Start it, stop it, then import again.", applyResult.ImbuesLeftOut);
                _shared.Logs.Write($"PoB import left out {applyResult.ImbuesLeftOut} imbued support(s): items.support_gem_index is missing.", Severity.Warning);
                SetIssues(BuildIssueRows([], [.. preview.Warnings, lost]), L.Text("No warnings or errors."));
                detail += " " + lost;
            }
            ShowToast(title, detail, ToastKind.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            if (!IsVisible) return;
            SetIssues(BuildIssueRows([ex.Message], []), L.Text("No warnings or errors."));
            ShowToast(L.Text("Import failed"), ex.Message, ToastKind.Error);
        }
        catch (Exception ex)
        {
            if (!IsVisible) return;
            _shared.Logs.Write($"PoB import failed: {ex.Message}", Severity.Error);
            SetIssues(BuildIssueRows([ex.Message], []), L.Text("No warnings or errors."));
            ShowToast(L.Text("Import failed"), ex.Message, ToastKind.Error);
        }
        finally
        {
            if (IsVisible)
            {
                SetBusy(false);
                UpdateImportAvailability();
            }
        }
    }

    string DeriveCharacterName(PobPreviewResult preview, string? fileStem)
    {
        static string Sanitize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            string clean = new([.. value.Trim().Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_')]);
            clean = clean.Trim('_', '-');
            while (clean.Contains("__", StringComparison.Ordinal))
                clean = clean.Replace("__", "_", StringComparison.Ordinal);
            return clean.Length > 20 ? clean[..20] : clean;
        }

        string baseName = Sanitize(fileStem);
        if (baseName.Length < 3)
        {
            string role = string.IsNullOrWhiteSpace(preview.Ascendancy) ? preview.Class : preview.Ascendancy;
            baseName = Sanitize(role);
        }
        if (baseName.Length < 3) baseName = "PoB_Build";

        var existing = _accounts.SelectMany(a => a.Characters).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!existing.Contains(baseName)) return baseName;

        string trimmed = baseName.Length > 19 ? baseName[..19] : baseName;
        for (int n = 2; n < 10000; n++)
        {
            string candidate = $"{trimmed}_{n}";
            if (!existing.Contains(candidate)) return candidate;
        }
        return $"PoB_{Guid.NewGuid().ToString("N")[..8]}";
    }

    List<IssueRow> BuildIssueRows(IReadOnlyList<string> errors, IReadOnlyList<string> warnings)
    {
        var rows = new List<IssueRow>(errors.Count + warnings.Count);
        foreach (string err in errors)
            rows.Add(new IssueRow(L.Text("ERROR"), err, MaterialIconKind.AlertCircleOutline, ErrorTextBrush, ErrorBgBrush));
        foreach (string warn in warnings)
            rows.Add(new IssueRow(L.Text("WARN"), warn, MaterialIconKind.AlertOutline, WarningTextBrush, WarningBgBrush));
        return rows;
    }

    void SetIssues(List<IssueRow> rows, string emptyText)
    {
        IssuesList.ItemsSource = rows;
        IssuesEmpty.Text = emptyText;
        IssuesEmpty.IsVisible = rows.Count == 0;
        IssuesHeading.Text = rows.Count == 0
            ? L.Text("WARNINGS & ERRORS")
            : L.Text("WARNINGS & ERRORS ({0})", rows.Count);
    }

    enum ToastKind { Working, Success, Error }

    void ShowToast(string title, string detail, ToastKind kind)
    {
        ToastBanner.IsVisible = true;
        ToastTitle.Text = title;
        ToastDetail.Text = detail;
        ToastDetail.IsVisible = !string.IsNullOrWhiteSpace(detail);
        switch (kind)
        {
            case ToastKind.Success:
                ToastIcon.Kind = MaterialIconKind.CheckCircleOutline;
                ToastIcon.Foreground = ToastTitle.Foreground = ToastBanner.BorderBrush = SuccessTextBrush;
                ToastBanner.Background = SuccessBgBrush;
                break;
            case ToastKind.Error:
                ToastIcon.Kind = MaterialIconKind.AlertCircleOutline;
                ToastIcon.Foreground = ToastTitle.Foreground = ToastBanner.BorderBrush = ErrorTextBrush;
                ToastBanner.Background = ErrorBgBrush;
                break;
            default:
                ToastIcon.Kind = MaterialIconKind.ProgressClock;
                ToastIcon.Foreground = ToastTitle.Foreground = ToastBanner.BorderBrush = ResourceBrush("Shell.Accent");
                ToastBanner.Background = ResourceBrush("Shell.Panel");
                break;
        }
    }

    void ShowStatus(string text, MaterialIconKind icon, IBrush brush)
    {
        StatusRow.IsVisible = true;
        StatusText.Text = text;
        StatusIcon.Kind = icon;
        StatusIcon.Foreground = brush;
    }

    void HideStatus() => StatusRow.IsVisible = false;

    void SetBusy(bool busy)
    {
        _busy = busy;
        LoadFileButton.IsEnabled = !busy;
        ClearButton.IsEnabled = !busy;
        StrictBox.IsEnabled = !busy;
        AccountCombo.IsEnabled = !busy;
        CharacterCombo.IsEnabled = !busy;
        NameBox.IsEnabled = !busy;
        LeagueCombo.IsEnabled = !busy;
        ImportButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(SourceBox.Text);
    }

    IBrush ResourceBrush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush b ? b : Brushes.Gray;
}
