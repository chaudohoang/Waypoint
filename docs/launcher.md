# Waypoint

A Windows window over a [LocalExile](https://github.com/LocalExile/LocalExile) server checkout: buttons for its
`scripts/dev/live.ps1`, the services' state, guided setup, mods, save backups, live performance charts, every log, the
accounts, and a console for the Gateway's chat commands. It changes nothing in how the game runs: every start, restart
and stop is a `live.ps1` switch, so the rules of the server's
[GettingStarted](https://github.com/LocalExile/LocalExile/blob/main/Agents/GettingStarted.md) (one client, only through
`live.ps1`, from the checkout's root) still apply.

Waypoint references no server project. It drives the checkout through what the server offers outside tools:
`live.ps1` and its `-Stop`, the Gateway's `commands` and `values <kind>` modes, the dev host's JSON-lines protocol
(`accounts`, `register`, `create_character`), the client control bridge and the server's logs. A checkout without them
(older than the server's launcher hooks) shows as too old in the Setup list.

Beside those it has an adapter of its own, the PowerShell and Python scripts in `scripts/`: `RuntimeBridge.ps1` inspects
the checkout and runs the operations that need more care than a button can give them, the setup steps, the mod operations,
the save backups and the offline account tools. [runtime-contract.md](runtime-contract.md) describes its guarantees. The
scripts are embedded in the exe (`Launcher.Core`) and unpacked once per version to `adapter\<hash>` in Waypoint's data
folder ([Folders and tools](#folders-and-tools)), so a self-update, which replaces one file, carries them.
`Workspace.cs` is the app's side of it. The adapter still has its own start, stop and branch-switch actions, covered by its
tests; the app does not use them.

On a source checkout, the setup guide checks preparation again on every run. If the copied `PathOfExile.exe` (a client
from Steam: `PathOfExileSteam.exe`, the same file) matches the
known fingerprint for that checkout's declared client build, preparation can replace a stale `Game.exe` and rebuild its
patched copy using the existing login keys. It finishes patching a temporary executable before replacing either existing
file and keeps the previous executables under `data/client-preparation-backups/`. A linked client is never repaired here;
unrecognized originals and other client builds do not authorize replacement. HNC extraction failures identify the actual
`Client/Game.exe`, include both executable fingerprints, and point to `logs/extract-client-constants.log`.

**A checkout's client is prepared in either layout**, by the steps of LocalExile's own guide (`Prepare-Client` in
`scripts/RuntimeBridge.ps1`). The adapter tells the layout as LocalExile does (`Get-ClientLayout`: `Client\Content.ggpk`
first, else the loose files of a Steam install, known by `Client\Bundles2\_.index.bin`). `Game.exe` is a copy of
`PathOfExile.exe` or of Steam's `PathOfExileSteam.exe`; LocalExile's Auth tool makes the keys, which are kept when they are
there, and the patched copy, and makes a Steam install's copy read the loose files by itself; LocalExile's Patch tool
points the login list at the local server, in the archive for a standalone client and in the client folder
(`Client\gateway_list.txt`) for one from Steam, as `live.ps1` gives it. Whether a checkout's LocalExile runs a Steam
install is its own to say: its `live.ps1` accepts the index in place of `Content.ggpk` or does not
(`Test-SteamLayoutAccepted`), and for one that does not, the Setup section's **Client archive** line and the preparation
say that this LocalExile runs only a standalone client.

The Tools section opens the map viewer (on Windows and Linux) when the selected source checkout has the terrain generator and extracted
game data. Waypoint carries its own read-only map helper, builds it against that checkout's existing generator libraries,
and closes it with the viewer. No LocalExile map-service hook or source changes are needed. The helper and all build outputs
stay in Waypoint's data folder; closing the viewer discards its private build.
The area list loads first; generation starts only when requested. Search
matches every space-separated term against the area name or ID; Enter selects the first match. The list can sort by name or
natural ID order. The native view displays the generated tiles and walkability at 45 degrees, plus distinct markers for
area transitions, internal teleports, bosses, NPCs and other known objects. Selecting a marker opens its details; known
connected areas can be opened and the previous map restored. Clicking overlapping markers opens a compact picker.
The default view hides grid lines, environment helpers, critters and unused exits; the tile list contains used, nonblank
tiles. **Display** controls walkability, landmarks, grid and teleport links, plus **Internal markers** and the **Full tile
catalog** for inspection. These choices are remembered; saved grid choices from earlier versions are preserved.
**Copy map details** beside the title copies the area, actual and substituted seed, actual level, layout dimensions,
generator checkout revision, tracked-change state and warnings. It describes the displayed map even after inputs change.
**Monster packs** is off by default. It shows one marker per authored pack anchor in a placed room, with configured rarity
when specified, possible monsters, base pack size and possible leaders from the extracted tables. It does not run the
server's population planner or show individual, scattered or live monsters. Generic room anchors are possibilities; the
server may use only some of them. Missing pack tables leave the map usable and are reported beside the optional layer.
**Encounters**, also off by default, shows explicit mechanic objects and named anchors in generated rooms: supported
classifications include shrines, strongboxes, tormented spirits, rogue exiles and several league encounters. It uses
specific object types and point names, not scenery names. An anchor or placed object does not establish live gameplay
support or activation. Client catalogs alone cannot predict random ghost, strongbox or exile locations from a map seed;
unidentified league-chance columns are not presented as probabilities.
Numbered boss points show their WorldAreas boss names and IDs when available; unnumbered points show candidates.
The catalog and placement coverage depend on the server's generator; release installs and
older checkouts without the generator do not offer this tool. An incompatible generator reports a preparation error.
When generation substitutes a seed, the viewer briefly displays the original and actual seed without interrupting the map.
The random seed button uses the server's normal instance seed range; manually entered seeds may use the full unsigned
32-bit range. Area level can affect generation and defaults to the area's data when left blank.

## Releases and updates

A release is a git tag `v<major>.<minor>.<patch>` pushed to GitHub. The release workflow
(`.github/workflows/release.yml`) runs the tests, publishes `Waypoint.exe` with the tag's version
(`-p:Version`), writes its SHA-256 to `Waypoint.exe.sha256`, builds the Linux `Waypoint-x86_64.AppImage` from the same tag
with its `.sha256` ([Linux](#linux)), and attaches them to a GitHub release of the tag with generated notes; the Windows job
publishes only once the AppImage's job has built it. Before publishing it runs `tools/Get-DepotDownloader.ps1 -Source`, so the exe carries the Steam
download tool and the release also gets that tool's source zip ([The game client from Steam](#the-game-client-from-steam));
a release fails when the tool cannot be fetched or its hash differs. A tag that is not `v1.2.3` fails the workflow. The CI workflow (`ci.yml`) builds and tests every
push to `main` and every pull request, and runs the adapter's checks and the translation check; its `linux-appimage` job builds
`Waypoint.Linux.slnx` and the AppImage, starts it with no display on a throwaway folder, and keeps it with the run.

```powershell
git tag v0.2.0
git push origin v0.2.0
```

The version shows in the window's title. A build from source is 0.0.0 ("built from source") and never offers updates.

A release build asks GitHub's public API for the latest release of `Updates.Repository` (LocalExile/Waypoint) when it starts (**Look for
updates at start** in Settings; **Check for updates** there asks at once and says what it found). A newer
version shows a green card floating over the bottom of the window. **Update now**, after a confirmation:

1. downloads the release's `.sha256`, then its exe beside the running one (`Waypoint.exe.new`);
2. refuses an exe whose SHA-256 differs, changing nothing;
3. renames the running exe to `.old` (Windows lets a running exe be renamed, not replaced) and gives the new one its
   name, renaming the old one back if that fails;
4. gives up its single-instance claim, starts the new Waypoint and closes this one without asking about the servers,
   which keep running;
5. the new Waypoint deletes the `.old` when it starts.

Only the published single-file exe updates itself; under `dotnet run` the bar offers the release page only. On Linux the
AppImage updates itself the same way ([Linux](#linux)). A transferred
repository's old name keeps answering, so builds made before a transfer still find the releases.

## Release installs

LocalExile publishes player releases: a zip with `LocalExile.exe`, `release.json` and everything else already built (the
server's `Agents/docs/dev/releases.md`). Such a folder (`LocalExileReleases.IsInstall`) is the other kind of root Waypoint can
work from, beside a source checkout. It has no `live.ps1`, source or git, so `Repo.IsInstall` changes what the sections do:

- **Play** (`InstallTab`) and **Versions** (`ReleasesTab`: the installed version and every release's notes) have views of their own.
  Branches and pull requests need git, so that Versions page leads to another folder or a new copy.
- **Control** starts and stops everything together, because one `LocalExile.exe` holds an install: no per-service actions, and
  the game cannot join servers started alone.
- **Backups, Accounts, Mods** use the adapter, which recognises a release (`$script:isRelease`) and its servers in `app\`. Save
  backups, empty database creation and account browsing/editing run natively in Waypoint's own .NET SQLite helper
  (`SqliteSaveBackup`, `AccountStore`, via `--waypoint-helper`), so release installs need no Python. Create account goes through
  `LocalExile.exe account create`; the dev host's tools are hidden. Mods are the built ones, enabled or disabled while the game
  is closed.
- **Console** lists the release Gateway's commands and copies a line to paste into the game's chat, because a release has no
  client control bridge or Frida. Nothing can read the replies.
- **Tools** offers the item crafter as on a source copy. Its window reads the release Gateway's assembly before asking it for
  the `crafter` mode ([below](#tools-the-item-crafter)), so a release older than the hook says so instead of starting a server.
  **Give item** goes through the Waypoint Tools mod, as on a source copy.

Waypoint drives it only through `LocalExile.exe --json` (`LocalExileTool`), one JSON event per line:

- **Play** is `run --no-update-check`. Below its button it shows the run: a row per stage with its latest message, the time so far,
  and the output with timestamps; these stay after the run, so a failure can be read there. It holds the install's lock until the `ready` event, so the window can close or go to the
  tray while the game runs; ending the process ends the servers and the client (the release's job object). A `needs-input`
  answer sends the player to the setup guide.
- **Stop playing** and **Settings'** stop on exit run `LocalExile.exe stop`. That ends the install's processes outright, so it is
  hidden during a step that writes the client or the keys (`MustFinish`). An update never uses it.
- A password goes to `--password-stdin` and nowhere else, never to a command line or a log. Standard input uses the console's
  code page, so the guide accepts only printable ASCII passwords: anything else could arrive as a different password.
- An event with a `schema` above `LocalExileEvent.KnownSchema` ends the run and asks for a newer Waypoint.

### Its updates

At start (**Keep LocalExile up to date**) and on **Check for updates**, Waypoint compares GitHub's latest release with
`release.json` in SemVer's order (`ReleaseVersion`: 0.1.0 is newer than 0.1.0-beta, which the release's own check, comparing
numbers only, cannot see). A newer one shows a green card beside Waypoint's own. **Update now** refuses while anything runs,
since nothing is force-stopped for an update, and after a confirmation:

1. copies the save databases and their journals (`data\saves.db`, or `auth.db` and `characters.db` from the database split on,
   and a `saves.db` not yet migrated) to `backups\before-update-<version>-<time>\` (unless **Automatic backups** is off); a
   failed copy means no update. The first start of a version with the split moves an old `saves.db` over by itself;
2. downloads the zip into `.waypoint-update\` and checks it against the release's `.sha256`;
3. refuses a zip with a path outside its `LocalExile/` folder, or one naming `Client\` or `data\` (other than `data\schema\`);
4. extracts it into staging, creates any safe empty directories from the zip (such as `Mods\Binaries\`), then moves the files into place, the launcher and `release.json` last, so a cut-short update still
   reads as the old version and is offered again.

As with the release's own instructions, the new zip goes over the old one: a file a newer release dropped stays, and there is no
way back beyond the saves' copy. The next Play extracts whatever game data the new version needs.

## Build and run

```powershell
dotnet publish src/Waypoint -o .     # one Waypoint.exe in this repository's root (git-ignored)
.\Waypoint.exe                       # or double-click it
dotnet run --project src/Waypoint    # while working on it
dotnet test Waypoint.slnx            # the tests
```

To update it after a pull or a change, close Waypoint first (a running `Waypoint.exe` is locked and the publish fails to
replace it; leave the servers and the game running if you want), run the same `dotnet publish`, and start it again.

`--repo <folder>` starts it on a checkout for one run, without changing the saved one. `--allow-multiple` lets a second copy
run beside the first, for testing: normally a second start only brings the first window forward, because two copies would
fight over one checkout's services.

It needs the .NET 10 Desktop Runtime, which the .NET 10 SDK installs on Windows.

### The server folder

The folder Waypoint works on is at the top of the sidebar, under its name: what it is (**Release 0.3.0-beta**, or
**Source, main** for a source copy and its branch) over its path, and under that the version of its game client
(**Path of Exile 3.29.3d**) once it is read. A click opens the list of the LocalExile folders Waypoint knows, each with its
client's version beside its name, and a click on one starts Waypoint again on it. The version is the one the folder's own
LocalExile gives that build ([Game client builds](#game-client-builds)); a folder with no client, or a client of a build
nothing names, shows none. A release's Play page says the same beside LocalExile's version. A click on a folder starts
Waypoint again on it ([Copies and changing folder](#copies-and-changing-folder)).
A client of a version the folder's LocalExile does not run (`FolderList.ClientFits`: after an update of LocalExile that left
the client behind) shows in the warning colour, with a warning sign in the box and "does not fit" on its row of the list.
**Game client…** under the list opens the Game client window for the folder in use
([The game client from Steam](#the-game-client-from-steam)): the one way to it, the same for a release and a source copy,
in Simple and in Advanced mode.
**Add a folder you already have…** under the list takes a checkout or a release install that is already on this PC.
**Change folder…** on a release's Versions and **Change…** on Control do the same. **Set up a new copy…** in the list, on
Control and on a release's Versions opens the setup guide on its source route, which clones LocalExile with git into a
chosen new or empty folder and sets it up; on a release the list has it only with Developer Mode on.

### From a release to a source copy

A source copy has what no release has yet. **Set up a new copy…** on a release opens the guide's source route with one more page, **Your characters**, after the client (`SwitchToSource.cs`). The release's
client comes first in the list, and is shared rather than copied when its keys fit. **Browse…** on this route refuses a release, which
has no source to build, and turns to the download instead.

- **Your characters**: **Bring my characters** copies the database (`saves.db`, or `characters.db` with `auth.db`), what a stopped
  release still holds in its `-wal` included,
  with the same online backup Waypoint's backups use, and it is checked before anything here changes (the adapter's `ImportSaves`). The
  mod choices come along; mods the player added do not. Anything already in the folder is backed up (with **Automatic
  backups** off too: every character there is replaced) and set aside, and
  `data\saves-brought.json` keeps the guide run again from copying over newer progress. A copy from before the database split
  is migrated by the next server start; an older copy refuses split saves, which it cannot read. **Start with a new database** copies nothing,
  and the account dialog opens after Waypoint starts on the copy. The two never share one database: a newer server may write saves
  an older release cannot read.
- **Your current LocalExile**: **Keep both** leaves it as it is. **Remove the old one later** (`Settings.RemoveRelease`) leaves it
  until the user has started the game on the copy and closed it. The copy is shown in Advanced mode and plays from Control, so
  Control notes the start (Play, or the game's own Start: `Editions.PlayedOn`) and then, while nothing runs, asks above its table
  whether the new copy has worked (`Editions.Replaced`); someone who chose this under an earlier Waypoint, which asked on Play, is
  asked there too. **Delete the old one…** holds the folder as any other work does, moves a shared client into the copy when both
  are on one drive, and deletes the release's program files. Its `data` and `Mods` stay, and so does anything a release does not
  ship. **Keep it** drops the question and leaves the release as it is.
- **Updates**, for a download: **Keep an older version that does not change** puts the copy on its own branch `waypoint-tested` at
  `SwitchToSource.TestedCommit` (LocalExile v0.4.2-beta, a6e3b6a2). **Get the newest changes** leaves it on `main`. Nothing moves
  either by itself: its user updates the copy, or moves it from the older version to the newest changes, from Versions. Changing
  the commit means testing it again: a release's database opened on it, and an item given through the Waypoint Tools mod
  (v0.4.0-beta or later).

The Run page lists what these choices will do instead of its steps until **Start setup**. The last page says where everything
is: the copy plays from Control, and **Change…** there is the way back to the release.

On its first start Waypoint asks for the server checkout: the folder with `GameServer.slnx` and
`scripts\dev\live.ps1`. It searches the usual folders and lists what it finds, marking those at the upstream's HEAD
([repository-discovery.md](repository-discovery.md)); the player picks one or browses. Nothing found is used without being
picked. The picker starts at a `LocalExile` folder beside this repository when there is one. A folder that is not a checkout
is refused. The choice is saved; **Find automatically…** and **Change…** in Setup, Settings and the Control section's Setup
panel pick another one and start Waypoint again on it. Started from a checkout's root (`dotnet run` there), Waypoint uses that
checkout when none is saved.

At startup Waypoint makes the checkout its working directory, so every path it uses (`logs\`, `data\`, `Client\`,
`src\…\bin\Debug`) is the checkout's, as for the server's own tools.

Its own settings (the server folder, the switches, the appearance, the language, pinned console lines, the history) are per
Windows user in `%LOCALAPPDATA%\Waypoint\settings.json`, never in a repository. The first start takes over
`%LOCALAPPDATA%\LocalExile\launcher.json` and `%LOCALAPPDATA%\EmulatorWorkspaceLauncher\settings.json`, and leaves both as
they are. The adapter's operation logs and the save backups stay under `%LOCALAPPDATA%\EmulatorWorkspaceLauncher` unless the
player chooses otherwise, so backups made by an earlier Waypoint are still listed.

### Data directory

**Settings → Data directory** (`DataLocation.cs`, `PathChoices.cs`) chooses where all of Waypoint's own files are: settings,
saved items, logs, tools, and under `data` the operation logs, the adapter and the backups. Unset, they are in the two
standard folders, `%LOCALAPPDATA%\Waypoint` and `%LOCALAPPDATA%\EmulatorWorkspaceLauncher`.

- **Make portable** puts everything in `WaypointData` beside the program. **Use the standard folders** goes back, and a typed
  or browsed folder can be saved. A new folder must be empty; one that already is a data directory is used as it is.
  Changing moves the files and starts Waypoint again, only while nothing runs. Waypoint refuses linked files and
  folders and keeps the originals until the new location is saved. Unset `WAYPOINT_DATA` before changing directories.
- On the first start, when nothing is kept for the user yet and the program's folder is writable, Waypoint asks:
  **Standard** or **Portable**.
- The choice is one line in `waypoint.location`: beside the program for a folder there (relative, so it moves along), else
  in `%LOCALAPPDATA%\Waypoint`. `WAYPOINT_HOME` overrides it.
- A portable install still stores full paths to LocalExile folders, and the Steam download tool keeps its sign-in in the
  user's profile.

### Folders and tools

**Settings → Folders and tools** (`PathChoices.cs`) chooses where Waypoint keeps its files and which programs it uses. It shows
with Developer Mode, on a source copy (Advanced mode), and also whenever something there is chosen or a choice cannot be used, so
what startup reports can always be changed there. **Settings → Game settings**, for everyone, has the game settings profile (below). A field
left empty is the default, which is where every Waypoint before this setting kept things, so an existing setup changes nothing.
Each field takes a typed path as well as **Browse…** (on Linux a picker may be missing), and **Save** applies it.

| Row | Default | What it holds |
|---|---|---|
| Save backups | `backups` in the data folder | the save backups |
| Wine prefix (Linux) | `WINEPREFIX`, else Waypoint's own | the prefix the client runs in; nothing is moved, the game sets up a new one there |
| Game settings profile | the folder the client uses now | LocalExile's graphics, keys and saved login (below) |
| Git, .NET SDK, Node.js, Python, PowerShell | found on PATH as before | the program for that tool |

- **A new backups folder** must be empty or new: Waypoint copies everything there, checks every file's size, removes the
  old ones and starts again (`Folders.Move`). A failure removes the copies and changes nothing, and offers **Open both folders**
  to move them by hand. A folder that already has files (moved by hand, say) is used as it is, with **Use it as it is**. Only
  while nothing runs.
- **A chosen program**'s folder goes first on Waypoint's PATH (`ToolPaths`), which everything it starts inherits, `live.ps1`
  and LocalExile's scripts included. Each row shows the version and program in use. Versions are shown, never refused; a
  program that does not answer `--version` is used only on **Use it anyway**.
- **A choice that cannot be used now** is skipped at start and reported once. The saved choice is kept. If Waypoint cannot
  unpack its adapter in the requested data folder, it tries the default and then the `data` subfolder of Waypoint's
  settings folder. The warning names the folder in use for that run (`Settings.ApplyPaths`).
- The adapter is told the folders as `WAYPOINT_DATA` and `WAYPOINT_BACKUPS`, and falls back to the defaults without them.
  `WAYPOINT_HOME` moves Waypoint's own settings and saved items, the one folder Settings cannot choose since the choice is kept
  in it. The two variables can also be set by hand, as the folders' defaults.
- **Game settings profiles** (Windows), as Mod Organizer's profiles: a profile is a folder right under
  `Documents\My Games\Path of Exile` (graphics, keys, network mode and saved login), and the active one is the folder
  `Client\config.json` names (`ClientSettings.Profile`); the client reads those names relative to that folder, so a profile is
  always one plain folder there. The profile in use is the default: nothing changes until the player picks another.
  - **The player's own profiles** are the default (`LocalExile`), those made here and the active one (`PathChoices.IsYours`).
  - **On Play** (both views, `ProfilePicker`), **Game settings:** lists the player's own profiles, the active one selected (or
    **Your normal settings** while none is), and **Manage…**; picking one uses it from the game's next start. It shows only
    once there are two of them, so a player with one profile sees Play as before. **Settings → Game settings** shows the
    profile in use with **Manage…** and **Open**.
  - **The Profiles window** (`ProfilesWindow`) lists the player's own profiles, the active one marked, then the other folders
    there with settings under **Other folders**. **Select** uses one; **Create…** makes one from the normal settings (no login,
    preferred network mode: Lockstep on current LocalExile, Predictive on older checkouts); **Copy…** makes one from the selected profile as it is, without its saved login; each asks for the name
    (`NameDialog`), and lists the new profile without selecting it. **Rename…** asks for the new name. **Rename** and **Remove** are offered only for a profile made here (`MadeGameSettings`) that is not
    the active one, and Remove never for the last; Remove asks, then sends the folder to the Recycle Bin.
  - Only while the game is closed; a shared (linked) client is asked about first, since every copy that uses it switches too.
    Only `config.json`'s two names change on a switch, and the normal `production_Config.ini` is only read.
- On Linux the game settings are the Wine prefix's (`GameSettings`): the row shows that folder, and another prefix is
  another set.

## Linux

`src/Waypoint.Linux` is Waypoint on Linux: its own executable and interface (Avalonia) over the same engine, whose files it
links from `src/Waypoint` (a Linux path in one goes behind `#if WINDOWS`). It uses Avalonia's native Wayland backend when a
Wayland compositor is available (`UseWaylandWithFallback`), falling back to X11 otherwise. Its views are copies of the Windows ones, with the same
logic, and the sections and windows are the same: the Game client window and the Steam download, the item crafter and its
import, the lab layout, the map viewer, the appearance editor, the update cards and the tray.

- **The AppImage.** `tools/build-appimage.sh [version] [folder]` publishes Waypoint.Linux self-contained for `linux-x64`, with
  DepotDownloader's Linux release embedded, adds `packaging/linux/` (the desktop entry and `AppRun`) and the emblem
  (`branding/waypoint-192.png`), and packs `Waypoint-x86_64.AppImage` with its `.sha256`. appimagetool and the type 2 runtime
  it packs are downloaded once into `tools/bundled/` and held to the SHA-256 in the script, as DepotDownloader is; appimagetool
  runs extracted, so building needs no FUSE. The release workflow runs it for a tag, CI for every pull request.
- **Its updates.** The release check is the exe's; the file is the AppImage (`LauncherFile.Running`): the one the AppImage
  runtime names in `APPIMAGE`, and only while Waypoint runs from inside that image (`APPDIR`), so a Waypoint started by
  another AppImage, or built from source, never takes that file for its own. **Update now** downloads the release's
  AppImage beside it (`.new`), refuses one whose SHA-256 differs from the release's `.sha256`, makes it executable and
  renames it over the running one (the mounted image goes on until it exits), then starts it and closes. A renamed
  AppImage keeps its name. Starting again after a change of folder starts the AppImage, not the image's mount, which is
  gone once Waypoint exits; the folder suggestions start from the AppImage's own folder.
- **Its files.** Settings, saved items, the adapter and the Steam tool are in `~/.local/share/Waypoint`, outside the AppImage,
  so an update keeps them; `WAYPOINT_HOME` moves them as on Windows. Game settings are the Wine prefix's
  (`~/.local/share/LocalExile/wine-prefix`). Started from a desktop entry, Waypoint adds `~/.dotnet` and `~/.dotnet/tools` to
  its PATH, after what it has, with `DOTNET_ROOT`, when they are there: the PowerShell 7 that `dotnet tool install` puts
  there cannot start without them, and a desktop has no shell profile.
- **Finding a client.** Besides the Wine prefixes and the home folder, the setup guide's search reads every Steam root
  (`~/.steam/steam`, `~/.steam/root`, `~/.local/share/Steam`, the Flatpak's `~/.var/app/com.valvesoftware.Steam/…`) and the
  libraries each one's `libraryfolders.vdf` names, in the folder the game's `appmanifest_238960.acf` names
  (`ClientLocator.SteamClients`).
- **The game client from Steam** works as on Windows ([The game client from Steam](#the-game-client-from-steam)), with the QR
  sign-in only.
- **Walk maps.** A checkout whose `live.ps1` records under Proton (it has `scripts/walkmaps/proton.py`: a small Frida Gum
  recorder that `live.ps1 -Walkmaps` builds with `g++` and preloads into the client) shows **Walk maps** in Control and the
  recorder's row; Linux capture must start with the client, so Play restarts a running one with `-ClientOnly -Walkmaps`. No
  Frida package is installed for it. An older checkout keeps the option out of sight.
- **The console.** The client control bridge (`scripts/dev/client_control.py`) attaches Frida to `Game.patched.exe` and
  hooks its Windows modules, which Linux Frida cannot see in a process under Proton, so the Console copies a command for the
  game's chat box instead of sending it, as on a release. Sending needs a Proton transport for the bridge in LocalExile first,
  as walk maps have.
- **The tray** is Avalonia's tray icon, a StatusNotifierItem, which only a desktop with a tray host shows (KDE, GNOME with its
  AppIndicator extension). Waypoint asks the session bus for one (`org.kde.StatusNotifierWatcher`); without it the window
  never hides, and the tray choices are left out of Settings and of the close question. Why the window went to the tray is a
  desktop notification (`notify-send`).
- **The look.** `AppTheme` puts the same palette as Windows (`ThemePalette.cs`, linked) into the `Shell.*` brushes, and System
  follows the desktop's light or dark setting as it changes. The reading font is every Fluent control's
  (`ContentControlThemeFontFamily`); OpenDyslexic is bundled. The text size and the stronger focus borders are Windows-only.
- **No single-instance guard** yet: the Windows one (`AppInstance`) uses Windows' named pipes and accounts.
- **Checking it with no display.** `Waypoint <folder> --render out.png [Section or Window[:page]] [seconds]` draws the window,
  a section or a window of its own into a picture, which is how CI checks that the AppImage starts.

## Look

Waypoint draws its own title bar, in the theme, on every window. In the main window the header is the title bar: it drags
the window, double-click maximizes, and it holds the minimize, maximize and close buttons, with Snap Layouts on Maximize on
Windows 11 (`WindowFrame.cs`). The dialogs with fields have a thin caption with their title and a close button
(`FormWindow.cs`); the message boxes are cards without one. Only Windows' own folder picker keeps the system's look.

The window is a coloured sidebar with the sections, a header (the section's name, the checkout's branch, the theme, the
settings) and a status strip on every section: a named lamp for Patch, Gateway, Auth and the game, and for the dev host and
the walk-map recorder while they run, since neither is needed to play (green running, amber starting, red when another
program holds the port, grey stopped; click one for the Control section), whether anything holds the checkout, and a link to
the logs. A running lamp glows, unless Increase text contrast or Windows High Contrast is on, and each state has its own mark
inside the lamp, so it reads without the colour. A newer release shows as a green card floating over the bottom of the whole window,
apart from the strip; **Later** hides it until the next start.

The controls are [Material Design in XAML](https://github.com/MaterialDesignInXAML/MaterialDesignInXamlToolkit)'s,
restyled flat in `Shell.xaml` (which `App.xaml` merges): 30 px buttons with 4 px corners and no shadows, an outlined one by default and one
primary button per view, thin borders, tables with small grey column titles. Waypoint's own colours are the
`Shell.*` brushes: Shell.xaml holds the default scheme's light ones and `Theme.cs` replaces every one of them, with Material's
base theme and primary colour, from the chosen palette (`ThemePalette.cs`). Views use them through `DynamicResource` (code
through `Theme.Brush`), so a change reaches everything at once; a colour written into a view would stay the same in every
scheme. The default scheme, **Waypoint blue**, keeps the blue sidebar on a white or near-black page. The dialogs with fields
(`FormWindow.cs`) use the palette's role brushes (`Muted`, `Accent`, `Font12` and so on).

**Settings → Appearance** has light, dark and system modes, 19 color schemes, custom colors, reading fonts (OpenDyslexic is
bundled), text size, color-vision profiles, contrast protection, stronger keyboard focus and reduced motion
([appearance.md](appearance.md)). The text size zooms the whole window, so the fixed row and button sizes grow with the text.
The emblem is the artwork as painted on the default scheme, and recoloured with the scheme's accent on the others
(`WaypointArtwork.cs`). Windows High Contrast takes over from every palette.

The theme button in the header goes Light → Dark → System. System follows the Windows app theme, also when it changes
while Waypoint runs. The choice is saved. The branch is read from the checkout's `.git/HEAD` (a short commit when detached); clicking it opens the
Versions section. The settings button opens the Settings section.

The interface is in English, Russian or Simplified Chinese (**Settings → Language**, at once; until one is picked it
follows the system's display language; [localization.md](localization.md)).

Ctrl+1 to Ctrl+9 and Ctrl+Tab choose a section, F5 inspects the checkout again, and Ctrl+Shift+R restores the default
appearance.

Questions and notices are Waypoint's own message boxes (`Dialog.cs`), in its look and theme, never Windows'
MessageBox: the kind's icon, a title, the text, details such as a list of files in a scrolling box, and buttons named
after what they do ("Stash and switch", not OK). Enter presses the main one, Esc or closing the box cancels; a risky
question (a fork's pull request) has Cancel as its default.

## Simple and Advanced modes

**The mode follows the folder** (`Editions.Advanced`), and is worked out each time, never written:

- **A release install** shows what its user chose. A new user starts in **Simple mode**, with one list of eight sections
  (Play, Mods, Modules, Leagues, Backups, Accounts, Tools, Settings) and no status strip or branch chip: nothing to choose
  before playing. Modules and Leagues are the sections a source copy has; what a release takes from them is under
  [Modules and Leagues](#modules-and-leagues).
  Console and Logs are not in the list; two cards on Tools open them, and a link that leads to one, such as Play's **See
  what happened**, opens it too (`MainWindow.ShowSection`). **Settings → Developer → Developer Mode**, off by default, adds
  the **Simple | Advanced** switch at the bottom of the sidebar. **Advanced** replaces Play with Control, as that section has
  it, lists Console and Logs, and adds Versions, Performance and Server timings. Turning Developer Mode off goes back to
  Simple mode. Someone who used an earlier launcher, or Waypoint before the modes, starts in Advanced mode with Developer
  Mode on (`Settings.Load`).
- **A source copy** is always shown in Advanced mode, with no switch: Simple mode is for the release. It plays from Control,
  Setup is reached from there, and Versions updates it and has branches and pull requests. Going to a source copy does not
  change what was chosen on a release, so going back to the release shows Simple mode again. Settings shows no Developer
  group there: Developer Mode is set on a release, and nothing on a source copy writes it or the mode.

**Someone who was in Simple mode on a source copy** before this rule is asked once (`Editions.MustChoose`,
`Settings.SourceChoiceMade`). Their Play page says "Simple mode plays the release" and has two buttons in place of Play:
**Switch to the release…** is the step to the release described below, and **Use Advanced mode** shows this copy in
Advanced mode from then on. Each is one click, and until they choose nothing of theirs is changed. While the game or a
server runs the page shows that and **Stop playing**, and the choice comes after. Nobody else sees the page: someone who had
Advanced mode, someone new, and someone who goes to a source copy on purpose are in Advanced mode at once. On purpose is
every change of folder (`Editions.LeftFor`) and, at startup, any folder but the one the settings named
(`Editions.Arrived`): the first start's guide or its chooser, `--repo` (on Linux a folder as the argument), and the folder
Waypoint was started in. Only someone who starts on the saved source copy is asked. The button's tooltip says what it
does: this copy in Advanced mode, and a release keeps the mode chosen there.

Nothing moves a source copy by itself any more. Simple mode's Play page for a source copy had a once-a-day update, **Update
now**, a way back after a failed start and **Go back to the version you had** (`CheckoutUpdates`); that page is now only the
choice above, and those parts are not reached ([No longer reached](#no-longer-reached) lists them). A source copy is updated
from Versions, by its user.

The quiet **Run setup guide…** link at the bottom of Play is always visible, for both a source copy and a
release install, on Windows and Linux. It reopens the guide for the current folder to recheck requirements and refresh
preparation, even when the main button says Play. Its tooltip explains this; the link is disabled while the game, servers or
another operation run. A failed Play attempt with the recognized HNC mask error also recommends this link directly on the Play
screen. Other startup errors keep their own guidance, and the full HNC diagnostic remains in the logs.

### Copies and changing folder

A release install and a source copy ("Latest") are each a folder of their own, anywhere, with their own build, game client
and characters. Waypoint works on one at a time. Changing folder moves no file of either: Waypoint saves the other folder and
starts again on it.

**The folder list** (`FolderPicker`, `FolderList`) is the everyday way between them. It is at the top of the sidebar in
both modes, for everyone: someone with one release sees that release and nothing about source copies.

- It lists every folder Waypoint has run on and every folder added with **Add a folder you already have…**
  (`Settings.KnownFolders`), releases first, then source copies, each in the order it came, so a row stays where its user
  last saw it. Settings saved before the list name up to three folders (the one in use, the last release and the last
  source copy); those stand in until the list is first written. Waypoint started with `--repo` shows that folder in the
  list without saving it.
- The list holds paths only. What a folder is, a release with its version or a source copy with its branch, is read from
  the folder each time the list opens (`FolderList.Read`, off the UI thread), so a release updated or a copy switched to
  another branch outside Waypoint shows as it is. The branch comes from the copy's `HEAD` file, a worktree's too
  (`Repo.BranchIn`); no git process runs.
- The folder in use is shaded and marked **In use**. A click on another row is the change of folder below.
- A folder that is not there (moved, renamed, a drive not connected) stays in the list, greyed and marked **Not found**.
  A click on it asks: **Find it…** takes its new place and puts that in the list instead, **Take it off the list**
  removes the row, **Cancel** leaves it.
- The small **×** on a row, shown while the mouse or the keyboard is on it, takes that folder off the list
  (`FolderList.Forget`). Nothing in the folder is touched, and adding it again brings it back. The folder in use has none.
- The sidebar is too narrow for most paths, so a path keeps its end, which says which folder it is, and loses its
  start behind dots: never dots at both ends (`PathLine`, fitted to the width the line has). The tooltip has all of it.

Every way of changing folder goes through one step (`App.SwitchServerAsync`): the folder list, **Change folder…** on a
release's Versions, **Change…** and **Find automatically…** in Advanced mode, and the setup guide when it made another copy.

- The folder is compared with the one in use (`Editions.SameFolder`), not the saved one, which differ when Waypoint was
  started with `--repo`.
- When the game or servers run, Waypoint asks first (`Editions.ReadyToLeaveAsync`): **Stop and switch** stops them as
  **Stop playing** does and waits until they are gone; **Cancel** leaves everything as it is. The question promises no more
  than that: the stop ends the processes, and does not wait for a save.
- From the stop until Waypoint starts again or the change is given up (`Shared.Leaving`), the window is not usable and
  its title says "Waypoint: stopping …", as when it stops what runs before closing. Closing the window then does nothing:
  it closes by itself when the wait ends, so a close in that time can't leave the other folder saved with the window still
  open. A second change of folder does not start meanwhile.
- Waypoint finds what runs by its name, not its folder, so what is left running shows in the next folder as that folder's
  own. **Switch without stopping**, for someone who keeps one copy's servers up while looking at another, is therefore
  offered only with Developer Mode, or in Advanced mode when the other folder is a source copy too
  (`Editions.MayLeaveRunning`): without Developer Mode, nobody leaves a source copy's servers running by choice on the way
  to a release. Only **Switch anyway**, after a stop that left something running, opens a release so.
  It leaves everything running for that restart, whatever **When Waypoint exits** is set to; an ordinary exit and the
  tray's Exit still follow that setting.
- Each folder's stop ends only what was started from that folder. When something still runs after **Stop and switch**
  (it was started from another folder, or it would not end), nobody is refused: Waypoint says so and asks, **Switch
  anyway** or **Cancel**. Switch anyway opens the other folder with it still running, shown there as that folder's own; if
  it was started from that folder, it can be stopped there.
- The folder is saved only after that, and only when no operation is in progress: an operation is the one thing that makes
  the window refuse to close, and a folder saved before a refused close would open at the next start instead.
- The setup guide saves the folder it works on as it goes. When it made another copy and the change of folder then does
  not go on (**Cancel** above), the settings name again the folder they named before the guide, no Create account dialog
  waits for the next start, and Waypoint says where the guide's folder is: it is in the folder list from then on.

**Each folder has its own characters**, and a change of folder leaves them where they are. Going between a release and a
source copy is where they can come along. The list replaced the **Release | Latest** switch that a release's Play had with
Developer Mode on, and asks what that switch asked on the way to a source copy; on the way to a release the offer waits on
the release's Play page instead of being a question. **Set up a new copy…** in the list of a release, which sets up a copy
from source, still shows only with Developer Mode on (`Editions.Offered`): a source copy needs .NET, Git, Python and Node
and is LocalExile's newest, less tested code, which is not what someone who came to play wants. **Run setup guide…** stays for
everyone.

- **Between two source copies, or two releases**: nothing is asked beyond what runs.
- **Release → source copy** (`Editions.BringAlongAsync`): bring your characters? The question says first that Latest has
  LocalExile's newest changes, reviewed, but possibly less stable than the release. **Bring my characters** copies them in
  (the adapter's `ImportSaves`, as the guide's Your characters page: that copy's own are backed up and set aside first);
  **Keep Latest's own** leaves both as they are; **Cancel** stays on the release. The saves of the release are backed up
  first while automatic backups are on (Backups), and the question says so. It is asked once nothing runs, after
  **Stop and switch**; with **Switch without stopping** nothing is asked and nothing is brought, since saves in use are
  not copied.
- **Source copy → release**, by whatever way: the release keeps its own characters, and the copy's stay in their folder.
  Waypoint notes that folder (`Editions.LeftFor`, `Settings.BringFrom`), and the release's Play page then shows a card
  while that folder is still a source copy with saves (`Editions.BringFrom`): "Your characters are still in {folder}",
  with **Bring my characters…**, **Not now** (until Waypoint starts again) and **Don't offer again**. That last one asks
  once and then drops the note (`Editions.StopOfferingBring`): the characters stay in their folder, and a later change of
  folder from that copy does not bring the card back (`Settings.NoBringFrom`). It returns only when someone asks for it
  by name: **Switch to the release…** on that copy's choice page, which also asks before it switches and backs the copy's
  saves up first.
- **Bring my characters…** (`Editions.BringToReleaseAsync`) first checks that they fit (`Editions.ReleaseTakesAsync`): the
  release's `release.json` names the commit it was built from, and the copy must be on that commit or an older one (git's
  `merge-base --is-ancestor`), with no changes of its user's own to the code: no tracked file that differs, and no new
  file under `sql`, `src` or `Modules` (a database change waiting to be applied, source the servers compile). A league
  made in Waypoint's Leagues section, or shown or hidden there, is not such a change. That is the step every update of
  a release makes. A copy that is ahead of the release, or on a branch the release does not hold, may have saved what the
  release can't read: Waypoint says so, says the characters are safe where they are, and offers again once a newer release
  is installed.
  - When the copy has never seen the release's commit, Waypoint fetches LocalExile's branches once, by LocalExile's public
    address into `refs/launcher/upstream`, whatever the copy's origin is (`Git.FetchUpstreamInAsync`): a fork may not have
    that commit, nothing is asked for, and no branch or remote of the copy changes. The fetch is ended after two minutes;
    when it fails, Waypoint says to check the connection and try again.
  - While it checks, the card's button reads **Checking…** and Play waits: the check holds the folder as any other work
    does.
  - The check compares the copy's current commit, not the code its saves were last played on, which nothing records: a
    copy that ran newer code and was then put back on an older commit with its saves left in place passes it, and the
    release then gets saves newer than itself. The release's own saves are backed up first, so they can be restored from
    Backups.
  - When they fit, Waypoint asks, then copies them with the adapter's `ImportSaves`: the source copy is only read, the
    release's own saves are backed up (with **Automatic backups** off too) and set aside first, and the release keeps
    its own mod choices.

A link to a section Simple mode's list lacks (a log, from a failure) shows that section without selecting anything.

## Sections

| Section | What it does | How |
|---|---|---|
| Play | Simple mode's home on a release: one sentence and one button. On a source copy only the one-time choice between the release and Advanced mode | `InstallTab` and the release's `LocalExile.exe`; `PlayTab`, `Editions.MustChoose` |
| Control | Play, Start servers, Stop servers, Stop all and the Skip build, Skip data check, Walk maps (and on older checkouts, Hot reload) switches; every service as a table row with its state and one Start/Stop button; the script's output; the server folder and the setup checks | `live.ps1` (or `live.local.ps1`, see below), `-NoClient`, `-Stop -NoClient`, `-ClientOnly`, `-Stop`, `-Only <server>`, `-Walkmaps`, `-NoBuild`, `-NoExtract` (and `-NoHotReload` only on older checkouts that declare it); Close game ends the client's process, Stop all also the dev host |
| Setup | every requirement of the checkout with its next step: instructions, Prepare client, Install dependency, Create account, the Client folder, the setup guide | the adapter's `Inspect`, `PrepareClient` and `Dependencies` |
| Versions | what the checkout runs and how far it is from LocalExile: LocalExile's branches and open pull requests, a fork's branches, the checkout's own, switching between them, updating the current one, going back to the default branch, restoring stashed changes, deleting the branches of closed pull requests; the commit and the built versions, Build checkout, Reload game data, fresh saves | git in the checkout (`fetch --prune`, `switch`, `merge --ff-only`, `pull --ff-only`, `stash`, `fetch <LocalExile> pull/<n>/head`); the open pull requests from GitHub's public API; the adapter's `Backup`, `Build`, `ReloadData`, `FreshSaves` |
| Mods | the checkout's mods, built from source or binary only: search, enable and disable, build one or all, reload, live status, the folders | the mods' manifests and the server's saved choices (`ModCatalog.cs`); the adapter's `BuildMod`, `BuildMods`, `EnableMod`, `DisableMod`, `ReloadMod`, `QueryMods` |
| Backups | the save database's backups: what each was made from, back up now, restore saves, restore mod choices, delete, the automatic backups switch | the adapter's `Backup`, `RestoreBackup`, `RestoreModChoices`, `DeleteBackup` and Waypoint's native SQLite backup (`SqliteSaveBackup.cs`, with `SaveBackup.py` fallback when run standalone); `BackupCatalog.cs` |
| Performance | CPU and memory of every service; for the chosen server, GC heap, allocation rate, collections, time in GC, thread pool, lock contention and exceptions | the processes once a second; the runtime's `System.Runtime` counters through its diagnostics port (what `dotnet-counters` reads), with nothing changed in the servers |
| Server timings | what each Gateway operation costs over a window (30 s to 15 min, 1 min by default): calls per second, average, p95 and p99 (the worst second's), milliseconds per second; client messages by id, server phases (input queue, handler, send and wire gates, combat lock, surround, blocker build), level generation by area; the five busiest charted (p95 and ms per second) | the Gateway's `LocalExile.Gateway` meter (`localexile.gateway.duration`, ms, tags `phase` and `operation`) through the runtime's `System.Diagnostics.Metrics` event source, in the Gateway's counter session, published once a second; a checkout older than the `Message` and `LevelGen` phases shows only the phases |
| Logs | every server's `logs\live-*.log` with its `.err`, the walk-map recorder, the dev host, the client's `Client\logs\Client.txt`, the launcher's own lines, and "All errors" from all of them | follows each file twice a second; a file `live.ps1` recreates starts over; a large file from its last 512 KB |
| Accounts | the accounts and their characters, searchable; registering an account; creating a character; creating, duplicating, renaming, setting a password and deleting with everything stopped | the list and those changes are the adapter's (`QueryAccounts`, `Register`, `ManageAccount`, powered natively by `AccountStore.cs` with `AccountData.py` fallback when run standalone; [account-management.md](account-management.md)); Register and Create go through the server's dev account service (`GameServer.Host`, its `Agents/docs/dev-server.md`): `register`, `create_character`; Waypoint builds and starts it when needed |
| Console | the Gateway's chat commands for the character in game, with suggestions, usages, pinned lines and history | the server's client control bridge (`scripts/dev/client_control.py --stdio`); the lists come from the built Gateway (`GameServer.Gateway commands` and `values`) |
| Tools | tools for the game itself, each in its own window: the map viewer, the item crafter, the Path of Building importer, the lab layout, the loot filter editor | the server's item crafter hook (its `Agents/docs/dev/item-crafter.md`): `GameServer.Gateway crafter`, and items given through the Waypoint Tools mod; read-only `data/client.db` (and `data/world.db`) for the Path of Building importer; the Gateway's `labyrinth <yyyy-mm-dd>` mode for the lab layout; nothing from the server for the loot filter. The map viewer and Path of Building importer cards re-check game-data availability off the UI thread when Tools opens, after setup/updates, and when Gateway or Auth starts or stops listening (`ToolsAvailability`) |
| Settings | the appearance, the language, what closing the window does, updates, the checkout and its local launch profile (Advanced mode only) | saved as chosen; `Settings.cs` |

### No longer reached

Simple mode plays the release, so the parts below, which served Simple mode on a source copy, are still in the code but are
not reached. They are left for one cleanup, on Windows and in the Linux copies of the views alike; nothing here is offered
to a user.

- **`PlayTab`** (`src/Waypoint/PlayTab.xaml.cs`, `src/Waypoint.Linux/Views/PlayTab.axaml.cs` and their views) is listed only
  as the choice page (`Editions.MustChoose`), where `MainButton`, `BehindPanel` with `UpdateNowLink`, `GoBackLink` and
  `NewCopyLink` are hidden. Not reached: `MainClicked`, `PlayAsync`, `UpdateAsync`, `ClientAllowsUpdateAsync`, `NewestBackup`,
  `GoBackAsync`, `GoBackClicked`, `UpdateNowClicked`, `NewCopyClicked`, `DetailsClicked` with `DetailsLink` and `_failed`
  (only those set it), and the events `NewCopyRequested`, `DetailsRequested` and `CheckoutChanged` with what the window
  attaches to them. The half-hour look for changes is no longer started, so `_lookAgain`, `LookForChangesAsync`, `LookAsync`
  and `_behind` are not reached either: it was a `git fetch` holding the folder for a number the page no longer shows.
- **With them**: `CheckoutUpdates` and its `CheckoutUpdate` record (`src/Waypoint/CheckoutUpdates.cs`; its tests remain),
  `ClientUpdate.BeforeUpdate` and `ClientUpdate.Answer` (`src/Launcher.Core/ClientUpdate.cs`; their tests remain),
  `Git.MoveForwardAsync`, `Git.ResetToAsync` and `Git.FileAtSourceAsync` (`src/Waypoint/Git.cs`), and the settings
  `LastUpdateCheck`, `LastUpdate` and `UpdatesPausedUntil` (`src/Waypoint/Settings.cs`). `KeepUpToDate` is read only on a
  release now.
- **The Release | Latest switch** (`EditionSwitch`) is gone: the sidebar's folder list replaced it. Its texts stay in the
  catalogs until this cleanup. `EditionStep.SetUpLatest` is returned only when the source copy Waypoint remembers went
  missing between two checks (`MainWindow.GoTo`).
- **`Editions.MoveToNewestAsync`** is reached only from Control (`ControlTab.ClientFitsNow`), which answers its question for
  the user: the question's text is never shown, and its reset of `LastUpdateCheck` feeds nothing.
- **Settings**: the source-copy tooltip of **Keep LocalExile up to date** ("Play gets the newest LocalExile at most once a
  day…": `SettingsTab.xaml`, and the other branch in the Linux `SettingsTab.axaml.cs`), since the box shows only on a release.
- The texts only these parts use are still in the three catalogs, and go with them.

### Control

- Above the table, on a source copy that replaced a release through the guide's **Remove the old one later**: once the
  game has been started here and nothing runs, "Has the new copy worked for you?" with **Delete the old one…** and **Keep
  it** ([From a release to a source copy](#from-a-release-to-a-source-copy)).
- The toolbar holds `live.ps1`'s switches and the actions on everything: **Stop all**, **Stop servers**, **Start
  servers** and **Play**, the one blue button. While a server runs, Start servers reads **Restart servers**: the same
  `live.ps1 -NoClient` rebuilds and restarts all three (on current LocalExile, servers restart on code edits while
  modules and mods reload by themselves).
- Below it every service is a row: its state (running, starting while its port is not open yet, stopped, or its port
  held by another program; a Gateway under `dotnet watch` is "Running · hot reload"), ports, process, uptime, CPU and memory, and one button that starts or stops that service
  alone. A server's is `live.ps1 -Only <server>` (build and start) or `live.ps1 -Stop -Only <server>`; the client's is
  Start game only or closing its process; the dev host's builds and starts it or ends it; the walk-map recorder's only
  stops it (it starts with a run while Walk maps is on). The ⋮ menu restarts a server and opens the service's log.
- A run that starts a Gateway (Play, Start servers, a Gateway's Start or Restart) first backs the saves up, unless **Automatic
  backups** is off on the Backups section. When the backup fails, Waypoint asks before starting without one.
- With **Use the checkout's local launch profile** on (Settings, on by default) a checkout's `scripts/dev/live.local.ps1`
  is what runs, in place of `live.ps1`.
- A run that starts a server first looks for anything else on its ports, because `live.ps1` would end it without asking.
  Waypoint shows the program, its PID, command line and start time and asks: **Check it first** opens its folder (or Task
  Manager) and starts nothing; **End it and continue** gives a console server its Ctrl+C and up to 20 seconds to save, then ends
  it, with its `dotnet watch` if it has one; **Cancel** starts nothing. A port held by Windows itself is never offered for
  ending. The setup guide asks the same, once a run.
- **Play** with the three servers already listening is `live.ps1 -ClientOnly`: only the game, against them, and a
  running game is closed first after a question (`-ClientOnly` refuses a second client). With Walk maps on it is
  `-ClientOnly -Walkmaps`, which also starts the walk-map recorder (it ends with each client). The servers are not
  rebuilt: the Gateway's edits apply by hot reload, and **Restart servers** rebuilds them for the rest. Otherwise Play
  is plain `live.ps1`: it builds, restarts the servers and starts the client, asking first if a client is running,
  because `live.ps1` closes it. A checkout whose `live.ps1` refuses `-ClientOnly -Walkmaps` (older than that hook) gets
  the full run while Walk maps is on and no recorder runs. Its tooltip says which one Play does.
- **Start servers** is `live.ps1 -NoClient`, **Stop servers** `live.ps1 -Stop -NoClient`: the servers and the walk-map
  recorder, the client staying (it drops to the login screen).
- The client row's **Start** is `live.ps1 -ClientOnly`, with the unreachable proxy the control bridge also sets for it. It
  needs the servers running, and `live.ps1` refuses a second client.
- **Stop all** is `live.ps1 -Stop` (the client, the walk-map recorder and the three servers, a watched Gateway with its
  `dotnet watch` included, then it waits until their ports are free) and the dev host the Accounts section started. The
  tray's Stop all and closing with "Yes" do the same.
- A server's **Restart** is `live.ps1 -Only <server>`. With Walk maps on, the restarted Gateway announces area loads to the recorder
  that is already running.
- **Hot reload** (shown only on older checkouts whose `live.ps1` still runs the Gateway under `dotnet watch` and declares
  `-NoHotReload`): on by default; off passes `-NoHotReload` to runs that start a Gateway. Current LocalExile restarts
  servers instead (modules and mods still hot reload), so neither the switch nor `-NoHotReload` is used there.
- The network mode is the game's own setting (`networking_type`), and there is no switch for it here: a current Gateway serves
  whichever the client picks (LocalExile #684), so a player changes it in game and enters again. Runs set no variable for it.
- Only one `live.ps1` runs at a time; the buttons wait while one does (the status strip says so). The launcher runs it with Windows PowerShell and
  turns off MSBuild's reused nodes for it, the fix the server's troubleshooting table names for a script that never
  returns. It takes the script's end from the process's exit, not from the end of its output.
- Waypoint started from a PowerShell 7 shell (a terminal, an editor's) inherits that shell's `PSModulePath`, which names
  PowerShell 7's own module folders first. Windows PowerShell, which `live.ps1` and the adapter run under, then cannot load
  its built-in modules, and a script stops at a command as plain as `Get-FileHash` ("is not recognized"). PowerShell 7 takes
  its own folders out when it starts Windows PowerShell itself, but not for a program in between, so Waypoint does the same
  for its own process at its start (`Platform.UseWindowsPowerShellModules`): PowerShell 7's user folder, its shared folder
  and the `Modules` folder beside a `pwsh` go; every other entry stays, and so everything Waypoint starts gets a path
  Windows PowerShell can use.
- The **Setup** list checks the server's one-time steps (**Guided setup** opens the Setup section): the client copy, the keys, the patched client, the gateway
  list, the extracted data, Node and ooz, whether the checkout has the launcher hooks, whether the game settings are separate
  from the normal game's, the network mode in the settings file this client really uses (on current LocalExile, Lockstep is
  preferred and "auto" picks Lockstep on localhost, while Predictive passes with a hint; on older checkouts with
  `LockstepLatency.cs`, Predictive is preferred and Lockstep/"auto" passes with a hint; on very old Predictive-only
  checkouts, anything other than Predictive fails), and
  Python with Frida. **Game data** runs `extract-data.ps1 -List` (with `-Servers` when the script has it: from LocalExile's
  database split on, the servers read the client tables from `client.db` and live.ps1 extracts only what they still read; the
  setup guide's extraction and a start from the adapter do the same).
- The services are found by process: a hot-reloaded Gateway by its own `GameServer.Gateway.exe` (rather than the
  `dotnet watch` around it), the other servers and a Gateway without hot reload by `GameServer.<Name>.dll` on a dotnet
  command line, the client by `Game.patched.exe`, the recorder by `walkmaps.py`. A port that listens without such a
  process shows as held by another program.
- Closing the window with something running asks what to do, once: keep Waypoint in the tray, exit and leave everything
  running, or stop everything (Stop all) and exit. **Remember this** saves the answer; **Settings → Window behavior** holds
  it, with **Always ask**. With nothing running the window just closes, unless the tray is the saved choice. Closing waits
  for a run that is going on.
- **Tray while the game runs** (on by default, in Settings): when a client starts, Waypoint hides in the tray, and when no
  client is left it comes back. A client that Play closes and starts again keeps it in the tray, and a window opened
  while the game already runs stays open. The tray icon's menu shows the window, stops everything or exits.
- A failure on a background thread (the process sampling, a runtime counter session, the log reading) is reported in
  Waypoint's log, never ends it: a server that `live.ps1` stops ends its counter stream anywhere, even inside
  a block. Anything that still ends the process is written to the checkout's `logs\launcher-crash.log` and to
  Waypoint's own log on disk.

### Versions

- LocalExile is the reference whatever `origin` is: a contributor's origin is their fork, which knows nothing of LocalExile's
  newer commits or pull requests. Beside a fork, Waypoint fetches LocalExile by address into `refs/launcher/upstream/*`, so no
  remote of the player's changes (the old `Wrathen/LocalExile` address counts as LocalExile). The header says how far the
  branch is from LocalExile's: "195 commit(s) behind LocalExile".
- The section lists LocalExile's branches, then, beside a fork, the fork's that LocalExile has not (a **your fork** label,
  and LocalExile's get one too), the checkout's own (a **local** label: work not pushed yet; the `pr/<n>` ones stay in the
  pull requests' list) and LocalExile's open pull requests, with their last commit or title, author, age, and a **draft** or
  **fork** label. Showing it fetches when the lists are older than five minutes; **Fetch** does at once. GitHub's API
  is used without a token (60 requests an hour), so the pull requests are read again only on Fetch or after a minute.
- **Switch** to a branch switches to the local branch of that name, moved forward to what it follows (LocalExile's, else
  origin's) when that loses nothing (a local branch with commits of its own is left as it is; one neither has is only
  switched to), or makes one from origin's, which it tracks, or from LocalExile's beside a fork. **Switch** to a pull request fetches its head (`pull/<n>/head`, from LocalExile) into the local branch `pr/<n>`,
  again on each switch and on **Update**, so a force-pushed pull request comes in whole. It refuses when `pr/<n>` has commits of the player's own: the launcher
  remembers the head it fetched last (`refs/launcher/pr/<n>`), so commits a force-push left behind are not taken for
  the player's.
- Every switch has the same guards, in this order. A pull request from a fork (or a deleted one) asks once, with the
  author's repository named: its code, `live.ps1` and the scripts included, runs on this computer with the player's
  rights. The agreed ones are kept in the settings. Uncommitted changes (the ignored `data\` and `Client\` are not
  any) are listed and stashed as `launcher: <branch> before switching to <target>`; going back to that branch offers
  them back, and **Restore stashed changes** next to the branch's name does it later. Running servers or a running game
  are stopped first (`live.ps1 -Stop` and the dev host), or a watched Gateway would rebuild halfway through. When the
  stop fails, most often because the checkout's version is older than the launcher hooks and its `live.ps1` has no
  `-Stop`, the switch asks before going on with the servers running: switching to a version that has `-Stop` is the way
  back to stopping them. A switch
  that fails puts the stashed changes back.
- Before git changes anything the saves are backed up (unless **Automatic backups** is off; when the backup fails, Waypoint
  asks). **Start with fresh saves after the next switch** then moves the saves aside and starts an empty database, for that
  one switch; they stay in the operation's folder under Waypoint's data folder, and in the backup.
- A pull request that is not in the open list can be reached by number: type it in the search box, on the pull requests'
  list, and **Switch to #n** appears. The same guards apply, and the fork question, because its author is not known.
- git, `live.ps1` and the adapter's operations never run at once: a switch takes the same lock as a `live.ps1` run, and the
  status strip says which one runs. After a switch the header's branch and the setup checks are read again, and the launcher offers Play,
  which builds the new version (`live.ps1` regenerates the game data the version's manifest changed).
- **Update** fetches and fast-forwards a branch to what it follows, and refuses when it has commits of its own; on a pull
  request it is a new fetch. Nothing is pushed: a fork's `main` stays where it is. **Back to main** switches to the default
  branch. **Clean up** deletes the `pr/<n>` branches of pull requests that are no longer open.
- git runs with `GIT_TERMINAL_PROMPT=0`: the server repository is public, and a credential prompt would hang a hidden
  process. git's output goes to the section's output and the launcher's log.

- The **Build** panel shows the commit and what each server was built from, and the Gateway's last hot reload event. **Build
  checkout** needs the servers stopped; **Reload game data** needs a client in game, and sends `/reload` (`/game_data reload`
  before the database split).

### The setup guide

With no checkout or release install, the first start opens the guide (`SetupWizard.xaml`); **Run setup guide…** on the Setup
section, or **Finish setup** on a release install's Play, opens it any time (for a folder with no game client, Finish setup first asks where the client should come from). A saved folder that is not there any more is not
a first start: Waypoint says which folder it can't find (`MissingFolderDialog`) and offers **Open** for each other folder of
the list that is there, **Find it…**, **Set up again…** (the guide) and **Close**. Nothing is changed until one is chosen,
and the missing folder stays in the list, marked **Not found**. **Skip setup** leaves it: with nothing to open on,
Waypoint still needs a checkout, so the plain chooser follows.

Its second page chooses the route. **The ready-to-play release**, the default, asks for a new or empty folder (or an existing
install), the client, and an account when the install has no saves. Its run is two steps: the zip, as an update does it, then
`LocalExile.exe setup --json`, shown by its events' stage and progress. The client is copied (`--client-mode copy`), as LocalExile's own launcher
does it; only with Developer Mode on does the page offer to link the chosen folder instead
([A client linked to the user's game](#a-client-linked-to-the-users-game)). A stop waits out a step that writes the client or the keys. A `needs-input` answer returns to the page that gives
that option, and the run starts again from where it was. **The source code** is everything below.

Until **Start setup** it only looks. It checks .NET 10, Git, Python and Node (a missing one has a button for its download page,
and **Check again** reads the PATH again, what an installer added in front, so Waypoint need not restart). Python is looked for on
PATH first and then, on Windows, through the py launcher, the installers' registry entries and python.org's default folders:
python.org's installer leaves its PATH option unticked, and `python` then answers with the Microsoft Store's shortcut, which is no
Python. A Python found that way goes first on Waypoint's own PATH, for itself and the scripts it runs (`PythonLookup`; the
player's PATH is not touched), and the line says which Python was found and where, or that the Store's shortcut answered, or that
the one on PATH is too old. The start does the same once, as do the Setup and Control sections' **Check again**, so a Python
installed while Waypoint runs counts without a restart. It lists the LocalExile checkouts it finds, or offers to
clone upstream into a new or empty folder, with the drive's free space. It lists the clients it finds (other checkouts'
`Client` folders, what the installers recorded in the registry, the default folders, a time-limited walk of the fixed drives),
and when there is none it says where it looked. A Steam install is a client like a standalone one (`ClientKind.Steam`: its game
files loose in `Bundles2`, known by `Bundles2\_.index.bin`, its executable `PathOfExileSteam.exe`; the same test as
LocalExile's `ClientFiles` and `ClientInstall`), copied and prepared the same way, for a LocalExile that runs one. Which
does is the folder's own to say (`ClientLocator.RunsSteamFiles`: its list names a Steam index); the last LocalExile made for
3.29.3b runs none, and the guide then says to update LocalExile or choose a standalone client. Steam files that are another
build's than their executable (a game update that did not finish) are warned about, not refused: LocalExile has the last word.
An Epic install, and a Steam one without its index, is listed struck out, so a player sees why theirs was passed over.
**Browse…** takes any folder. `PathOfExile.exe` has no version
resource, so a build is recognized by its SHA-256 (`ClientLocator`), and the list shows it beside the size. A build the folder's
LocalExile cannot use is refused with the reason ([Game client builds](#game-client-builds)); one Waypoint does not know is warned
about before a 70 GB copy, but not refused. For a new folder the guide sets up what the client fits: the newest LocalExile when a
3.29.3c client was found, and only when the player has nothing but 3.29.3b, the last LocalExile made for it (release v0.1.0-beta,
or a source copy on its own branch `waypoint-3.29.3b` at the head of the server's `3.29.3b` branch), with the quiet note below.
**Set up the rest now** goes on without a client. The guide itself never downloads the game: without a client, **Finish setup** on a release's Play page can get one from Steam, and so can **Game client…** in the sidebar's folder list on a source copy ([The game client from Steam](#the-game-client-from-steam)); the guide's note names the one that applies, and only where it holds (`ClientVersions.FirstDownload`; for a source copy, a list that names a build Steam can deliver).

### Game client builds

**Which client versions a LocalExile runs is that LocalExile's to say**, so that the two never disagree. A release answers
`LocalExile.exe builds --json` (from v0.5.0-beta: one `build` event per allowed build, with its version, its name, the
SHA-256 of its unpatched executable, and its Steam index and manifests), and a source copy's list is its
`src/GameServer.Core/Protocol/ClientBuilds.cs` (`LocalExileBuilds`, asked once per file and remembered until the file changes).
`ClientLocator.Supported` gives a folder's versions, newest first; the builds a list names are recognized from then on by
their executable's hash (`ClientLocator.Learn`), so a build LocalExile comes to allow shows by its version without a new
Waypoint. A LocalExile that cannot say (a release before v0.5.0-beta, an older checkout) runs the one version its
`release.json` or `scripts/release/build-release.ps1` names, and a release before the command is never asked.

LocalExile moves to a new client now and then. v0.2.0-beta moved from 3.29.3b to **3.29.3c**: a 3.29.3b client no longer logs
in to it, and v0.1.0-beta (the server's `3.29.3b` branch) is the last LocalExile for 3.29.3b. v0.5.0-beta runs **3.29.3c and
3.29.3d** side by side: a client of either fits. `ClientLocator.Builds` holds the builds Waypoint knows without asking (the
SHA-256 and size of each `PathOfExile.exe`, and for an older build its last release and commit), with a row for each
executable GGG shipped under a version's name: the 3.29.3.5 hotfix is still 3.29.3c. They serve the folders that cannot say,
and `ClientLocator.Current` names the versions the newest LocalExile runs, for a folder that has no LocalExile yet. A client
of no build that a list or a row names shows as "not a version LocalExile runs" in the setup guide, which warns before the
copy and lets the player go on. `ClientLocator.Needed` is the version a folder's client is held against: its own when its
LocalExile runs that one, and otherwise the newest it runs.

The rule: a player who has a client of a version current LocalExile runs (3.29.3c or 3.29.3d) plays on it; one who has only
3.29.3b keeps the last LocalExile for it. Waypoint
looks when a folder is about to start the game (Play, and Control's Play or Start game), and before a source copy's Start
servers, because `live.ps1` first reads the game data from the client and LocalExile refuses a client it does not run. Start
servers is not checked with **Skip data check** (nothing is read from the client then), and after a Not now it goes on and
is not asked again while Waypoint runs: the servers can run without the game, and LocalExile's own check has the last word.
A restart of one server and a stop are never checked.
When LocalExile refuses the client all the same (`ClientExtractionFailure.IsBuildRefusal`: its allowed-builds sentence in
`live.ps1`'s output, which PowerShell wraps, or a release launcher's error), the run's last line and Control's status line
say so in plain words and point to **Game client** in the folder list; a release's Play page says it under Play, with a
**Game client…** link that shows only then.
It looks at that folder's client and, when it matters, takes a quick
look (two seconds: the player's other LocalExile folders and the usual places first, a plain client before one another LocalExile
prepared) for a client of another build. Clients it merely finds are never changed. `ClientUpdate` decides:

- **A move to a found 3.29.3c client** is asked once (`ClientUpdate.AskMove`): two short lines (what happens, what Not now does),
  then a box with each folder and what happens to it (the client found: only read; the current client: replaced, with its size,
  or for a link only the link), a button to open each so the player can back it up, then **Continue** (the default) or **Not
  now**. Not now changes nothing and never updates. When the old setup still works (a folder on the 3.29.3b version with its
  3.29.3b client), the game starts on it; otherwise nothing starts and the page says so. Either way the folder is not asked again
  while Waypoint runs. Continue is kept with the client found, so the steps after LocalExile's update ask nothing and use that
  client, not a second search's; a failed update forgets it, and the next Play asks again.
- **The client is older than the folder's LocalExile, and a 3.29.3c client was found**: the old client is taken out
  (`ClientLocator.RemoveClient`: its `config.json`, which names LocalExile's own game settings, is kept in
  `data\client-config.waypoint.json` first; a linked client loses only the link and the folder it points to is never touched; a
  copy is renamed first, which fails as a whole while the game holds a file, then deleted, without following a link inside it; a
  delete cut short is finished by the next start; saves, accounts and keys in `data\` stay). A release's Play then runs
  `LocalExile.exe setup --client <found> --client-mode copy` (always a copy: a link would let LocalExile write into the player's
  own install, which the official launcher may update under it; LocalExile copies into `Client.partial`, so a stopped copy is
  resumed, never used), drops the patched executable when the source was another LocalExile's prepared client (it trusts that
  folder's keys), puts the game settings back, and only then runs the game. A checkout opens the setup guide with the found client
  chosen; the guide copies it and puts the settings back (**Bring back your game settings**).
- **The client is older and no 3.29.3c client was found**: the client stays, and Waypoint asks once whether to use the version for
  it. A checkout moves to `waypoint-3.29.3b` (`Editions.MoveToOlderAsync`: saves backed up, nothing done with changes of the
  player's own; a copy without a client then gets the older one through the guide); a release cannot go back in place (a newer
  release's modules would stay behind), so the guide sets up v0.1.0-beta in a new folder and this one stays as it is.
- **The folder's LocalExile is older than its client, or a 3.29.3c client was found for a folder still on the 3.29.3b version**:
  after the question above (or, with no client found elsewhere, one that only says LocalExile needs the update), a release updates
  itself to the newest release on the Play page (`ClientUpdate.UpdateReleaseAsync`, saves copied first when Automatic backups is
  on), then moves to the found client as above. A copy on an older version of its own goes to the newest changes
  (`Editions.MoveToNewestAsync`); any other checkout is told to update it on Versions (`ClientUpdate.HowToUpdateCopy`), since
  Waypoint moves one only on the player's word.
- **A client of no build Waypoint knows** is left to LocalExile's own check.

While a folder runs the 3.29.3b version and no 3.29.3c client is there, Play shows a quiet note (not a warning) that versions for
3.29.3b won't be offered after 3.30; it is looked for again only when the folder's LocalExile changes. A release's **Update now**
to a version for a newer client than the only one on the PC asks first, with **Keep this version** chosen (the build is read from
the release notes' "For the Path of Exile **3.29.3c** client"). The setup guide shows each client's build; a source copy that
needs 3.29.3c on a PC with only 3.29.3b can pick it, and the guide moves the copy to the version for it, while a release folder
says to go back and choose a new, empty folder for v0.1.0-beta. A new client build means a new row in `ClientLocator.Builds`, with
the old build's last release and commit.

Release files are downloaded through `GitHubDownload`: a release's download link (github.com/…/releases/download/…) that fails
with a server error or a time-out is fetched once more through GitHub's API (the release by its tag, the asset by its name, as
`application/octet-stream`). On 2026-11-08 the download links answered 504 for a long while as the API served the same files. It
serves LocalExile's updates and downloads, Waypoint's own update, and mod releases.

The run is a list of steps (`SetupSequence`): the server ports (the question on the Control section, asked first so that it does
not wait at the end of a long copy), download, copy, the extraction dependency, preparing the client, build, game data. Each
knows when it is already done or goes on from where it stopped, so **Stop**, **Try again**, **Finish later** and a guide opened
another day all come down to running the same list again.

**Stop** is always there, and closing the window is the same as pressing it. What it does depends on the step:

| Step | Stop | Next time |
|---|---|---|
| Download | ends git, removes the unfinished folder | starts over; the folder must be new or empty, so nothing of the player's is ever in it |
| Copy | stops within one 4 MB block | goes on from `name.partial`, after checking its last block against the source. A file takes its real name only when complete, and the file a layout is known by goes last (`Content.ggpk`, or a Steam install's `Bundles2\_.index.bin`), so a checkout that has it has the whole client |
| Dependency, build | ends the tool | run again |
| Keys, patching, gateway list | finishes the stage, then stops before the next: a half-written `Game.patched.exe` or `Content.ggpk` would be worse than a few seconds' wait (`RuntimeClient.Interruptible`, `stop.request` in the adapter) | goes on from what exists |
| Game data | ends the extraction | an entry is stamped only when complete, so one cut short runs again |

A prepared client from another checkout brings that checkout's `login-keys.json`, because a patched client works only with the
keys it was patched for. A checkout with keys of its own keeps them, and its client is patched again.

**A prepared client can be shared instead of copied**, which saves about 70 GB. `Client` then is a junction, made by the guide
or by hand, and that state is a normal one:

- **Sharing** is offered, on by default, and chosen first among the clients found, only for a client already prepared, because preparing changes a client and a
  player's real install must not be changed. Its keys must fit: the public key is in the patched executable as it is, so
  `ClientCopy.KeysFit` reads whether they belong together. Keys come from the client's checkout or a checkout linked to it, and
  a checkout with other keys cannot share it. When that can't be shown, the option does not appear and the copy stands.
- **A working link** is used as it is. Setup says where it leads, and Prepare client does nothing: it never writes through a
  link, because other checkouts may share the folder.
- **A link that leads nowhere**, or to a folder without a client, is replaced by the guide's copy or link. Deleting a link
  removes the link and nothing it points at. A link to a working client is never replaced, and a `Client` folder with files in
  it, such as a stopped copy, stays.

A requirement that is met shows no action, so Setup offers nothing that has nothing to do.

The player's own install is only ever read.

**LocalExile gets game settings of its own.** Retail, Steam and Epic all use `production_Config.ini` and
`production_login.credentials` in `Documents\My Games\Path of Exile`, and so does any client whose folder has no `config.json`
naming other files. A client started by LocalExile, from either a checkout or a release, starts in `Client`, so a
`config.json` there decides (`ClientSettings`):

| What Waypoint finds in `Client` | The guide |
|---|---|
| A folder of its own, naming no other file | Adds **Give LocalExile its own game settings**: `LocalExile\production_Config.ini` and `LocalExile\production_login.credentials` |
| A `config.json` naming another file | Leaves it: the player has chosen |
| A link, or a `config.json` it can't read | Asks on **Game settings**: anything else started from a linked folder would use the same settings. Leaving it changes nothing |

A new settings file starts as a copy of the shared one without its `[LOGIN]` section, or empty on a PC that never ran the game,
with `networking_type=lockstep` on current LocalExile (`networking_type=predictive` on older checkouts), the preferred mode, so the player no longer sets it by hand (they can still pick another in
game: the server follows it). A file that already exists there is
kept, with only that line changed. The shared files are only ever read. `config.json` is written last, so a stop leaves the
client as it was, and other keys in it stay; one that can't be parsed is kept as `config.json.old`.

An existing setup changes only when the player asks: Setup's **Use separate game settings…**, shown until they are separate, and
Play's card, which a Simple mode player or a release sees once (`SettingsOffer`, remembered in `GameSettingsOffered`). Either
answer ends the card, and a guide that finished with a client counts as answered. The Linux guide has no such step: a Linux
client's Documents are those of its Wine prefix. LocalExile on its own uses one per install (`data/wine-prefix`), so Waypoint
names one for everything it starts, `~/.local/share/LocalExile/wine-prefix`, through `WINEPREFIX` (`GameSettings`): every
checkout and release shares it, it outlives them, and no other Path of Exile uses it. Waypoint creates its first settings there
with the preferred Networking Mode (Lockstep on current LocalExile and releases, Predictive on older checkouts), from the install's older `data/wine-prefix` when it has one, and leaves them alone after that. A
prefix the shell names with `WINEPREFIX` is the player's, and is only read. A Gateway asked for its commands, values or crafter
data gets a temporary folder of its own: on Linux its start would otherwise delete a running Gateway's module copies.

On Linux (`src/Waypoint.Linux/Views/SetupWizard.axaml`) the guide is the same, with what running there takes. The release route
also passes through the Tools page, which lists umu-launcher (or a runner named in `Game_CLIENT_RUNNER`): `LocalExile.exe` runs
under Proton, and Next waits until it is found. The source route's tools include PowerShell 7, which runs the checkout's scripts.
The client's folder goes to `LocalExile.exe` as a `Z:\` path: Proton gives the install a drive letter of its own, so an
unqualified Unix path would land on that drive, while `Z:` is the root in every prefix.

### The game client from Steam

The official launcher only ever gives the newest game, so once the game moves on, the versions LocalExile runs can no
longer be had from it. Steam still serves them, and **Game client…** (in the sidebar's folder list; `ClientVersionsWindow`)
gets one with the user's own Steam account, for a release and for a source copy. Windows and Linux, on x64.

- **A source copy** has the same window, list and download. What came in is prepared by the adapter (`PrepareClient`, the
  setup guide's own step, which prepares either layout as the top of this file tells) where a release runs
  `LocalExile.exe setup`; when the preparation stops, the line under the list says why, and **Prepare client** on Setup
  tries again. What Waypoint keeps beside `Client` (`Clients\`, and the `.waypoint-…` folders a download, a copy or a
  removal works in) is its own, and in a checkout git would list it as new files, and a switch of the checkout, which
  stashes what is not committed, would take a client apart. So before Waypoint makes one of them there, it names them in
  the checkout's own `info/exclude` (`CheckoutIgnores`: `/Clients/` and `/.waypoint-*`), git's place for what one clone
  ignores: no commit holds it, so it stays whichever revision the copy is on, and nothing tracked is changed. A source
  copy's linked client gets no warning: that is the release launcher's, and a developer links on purpose.
- **The window is a chooser.** Any line that is not the client in use has one button, **Use this client**, and it
  always means that the folder in use will run that client: the words name what the folder in use gets, because the line
  chosen is often another folder's. It works the same for a release and a source copy, and for a folder with no client
  yet, which starts on the first client it could take. Nothing is deleted by any of it.
  - **A client the folder set aside** (`Clients\`) is swapped in at once, by two renames
    (`ClientVersions.Use`). In Advanced mode it also takes a link's place: only the link goes, once the kept client is
    there (`Use(overLink)`), and the folder it led to is not touched.
  - **A client of another folder** (**Use this client…**, in use there or kept) is asked about first, and only when the
    LocalExile of the folder in use runs it (`RunsHere`: a build it lists, a client from Steam with the index listed for
    it); otherwise the line under the list names the versions it runs. **Browse for a client…**, beside the download,
    takes a folder that is in no list the same way.
  - **The question** (`TakeAsync`) names both ends, "This client" and "The folder in use", says what becomes of the
    client in use (a copy "is kept, not deleted": it goes to `Clients\`; a link is removed and the folder it leads to is
    not changed), and gives the ways there are. Enter is Cancel.
    - **A copy**, in every mode (`ClientVersions.CopyInAsync`): made beside the client in use with the copy the setup
      guide uses (`.waypoint-copied-client`), so the client in use works meanwhile, a stop leaves what was copied and the
      same copy goes on from it. Only a whole copy is swapped in, then prepared the folder's own way (LocalExile's setup,
      or the adapter's `PrepareClient`). The folder copied from is only read; its patched executable comes along only
      with the keys it was patched for. Without the room for it the question only says so.
    - **A link**, in Advanced mode only (`ClientVersions.LinkAsync`): Simple mode never links. The client in use is
      set aside first and comes back if the link cannot be made. A game folder of the user's own, for a release, is
      linked by LocalExile itself (`LocalExile.exe setup --client <folder> --client-mode link`, its developers' option,
      which checks the folder, prepares it and warns), and its refusal is shown in its own words. A client another
      LocalExile uses, and any client for a source copy, must be prepared for this folder's login keys already
      (`ClientCopy.SharedKeys`, as when the setup guide shares one), because Waypoint never changes a linked client and
      LocalExile would patch it for the wrong keys; where it is not, the question says that a link is not possible here.
      A client another folder only keeps, and one the link in use already leads to, has no link either.
  - **Make a copy…** on a linked client in use changes how the same client is held: the copy `OwnClient` makes
    ([A client linked to the user's game](#a-client-linked-to-the-users-game)), beside the link, which works until the
    copy is whole, with the folder it leads to only read. A release's link to the user's own game folder has it in every
    mode, on its Play page; Advanced mode adds a source copy's link and a link to another LocalExile's client
    (`OwnClient.Check(folder, shared: true)`), copied from this window with its own progress and **Stop**.
- **A client that is no version this LocalExile runs** (none of the builds it lists; for a LocalExile with no list, a
  version it does not name) says "does not fit this LocalExile" on its line, and the line under the list names the versions
  it runs. When a quick look finds a client that fits on this PC (`ClientUpdate.Check`, as before a Play), that line says
  where, and **Use another client…** is the primary button: the window closes and the move a Play would make is carried out
  with nothing started after it (`ControlTab.MoveClientAsync` on a source copy, where the setup guide brings the client;
  `InstallTab.MoveClientAsync` on a release, where LocalExile's own setup copies it in). Its question names both folders.
- **The window says little by itself.** Its title and its list carry what it is; no sentence explains it. A button
  beside the list shows only for the line it applies to; the one button that is the likely next step has the primary
  style (`Enable`, `Lead`: the chosen line's own action when it can run, else **Make a copy…** on a release linked to the user's own game, else **Download a
  version…**, and **Close** after a download that ended ready to play); a sentence appears only where something is
  blocked or not safe, or when a thing happens. Its English is short, whole sentences, so that it translates cleanly.
- **The list** is the game clients this PC has for LocalExile, drawn as the sidebar's folder list draws its folders. The
  clients of the folder in use come first: the one it uses (`Client\`, marked **In use**) and those it set aside
  (`Clients\`). Those of the other LocalExile folders Waypoint knows (`FolderList`) follow under **Other folders**,
  quieter, each with its folder's title. A line is the version (with LocalExile's own name for the build only where the
  version is several builds: 3.29.3c has a release and the 3.29.3.5 hotfix), then **Steam version** or **Standalone
  version** (`ClientVersions.FilesOf`) and what is particular about it (a kept one's size, half-way, linked), then where
  it is. The path keeps its end and loses its start behind dots when the line is too narrow (`PathLine`); the tooltip
  has all of it and the build's name. A folder with no client says so in the list's first line.
  Only the folder in use is changed here: **Use this client** brings a kept one back by two renames, **Delete this
  copy…** deletes a kept one (a deletion that was cut short is finished when the window opens,
  `ClientVersions.FinishDeletes`), and a client of another folder is only read (**Use this client…** above, and **Open
  folder**). Nothing here runs while the game or a server
  does: the window says so on a line above the list.
  - **A linked client** is shown where it is used, as the link and then where it leads. One that leads to another
    LocalExile folder's `Client` reads "shares another LocalExile folder's client"; one that leads to a game folder
    outside LocalExile (`OwnClient.InLocalExile` says which) reads "linked to a game folder", and for the folder in use
    the line under the list is LocalExile's warning and **Make a copy…** is the primary button: the Play page's own copy
    ([A client linked to the user's game](#a-client-linked-to-the-users-game)). A linked `Client` is never downloaded
    over (the download button's tooltip says why it is off), and outside Advanced mode a kept one does not take its place.
  - **A client half-way to another version** (it carries `.waypoint-switching`) says so on its line, in the warning
    colour for the folder in use. The one in use is finished by **Finish the switch**. A kept copy in that state cannot
    be used; **Finish this copy** makes it whole where it is, as the build it was on its way to
    (`ClientVersions.FinishKeptAsync`: Steam sends what is missing, the copy is checked as a client in use is, the mark
    goes and the folder takes that version's name). When Steam cannot deliver that build for this LocalExile it can only
    be deleted, and when the list could not be read the window says that instead. Current Waypoint never sets a half-way
    client aside; this is for one that got there another way.
- **Download a version…** is apart from the list, as setting up a new copy is apart from the sidebar's folders. It opens
  the builds the folder's LocalExile lists that Steam can deliver and the folder does not hold (`ClientVersions.Offered`;
  which versions, and Steam's app, depots and manifests for each, are LocalExile's to say: `LocalExile.exe builds`,
  [Game client builds](#game-client-builds)), newest first, each with LocalExile's name for it, and the one chosen is
  downloaded into the folder in use. Enter in that list is Cancel. Beside the button a note shows only when there is a
  reason it is off (a LocalExile that lists nothing, a folder that already has every version, a PC the tool does not
  run on) or something a download will go on from (what an unfinished one left). A LocalExile that failed to answer is
  asked once more when the window opens (`LocalExileBuilds.Of(folder, again: true)`, at most every half minute, never
  from the UI thread).
- **From Finish setup.** A release folder with no game client, in use or kept, has nothing to finish setup with. Its
  Play page says "No game client in this folder yet.", and **Finish setup** asks where the client should come from:
  **Download from Steam** (the question names the version: the newest its LocalExile lists that Steam can deliver,
  `ClientVersions.Newest`), **Use a client on this PC** (the setup guide, as before) or Cancel. The download opens this window
  and starts at once (`downloadNewest`): the sign-in when there is none, then the question with the size, which Enter
  cancels. When the client is there and the folder still needs an account, the guide opens next. A LocalExile that
  lists nothing (before v0.5.0-beta), and a Waypoint that cannot run the tool, go to the guide as before.

- **The tool.** Waypoint does not speak to Steam itself: it runs [DepotDownloader](https://github.com/SteamRE/DepotDownloader)
  (GPL-2.0), a program of its own (`DepotTool`, `SteamDownload` in `src/Launcher.Core/SteamDownload.cs`). A released
  `Waypoint.exe` carries the tool's official release for Windows x64, unchanged, and the AppImage its release for Linux x64
  (`DepotTool.For`), so that a user's Waypoint downloads no tool: `tools/Get-DepotDownloader.ps1` (with `-Linux` for the
  Linux one) fetches it when Waypoint is built and holds it to its SHA-256, the project embeds the zip when it is there, and
  the release workflow runs the script and attaches the tool's source beside `Waypoint.exe` and the AppImage
  ([THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)). The first time it is needed it is unpacked into
  `%LOCALAPPDATA%\Waypoint\tools\DepotDownloader` (`~/.local/share/Waypoint/tools/DepotDownloader` on Linux, where it is
  then made executable), checked against the same SHA-256. A Waypoint built without the zip
  fetches that release then. Neither Steam nor SteamCMD has to be on the PC.
- **The sign-in.** Steam's anonymous account cannot fetch the game, so the user signs in once, with an account that has
  Path of Exile in its library. There is no sign-in button in the window: a download signs in when it needs to. That is
  the tool's own QR sign-in: Waypoint draws the code the tool prints (`SteamSignInWindow`), the user scans it with the
  Steam mobile app and approves, and the picture follows when Steam changes the code. The tool gives up after about two
  minutes without an approval: the window then says so and offers **New code**. **Sign in with a password…** in that
  window (Windows only: Linux has no one way to open the tool's console window) is for someone without the app: Waypoint asks only the account's name, and the tool asks for the password and
  the Steam Guard code in a console window of its own, which stays open after a failure. Either way Waypoint sees no
  password and no token: the tool keeps the sign-in (in the user's isolated storage, by where the tool runs from,
  which is why its folder has no version in its name), and Waypoint keeps the account's name (`Settings.SteamAccount`),
  which names that sign-in on later runs and is shown at the foot of the window once there is one, with **Forget the
  sign-in**, which drops the name.
  When Steam no longer takes the remembered sign-in, the next download asks again. A log never gets the code or the name.
- **Getting a version.** Waypoint first asks Steam how large the build is (its manifests, a few seconds). A folder with no
  client downloads it whole. A folder that has one is asked how to move, each time (`SwitchWay`), with only the ways the
  drive has room for. The question's title names the build; its text gives the size (when the whole build is
  downloaded) and the free room, then one line a way, which says what that way costs:
  - **Update in place**: the one client is brought to the other version where it is. Only what differs is downloaded and
    it needs no more room, but the version it was is gone. The client carries `.waypoint-switching` (the version and
    the build's executable hash) until it is whole: Play starts nothing on it meanwhile, and **Finish the switch** on its
    line, or the same download again, finishes it. A client half-way is only ever made whole where it is, whichever
    build is asked for: it is never set aside or copied.
  - **Keep both**: the client in use is set aside in the folder's `Clients\<version>` and the other version takes its
    place. With a client from Steam in use, the new one starts as a copy of it, so only what differs is downloaded; it
    needs the room of both.
  - A standalone client (`Content.ggpk`) shares nothing with Steam's files: the version is downloaded whole either way,
    and **Replace** deletes the standalone one once the new client is in place. Steam cannot bring a standalone client
    back, so **Keep both** is the first button there. Enter and Esc are always Cancel.
  - **Settings → Game client versions** makes one way the way every time (`Settings.ClientSwitch`); a way the drive has
    no room for is asked about instead, and so is a standalone client under "always update in place", because it would
    be deleted for good.
  Everything but an update in place is made ready in `.waypoint-next-client`, beside a client that goes on working, and
  only a whole build is swapped in (its executable is the build's, and its `Bundles2\_.index.bin` has the hash LocalExile
  lists); a rename that fails puts the old client back. **Stop** keeps what was fetched, and the next try goes on from it:
  the window says how much is there, and it counts as room the next try does not need again (the question still gives
  the drive's own free space). Updating a client from Steam in place needs no second folder and removes what one was
  begun in, which the question says on that way's line.
- **Afterwards** Waypoint runs `LocalExile.exe setup`, which makes `Game.exe` and the copy patched for the folder's keys
  from the client that came in (Waypoint removes the ones made for the build before it, and the client's `config.json`,
  which names LocalExile's own game settings, goes with it). A folder that still needs an account is finished from Play.
- **Kept versions.** `Client` is all LocalExile ever looks at; `Clients\` is Waypoint's own. **Use this client** on a kept
  one swaps it with the one in use, two renames and no download, with what LocalExile prepared for it still there.
  **Delete this copy…** asks first.

### A client linked to the user's game

LocalExile's launcher always copies the client. Its `--client-mode link` makes `Client` a link to the folder it was given
instead; that is for developers, and neither `LocalExile.exe` nor Waypoint offers it to anyone else. A release linked to the
user's own Path of Exile folder runs from it: LocalExile writes `Game.exe`, `Game.patched.exe` and the login list there, and
the game data is shared, so a game update in that folder can break the install. Waypoint follows LocalExile in each part:

- **The setup guide** offers "For developers: use this folder itself instead of a copy" on a release's client page only with
  Developer Mode on, with what it risks, and passes `--client-mode link` for it.
- **The warning.** LocalExile warns at every start when `Client` is a link to anything but another LocalExile's `Client`
  (the folder above it holds a `GameServer.slnx` or a `release.json`). Waypoint tells such a link by the same test
  (`OwnClient.Check`) and shows the same words on the release's Play page (`OwnClient.Notice`), and LocalExile's own warning
  is in the run's output. Nothing is refused, and Play starts the game as before. A source copy is not looked at; in
  Advanced mode the Game client window still offers its link a copy ([The game client from Steam](#the-game-client-from-steam)).
- **Make a copy…**, under that line, is the way out LocalExile's warning names, done safely (`OwnClient`,
  `src/Launcher.Core/OwnClient.cs`). It asks first: a box with both folders (the user's: only read; the copy and its size),
  **Copy now**, **Open folder** and **Cancel**. Enter and Esc press Cancel, so a box that opens while its user types cannot
  start the copy by accident. Without the room for the copy (what is left to copy and 2 GB more) the box only says so, with
  the two numbers.
  - **The copy** goes into `.waypoint-new-client` beside the link, with the resumable copy the guide uses, the patched
    executable included (it was patched for this folder's keys, and `IsSetUp` needs it). The link keeps working meanwhile.
    The page shows the progress and **Stop the copy**; a stop or a failure leaves the release as it was, and the next try
    goes on from what was copied. A file an earlier try copied counts only while it still has the size and time of the one
    in the user's folder.
  - **The swap** happens only for a copy that is whole and matches the user's folder as it is then (every file's size and
    time, and the build): `.waypoint-complete` is written into it, the link is set aside as `.waypoint-old-link` (a rename,
    so it can be put back; on Linux the link is removed and made again if needed), the copy is renamed to `Client`, and the
    link is removed, which removes nothing it leads to. A rename that fails puts the link back. A move cut short between
    those steps is finished when Waypoint next opens the folder (`OwnClient.Finish`, before the page decides whether the
    release is set up), forward when the copy is whole and back to the link otherwise. A `Client` that is a folder of its
    own is never replaced.
  - **Afterwards** a box names the files LocalExile left in the user's folder, for the user to delete (`Game.exe`,
    `Game.patched.exe`, and `config.json` only when it is the one naming LocalExile's own settings). Waypoint deletes
    nothing there and does not put that folder's login list back.
  - A copy begun for a link that is gone since is removed (`OwnClient.Discard`): only Waypoint's own folder, and never
    while `Client` is a link.

### Setup

The requirements come from the adapter's inspection, each with what to do about it. **Prepare client** creates what is
missing from the client copy and keeps what exists (keys, `Game.patched.exe`), and sets the copy's gateway list to localhost.
**Install dependency** is `npm ci` in `Tools/ooz`. Both want the game and the servers stopped. Each step shows its
instructions first. The **Python** requirement runs the Python the extraction would use (the checkout's `.venv`, else the one on
PATH) and wants a 3.9 or newer, so the Microsoft Store's python shortcut does not count.

Frida is optional for ordinary play. On Windows, direct console commands and game status, walk maps, live mod
controls and game-data reload offer **Install Frida** when their Python cannot load it. Declining leaves the requested action
unstarted; Console keeps the unsent text. A queued mod build ends when preparation is declined or fails; only a busy
workspace is retried, so **Not now** does not reopen the prompt. Installation uses the checkout's `.venv`, shows output in
the requesting tool and Logs, and verifies that Frida loads before continuing. It shares the checkout lock with other operations and changes no global
Python packages. On Linux walk maps need no Frida package: `live.ps1 -Walkmaps` builds LocalExile's Proton recorder itself
([Linux](#linux)). The console's commands and game status explain there that they are unavailable, and nothing is offered to
install for them.

### Mods

Official mod names, summaries and setting labels follow Settings → Language in Browse, My Mods and mod details.
Installed mods also use those display names in league controls and mod dialogs. A mod description or setting without an
entry in Waypoint's language catalog is shown as supplied by the mod. The names of saved settings stay the same.
The catalog includes the official mods for LocalExile 0.7.1-beta, including Crucible and Prestige.

Mods, Modules and Leagues share the same title hierarchy, themed cards, badges, icon frames, refresh position and settings
footer. The info button beside each title explains their relationship: Mods installs add-ons for the checkout, Modules
configures shared gameplay systems, and Leagues chooses the modules used by each player-facing flag and linked mode.
The explanation opens on demand so it does not crowd the working area.

Laid out like an addon manager, with **My Mods** and **Browse** beside Refresh and **Open folder** (the section has no
heading of its own). Both lists use themed cards with small semantic icons, clear names, descriptions and quiet
author/type metadata. Installed manifest names take precedence; repository names and descriptions fill missing metadata
without changing mod IDs or operation targets. An `icon.png` in a mod's folder (a PNG of at most 1 MB and 1024 pixels a
side) replaces its symbol in both lists and on its page: the installed mod's, or its source project's, then its
repository's (`mods/<id>/icon.png`, needing no field in `mods.json`), which Waypoint keeps in `mod-icons\` of its data
folder and refreshes each time it reads the repository. A mod without a usable one keeps its symbol; unknown mods use a
puzzle icon. Each column's heading is a button: a click
sorts the list by that column (My Mods: Use, Mod, Client version, Action; Browse: Mod, Client version, Package status,
Action), a second click reverses it, and an arrow marks the column in use. An **Update** button is green wherever it shows
(a row, Update all, a mod's page), and its tooltip in My Mods names the version change.

**Client version** shows the LocalExile versions a mod declares it works with (`compatibleClientVersions` in its
`mod.json`, carried into the repository's `mods.json`; an installed mod whose own manifest has none shows its repository's),
in place of the mod's own version. Waypoint compares them with the checkout's LocalExile version: a release's
`release.json`, a source checkout's newest version tag (`git describe --tags --abbrev=0 --match v[0-9]*`), read again when
the section opens and on Refresh. A mod whose list does not hold that version gets a yellow exclamation mark (its tooltip
names both) in My Mods, Browse and on its page. It can still be installed, updated or built, after "This mod is
incompatible with your client version: … Are you sure you want to install it?". A mod that declares no versions, or a
checkout whose version cannot be read, is not judged. Search also finds the displayed repository metadata; the installed count reflects its filter. **Details** or the name opens
the mod page, while package actions and progress stay on the row. Unmatched installed packages are labelled **Installed**,
not assumed **Up to date** without repository evidence. **Open folder**, Refresh, and the rarer **More** tools stay available.

**My Mods** lists the installed mods (from the manifests under
`Mods/Binaries` and `Mods/Source`, script mods included: loose `.cs` files in `Mods/Binaries/<id>/`) with their client
versions and author; the Action column says what it needs (Update, Build, Reinstall) or that it is up to date. A mod whose
`depends` names something that is neither another usable mod nor one of the checkout's modules (`Modules/**/module.json`,
by its exact id, as the Gateway resolves it) is **Dependency blocked**, with what it needs; `"Game"`, the Game module,
counts as there (`ModCatalog.ModuleIds`). A row's check box turns the mod on or off at once: Waypoint rewrites
the server's `mod-state.txt` (no backup, no client), which a stopped Gateway reads at its next start and a running one
applies within a second (LocalExile since 2026-11-07; an older Gateway applies it at its next start). While Gateway runs,
Windows and Linux show a restart notice when the checkout's source does not identify the live-choice hook; release installs
also show the notice because they have no source to verify. The checkbox represents the saved choice, not proof of a live
load. A league's mod (`mod.json` `"leagues": "listed"`; LocalExile's mod guide, "Leagues") has the tag **League content** on its
page, and **Adds league …** for each league in its `Leagues/` folder; Browse takes the tag from the index's `leagues`. One
that no league lists is not a failure: its row says **No league uses it** and offers no Reinstall. The servers read a
mod's leagues and world data, and which leagues list a mod, only when they start: after such a mod is installed, updated,
uninstalled or switched while they run, the notice says to restart them, until they stop. A switch holds the workspace lock and is refused while another operation holds it. A program that is no LocalExile
server holding one of the servers' ports (Steam's helper on 8080, say) does not block mod changes, nor Modules, Leagues
or Accounts: it blocks only a start, and the message names it. **Update** and
**Update all** appear when the confirmed repository has a newer version. The ⋮ menu holds the rarer tools: Install from folder…,
Build all mods, Check live status (Python with Frida), Gateway log, the operation log, and the backup choice.

The community catalogue v1 reader in Launcher.Core is offline only. Its [example snapshot](../tests/Waypoint.Tests/Catalogue/catalogue.json)
and [invalid cases](../tests/Waypoint.Tests/Catalogue/rejections.json) mirror LocalExile/Archives under catalogue/examples/.
Run the Archives fixture comparison when updating either file. The feed carries release IDs and digests, never install instructions.
The reader keeps publishers separate by repository ID and mod ID. It does not change Browse or update selection.

**Browse** reads a repository's `mods.json` index (the official one is `LocalExile/LocalExile-Mods`; others are added
from its ⋮ menu by URL and get a trust warning) and its GitHub releases. **Install** and **Update** prefer a release asset
`<id>-<version>.zip` from the tag `<id>-v<version>`, checked against its SHA-256; a mod without a release is
installed as source (a source checkout only, after asking) and built when the player presses **Build** in My Mods,
which needs the .NET 10 SDK. Downloads are staged in Waypoint's `mod-downloads` folder. Install and settings-save paths
are checked using the platform's separators and path casing; sibling directories and parent traversal are refused.

**Update sources.** My Mods shows the GitHub publisher, repository and branch or release channel separately from the credited
author. Browse keeps different publishers separate even when they use the same mod ID. A repository URL takes stable releases
first. An explicit branch URL (including /tree/main) selects its own source, including scripts.
Refresh resolves GitHub renames by repository and owner ID. Removing a repository leaves installed files and
settings alone. A missing, private or unverifiable repository pauses updates. Add it back and refresh to resume.

For an existing mod with no verified source, open **Browse**, select the repository, search for the mod ID and
click **Source…**. Check the owner, repository, branch and numeric IDs before choosing **Use this source**.
This only selects future updates. It does not download, enable or replace the mod. Another publisher or branch
cannot install into the same slot. Uninstall first to switch to an unrelated source or to replace it from a folder.
A transfer, reused name or change to the installed release or asset requires review in Browse. The official
shortcut accepts only the original LocalExile repository and owner. Dependencies remain informational.
Update all, Versions and Reinstall use the same source checks. Disabled choices and data/mods settings survive updates.

Each mod in **Browse** shows the total downloads of its release ZIPs from the selected repository. A mod's page also
shows the repository total when opened from **My Mods** or **Browse**. Open **Versions** for a count beside each release.
GitHub counts downloads made through Waypoint or directly from the release, including repeat downloads and updates.
Source installs and local folder copies bypass those ZIPs.
**Refresh** updates the counts. If release history or a ZIP's count is unavailable, Waypoint leaves the total blank
and still shows the counts it has for individual versions. A refresh reads up to 50 pages of 100 releases per repository
within the 30-second release request timeout.

Each install, build or uninstall shows on its mod's row in place of the button: a box that fills with the download,
then "Installing…", "Building…" or "Uninstalling…"; then the row shows the mod's state again (Up to date, as text, once it is built). Several can start at once (Update all
starts every update): downloads run side by side, and the checkout operations wait their turn, since the adapter runs
one at a time. Installs, uninstalls and builds waiting together run as one operation of their kind: one save backup, and the builds
in parallel. A failed one opens the operation log.

Mod names, descriptions and settings labels use the selected interface language when a translation exists. Search
matches both the manifest text and its translation. Clicking a row opens the mod's page: its README (Overview,
drawn as GitHub-flavoured Markdown with Markdig; images show their alt text, HTML is left out, relative links open
the mod's folder on GitHub), its shared settings editor
(all declared types below; written to `data/mods/<id>.json`, which holds only what differs from the defaults,
and a running Gateway reloads the mod), and its releases (Versions, each installable). The page scrolls as one, its heading
and tabs with it; the back button stays above it, and the settings' Save bar below it on the Settings tab. Right-clicking a
row shows its actions; **Uninstall** asks first. Waypoint archives replaced or uninstalled files in `Mods/.replaced/<stamp>/`.
With a custom mod folder, server files go to `.replaced/<stamp>/` inside that folder. Removed client files go to
`Mods/.replaced/<stamp>/`. Waypoint leaves linked client folders untouched. The confirmation shows the recovery locations.

The mod page shows both the mod's versions (installed and latest, not repeated when identical) and its client versions,
with the incompatibility warning under them when there is one. A checked enable box or a successful build is never
presented as a live load; **Check live status** stays in My Mods' ⋮ menu. An up-to-date package is text rather than a
disabled action button.

**Settings** remains visible so an uninstalled mod, an installed package without a declaration, a release without support,
an empty declaration and a read/validation failure each have an explanation. Missing declarations do not imply that the mod
has no separate configuration files. Save, Discard and Reset stay below the scrolling form. Save requires an edited form
and the existing operation capability; refresh preserves an unsaved form for the same installed mod. Release settings
show no editor and no save/reset actions. Error details expand on demand. These are presentation changes over the same
validated settings writer, backup, expected-hash checks and serialized operations.

A release from v0.2.0-beta on is made for downloadable mods (it ships an empty `Mods\Binaries\` for Waypoint to fill):
Install, Update, Uninstall and settings editing work there as in a source checkout, from a mod's release (a release cannot
build a project from source). An older release (v0.1.0-beta, or one whose `release.json` has no readable version) keeps
the mods it shipped with, built for the older mod API: Waypoint leaves its saved mod switches available (the server
applies them at its next start) but disables install, update, uninstall and settings editing there
(`Repo.LegacyReleaseMods`). This is checked in the adapter (`Test-LegacyReleaseMods`) as well as in the interface. Modules and Leagues are listed in both modes, and a release from
v0.2.0-beta on takes their changes too: which modules a league uses, and module and league settings. Those are its user's
own files under `data\` (`data\league-modules.json`, `data\modules\`, `data\leagues\`), which the release's servers read
from its folder and which no update of a release touches. A release has no source to look for a hook in, so what it takes
follows from its version, as for its mods (`Get-ContentEnvironment`, `Test-LegacyReleaseMods`): an older release, or one
whose version can't be read, stays read-only. A league can be made on such a release too: it ships its leagues as source
with the compiler that builds them at each start, and an update writes only the files of its zip, so a new league's folder
is left alone. The leagues that came with the release are the release's own files, which an update writes over: only a
league made in Waypoint is hidden or shown there (`ContentEnvironment.ShippedLeaguesFixed`).

v0.2.0-beta and v0.2.1-beta take downloaded mods but cannot load the compiled ones: their `GameServer.Modding.dll` carries
the release's version (0.2.x), the mods of LocalExile-Mods are built for 1.0.0.0, and the server reports "Could not load
file or assembly 'GameServer.Modding, Version=1.0.0.0'" (fixed in LocalExile #762, first released as v0.2.2-beta). On
those two the Mods section only warns, above its other notices, that the release has this bug and that updating LocalExile
fixes it (`Repo.ReleaseModsMayNotLoad`). Nothing is refused: a player can still uninstall a mod there, and a script mod
is compiled by the server itself.

### Modules and Leagues

**Modules** lists gameplay systems from the selected checkout's `Modules/`, without loading server assemblies. Select one
to see its dependencies, the leagues using it and its settings. **Manage in Leagues** opens Leagues. Module
settings are shared by every league using that module, rather than being separate per league.

The module navigator uses the same selectable cards and icon defaults as the module rows in Leagues. **Find a module**
searches the translated and original names and descriptions, plus the module ID and path. The packaged language resources
cover the shipped modules and their settings. The count and empty state reflect the filter. Filtering preserves the
current form while its module still matches, and asks before discarding an unsaved form if the filter would switch modules.
The selected module has a clear heading and icon, a **Shared settings** card, **League usage**, and collapsible dependencies.
Modules with settings show that card first. **Settings not exposed to Waypoint** means there is no declaration for the
launcher; separate module configuration files may still exist. **Settings support unavailable** means a declaration exists
but the selected LocalExile version lacks the supported shared-settings hook. **No editable settings** is shown only when
a declaration loads successfully and is empty. **Settings could not be loaded** identifies a reading or validation failure
inside the settings card, with expandable error details and a Refresh suggestion. These states never enable save/reset.
League usage counts definitions, including linked modes, rather than claiming they are separate player flags. The first
five names are visible and the remaining definitions expand on demand. Save and Discard stay in the fixed footer.

**Choose icon…** opens a shared library of 184 symbols with search and category filters, covering existing and possible
future modules (combat, magic, loot, crafting, exploration, encounters, progression, companions, nature, building and
administration). All 24 known modules have distinct defaults; the seven original distinctive icons are retained. Unknown
modules use the generic modules icon until the player chooses another. **Apply** changes that module's icon throughout
Modules and Leagues immediately, without rebuilding or discarding an unsaved settings form. **Cancel** keeps the previous
choice; **Use module default** selects its default for review before Apply. Icons use theme resources in both front ends.
The preference is scoped by checkout and module ID and saved only in Waypoint's settings, never in module manifests,
league choices or the client. Existing releases keep their capability guards, and icon selection does not enable editing
unsupported gameplay settings.

The **Global mods** summary stays above the league workspace while switching flags or modes. It lists the checkout's
saved enabled mod names (up to three, with the full list in its tooltip), separately from the last-checked live load count.
It holds the mods of every league; a league's mod is in the leagues' lists (below).
Saved choices never imply a successful live load. An unavailable/not-checked report is identified explicitly; an existing
report is always labelled **Last checked**, even if the server has since stopped or restarted. The summary never runs a
live inspection itself. **Manage in Mods** opens Mods without changing league choices.
Mods apply across all leagues, so the summary is not repeated inside individual league cards. Refresh or a workspace
inspection updates the summary without rebuilding an unsaved league form. Existing release/capability guards still apply.

**Leagues** lists the separate flags declared for the game's character-creation screen. Only explicit `entryOf` / `entryKind`
links make another definition a mode option on that flag. Sharing a game base, migration destination or Hardcore death
destination never merges flags: Hardcore Allflame remains separate from Allflame when its definition has no `entryOf`.
The flag count and order follow the checkout's startup catalogue (Standard first). Known league names and descriptions
follow Waypoint's language on flag cards, mode links, module usage lists and the turned-off league controls. Saved
choices and links keep the original league names. Custom leagues made in Waypoint retain the text you entered.
Names and descriptions come from the
definitions; a description beginning with `#` is identified as a game text key rather than pretending to resolve client text.
The list uses selectable flag tiles with the native Standard/Hardcore banner artwork when it can be verified from the
selected client. The flag image is literal; surrounding controls do not attempt to copy the whole character-creation screen.
This is not a query of a running server's cached catalogue.

Artwork is read through the checkout's already-built `PoEDataExtractor cat` tool, never through a build or a server/client
launch. The optional reader needs Python with Pillow and the checkout's existing Node/ooz dependency. It validates the known
banner-selection contract, reads `LeagueFlag.datc64` and the atlas, resolves explicit selectors or the native generic fallback,
and crops the inclusive sprite rectangle from the DDS texture. Thus a custom league uses the same generic flag the client
would use, rather than invented art. Unsupported contracts or unavailable tools show an explicitly labelled placeholder.
No dependency is installed automatically. Extracted artwork stays in Waypoint's `league-art` cache, outside its source;
the client GGPK is only read. Cache identity includes client size/time, the presentation contract, helper and decoder version;
the reader rejects a changing client and rechecks cached image hashes.

The selected flag has a distinct heading and banner; secondary text is muted, and module rows use small consistent icons
with separate selection/required states. Neutral badges avoid competing status colours. **League settings** is
expandable so the flag and gameplay modules remain the main focus. Save/Discard stay in a fixed footer.

The flag's gear button opens **League settings → Flag appearance in Waypoint**. Automatic uses the theme accent for normal
flags and theme red for Hardcore. Theme accent, theme red, neutral and a custom colour are available per flag and checkout.
These personal choices apply immediately and are stored only in Waypoint's settings, not league manifests. They colour the
frame/fallback emblem, never tint the original artwork or affect the game. Frames adapt for contrast, grayscale and Windows
High Contrast; theme changes update them without dropping a draft. In-game artwork editing remains separate future work.

Select a flag, expand **League settings**, then choose **Game mode** to manage its default or an explicitly linked combination. **In-game mode links
and combinations** shows each exact checkbox path and destination league, including nested SSF/Hardcore/Ruthless links.
Hardcore or SSF already fixed on a separate flag does not become an invented checkbox. **Show hidden definitions** exposes
hidden/ended/unloaded cards and modes for inspection, clearly marked **not shown**; broken, cyclic or ambiguous links never
appear as selectable player modes. Unlinked modes are labelled as definitions, not invented flags. A mode with a hidden
ancestor is not offered as reachable. The default list includes only offered flags and reachable modes; editing compatibility
families remain a separate safety concern and never determine the player-facing grouping.

Modes stay separate internally for characters, stashes and death rules. Choosing a mode here browses that existing variant;
it does not convert any characters. The Game module is required; saving refuses
missing dependencies and modules. Ended and non-playable leagues are read-only. Hidden leagues remain configurable and usable as templates; hiding affects only creation availability. Choices are saved
in the user's `data/league-modules.json` overrides (or the selected profile's `Game_LEAGUE_MODULES` path), preserving other
leagues and leaving shipped manifests unchanged. Auth and Gateway read these choices at startup: Waypoint says to restart
the servers when ready and never restarts them automatically. Existing characters stay in their league. Deleting or
migrating leagues is not part of these controls.

The module list appears below the mode selector. **Find a module** searches names, IDs and descriptions without changing
the selection. Required modules stay readable and cannot be disabled; what can't be turned on for the league is grouped
under **Unavailable modules**.

**Which modules a league can have** follows LocalExile's own rules, in the interface (`GameSystems.ValidateComposition`)
and again in the adapter (`LeagueData.py`, `validate_modules`). LocalExile says that a module has no knowledge of leagues
and that any league can list it, so an installed module is a box to tick for every league that can be edited: a core
module the league does not ship with (the Currency Exchange in an SSF or a Ruthless league), another league's mod (the
Phrecia ascendancies), and an add-on. What stays:

- **The game and dependencies.** `Core/Game` cannot be removed, and what a module needs has to be on, as LocalExile itself
  requires.
- **A league's own bundle asks first** (`BundleModules`, `BundleLeftOut`): the modules outside `Core/` that its shipped
  list names, such as Ruthless in a Ruthless league. LocalExile loads the league without them and keeps its saved data,
  so they are boxes like any other. Once one is unticked, the line under the list says that the league will run without
  the rules or content it is named for, that its characters stay as they are and that it can be turned back on; the
  question before saving says it again, as a warning. A league made from one says the same about the new league. A
  module someone added by hand to a shipped list counts as part of that league's bundle, since nothing tells the two
  apart: it gets the same warning and can be unticked. Only the game is **Required** and locked.
- **A module made for an isolated league stays in isolated leagues** (`IsolatedModule`, `Isolated`). A league is isolated
  when its parents lead to Void, so nothing of it reaches Standard: Survivors is one, and so is every league made in
  Waypoint. A module or mod LocalExile ships only in such leagues (the survivors mod: a run starts by itself, refuses
  ordinary exits and hands out rewards) shows as **For isolated leagues only** in a league that leads to Standard.
- **The rules of a game mode go with that mode** (`ModeOf`, `ModeFits`, `RulesOnly`). A module that LocalExile ships
  only in leagues of one `form` is that mode's rules: the Ruthless module, which the eight leagues of the form
  `ruthless` list and no other. Nothing names the module or the mode; the league files say it, and once a league
  LocalExile ships in another mode lists the module, it is a module like any other. LocalExile takes a league's rules
  whole from one module, so turning it on changes every rule of the mode for every character of the league, and the
  rest of the mode does not come with it: the mode's own versions of skills, vendors and quest rewards belong to the
  league's definition (`dataSet`), and the game shows the league by its `form`. So:
  - in a league of that mode it is the league's own bundle, as above;
  - the leagues LocalExile ships in another mode (Standard, Allflame and their Hardcore and SSF versions, and the leagues
    a mod brings, such as Phrecia and Survivors) do not get it: they have their own versions in that mode. It shows under **Unavailable modules** as
    **Rules of a game mode**, and its tooltip names the flags a new league can start from to have it (`ModeStarts`);
  - a league made in Waypoint can have it when the game base it was made on has that mode: one that starts from
    Standard, Allflame or Phrecia, not one that starts from Survivors, whose own base has no league of that mode. Once
    the box is ticked, the line under the list and the question before saving say that the league gets that mode's
    rules, for every character in it, without that mode's own skills, vendors and quest rewards, and that the game
    still shows the league as it is. A new league says the same, and where its starting flag has a league of that
    mode, that the whole mode is a choice of the first step (**Game mode**). There it is an extra and not part of the
    league's bundle: unticking it takes it back without a question;
  - one that is already on where it does not fit (a hand edit of `data/league-modules.json`) stays ticked until its
    user unticks it, and other changes still save. It cannot be turned on anew there.
- **An add-on** is a module or league's mod that no league LocalExile ships lists (`GameSystems.AddOn`: the playerbots
  and nessadevelopmenttabs mods, at the time of writing), off until its user lists it in the league they want it in, which
  is how such a mod is turned on (`{"Standard": {"add": ["playerbots"]}}` in `data/league-modules.json`).
  Saving writes that same entry. An add-on is never part of a bundle, in a league made in Waypoint that lists it either.
- **A league's mod** (an installed mod that is on and whose `mod.json` says `"leagues": "listed"`; LocalExile's mod
  guide, "Leagues") is a row of the list like a module, with a **Mod** badge: ticked where a league lists it, in its
  `league.json` (`"mods"`) or the user's choices, and ticked or unticked like a module. It is listed by its id, and an
  entry that names it in another case or by the path it had as a module (`Custom/PlayerBots`) is that mod's row. It
  follows the module rules: what it `depends` on is on, one that only isolated leagues list stays there, a league's own
  asks first. A mod with a module's id is not shown: the module runs. The Modules section lists LocalExile's modules
  only.
- **A league that a mod brings** (its `Leagues/<Name>/` folder, read while the mod is on, after the checkout's own: the
  first of a name stays) is a league like the others, and its details say which mod it is from. Its module choices are
  edited and saved as any league's; it is not hidden or shown here and its settings are not edited here, because its
  files are the mod's and an update of the mod replaces them. A league made from one keeps that league's mods that
  stay ticked as its own (`league.json` `"mods"`). A league whose `league.json` names a mod that is not on, and still
  lists it, is shown as not offered (LocalExile does not load it), with that mod's row as **{id} (mod not on)**. A mod's
  league that cannot be read is left out, as LocalExile leaves it out; a new league is not named as an installed mod.
  All of this needs a LocalExile that has listed mods (its catalog's `ModFolders.On`; a release above 0.6.0); with an
  older one, or `Game_MODS=0`, Waypoint reads no mod here.
- A league's mod may depend on a mod of every league that is on.
- **What a module or mod declares** about the company it keeps (`conflicts` and `only` in its `module.json` or
  `mod.json`, LocalExile's `ModFolders.Limits` and `Clash`) holds for the whole list: nothing beside one it conflicts with,
  and beside one whose `only` names the ones it allows (the survivors mod: Cosmetics, Chat and Commands), nothing else but
  the game. Ticking one that breaks it shows why under the list and does not save, as LocalExile would not load the league
  (a new one) or would skip the change (the user's choices); a saved change that breaks one shows as LocalExile runs it,
  the league's own list. Every module and every mod that is on declares them, a mod of every league too, but a mod with a
  module's id. The keys are read as written, in lower case, and a `conflicts` or `only` that is not a list of ids declares
  nothing, as LocalExile reads them.
- **A listed module that is not installed** (a typo in a hand edit, a module taken away since) shows as
  **{path} (not installed)**, ticked. LocalExile skips it and loads the league, so the league stays editable; unticking
  the entry takes it off the list. It is never required, and a new one that is not installed is refused. Save, discard and validation feedback stay visible below the scrolling panel. Details, the card
preview and league settings are expandable. Search hides an empty unavailable group and updates its matching count.
Refreshing or applying a change locks editing until the operation finishes;
switching league or mode asks before discarding a draft.

**Visible to new characters** / **Hidden from new characters** reflects LocalExile's global creation list (`creatable` and
not `ended`), not an account-specific permission. **Hide…** hides the selected league and its linked mode descendants;
**Show…** also restores any parent cards it needs. Independent cards stay independent. At least one
playable main card must remain visible, and visible mode options cannot lose their parent. Hiding changes only `creatable`:
it does not end the league or prevent existing characters from entering it. Existing saves and stashes are not opened or
changed by visibility edits. Void and ended leagues cannot be offered with these controls.

**Turned-off leagues and modes**, below the global mods summary, turns a league or a game mode off at once: Hardcore,
Solo self-found and each league form the checkout has (Ruthless), and each flag of the create screen (Standard, Allflame,
Hardcore Allflame, a league made in Waypoint or a mod's), in any combination. Saving writes LocalExile's own
`data/disabled-leagues.json` (`Game_DISABLED_LEAGUES` moves it), `{"leagues": [...], "modes": [...]}`, and leaves every
league definition as it is; the earlier file goes to configuration history and the usual save backup runs first. LocalExile
reads it when Auth and the Gateway start (its `LeagueCatalog.Disable`), so it applies at the next server start, as visibility
does. A mode turns off every league of it; a flag takes the mode check boxes on its card with it (Standard takes Hardcore,
SSF Standard and Ruthless), but not a separate flag (Hardcore Allflame stays when Allflame is off). A league turned off is not
offered for new characters, is not a way to migrate, and its characters are not deleted or moved: they stay listed with the
game's marker and can't be entered, with their stashes kept, until it is on again. This differs from **Hide…**, which only
stops new characters. The line under the boxes names every league the choice turns off; a choice that would leave no flag to
create a character in, or names a league that is not there, cannot be saved (LocalExile would ignore such a file). A turned-off
flag shows **Turned off** in its preview, and the flag count leaves it out. A hand-edited file that LocalExile cannot read is
shown as such, and turns nothing off. The panel needs a LocalExile with the hook (`Game_DISABLED_LEAGUES` in its
`LeagueCatalog.cs`, or for a release in its `app\GameServer.Core.dll`, as a core patch adds it); without it the panel is
read-only. The adapter
(`LeagueData.py`, `SetDisabledLeagues`) checks the choice again and refuses a file changed since it was read.

Visibility editing requires the league-definition hook (`CanCreate`), and on a release applies only to a league made in
Waypoint. It does not wait for the game or the servers to stop: LocalExile reads its leagues once, when a server starts, so
a change made while one runs is what its next start reads. After the optional backup,
Waypoint checks the full reviewed inventory again. Multi-file edits preserve comments and formatting, retain
the original files in configuration history, apply children before hiding parents (parents before showing children), and
roll back their own writes on failure without overwriting another tool's changes. Visibility takes effect at the next
server start. Per-account visibility requires a separate LocalExile hook and is not implied by this global control.

Dependencies must be present and acyclic, and Game is required. An already selected module that can't be turned on here
can be deselected to repair a draft; invalid selections cannot be saved. Parent chains must lead to Standard or Void.
The backend repeats these checks, even if an outside caller bypasses the interface.

**New league** creates a separate league in two steps. First choose the starting league and game mode, then enter a new
name and description. **Next: modules** opens the module choices and review; **Back to name and mode** keeps the draft.
Starting profiles use the same explicit flag grouping. Review states that creation adds one independent flag with the
chosen mode fixed, rather than adding mode checkboxes or rewriting another flag's links.
**Customize as a new league** starts with the selected profile and its current module choices. Profiles with custom code
or no reusable source template disable this action and explain why. A family with no SSF, Hardcore or Ruthless variant says that the option is unavailable: Waypoint never
invents unsupported flags. Modes of an existing league are not changed underneath its characters; another mode creates
another identity and card. New cards are independent, so they cannot displace an existing card's mode checkboxes.

Custom leagues use Void as their parent and, for Hardcore, their death destination. A valid isolated Void definition must
exist, hidden and without a parent; its module list may be empty or contain only the core Game foundation. The review and confirmation explicitly warn that Hardcore death in a custom league is permanent. Existing leagues, characters, stashes, shipped definitions and source are preserved. Creation does not wait for the game
or the servers to stop, for the same reason as visibility: a league made while a server runs is there at its next start. It
uses the normal optional save backup. A read-only save
inspection refuses names retained by characters, deleted-character records, stashes or `village_*` town data, and blocks unfamiliar schemas and
pending imports rather than guessing. Names use 3–48 English letters, digits, spaces, underscores or hyphens.
The final Create action and the availability controls work while services run. Name feedback catches invalid or currently used names before proceeding; retained save names
are checked again by the adapter before creation.

Only an existing empty league marker class is reusable. A profile with custom league code or only prebuilt binaries is
not silently cloned. Waypoint writes a known empty marker into the new league's Source folder, its module list, optional
settings declarations, and its own `.waypoint-league.json` marker. It publishes the complete league manifest last, without
replacing an existing directory. It never builds or starts LocalExile. The new league is available on the next server start.

New league files and visibility edits are the player's own checkout changes. Waypoint never moves a source checkout by
itself, so such a customized checkout stays in place. Module overrides in ignored data
files keep their existing behavior.

Drafts review the complete relevant manifest/source inventory and user overrides. Adding, removing or changing a definition
invalidates the draft; the backend checks again after backup. These checks enforce the declared structure, not every hidden
assumption in arbitrary module code. What a module or mod declares (`conflicts`, `only`) is read as LocalExile reads it.
Waypoint adds two rules to LocalExile's, the modules of isolated leagues and the rules of a game mode, and two warnings,
about a league's own bundle and about a mode's rules without the rest of the mode; a declaration from LocalExile or the
modules of what belongs together would replace them. One thing no file says: two modules that both supply league rules
(Ruthless and Nessa's development tabs) in one league, where LocalExile uses the first listed and ignores the other. Apart from turning leagues and modes off, which needs LocalExile's `disabled-leagues.json` hook, these controls require no LocalExile source changes.

**League card preview** shows the definition's name, description, Hardcore/SSF/form flags and linked mode variants in a
collapsed, read-only panel. It reads files, not the running server's startup snapshot. LocalExile already reads descriptions
from `league.json` after a restart; no server code change is needed to edit that file. A name also identifies saved characters
and stashes, and mode links select real gameplay variants. There is no separate display-name override. Waypoint therefore
does not edit league presentation or rewrite these definitions.

The adapter supplies the selected profile's module, league and override paths. A source checkout must expose the shared
settings hook before editing settings, and the league-override hook before editing membership; an older checkout with no
verified hook remains read-only. A release has no source: from v0.2.0-beta on it takes settings and membership, and an
older one remains read-only. No listing command or server startup is used to discover these capabilities.

### Shared settings editor

Mods, modules and leagues use the same editor on Windows and Linux. Each setting is a card, its name and description on the
left and its control in a column on the right; in a card under 520 pixels wide the control moves under the text.

**Search settings** appears for two or more declarations, counting groups and their children. Each word must occur in
the same setting's key, label, description, unit or option labels and values. Search includes original and translated text,
ignores case and treats punctuation literally. A matching group shows its eligible children. The count includes each
matching list or map once. Conditions still apply, and if only advanced settings match, a hint points to **Show advanced
settings**. **Clear** or Escape in the search box restores the previous expansion state. Filtering leaves edits intact.
Save and Reset to defaults apply to the whole form, including hidden settings.

- On/off switches; text with length and pattern checks; single and multiple choices, including typed game-value sources.
- Numbers with exact-value boxes and sliders when bounded; percentages and multipliers are displayed in their declared units,
  and durations are edited in seconds. Step sizes and integer restrictions are checked before saving.
- Ranges have separate minimum and maximum controls; low cannot exceed high.
- Lists and maps have expandable, typed rows with Add and Remove. Map keys must be non-empty and unique; declared key
  options and value types are checked. Groups can contain further controls, lists, maps and groups.
- Advanced controls are hidden until requested. A setting's `when` conditions follow the other fields as they are edited.
- Descriptions and apply timing stay with each setting. A module reload, next-area change and restart are distinguished.

The editor preserves unknown values, including inside nested groups, applies declared renames, and stores only overrides.
Unreadable existing user files block editing instead of being silently replaced. Forms stay intact during background refresh;
Modules and Leagues ask before discarding a draft when switching selection or refreshing. Saving checks the reviewed file's
hash, so another tool's changes require a refresh. Changes use the shared workspace lock and the normal optional save backup.
Previous configuration files are copied to Waypoint's `config-history/<id>/` before replacement, separately from save backups.
Reset to defaults asks first. Mod values use `data/mods/`, module values `data/modules/`, and league values `data/leagues/`.
A mod that was a module (such as `playerbots` or `idols`) shows its old `data/modules/<Id>.json` values until it has its
own file, as LocalExile moves them when it next loads its mods; a save before that writes them to `data/mods/<id>.json`
with the change.

### Backups

Automatic backups run before a Gateway start, a switch of the checkout, and an account or mod change. Bringing
characters into a folder always backs that folder's own saves up first, with the switch off too. A backup is a
consistent SQLite copy, checked for integrity, with what it was made from (`backup.json`). From LocalExile's database split
on, it holds `characters.db` and `auth.db`, copied at the same moment; until the servers have moved an old `saves.db` over,
that file is backed up as it is, and its older backups stay in the list. **Restore saves** stops the servers, checks the
backup, backs the current saves up, and moves them aside before putting the copy in place; a `saves.db` backup goes back as
`data\saves.db` for the servers to migrate at the next start. Saved mod choices restore separately, with the Gateway stopped.

### Logs and errors

Lines are classified by what they report. A server's `.err` is all errors. Elsewhere an exception, an error, a failure
or a crash is an error, and a warning or a slow handler ("took 73 ms") is a warning. MSBuild's "0 Error(s)" is not an
error. A server that exits while no `live.ps1` run is going on is reported as an error in the launcher's log and in
"All errors"; a client closed by its player is not.

Waypoint keeps a log of its own on disk, `logs\waypoint.log` in its own folder (`%LOCALAPPDATA%\Waypoint`, or
`WAYPOINT_HOME`), not the checkout's (`SessionLog`). It holds every line of the launcher's log, so each `live.ps1` run and
adapter operation with how it ended and how long it took, the setup guide's steps (the guide runs before there is a
checkout, and its own log goes with its window), and the errors behind "Could not open Waypoint" and "Unexpected error".
Sessions follow one another in the file; at 1 MB it is set aside as `waypoint.1.log`, and two older files are kept. Every
line is redacted as a report is before it is written. On the launcher's log, **Open file** opens it.

**Diagnostic report** builds the report a user gives when someone asks for their logs (`SupportReport`): the versions,
the LocalExile release or source checkout, the services, what is missing, the recent operations, the end of Waypoint's
log on disk and the newest lines of every server log and the game's, with paths, account and character names and
credentials redacted. It is previewed first, and more names can be removed there. **Copy reviewed report** puts it on the
clipboard; **Save as a file** writes it to `reports\waypoint-report-<date>-<time>.txt` in Waypoint's folder and shows the
file, ready to attach or drag into a chat; **Open log folder** shows the log files themselves. Nothing is sent by
Waypoint. The same report opens from three places: the lifebuoy button in the window's header (Windows, in Simple and
Advanced mode), the **Diagnostic report** button on an operation's failure dialog, and this section's button.

### Console

- Typing `/` opens the command list: the commands whose name starts with what is typed, then those that contain it.
  ↑/↓ choose, Tab or Enter take one, and Enter on what the list already shows sends the line.
- After the command, each argument has its own list. An argument the Gateway names a kind for comes from the Gateway's
  catalogs (`GameServer.Gateway values <kind>`, loaded once per kind): `/goto` the areas, marked server-built,
  captured or client-only; `/spawn_mob` the monsters; `/item` the item types and uniques; `/gem` every creatable gem
  variant; `/set_stat` and `/stat` the stats; `/npc` the NPCs; `/quest_flag` the flags. A name several rows share
  (Hillock, Small Life Flask) is listed once per row, by the name with the row's Id beside it, and taking one puts the
  Id in the line. A value of several words counts as given once it and a space are typed, the shared name too;
  `/spawn_mob`'s `@level` belongs to the monster. Every other argument is suggested from the usage's own choices
  (`[normal|magic|rare]`, `[all | <id>]`, "/cosmetic list | /cosmetic off"); a value to supply (`<area id or name>`,
  `[seed]`) is not one.
- The usage of the command being typed shows under the line. Without the list, ↑/↓ go through the history.
- A line without `/` is a chat line.
- The list on the right has every command with its explanation. Double-click puts it in the line.
- **★ Pin** makes the line a button; right-click a button to remove it.
  A pinned button only puts its line in the box, and Enter or Send sends it: a command that can take the client down
  is never one click away.
- Commands go to the client as typed chat, so the character must be in game. Without a client the bridge answers
  "Client is not running".
- The lists come from the Gateway the servers run (`src\GameServer.Gateway\bin\Debug`). When that build changes (Play,
  Restart Gateway or a hot reload after a pull), the next `/` reads the commands and their values again; **Reload
  commands** does it at once. The Gateway's catalogs write their own log lines beside the values ("[gateway] atlas: …"),
  which the launcher skips. The Gateway that is asked loads the mods as well, so the commands of the mods that are
  turned on are in the list.

### Tools: the item crafter

The interface follows the selected language. Simplified Chinese includes built-in translations for item classes, selected
bases and common modifier descriptions. With the [local Chinese item catalog](localization.md#importing-simplified-chinese-item-data),
Simplified Chinese also displays and searches the client's item names, modifiers, and item previews. The item the Gateway
receives uses the same IDs and values in any language.

**Open item crafter** opens its window (one at a time; the button brings it forward): a window of its own in the
taskbar, with Minimize and Maximize, not kept in front of Waypoint's. It makes any item the server can
write and gives it to the character in game.

- **Base** (left): the item classes as icons (Material Design's, no game artwork), a search and the bases with their
  class, drop level and attribute requirements. Choosing one puts its implicits on the item, and the enchantments a new
  item of that base has: a cluster jewel's "Adds N Passive Skills", which also holds its theme (what its small passives
  grant), and its jewel sockets. Without them it adds no passive. Explicit modifiers the new base can have stay.
- **Add modifiers** (left): one kind at a time: prefixes, suffixes, the bench's crafted modifiers, what each influence
  on the item adds, the base's enchantments (to put one back), corruption and Eldritch implicits, or any modifier
  without rules. Each shows its tier (T1 the best),
  its range as the game words it, its affix name and the item level it needs; **Best tier only** keeps the best tier for
  the item level of each group, **Above item level** also lists those that need more. Double-click, Enter or **+** adds one.
- The item (middle): rarity, item level, quality, sockets as `/sockets` takes them (shown as coloured, linked circles;
  empty for what a new item gets), the states and influences, a rare's name from the game's two word lists (or random),
  and the modifiers. Each modifier has its kind, a tier list to change tier, its line with the current values, a slider
  and a box per value (any whole number is accepted), and up, down and remove. A base's enchantment has the range the
  base gives it: 8 to 12 passives on a Large Cluster Jewel. On a cluster jewel, **Small passives grant** is a list of
  the size's themes by name (the game's own value is a number), and the socket enchantment has a list of its socket
  counts. The theme decides the jewel's affixes: Prefixes and Suffixes then list that theme's notables ("1 Added
  Passive Skill is …") with the modifiers every theme has. The prefix and suffix count for the rarity
  shows above them, and two modifiers of one group are marked; neither is refused.
- **Preview** (right): the item as text in the game's rarity and modifier colours (readable on every scheme), with its
  name, item level, requirements, sockets, implicits, modifiers and states.
- **Save** keeps it in **Saved** (left) with an optional label, in `crafted-items.json` beside Waypoint's settings:
  Waypoint's own file, never in the checkout. A saved item opens with a click; **New item** starts again. The icons
  beside it duplicate the selected item and delete the selected ones (Ctrl or Shift selects several, the Delete key
  deletes them too); each row also has its own delete icon under the mouse. Deleting asks first; the item on screen stays.
- **Import item** (or Ctrl+V outside a text box) opens a window with the item's text: what is on the clipboard when it
  looks like an item, editable. It takes Path of Building's Ctrl+C and the game's Ctrl+C or Ctrl+Alt+C. Under the text,
  every line shows what it becomes (a field, a modifier with its affix name and Id, or skipped); the lines left out are
  red, and so is the line that stops the import (a unique, a base this Gateway lacks). Clicking a line selects it in the
  text. **Add** opens the item as a new, unsaved one: its base, rarity, item level, quality, sockets, states and
  influences, a rare's name (as its label, and as the name when it is two of the game's words), and its modifiers.
  Each line is matched to the modifier the game words that way: the Mods.dat Ids PoB writes for an item crafted in it,
  and the game's tier ranges and affix names (Ctrl+Alt+C, a header per modifier) come first, then the base's own pools;
  the values are the ones that give the line's numbers (outside the tier's range only when no tier gives them).
  The base's own enchantments go on as on a new item, each with what the item's lines say: a cluster jewel's passive
  count ("Adds 10 Passive Skills"), its socket count and its theme ("Added Small Passive Skills grant: …"), whose
  notables are then found among that theme's affixes. Other enchantments and lines no modifier words are left out. Uniques are refused: the
  crafter makes normal, magic and rare items. `ItemImport.cs`, `ItemImportWindow`.
- **Give item** gives the item to the character in game, into the main inventory, through the Waypoint Tools mod
  (LocalExile-Mods' `waypoint-tools`, `WaypointToolsMod.cs`), the same on a source copy and a release; it needs no other
  mod and no Frida. The mod counts as loaded when its `data/waypoint-tools/loaded.json` names a Gateway process that still
  runs and lists `item_give`. A Gateway Waypoint asks a question (its commands, when Waypoint starts) loads the mods
  too, and the mod up to 1.0.2 then writes that short-lived process into the file, over the Gateway that runs the game:
  a Waypoint started while the game runs finds the mod "not loaded" until that Gateway loads the mod again (the game
  started again, or the mod reloaded). The mod from 1.0.3 leaves the file to the Gateway that runs the game;
  the file is the mod's, and Waypoint only reads it. Waypoint writes `data/waypoint-tools/requests/<id>.json` (as `.tmp`, then renamed) with the
  item and no character, and the mod gives it to the one character in game on that connection's next tick, then answers
  in `replies/<id>.json`, which Waypoint reads and deletes; the answer shows in the status line. Nothing goes over the
  network and nothing limits the item's length. An answer not there in 35 seconds (the mod waits 30 for a character in
  game) takes the request back, so a Gateway started later does not give it. With several characters in game the mod
  answers that it needs a name.
  Without the mod loaded: when it is installed, the status line says to play, turn it on in Mods and enter an area; when
  it is not, Waypoint offers to install it from the official mods, as Browse would: its release, or on a source copy its
  source, which `live.ps1` builds before the Gateway starts (or **Build mod** in Mods). The copy button puts
  `/item_give <the item as JSON>` (the `gm-commands` mod's command) on the clipboard, but the game's chat box stops at 175
  characters and a rare's command is about 530, so it says so when the command is too long.
- **Reset** starts over as the window opens: an empty item, every search and filter cleared, the Base page. It asks
  first when the item on screen has changes no save holds; saved items stay.

The data is the Gateway's own (`GameServer.Gateway crafter`, read once per Gateway build): the bases, the modifiers each
can have (the server's own rolling rules), their stat descriptions in English (the checkout's
`data/stat-descriptions.txt`) and the name words. `CrafterCatalog.cs` reads it and words the modifiers. A base's
enchantments are its `enchants` there, sent to `/item_give` in the `enchant` list; a cluster jewel base also has
`cluster`: the mod that holds the theme and the passive count, the mod for each socket count, and each theme with the
value that names it, what a small passive grants and the affix pool it opens (the server's
`Agents/docs/dev/item-crafter.md`, "Cluster jewels"). The game words a theme from its value alone, so Waypoint words it
from the theme's stats. A Gateway that does not list these yet shows a cluster jewel without enchantments; a server
with cluster jewel themes still gives such a jewel a random theme and count, an older one a jewel that adds no passive.

A Gateway built before the hook does not know `crafter` and would start for real, so Waypoint first reads the Gateway's
assembly (`GameServer.Gateway.dll`, beside a release's `app\GameServer.Gateway.exe`) without running it, and goes on only
if it defines `ItemCrafter`, which came with the hook (`CrafterCatalog.HasCrafter`). `/item_give`, which came with it too,
moved to the `gm-commands` mod in v0.4.0-beta, so the `commands` list no longer tells. If not, the window says the
checkout needs updating and building; nothing starts. A release has the hook from v0.2.2-beta; its modifier wording comes
from `client.db` from v0.4.0-beta.

### Tools: the Path of Building importer

The importer accepts a Path of Building share code or XML and previews it before saving the character.
For rare Cluster Jewels exported by poe.ninja, it reads the small-passive theme from the item's enchantment text
when the export omits the theme ID, and writes a single modifier for the passive count and theme.
A build that names no bloodline (`secondaryAscendClassId="nil"`, as PoB exports a character imported from the game)
but has bloodline passives all of one bloodline gets that bloodline, with a warning; passives of two bloodlines still
refuse the import.

The build preview uses each exported modifier's section, crafting tags, and the local game's unique-item catalogue to
choose its native modifier. It reads Eldritch influence headers, Foulborn replacements, anointed passives, and jewel
radii. It keeps the Mirrored flag from the export or unique catalogue. On a rare ring or amulet without that flag,
it can infer reflection from a reversed explicit affix that no ordinary roll explains. On unsocketed jewellery,
three distinct oversized positive affixes can also qualify, after checking for combined rolls including unveiled affixes.
Corrupted, influenced and synthesised items are excluded from inference. Implicits and anointments never count.

After accounting for base and catalyst scaling, the preview checks reflected affixes against the ordinary tier
range extended up to an estimated ×1.596 in either direction. This estimate is for the 3.29 Reflecting Mist
currency. Jewellery found at a Mist encounter can exceed it. The importer keeps out-of-range rolls and warns
in the preview.

For rare items, the importer also checks the base, item level and influence when resolving affixes with the same wording.
Elevated affixes are matched using the client's influence upgrade table and the item's class and influence. The extra
stat on an elevated hybrid or a roll above the ordinary tier can identify the upgrade.
For unscaled single-stat affixes, an exported roll can also identify a tier outside the base's normal spawn pool when
it fits exactly one tier in the same family and cannot be explained by overlapping natural affixes.
When two compatible affixes share a stat and one affix cannot explain the total, the preview reports the pair
it reconstructed. It tries ordinary pairs first, then pairs with unveiled affixes. Both rolls must reproduce the
exported totals after magnitude scaling. Several distributions can give the same total. Explicit lines tagged
`{unveiled}` or `{crafted}` stay separate, even if an ordinary affix has the same wording.

The importer excludes jewel and abyss jewel affixes from ordinary equipment, restricts talisman enchantments to
talismans and excludes unique-only explicit modifiers from normal, magic and rare items. Unveiled
affixes count as natural affixes, and so do essence-only affixes on the item classes the client's Essences table gives
them. An elevated affix is matched whatever the item level, because it comes from an upgrade. A hybrid whose rolls do
not fit is not preferred over separate affixes that do. When catalyst quality, a Heist base or an enchantment such as
"increased Explicit Defence Modifier magnitudes" scales the item's affixes, the tier is chosen from the native roll, not
the value PoB shows. A unique that scales its own explicit modifiers, such as Subsume the Source, is imported with the
native rolls instead of being skipped. Subsume the Source's retained abyss jewel modifiers are imported as those
affixes. The importer can recover up to four across the item, including several combined on one line. On a corrupted
unique, a scalable explicit roll within the Volatile Vaal range (0.78 to 1.22 times a native roll, rounded) does not
trigger a range warning. A Foulborn modifier that wraps over two lines keeps its tag on both. A synthesis implicit
whose roll fits is preferred to a unique-only modifier of the same wording.

Bases of one name (the three Two-Stone Rings, a legacy and a current quiver) are told apart by the exported implicit,
by its wording when catalyst quality pushes its value past the roll range; when that cannot decide, the one current base
is used and the preview says so. An export with catalyst quality but no `Catalyst:` line (Path of Building writes none
for a catalyst it cannot name) gets the catalyst whose quality brings the most rolls back into their ranges. A modifier
is worded as the item shows it: a stat fixed at zero has no line, a `local_display_` stat stands without the aura or buff
stat it describes, and the client's value handlers (per-minute, millisecond and the `divide_by_…` ones) are applied. The
Hungry Loop's consumed supports, a Foulborn unique whose artwork id ends in `_`, "Global" in a cluster jewel theme and
Path of Building's "This item can be anointed by Cassia" are recognized. Jewel corruption implicits fit cluster jewels.
A negative range keeps one sign when rolled (`+(-80--70)%` becomes `-71%`). `Corrupted` and `Mirrored` lines honour a
`{variant:N}` tag, so only the selected variant is flagged. Path of Building's display-only lines, the catalyst's
`Quality (… Modifiers): +N%` (the catalyst itself comes from `Catalyst:` and `CatalystQuality:`), an Abyss jewel's
`Abyss`, a tincture's `Inflicts Mana Burn every N Seconds` and `N Second Cooldown when Deactivated` (with either
decimal separator) and a flask's `Lasts N Seconds`, `Consumes N of M Charges on use` and `Currently has N Charges`, are
skipped without a warning; they keep their place in the `ModRange` numbering.

A gem the client renamed is found by the metadata id Path of Building writes (`gemId`): 3.29's Communion Support is
PoB's Minion Pact. A gem whose quality is past what a 3.29 gem holds (23%) is the quality it shows: 10% less when that
fits (a socket of its colour adds 10%), otherwise 20%, with a warning; Strict mode refuses it. A gem that cannot be
imported takes no socket. A skill group with more gems than its item has free
sockets keeps its active gems, then its supports in order, as many as fit, and names the ones left out instead of
skipping the whole group.

Builds made with newer Path of Building data are read in 3.29's terms, each change named in the warnings:
- A roll PoB extrapolated past its data's range (`{range:-1}`) comes to the nearest end of the client's range.
- A `{custom}` line, which the build's author typed in (That Which Was Taken's charm modifiers are written so), is
  imported when the client has a modifier worded like it, and left out otherwise.
- A catalyst the client lacks (such as Dextral) is treated as one the export does not name.
- A line no modifier matches is tried in 3.29's wording: `Grants Level N Aspect of the Spider` gets its trailing
  `Skill`, and `Enemies within N metres` becomes `nearby Enemies`.
- A line still unmatched gets a second, looser pass (`ModText.ResolveLoose`): a crafted modifier without its crafted
  tag, the base's own implicit listed among the explicit lines (Helical Ring's), and a line worded for a value the
  client's modifier does not roll (Foulborn Choir of the Storm's "50% of Overcapped Lightning Resistance"), which keeps
  the exported value. A crafted or unveiled modifier shown with fewer lines than the client's (the Jun Shatter craft
  without its Critical Strike Chance line) becomes the client's craft, the missing lines at their lowest roll. Each is
  named in the warnings.
- An affix the export gives several independent rolls (`{range:0,0.67}`) takes its values from the item's own line.
- A `{crucible}` line matches the crucible tree's own modifiers (generation 31) first, so a node's two lines stay one
  node ("100% chance to Avoid being Shocked" with "+20% chance to be Frozen").
- Newer wordings 3.29 words otherwise: Kalandra's Touch's "Reflects your other Ring" ("Reflects opposite Ring"),
  Impossible Escape's "Passive Skills in radius of …" in lower case. A line that is only an item class ("Rune Dagger")
  is no modifier.
- A synthesis implicit the export lists among the explicit lines is imported as an implicit.
- Thread of Hope's "Passives in Radius can be Allocated …" is 3.29's "Passive Skills in Radius …"; the "Passage" line
  the client adds to a few jewel descriptions is not needed for a match.
- An older export can leave a helmet's, body armour's, gloves' or boots' Eldritch implicits unmarked (no "Searing
  Exarch Item", "Eater of Worlds Item", `{exarch}` or `{eater}`). An implicit line that only an Eldritch implicit can be
  makes the item Eldritch, named in the warnings.
- More gems than sockets: the enabled gems are kept first; a disabled gem that is the group's imbued support takes no
  socket.
- A magic item's base is never read from inside its suffix ("Cobalt Jewel of the Leviathan" is no "The Leviathan" card).
- A Hollow Fossil's abyssal socket (a Delve affix) is accepted on any item.
- Other bloodlines' starting passives in the tree are left out.

Imbued supports are imbued into the gem rather than socketed: the 3.29 `imbuedSupport` attribute names one, and a build
on the 3.28 (Mirage) tree writes one as an extra support at level 1 and quality 0 (a Cast when Damage Taken group keeps
its level 1 supports). Each goes into the group's skill gems in order, saved as the gem's `support_gem_index` (its
`IndexableSupportGems` index; the server applies it when it builds the skill). A support the client cannot imbue, or a
group without a skill gem, is named in the warnings. The column comes with the server's update that adds it: start the
Gateway once after updating before importing. A save without the column gets the gems without their imbues, and the
import says how many it left out, in its toast, its warnings and the log.

Pearl of Tsoatha keeps its selected one-support or two-support variant. When `world.db` lists random modifiers for a
unique and its base, the importer prefers those matches. It can still use the fixed modifiers and base information
from older catalogues without roll options. Cane of Kulemak's unveiled modifiers are matched and saved at their
native rolls, including modifiers that grant a skill.

For tinctures with a shared name, the offline importer looks up the usable base in the client's Tinctures table.
It preserves the flask slot and quality, and recovers native rolls for supported base modifiers and affixes using
the item's quality and increased or reduced effect. When a modifier cannot be reconstructed, the preview identifies
the tincture and the affected line. The default import skips that item and continues with the rest of the build.

When a legacy item base shares a name with another base, the offline importer checks the exported original implicit
modifiers and their roll ranges. If no original implicit matches and the catalogue has exactly one current base, the
importer uses it, keeps the exported implicits it can import, and reports the choice in the preview. If several bases
still match, or no unique current base can be chosen, the preview identifies the affected item and skips it.
Strict mode treats the skipped item as an error and blocks the import.

The offline build importer recovers the original affix rolls on Heist jewellery whose base increases explicit, prefix,
or suffix modifier magnitudes. It keeps the base modifier and catalyst quality in the imported item so LocalExile applies
their effects when displaying the item. Catalyst quality contributes only to modifiers it affects.

### Tools: the lab layout

**Open lab layout** opens a window of its own (one at a time) with the day's Labyrinth as a map, as poelab.com draws it,
but built by the checkout's own Gateway: no layout is downloaded, from poelab.com or anywhere else. The tabs pick the
tier (Normal, Cruel, Merciless, Eternal); the arrows, the date and **Today** pick the day, a UTC day as the official
server's, and today's shows the time left until the next layout (UTC midnight), then moves on to it.

- The map: the rooms at their places on the in-game Labyrinth map (each section's LabyrinthSectionLayout positions,
  section after section), numbered left to right, with their connections and the way in from the plaza under the first
  room. The shortest way from the first room to Izaro's last fight is drawn in the accent colour, every one when
  several are as short. Over a room are what it holds, as Material Design icons (no game artwork): Izaro, Argus, a trap
  or escort gauntlet, a switch puzzle, a Darkshrine, a silver key or cache, the gold key and door, the Forgotten
  Reliquary, a secret passage. The wheel zooms at the pointer, a drag moves the map, and a double-click on an empty
  place or the fit button fits it again.
- Doors: a dot on a room's circle for each connection, and the connection drawn from dot to dot. The dots are a
  scheme, not the doors' places: in an Izaro room the way in is on the left and the way on on the right; in any other
  room the way in (the plaza's door, else the neighbour nearest the start) is at 6 o'clock, and the other doors each at
  one of 10, 12 and 2 o'clock, in the left-to-right order of their neighbours on the map and as near their direction
  as that allows (a fourth door shares the nearest dot, whose popup then lists both). Two doors on one side of an Izaro
  room are at 10 and 8 o'clock, or 2 and 4 (`LabTier.DoorSides`).
- Clicking a room, an icon or a door shows its details in a popup (the room, its area, Izaro's fight, what it holds,
  where a door leads). Clicking a connection marks it green over the rooms, as the game shows a way, and clicking it
  again unmarks it; **Clear marks** in the notes clears the tier's marks.
- The notes (right): the shortest way's length, each of Izaro's fights with the mechanics the layout gives it (a
  mechanic's companion carries it into the later fights; the official server may add one of its own), the gauntlets
  and puzzles by room, and the rooms of Argus, the Darkshrines, keys, caches and doors.

The layout is the Gateway's (`GameServer.Gateway labyrinth <yyyy-mm-dd>`, read once per Gateway build and day): the
client's own layout builder for the day's seed, the areas the official server picks, and each room's secrets
(LabyrinthSecrets: `Hidden` is a Darkshrine, `Payload` the escort gauntlet). `LabyrinthDay.cs` reads it.
When the server's seed is fixed (`Game_LAB_SEED`), its layout is the same on every day, and the window says so.
A Gateway built before the mode would start for real, so Waypoint first asks `commands` and goes on only if
`/lab_layout` takes a date, which came with the mode.

### Tools: the loot filter

**Open loot filter editor** opens a window of its own (one at a time), on Windows and Linux. It makes a loot filter from
NeverSink's the way FilterBlade does, for the 3.29 client LocalExile serves. NeverSink's 8.20.2 is the starting point, not a
dependency: later NeverSink releases follow the live game, so none is taken after it. The base filter changes only for a client
build LocalExile allows, a mod's `loot-filter.json`, or our own re-tiering.

- **Filters**: the player's filters, each a file in `loot-filter/filters` of Waypoint's data, picked from the list at the
  top; **New**, **Duplicate** and **Delete** (a copy saved to the game stays there). Two never have the same file name.
- **Strictness**: Soft, Regular, Semi-strict, Strict, Very strict, Uber strict, Uber+ strict: NeverSink's seven filters.
  It picks the base file; the player's changes apply to any of them. Opening, switching strictness and importing show progress in
  the status bar with a **Cancel** button while downloading or reading base files.
- **Import a filter** lists the filters in the game's folder and its `OnlineFilters`, and takes any file. **Open in the
  editor** works for a filter with NeverSink's rule tags (FilterBlade's and NeverSink's, any recent patch): it takes over
  the strictness, Show/Hide, looks, sounds and item tiers that differ from the base (`FilterImport`), and the player's own
  rules at their place; items the file's patch does not have stay in their 3.29 tiers. Not taken over: conditions changed on
  NeverSink's own rules, and tags the base does not have. **Convert and save to game**, and any filter without the tags,
  writes a copy straight into the game's folder (never over a file) with what the client would refuse taken out
  (`FilterConverter`): the item, class and modifier names it lacks, by the checkout's `sql/updates/client` tables; a rule
  with an empty list or an unknown condition is commented out. A filter that is mostly unknown (Path of Exile 2) is refused.
- **Your own rules**: rules typed as the game reads them, placed before all others; imported ones keep their place.
- **Items retail 3.29 does not drop** stay in sight in every filter the editor writes, converted ones included
  (`LegacyItems`): a mod can drop an earlier league's item, which NeverSink has no rule for and its presets then hide as
  ordinary gear (talismans, for one). Before the first rule that hides anything go Show rules, purple, for every item of the
  client's tables that FilterBlade's 3.29 catalog does not have, and for the states of earlier leagues (Synthesised, Crucible
  tree, Scourged, Shaped and Elder maps, alternate gem quality). A Hide rule that names such an item itself still hides it.
  A newer client's items, which this base does not know, stay in sight the same way.
  Not told apart: an earlier league's unique or modifier on a base that 3.29 does drop, and items the client's tables lack; a
  mod names those in its `loot-filter.json`.
- What it is built from: NeverSink's filter 8.20.2 (the last before 3.30, whose filters name items 3.29 does not have)
  and FilterBlade's option file of the same league, the file that lays out FilterBlade's Customize screen
  (`NeverSinkDev/FilterBlade-Public-Assets`, `FbPoe1Configs/CustomizerDefault.options`, with `BaseTypes.csv` from the same
  commit for the drop preview's item classes and sizes). Both are MIT. They are
  downloaded on first use from the commits `FilterSources` pins, checked against their SHA-256, and kept in
  `%LOCALAPPDATA%\Waypoint\loot-filter`. FilterBlade's site itself is not open source; only its option files are used.
- The window: the option file's sections on the left, by chapter; the section's rules in the middle, each with its label, how
  many items it has and Show, Hide or Off; the chosen rule on the right: Show, Hide and Off (those the option file offers for
  it), font size, text, border and background colours with their opacity, alert sound and volume, minimap icon, beam, the
  number conditions the option file offers (ItemLevel, StackSize, AreaLevel …), and for a tier list its items: each can be
  moved to another tier of the list or removed, and items can be added by name; a name the game does not have is refused, with
  the nearest it has. A dot marks a changed rule, and **Reset** takes its changes back.
- The search (Ctrl+F) finds rules whose title, place, description or items hold every word typed, and for item names it also
  shows where each item goes: a plain drop of it run through the filter as it is now, with the rule that decides it.
- **Drop preview** drops a sample through the filter as it is now and draws the labels,
  beams and minimap icons, and plays the alert sounds: currency, valuable currency (NeverSink's top four currency
  tiers), uniques, divination cards, or a map drop mix, at an area level. The sample comes from NeverSink's own tier
  lists, not the player's, and is redrawn after each change. Items are plain drops (no mods, influence or sockets).
- **Check an item** takes an item copied in game (Ctrl+C over it; Ctrl+Alt+C adds the mod names), runs it through the filter as it is now, and opens the rule that shows or hides it, with every rule it
  passed on the way (Continue rules first). It reads the class, rarity, name and base type, item level, stack size,
  quality, sockets and links, map tier, gem level, influences, the prefix and suffix names, and states such as
  Corrupted, Mirrored, Unidentified, Fractured or Synthesised; the base type's drop level, size and defences come from
  `BaseTypes.csv`. Enchantment names and cluster jewel passives are not read; rules that turn on something the copy does
  not say are named as not certain, and then no rule is opened.
- The alert sounds are the client's own: `PlayAlertSound` 1 to 16 and the named ones (ShDivine …) are FMOD samples in
  `Client/FMOD/Desktop/ItemFilter.bank` (FSB5 Vorbis without its setup headers, which nothing plays as it is). The editor
  decodes them once per bank with vgmstream, downloaded from a pinned release and checked by SHA-256, into
  `loot-filter/sounds/<hash of the bank>`, as WAV files. On Linux ffplay, pw-play or paplay plays them. Every sound control has a play button, and choosing a
  sound plays it. The player's own sounds (.mp3,
  .wav) are offered beside them from the game's filter folder and its subfolders (`CustomSounds`), and an imported filter keeps
  its own. They are written as `CustomAlertSoundOptional`, since the client refuses a filter over a missing
  `CustomAlertSound`; Save names the files that are missing. A standalone client keeps the bank
  inside `Content.ggpk`, which the editor does not read, so it has no sounds there. The same bank holds the beam
  sounds: `ItemFilter_1` to `_9` as the beam appears and `Loop_1` to `_9` while it stays.
- **Temporary beams only** makes every beam `Temp`. A beam that stays also keeps the client's `ItemFilterEffect/LoopSG`
  sound (3D, 45 units) playing near the item until it is picked up; a temporary one has no loop.
- Only the changes are kept, by FilterBlade's rule names, and saved as they are made. **Save to game** refuses a filter with
  item names the client does not have, or an own rule it cannot read, and leaves the last one as it is; else it writes `LocalExile - <name>.filter` into the folder the game reads filters from: Documents\My
  Games\Path of Exile on Windows, which retail and Steam share, so the name says it is LocalExile's; the Wine prefix's
  on Linux. The game lists a new filter without a restart (the server's login sends the account name). A tier list
  emptied by the player disables its rule, since a rule without its list would match every item.
- **Mods** take part through a `loot-filter.json` beside their `mod.json` (`ModFilters`), read for every mod the
  checkout has on (`Mods/Binaries`, `mod-state.txt`). `items` names base types the mod drops or makes worth more, each
  with the NeverSink tier it belongs in (`"tier": "currency;t2divine"`, the rule's `$type` and `$tier` tags); a base the
  catalog does not have also gives its `class` (and `width`, `height`, `dropLevel`). The items go into their tier before
  the player's changes, out of the other tiers of the same type, so the player sees them and moves them like
  NeverSink's; one the player's own lists leave out of every tier of its type goes back to the mod's. `rules` are whole
  rules (`id`, `title`, `description`, `lines` as in a .filter file) written at the top of the filter between
  `# >>> <mod> (LocalExile mod, from its loot-filter.json) >>>` and `# <<< <mod> <<<`, and shown in the editor's Mods
  chapter, where the player restyles or turns each off like any rule. A mod that writes its rule into .filter files
  itself between `# >>> <mod> … >>>` and `# <<< <mod> <<<` (Exciting Items does) keeps it: Write carries such blocks over
  to the top of the new file. A file the editor cannot use is named in the window and left out. For example, Exciting
  Items as a `loot-filter.json`:

  ```json
  {
    "rules": [
      { "id": "exciting", "title": "Exciting items", "description": "Drops the mod changed: they have the synthesised look.",
        "lines": [ "Show", "    SynthesisedItem True", "    SetFontSize 45", "    SetTextColor 255 255 255 255",
                   "    SetBorderColor 255 215 0 255", "    SetBackgroundColor 110 0 150 255", "    PlayAlertSound 6 300",
                   "    PlayEffect Yellow", "    MinimapIcon 0 Yellow Star" ] }
    ]
  }
  ```

  and a mod that adds a currency: `{ "items": [ { "baseType": "Orb of Example", "class": "Stackable Currency", "tier":
  "currency;t3annul" } ] }`.
- A rule runs to the next Show, Hide or Minimal, as the game reads it: blank and comment lines inside a rule that is on
  stay part of it (`FilterDocument`), so a rule from another filter or a mod keeps all its conditions.
- Not offered yet: FilterBlade's own new rules and tiers (Conditional, ElementAdder_Tier), BaseTypeMatrix,
  the stacked-currency threshold editor, conditions other than numbers, economy-based tiering, and styles other than
  NeverSink's default.

`FilterEditor` is the editor without its window (the filters, the open one's sections and `EditorRule`s, preview, import,
saving), shared by `LootFilterWindow` on both systems, whose code is the same but for the toolkit. Reading, parsing and matching run off the window's
thread, lists make only the rows in view, and the right side is one set of controls for every rule. `FilterDocument`
reads and writes .filter files (an unchanged rule is written back byte for byte), `OptionFile` the option language
(functions expanded where called, visible in their section; Searches by name), and `FilterCustomization` applies the
changes.

A move of LocalExile to a later game (3.30 and on): the item, class and modifier names are the checkout's own client's, and
a filter keyword Waypoint does not know counts when the client's `Game.exe` has it, so nothing here needs the version. Until the
base is renewed, what that client lacks is taken out of it and out of the player's tiers (Save names them), and its new items
stay in sight. Renewing it is `FilterSources`: the commits and hashes of the last NeverSink and FilterBlade files for that
game; the player's filters carry over by rule name. One Waypoint serving two games at once would then need both sets there,
chosen by the checkout's client.

### Accounts

The list is read from the checkout's save database (`auth.db` and `characters.db` from LocalExile's database split on, or an
old `saves.db` until the servers migrate it) through the adapter, with nothing running or built: every account with
its characters, nothing secret. Showing the section reads it; **Reload accounts** reads it again.

**Register** and **Create** are the dev protocol's `register`, `login` and `create_character` (the server's GettingStarted
step 8), so they work beside running servers. The character is created in Standard; the game's own creation screen offers
the other leagues. The dev host stays running afterwards (it shares the save databases with Auth and neither caches them);
**Stop dev host** ends it, and so do Stop all and stopping everything on exit. Its output is the checkout's
`logs\launcher-host.log`.

**Create account…**, **Duplicate…**, **Rename…**, **Set password…** and **Delete account…** change the database directly, so
they want the game and every server stopped, are reviewed in their dialog, are backed up first, and are refused when the
account changed since the list was read ([account-management.md](account-management.md)). A database whose layout the
adapter does not know can be browsed but not changed.
When a monitored server or the client stops, Waypoint checks the current workspace again before enabling account edits.

### LECE (LocalExile Client Extender)

**Settings → LECE (LocalExile Client Extender)** manages the optional, opt-in LECE client extender for Path of Exile
**3.29.3c** and **3.29.3d**. It is **off by default** for every LocalExile folder and never modifies stock `Client/Game.exe`,
`Client/Content.ggpk` or `Client/Bundles2/`.

- **Install & update:** **Install / Update from GitHub** downloads the latest `win-x64` bundle from
  `LocalExile/LocalExile-ClientExtender`, checks its SHA-256, and deploys `Client/LocalExile.ClientHost.dll` and
  `Client/nativemods-host/` (plus `addresses/`). **Import local zip…** and **Import dist folder…** accept a local release zip
  or `dist/win-x64/` folder. A linked `Client` folder is refused.
- **Modes & opt-in toggle:** **Proxy (`version.dll`)** (recommended) works on Windows, Linux/Proton (Waypoint appends
  `version=n,b` to `WINEDLLOVERRIDES`), release installs and source checkouts. **Import patch (`.nmimp`)** reversibly adds a
  single PE32+ import entry to `Client/Game.patched.exe` on source checkouts (disabled on release installs because
  `LocalExile.exe` validates `Game.patched.exe` length on startup). Turning the opt-in toggle **off** parks
  `Client/version.dll` as `version.dll.disabled` or unpatches `.nmimp` back to exact original bytes so launches stay vanilla.
- **Dual-side mods:** Mods whose `mod.json` declares `nativeClient` show a **LECE** / **Requires LECE** badge
  (with a warning icon when the extender is off). Installing or enabling a mod with `nativeClient.required: true` while LECE
  is not installed or disabled prompts the user to install and enable LECE first before allowing the mod to be installed or
  enabled. When LECE is already installed and enabled and an enabled or incoming mod's `nativeClient.sdkVersionRange`
  requires a newer LECE SDK version than currently installed, Waypoint automatically queries
  `LocalExile/LocalExile-ClientExtender` releases on GitHub, selects the latest non-prerelease release satisfying all active
  mods' ranges, verifies its SHA-256, updates LECE in place, and rebuilds `Client/Mods/.merged-cache/` if needed (on both
  mod install/enable and pre-launch preflight; offline or conflicting-range cases report an actionable warning/error without
  silently downgrading). Before install, Waypoint lints `.ui` layouts against the 3.29.3d scanner keyword table, validates
  `.datpatch.json`, `spritePatches`, `textPatches`, and VFX payloads (rejecting closed 3.29 `Stats`/`ItemClasses` appends),
  checks cross-mod conflicts, and prompts for explicit confirmation whenever `rawAccess` or stock path `replaces` are
  requested. Server files install into `Mods/Binaries/<id>/`, client payloads into `Client/Mods/<id>/` (excluded from git via
  `.git/info/exclude`, keeping `Client/` self-contained), and `Client/Mods/.merged-cache/` (`content-row-map.json`, merged
  `.datc64` tables, `art/uiimages1.txt`, and text patches) rebuilds deterministically on install, enable/disable and uninstall. A cache that no longer matches the
  enabled mods, the client build or Waypoint is rebuilt before an opted-in launch; a failed rebuild removes it, so the client
  starts with the stock tables. The launch still goes ahead, with a warning in its output and on the Mods section that the
  mods' game data could not be built and why. An update whose `mod.json` no longer declares
  `nativeClient` moves the earlier `Client/Mods/<id>/` to `Mods/.replaced/` and drops it from the ledger and the cache.
  Turning a mod off in My Mods (or `/mod_disable` in game, from the next launch) also turns its client half off: `enabled`
  in `Client/Mods/<id>/mod.json`, with its `files/` set aside as `files.off/`.
- **Source-built dual-side mods:** When a dual-side mod is installed from source (`Mods/Source/<id>/`) and built via **Build**
  or **More → Build all mods**, Waypoint also compiles its client project (`Mods/Source/<id>/Client/*.csproj`, if declared in
  `nativeClient.assembly`) offline against the installed `Client/nativemods-host/LocalExile.Client.Sdk.dll` (via an isolated
  local SDK NuGet feed), validates the assembled client payload (including `.ui` overlays, `.datpatch.json`, and `rawAccess`/replace
  confirmations), and deploys it into `Client/Mods/<id>/` with its ledger entry and `.merged-cache/` rebuild. When LECE is
  enabled and a built dual-side mod is missing its client half in `Client/Mods/<id>/`, My Mods flags it with a warning and
  offers **Build** (or **Reinstall** for release mods), and pre-launch preflight logs a non-blocking warning.
- **Launch environment:** When opted in, Waypoint passes `LECE_HOST_DIR`/`NATIVEMODS_HOST_DIR`, `LECE_ADDRESSES_DIR`/`NATIVEMODS_ADDRESSES_DIR`,
  `LECE_MODS_DIR`/`NATIVEMODS_MODS_DIR`, `LECE_LOG_PATH`/`NATIVEMODS_LOG_PATH` (converted to `Z:\...` on Linux/Proton) and `WINEDLLOVERRIDES=version=n,b`
  (in proxy mode) to `live.ps1` and `LocalExile.exe --json`. When opted out, those variables are stripped.

## Code

| File | Role |
|---|---|
| `App.xaml.cs`, `Repo.cs` | startup, the single instance, the server folder (saved, chosen, changed) and the checkout's paths |
| `LiveScript.cs` | `LiveRequest` (the buttons as `live.ps1` switches) and the PowerShell runner |
| `ServiceMonitor.cs` | the services, found by WMI every two seconds, sampled every second |
| `Shell.xaml`, `Theme.cs`, `ThemePalette.cs`, `WaypointArtwork.cs`, `WindowFrame.cs`, `SnapCaption.cs`, `MainWindow.xaml` | the look: Material Design's controls restyled, the palette and the `Shell.*` colours, the emblem, the sidebar, header and status strip |
| `Dialog.cs`, `DialogWindow.xaml`, `FormWindow.cs` | the message boxes; the dialogs with fields (the first start's checkout chooser, the close choice, the diagnostic preview) |
| `AppearanceDialog.cs`, `ColorPickerDialog.cs`, `AccountActionDialog.cs`, `WindowBehaviorChoices.cs` | the appearance, an account change, the close choices |
| `Workspace.cs`, `OutputPanel.xaml` | the app's side of the adapter: the last inspection, the operations and their output |
| `SetupTab`, `ModsTab`, `BackupsTab`, `SettingsTab` | those sections |
| `ToolsTab`, `ItemCrafterWindow`, `CrafterCatalog.cs`, `CraftedItems.cs`, `ItemImport.cs`, `ItemImportWindow`, `src/Launcher.Core/WaypointToolsMod.cs` | the Tools section; the item crafter, the Gateway's crafter data and the game's wording of modifiers, the saved items, importing an item copied from Path of Building or the game, giving it through the Waypoint Tools mod |
| `Loc.cs`, `src/Launcher.Core/Localization.cs`, `src/Launcher.Core/Resources/` | interface text in XAML and code, the languages (`L.Languages`) and their catalogs |
| `src/Launcher.Core/` | the adapter's client (`RuntimeClient.cs`, `BridgeScripts.cs`), the mods, backups, accounts, setup guidance, checkout discovery, diagnostics, the single instance |
| `scripts/` | the adapter: `RuntimeBridge.ps1` and its parts, `SaveBackup.py`, `AccountData.py` |
| `RuntimeCounters.cs`, `Metrics.cs`, `TimeSeries.cs`, `LineChart.cs` | the runtime counter sessions, the history, the charts (drawn directly: the WPF chart libraries pull in .NET Framework builds of SkiaSharp) |
| `Git.cs`, `PullRequests.cs`, `VersionsTab.xaml.cs` | git in the checkout and the parsing of its output, the open pull requests, the Versions section and its guards |
| `PlayTab.xaml.cs`, `CheckoutUpdates.cs` | the one-time choice page of a source copy (`Editions.MustChoose`); what was Play's daily update there, no longer reached |
| `Editions.cs` | the mode per folder, the guarded change of folder, the characters questions, the question about an old release |
| `FolderList.cs`, `FolderPicker.xaml.cs`, `MissingFolderDialog.cs` | the LocalExile folders Waypoint knows and what each is now; the sidebar's box and list; the question at startup when the saved folder is not there |
| `OperationTimings.cs`, `TimingsTab.xaml.cs` | the Gateway's operation timings (its meter's histogram intervals) and their window |
| `LogTail.cs`, `LogHub.cs` | following the logs, the severities |
| `CommandCatalog.cs`, `Completion.cs`, `ClientBridge.cs` | the Gateway's command list and argument values, the suggestions, the bridge process |
| `DevHost.cs`, `AccountList.cs` | the dev host and its account list |
| `SetupChecks.cs`, `Settings.cs` | the setup checks, the per-user settings |
| `SetupWizard.xaml`, `PortCheck.cs` | the setup guide; what holds a server's port, and the question about it |
| `src/Launcher.Core/LocalExileBuilds.cs` | the client builds a LocalExile folder runs, asked of that LocalExile (`builds`, or a checkout's `ClientBuilds.cs`) |
| `ClientVersionsWindow.cs`, `SteamSignInWindow.cs`, `src/Launcher.Core/SteamDownload.cs`, `ClientVersions.cs`, `CheckoutIgnores.cs` | a folder's game client from Steam: the window, the QR sign-in, the tool and its lines, the versions a folder holds and the switch |
| `src/Launcher.Core/OwnClient.cs` | a release whose client is a link to the user's game folder: LocalExile's warning, and the copy on the user's word |
| `src/Launcher.Core/SetupGuide.cs`, `ClientLocator.cs`, `ClientCopy.cs` | the guide's engine: tools that can be stopped, the prerequisites, the steps, finding a client, the resumable copy |
| `src/Launcher.Core/SwitchToSource.cs` | moving from a release to a source copy: what the choices will do, the older version (`TestedCommit`), Frida, removing the release |
| `Tray.cs` | the tray icon (Windows Forms' NotifyIcon; on Linux Avalonia's TrayIcon, `src/Waypoint.Linux/Tray.cs`) |
| `branding\` | the emblem: `waypoint-master.png`, the reviewed source and how it was made (`waypoint-artwork.json`); `app.ico` of the exe, the window and the tray (16 to 256 px) and the 192 px image of the sidebar, both from `scripts\New-Icon.ps1` |
| `Updates.cs`, `MainWindow.xaml.cs`, `src/Launcher.Core/LauncherFile.cs` | the version, the release check, the self-update (the exe, or on Linux the AppImage it runs from); the update strip |
| `MapViewerData.cs`, `MapPresentation.cs`, `MapCanvas.cs`, `MapViewerWindow` | the map viewer's data, markers and window |
| `src/Waypoint.Linux/` | the Linux app ([Linux](#linux)): its views (copies of these, in Avalonia), `AppTheme.cs` (the palette into its brushes), `Tray.cs` |
| `tools/build-appimage.sh`, `packaging/linux/` | the AppImage: the publish, the desktop entry and `AppRun`, appimagetool and its runtime held to their SHA-256 |
| `InstallTab.xaml`, `LocalExileRelease.cs` (Launcher.Core) | a release install's home; its versions, download, safe extraction, saves copy and `--json` runner |

Tests: `tests/Launcher.Checks` and `tests/*.Tests.ps1` run the core and the adapter on throwaway fixtures (mods, backups,
accounts, settings, discovery, the catalogs, the single instance). `tests/Waypoint.Tests` (the palettes, the `live.ps1` command lines, the server folder, following logs, severities,
command and argument suggestions, the dev host's account list, finding the services, versions and releases, counter
payloads, histogram tags and quantiles, the timings window, chart scales, origin's branches, remote URLs, the launcher's
stashes, pull requests and forks, ages).
`GitUpstreamTests` runs real git on throwaway repositories: a fork as origin against LocalExile, where each branch comes
from, updating, the refusal over a local commit, a pull request, going back.
The other switches (a force-pushed pull request, stash and restore) were run against a throwaway repository with its own
origin; they have no unit test.
The server's side of these hooks has its own tests there (`ChatCommandCatalogTests`, `HostTests`).
