using System.Text.Json.Nodes;
#if WINDOWS
using System.Windows;
using System.Windows.Controls;
#else
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
#endif

namespace Waypoint;

/// <summary>Leagues and game modes turned off (<see cref="GameSystems.TurnOffPlan"/>): LocalExile's
/// data/disabled-leagues.json, read when its servers start.</summary>
public sealed partial class GameSystemsTab
{
    Expander? _turnedOff;
    readonly StackPanel _turnedOffBody = new() { Margin = new Thickness(0, 10, 0, 0) };
    readonly Dictionary<string, CheckBox> _offModeChecks = new(StringComparer.Ordinal), _offLeagueChecks = new(StringComparer.OrdinalIgnoreCase);
    TextBlock? _turnedOffSummary;
    Button? _turnedOffSave;
    bool _turnedOffExpanded;

    Border CreateTurnedOffBar()
    {
        _turnedOff = new Expander { Header = Type(L.Text("Turned-off leagues and modes"), 13, true), Content = _turnedOffBody };
#if WINDOWS
        _turnedOff.Expanded += (_, _) => _turnedOffExpanded = true; _turnedOff.Collapsed += (_, _) => _turnedOffExpanded = false;
#else
        _turnedOff.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty) _turnedOffExpanded = _turnedOff.IsExpanded; };
#endif
        var bar = Card(_turnedOff, 12); bar.Margin = new Thickness(0, 0, 0, 12);
        return bar;
    }

    string[] OffModesChosen() => [.. _offModeChecks.Where(p => p.Value.IsChecked == true).Select(p => p.Key)];
    string[] OffLeaguesChosen() => [.. _offLeagueChecks.Where(p => p.Value.IsChecked == true).Select(p => p.Key)];

    void RenderTurnedOff()
    {
        if (_turnedOff is null || _catalog is null) return;
        _turnedOffBody.Children.Clear(); _offModeChecks.Clear(); _offLeagueChecks.Clear();
        int count = _catalog.CurrentlyOff.Count;
        _turnedOff.Header = Type(count == 0 ? L.Text("Turned-off leagues and modes") : L.Text("Turned-off leagues and modes ({0})", count), 13, true);
        _turnedOff.IsExpanded = _turnedOffExpanded;
        bool can = _catalog.Environment.CanDisable;
        _turnedOffBody.Children.Add(SettingsEditor.Note(L.Text("A league or game mode turned off is not offered for new characters or migration. Its characters stay saved, with their stashes: they are listed, marked and can't be played until it is turned on again. Applies at the next server start.")));
        if (!can) { var note = Type(L.Text("Turning leagues and modes off needs a newer LocalExile."), 12, false, "Shell.Warning"); note.Margin = new Thickness(0, 6, 0, 0); _turnedOffBody.Children.Add(note); }
        if (_catalog.OffError.Length > 0) { var note = Type(_catalog.OffError, 12, false, "Shell.Warning"); note.Margin = new Thickness(0, 6, 0, 0); _turnedOffBody.Children.Add(note); }
        CheckBox Box(string text, bool on)
        {
            var box = new CheckBox { Content = text, IsChecked = on, IsEnabled = can, Margin = new Thickness(0, 4, 18, 4) };
            Named(box, text); SettingsEditor.CheckChanged(box, UpdateTurnedOff);
            return box;
        }
        var modesTitle = Type(L.Text("Game modes"), 12, true, "Shell.TextSecondary"); modesTitle.Margin = new Thickness(0, 10, 0, 2); _turnedOffBody.Children.Add(modesTitle);
        var modes = new WrapPanel();
        foreach (string mode in _catalog.ModeIds.Concat(_catalog.OffModes).Distinct())
        {
            var box = Box(GameSystems.ModeTitle(mode), _catalog.OffModes.Contains(mode));
            _offModeChecks[mode] = box; modes.Children.Add(box);
        }
        _turnedOffBody.Children.Add(modes);
        var leaguesTitle = Type(L.Text("Leagues"), 12, true, "Shell.TextSecondary"); leaguesTitle.Margin = new Thickness(0, 8, 0, 2); _turnedOffBody.Children.Add(leaguesTitle);
        var leagues = new WrapPanel();
        // Every flag of the create screen, and a league the file names that is not one (a hand edit).
        var names = _catalog.Cards.Where(c => c.IsFlag && !c.Primary.Ended && c.Primary.Name != "Void").Select(c => c.Primary.Name)
            .Concat(_catalog.OffLeagues.Select(n => _catalog.Leagues.FirstOrDefault(l => l.Name.Equals(n, StringComparison.OrdinalIgnoreCase))?.Name ?? n))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            var box = Box(_catalog.LeagueDisplayName(name), _catalog.OffLeagues.Contains(name, StringComparer.OrdinalIgnoreCase));
            _offLeagueChecks[name] = box; leagues.Children.Add(box);
        }
        _turnedOffBody.Children.Add(leagues);
        _turnedOffSummary = Type("", 12, false, "Shell.TextSecondary"); _turnedOffSummary.Margin = new Thickness(0, 8, 0, 8); _turnedOffBody.Children.Add(_turnedOffSummary);
        _turnedOffSave = Named(SettingsEditor.Button(L.Text("Save turned-off leagues"), () => _ = SaveTurnedOffAsync()), L.Text("Save turned-off leagues"));
        _turnedOffSave.HorizontalAlignment = HorizontalAlignment.Left;
        // A filled capsule, so the panel's one action stands out among its check boxes.
        Primary(_turnedOffSave); _turnedOffSave.Padding = new Thickness(18, 0, 18, 0);
#if WINDOWS
        MaterialDesignThemes.Wpf.ButtonAssist.SetCornerRadius(_turnedOffSave, new CornerRadius(15));
#else
        _turnedOffSave.CornerRadius = new CornerRadius(15); _turnedOffSave.Height = 30; _turnedOffSave.VerticalContentAlignment = VerticalAlignment.Center;
#endif
        _turnedOffBody.Children.Add(_turnedOffSave);
        UpdateTurnedOff();
    }

    bool TurnedOffDirty => _catalog is not null
        && (!OffModesChosen().ToHashSet().SetEquals(_catalog.OffModes) || !OffLeaguesChosen().ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(_catalog.OffLeagues));

    void UpdateTurnedOff()
    {
        if (_catalog is null || _turnedOffSummary is null || _turnedOffSave is null) return;
        string[] leagues = OffLeaguesChosen(), modes = OffModesChosen();
        string? error = _catalog.TurnOffError(leagues, modes);
        var off = _catalog.TurnedOff(leagues, modes);
        _turnedOffSummary.Text = error is not null ? L.Text("Cannot save: {0}", error)
            : off.Count == 0 ? L.Text("Every league is on.")
            : L.Text("Turned off: {0}", string.Join(", ", _catalog.Leagues.Where(l => off.Contains(l.Name) && l.Name != "Void").Select(l => l.DisplayName)));
        if (TurnedOffDirty) _turnedOffSummary.Text += "\n" + L.Text("Unsaved — applies after a server restart.");
        _turnedOffSave.IsEnabled = !Busy && _catalog.Environment.CanDisable && error is null && TurnedOffDirty;
    }

    async Task SaveTurnedOffAsync()
    {
        if (_catalog is null || Busy) return;
        try
        {
            if (Dirty) throw new InvalidOperationException(L.Text("Save or discard the current draft before turning leagues or modes off."));
            var plan = _catalog.TurnOffPlan(OffLeaguesChosen(), OffModesChosen());
            var off = _catalog.TurnedOff(OffLeaguesChosen(), OffModesChosen());
            string list = off.Count == 0 ? L.Text("none") : string.Join(", ", _catalog.Leagues.Where(l => off.Contains(l.Name) && l.Name != "Void").Select(l => l.DisplayName));
            if (!Dialog.Ask(Owner, DialogKind.Question, L.Text("Turn leagues and modes off"),
                L.Text("Turned off after the next server start: {0}. Their characters and stashes are kept, but can't be played until turned on again. Nothing is deleted.", list),
                L.Text("Save"), L.Text("Cancel"))) return;
            var request = new JsonObject { ["review"] = _catalog.Review.DeepClone(), ["previous"] = _catalog.OffHash, ["leagues"] = plan["leagues"]!.DeepClone(), ["modes"] = plan["modes"]!.DeepClone() };
            var result = await SaveAsync("SetDisabledLeagues", request);
            if (result?.Ok == true) RefreshAfterSave(L.Text("Turned-off leagues saved. They apply after the next server start."));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException) { SetStatus(e.Message); }
    }
}
