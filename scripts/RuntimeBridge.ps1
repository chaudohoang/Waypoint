# Adapter v1: Windows PowerShell 5.1, upstream LocalExile 3.29.3c / .NET 10 Debug layout.
# All operations use result files; live.ps1 never runs in a pipeline or with captured stdout.
param(
    [Parameter(Mandatory=$true)][ValidateSet('Inspect','Start','Play','Stop','CloseGame','Restart','Build','PrepareClient','Dependencies','Register','Switch','Fetch','ReloadData','Backup','RestoreBackup','ImportSaves','DeleteBackup','BuildMod','BuildMods','EnableMod','DisableMod','ReloadMod','QueryMods','RestoreModChoices','InstallMod','SaveModSettings','UninstallMod','SaveContentSettings','SaveLeagueModules','CreateLeague','SetLeagueVisibility','SetDisabledLeagues','QueryAccounts','ManageAccount','CheckCapture','SetupCapture','StartCapture','StopCapture','FreshSaves')][string]$Action,
    [Parameter(Mandatory=$true)][string]$RepoRoot,
    [ValidateSet('All','Auth','Patch','Gateway')][string]$Service = 'All',
    [Parameter(Mandatory=$true)][string]$ResultPath,
    [switch]$UseLocalProfile,
    [switch]$NoHotReload,
    [switch]$NoBackup,
    [switch]$CaptureAreaLayouts,
    [switch]$StartFresh,
    [ValidateSet('Branch','Remote','PR')][string]$SourceKind = 'Branch',
    [string]$SourceValue = '',
    [string]$BackupId = '',
    [string]$SaveSource = '',
    [string]$ModId = '',
    [string]$ModProject = '',
    [string]$ModIds = '',
    [string]$ModProjects = '',
    [string]$ModStageds = '',
    [string]$ModTargets = '',
    [string]$ModStaged = '',
    [ValidateSet('','Origin','Binaries','Source','Modules','Leagues')][string]$ModTarget = '',
    [string]$ModExpectedHash = '',
    [ValidatePattern('^$|^[0-9a-fA-F]{64}(,[0-9a-fA-F]{64})*$')][string]$ClientExecutableHash = ''
)
. (Join-Path $PSScriptRoot 'ModBridge.ps1')
. (Join-Path $PSScriptRoot 'AccountBridge.ps1')
. (Join-Path $PSScriptRoot 'CaptureBridge.ps1')
. (Join-Path $PSScriptRoot 'ContentBridge.ps1')
$ErrorActionPreference = 'Stop'
$result = $null
$transcribing = $false
$mutex = $null
$hasLock = $false
$script:accountData = $null
$script:stage = 'Checking setup'
$names = @('Patch','Gateway','Auth')
$portMap = @{ Patch = @(12995,8080); Gateway = @(6112); Auth = @(20493,20495) }

function Write-Result($value) {
    $value | ConvertTo-Json -Depth 9 | Set-Content -LiteralPath $ResultPath -Encoding UTF8
}
function Require($condition, [string]$message) { if (-not $condition) { throw $message } }
function At([string]$relative) { Join-Path $script:root $relative }
function Set-Stage([string]$stage, [string]$detail = '') {
    # Waypoint asks an operation to stop with this file: between stages, so what a stage writes is never cut short.
    if ($stage -ne 'Completed' -and (Test-Path -LiteralPath (Join-Path (Split-Path $ResultPath) 'stop.request'))) { throw 'Stopped by the player.' }
    $script:stage = $stage
    if ($Action -eq 'Inspect') { return }
    $progress = @{ Stage=$stage; Detail=$detail; LogPath=(Join-Path (Split-Path $ResultPath) $(if ($Action -eq 'Register') { 'account-service.log' } else { 'operation.log' })) }
    $path = Join-Path (Split-Path $ResultPath) 'progress.json'
    $progress | ConvertTo-Json | Set-Content -LiteralPath ($path + '.tmp') -Encoding UTF8
    Move-Item -LiteralPath ($path + '.tmp') -Destination $path -Force
}
function Same-Path([string]$a, [string]$b) {
    if (-not $a -or -not $b) { return $false }
    try {
        $na = [IO.Path]::GetFullPath($a).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
        $nb = [IO.Path]::GetFullPath($b).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
        if ([IO.Path]::DirectorySeparatorChar -eq '/') { return $na -ceq $nb }
        return $na -ieq $nb
    } catch { return $false }
}
function Import-RuntimeProfile {
    $script:profile = 'Upstream live.ps1'
    if ($UseLocalProfile -and (Test-Path -LiteralPath (At 'scripts/dev/live.local.ps1'))) {
        # Inspection does not execute arbitrary profile code. Adapter v1 accepts constant Game_* assignments only.
        $script:profile = 'Local runtime wrapper'
        $path = At 'config/runtime.local.ps1'
        Require (Test-Path -LiteralPath $path) 'Local runtime wrapper exists but config/runtime.local.ps1 is missing.'
        $tokens = $null; $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
        Require (-not $errors.Count) 'The local runtime profile has PowerShell syntax errors.'
        foreach ($statement in $ast.EndBlock.Statements) {
            Require ($statement -is [System.Management.Automation.Language.AssignmentStatementAst]) 'Adapter v1 supports only constant Game_* assignments in the local profile.'
            $variable = $statement.Left.Extent.Text
            Require ($variable -match '^\$env:(Game_[A-Za-z0-9_]+)$') 'Only Game_* environment assignments are supported in the local profile.'
            $key = $Matches[1]
            $expression = $statement.Right
            if ($expression -is [System.Management.Automation.Language.CommandExpressionAst]) { $expression = $expression.Expression }
            Require ($expression -is [System.Management.Automation.Language.StringConstantExpressionAst]) 'Local runtime values must be literal strings; complex profiles need a newer adapter.'
            [Environment]::SetEnvironmentVariable($key, $expression.Value, 'Process')
        }
    }
    # Game_GGPK: LocalExile stopped reading it when its servers stopped opening the client's files; a profile from before
    # may still name the old default. The client's files are found in Client, in either layout (Get-ClientLayout).
    foreach ($entry in @{
        Game_BIND='127.0.0.1'; Game_LOGIN_PORT='20493'; Game_GATEWAY_PORT='6112'; Game_AUTH_CONTROL_PORT='20495';
        Game_PATCH_TCP_PORT='12995'; Game_PATCH_URL='http://127.0.0.1:8080/'; Game_CLIENT_EXE='Client/Game.exe'; Game_GGPK='Client/Content.ggpk'
    }.GetEnumerator()) {
        $value = [Environment]::GetEnvironmentVariable($entry.Key)
        Require (-not $value -or $value -ieq $entry.Value) "Adapter v1 requires the standard local value for $($entry.Key)."
    }
    Require (-not $env:Game_TLS_PFX -and -not $env:Game_CDN_PASSTHROUGH -and -not $env:Game_PATCH_WEB_ROOT -and -not $env:Game_PATCH_BACKUP_WEB_ROOT) 'Custom TLS/CDN patch settings are not supported by adapter v1.'
    Resolve-SaveLayout
}
# Where the saves are. A LocalExile with sql/base/characters/ (a checkout or a release from the database split on) keeps
# accounts in auth.db and everything else in characters.db, and its first server start moves an old data/saves.db over
# (its Agents/docs/dev/databases.md); an older one keeps everything in saves.db. $script:savePath names the saves either
# way: characters.db, or saves.db. $script:earlierSavePath is the data/saves.db a split LocalExile still migrates: its
# backups stay in the same backup folder, and it is backed up and set aside with the new files until the servers move it.
function Resolve-SaveLayout {
    $script:splitSaves = Test-Path -LiteralPath (At 'sql/base/characters') -PathType Container
    $script:earlierSavePath = ''
    $script:authPath = ''
    if (-not $script:splitSaves) {
        $script:savePath = if ($env:Game_SAVES_DB) { [IO.Path]::GetFullPath((Join-Relative $env:Game_SAVES_DB)) } else { At 'data/saves.db' }
        return
    }
    $script:savePath = if ($env:Game_CHARACTERS_DB) { [IO.Path]::GetFullPath((Join-Relative $env:Game_CHARACTERS_DB)) } else { At 'data/characters.db' }
    # The servers' rule (SaveDatabase.AuthPathFor): auth.db beside characters.db, else <name>-auth.db beside the file.
    $name = [IO.Path]::GetFileNameWithoutExtension($script:savePath)
    $script:authPath = if ($env:Game_AUTH_DB) { [IO.Path]::GetFullPath((Join-Relative $env:Game_AUTH_DB)) }
        else { Join-Path (Split-Path $script:savePath) $(if ($name -ieq 'characters') { 'auth.db' } else { $name + '-auth.db' }) }
    # The servers migrate data/saves.db only for the default characters.db (SavesMigration.MigrateIfNeeded).
    if (Same-Path $script:savePath (At 'data/characters.db')) { $script:earlierSavePath = At 'data/saves.db' }
}
# The save files as they are now, each with the name it has in a backup. A split LocalExile whose servers have not yet
# moved data/saves.db over has only that.
function Get-SaveFiles {
    if (-not $script:splitSaves) { return @(@{ Name='saves.db'; Path=$script:savePath } | Where-Object { Test-Path -LiteralPath $_.Path }) }
    $current = @(@{ Name='characters.db'; Path=$script:savePath }, @{ Name='auth.db'; Path=$script:authPath } | Where-Object { Test-Path -LiteralPath $_.Path })
    if ($current.Count) { return $current }
    if ($script:earlierSavePath -and (Test-Path -LiteralPath $script:earlierSavePath)) { return @(@{ Name='saves.db'; Path=$script:earlierSavePath }) }
    return @()
}
# The helper's database arguments: saves.db, or characters.db and its auth.db. Until a split LocalExile's servers have
# moved an old data/saves.db over, the accounts are still there.
function Get-AccountDatabases {
    if (-not $script:splitSaves) { return @($script:savePath) }
    if (-not (Test-Path -LiteralPath $script:savePath) -and -not (Test-Path -LiteralPath $script:authPath) -and
        $script:earlierSavePath -and (Test-Path -LiteralPath $script:earlierSavePath)) { return @($script:earlierSavePath) }
    return @($script:savePath, $script:authPath)
}
# Every file a restore or a fresh start sets aside, with its journal: the new files and an unmigrated saves.db.
function Get-SavePaths {
    $paths = @($script:savePath)
    if ($script:authPath) { $paths += $script:authPath }
    if ($script:earlierSavePath) { $paths += $script:earlierSavePath }
    foreach ($path in $paths) { foreach ($suffix in @('','-wal','-shm')) { $path + $suffix } }
}
# Waypoint's own .NET executable (--waypoint-helper) runs SQLite backups, empty DB creation and account
# operations natively without requiring Python. Standalone adapter invocations fall back to Python when unset.
function Get-WaypointHelper {
    if (-not $env:WAYPOINT_HELPER -or -not (Test-Path -LiteralPath $env:WAYPOINT_HELPER -PathType Leaf)) { return $null }
    $prefix = @()
    if ($env:WAYPOINT_HELPER_PREFIX) { $prefix = @($env:WAYPOINT_HELPER_PREFIX) }
    return @{ Exe=$env:WAYPOINT_HELPER; Prefix=$prefix }
}
function Quote-NativeArg([string]$arg) {
    if ($arg.Length -eq 0) { return '""' }
    if ($arg -notmatch '[\s"]') { return $arg }
    $escaped = [regex]::Replace($arg, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}
# Starts the native helper with redirected pipes so a WinExe (Waypoint.exe) always blocks until exit and returns stdout/exit code.
function Invoke-WaypointHelper($helper, [string[]]$helperArgs, [string]$stdinText = $null) {
    $allArgs = @($helper.Prefix) + @('--waypoint-helper') + @($helperArgs)
    $psi = [Diagnostics.ProcessStartInfo]::new($helper.Exe)
    $psi.WorkingDirectory = $script:root
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = ($null -ne $stdinText)
    if ($psi.PSObject.Properties['ArgumentList']) {
        foreach ($a in $allArgs) { $psi.ArgumentList.Add($a) }
    } else {
        $psi.Arguments = (@($allArgs | ForEach-Object { Quote-NativeArg $_ }) -join ' ')
    }
    $p = [Diagnostics.Process]::Start($psi)
    try {
        $outTask = $p.StandardOutput.ReadToEndAsync()
        $errTask = $p.StandardError.ReadToEndAsync()
        if ($null -ne $stdinText) {
            $writer = [IO.StreamWriter]::new($p.StandardInput.BaseStream, [Text.UTF8Encoding]::new($false), 4096, $false)
            $writer.WriteLine($stdinText)
            $writer.Dispose()
        }
        $p.WaitForExit()
        return @{ ExitCode=$p.ExitCode; Stdout=$outTask.Result; Stderr=$errTask.Result }
    } finally { $p.Dispose() }
}
# Copies save files with the online backup (native .NET helper, else SaveBackup.py), all in one consistent read. $files: @{ Name; Path } each.
function Copy-SaveFiles($files, [string]$destination) {
    $arguments = @()
    foreach ($file in @($files)) { Assert-Physical $file.Path; $arguments += @($file.Path, (Join-Path $destination $file.Name)) }
    $helper = Get-WaypointHelper
    if ($helper) {
        $res = Invoke-WaypointHelper $helper (@('save-backup') + $arguments)
        if ($res.Stdout) { Write-Host $res.Stdout.TrimEnd() }
        if ($res.Stderr) { Write-Host $res.Stderr.TrimEnd() }
        return $res.ExitCode -eq 0
    }
    & (Get-Python) (Join-Path $PSScriptRoot 'SaveBackup.py') @arguments | Out-Host
    return $LASTEXITCODE -eq 0
}
function Get-ContentEnvironment {
    $modules = if ($env:Game_MODULES_FOLDER) { Join-Relative $env:Game_MODULES_FOLDER } else { At 'Modules' }
    $leagues = if ($env:Game_LEAGUES_FOLDER) { Join-Relative $env:Game_LEAGUES_FOLDER } else { At 'Leagues' }
    $choices = if ($env:Game_LEAGUE_MODULES) { Join-Relative $env:Game_LEAGUE_MODULES } else { At 'data/league-modules.json' }
    $disabled = if ($env:Game_DISABLED_LEAGUES) { Join-Relative $env:Game_DISABLED_LEAGUES } else { At 'data/disabled-leagues.json' }
    $hook = At 'src/GameServer.Core/Accounts/LeagueCatalog.cs'
    $canChoose = $false; $leagueMods = $false; $canDisable = $false
    if (Test-Path -LiteralPath $hook -PathType Leaf) {
        Assert-Physical $hook
        if ((Get-Item -LiteralPath $hook).Length -lt 1048576) {
            $catalog = [IO.File]::ReadAllText($hook)
            $canChoose = $catalog.Contains('Game_LEAGUE_MODULES')
            # A mod of the leagues that list it, and the leagues a mod brings (LocalExile's ModFolders, 2026-11-26).
            $leagueMods = $catalog.Contains('ModFolders.On')
            # Leagues and modes turned off by their user (LocalExile's LeagueCatalog.Disable, data/disabled-leagues.json).
            $canDisable = $catalog.Contains('Game_DISABLED_LEAGUES')
        }
    }
    $settingsHook = At 'src/GameServer.Gateway/Modding/ModSettings.cs'
    $canEditSettings = (-not $script:isRelease) -and (Test-Path -LiteralPath $settingsHook -PathType Leaf)
    $hostHook = At 'src/GameServer.Gateway/Modding/ModHost.cs'
    $canCreate = $false
    if (-not $script:isRelease -and (Test-Path -LiteralPath $hostHook -PathType Leaf)) {
        Assert-Physical $hostHook
        if ((Get-Item -LiteralPath $hostHook).Length -lt 1048576) { $canCreate = [IO.File]::ReadAllText($hostHook).Contains('ReadLeagueImages') }
    }
    # A release has no source to look at, so what it takes follows from its version, as for its mods
    # (Test-LegacyReleaseMods). Every release from 0.2.0-beta on starts its servers in its own folder and reads there the
    # league module choices (data\league-modules.json) and the module and league settings (data\modules, data\leagues);
    # data\ is its user's own, and no update of a release writes there. It also ships its leagues as source with the
    # compiler that builds them at each start, so a league made here loads like its own, and an update, which writes only
    # the files of its zip, leaves that league's folder alone. The leagues that came with the release are the release's
    # files, which an update writes over: those are not hidden or shown here (ShippedLeaguesFixed).
    # A release reads data\disabled-leagues.json when its GameServer.Core names the setting (a release built with
    # LocalExile's LeagueCatalog.Disable, or one with it added as a core patch); without it the leagues and modes stay as they are.
    if ($script:isRelease) {
        $canChoose = $canEditSettings = $canCreate = -not (Test-LegacyReleaseMods); $leagueMods = Test-ReleaseAfter '0.6.0'; $canDisable = $false
        $core = At 'app/GameServer.Core.dll'
        if ((Test-Path -LiteralPath $core -PathType Leaf) -and (Get-Item -LiteralPath $core).Length -lt 67108864) {
            Assert-Physical $core
            # The name as the assembly stores it: UTF-16, read byte for byte so either alignment is found.
            $name = -join ('Game_DISABLED_LEAGUES'.ToCharArray() | ForEach-Object { "$_`0" })
            # Keep only one block and enough overlap to find a name across the boundary.
            $encoding = [Text.Encoding]::GetEncoding(28591)
            $block = New-Object byte[] 32768
            $keep = 0
            $stream = [IO.File]::OpenRead($core)
            try {
                while (($read = $stream.Read($block, $keep, $block.Length - $keep)) -gt 0) {
                    $length = $keep + $read
                    if ($encoding.GetString($block, 0, $length).Contains($name)) { $canDisable = $true; break }
                    $keep = [Math]::Min($length, $name.Length - 1)
                    [Array]::Copy($block, $length - $keep, $block, 0, $keep)
                }
            } finally { $stream.Dispose() }
        }
    }
    return @{ Modules=[IO.Path]::GetFullPath($modules); Leagues=[IO.Path]::GetFullPath($leagues); Choices=[IO.Path]::GetFullPath($choices); Disabled=[IO.Path]::GetFullPath($disabled); CanDisable=$canDisable; CanChoose=$canChoose; CanEditSettings=$canEditSettings; CanCreate=$canCreate; ShippedLeaguesFixed=[bool]$script:isRelease; Mods=$(if ($leagueMods -and $env:Game_MODS -ne '0') { [IO.Path]::GetFullPath((Get-ModFolder)) } else { '' }) }
}
function Join-Relative([string]$path) { if ([IO.Path]::IsPathRooted($path)) { $path } else { At $path } }
function Get-Inventory {
    # Failure to inspect listeners or processes must fail closed, never report an empty/free machine.
    $script:processes = @(Get-CimInstance Win32_Process)
    $script:byId = @{}
    foreach ($p in $script:processes) { $script:byId[[int]$p.ProcessId] = $p }
    $script:listeners = @(Get-NetTCPConnection -State Listen)
}
# Waypoint's short-lived read-only Gateway listing runs (commands, values <kind>, crafter, labyrinth [date]) are never
# a running server: neither on a source checkout (dotnet ... GameServer.Gateway.dll commands) nor on a release
# (app\GameServer.Gateway.exe commands, or app/GameServer.Gateway commands on Linux).
function Test-GatewayToolMode($process) {
    if (-not $process -or -not $process.CommandLine) { return $false }
    return $process.CommandLine -imatch 'GameServer\.Gateway(?:\.(?:dll|exe))?["'']?\s+(commands|values|crafter|labyrinth)(?:\s|$)'
}
function Owned-Server($process, [string]$name) {
    if ($name -eq 'Gateway' -and (Test-GatewayToolMode $process)) { return $false }
    # A release runs each server's own executable from app\, under LocalExile.exe.
    if ($script:isRelease) { return $process -and (Same-Path $process.ExecutablePath (At "app\GameServer.$name.exe")) }
    if (-not $process -or $process.Name -ine 'dotnet.exe') { return $false }
    $configs = @("src\GameServer.$name\bin\Debug\net10.0\GameServer.$name.dll", "src\GameServer.$name\bin\Release\net10.0\GameServer.$name.dll")
    $arguments = Split-Arguments $process.CommandLine
    if ($arguments.Count -lt 2) { return $false }
    $expectedCount = if ($name -eq 'Auth') { 3 } else { 2 }
    if ($arguments.Count -ne $expectedCount) { return $false }
    if ($name -eq 'Auth' -and $arguments[2] -ine 'serve') { return $false }
    # An absolute DLL alone doesn't establish the working directory (and hence save/config identity).
    # Upstream starts a dedicated cmd with checkout-specific absolute log destinations: verify that parent too.
    $relative = $null
    foreach ($candidate in $configs) {
        if ($arguments[1] -ieq $candidate -or (Same-Path $arguments[1] (At $candidate))) { $relative = $candidate; break }
    }
    if (-not $relative) { return $false }
    $parent = $script:byId[[int]$process.ParentProcessId]
    if (-not $parent -or $parent.Name -ine 'cmd.exe' -or $parent.CreationDate -gt $process.CreationDate) { return $false }
    # live.ps1 names the DLL by its path under the checkout, or (LocalExile's launcher since 2026-10-31) by its full path
    # (quoted when it holds a space) with the whole line in quotes: /c "dotnet <checkout>\src\...dll 1>"log" 2>"err"".
    $tail = $(if ($name -eq 'Auth') { ' serve' }) + ' 1>"' + (At "logs\live-$($name.ToLower()).log") + '" 2>"' + (At "logs\live-$($name.ToLower()).err") + '"'
    return $parent.CommandLine.TrimEnd() -imatch ('/c\s+("?)dotnet\s+("?)(' + [regex]::Escape($relative) + '|' + [regex]::Escape((At $relative)) + ')\2' + [regex]::Escape($tail) + '\1$')
}
function Split-Arguments([string]$line) { [NativeRuntime]::Arguments($line) }
function Owned-Watcher($process) {
    if (-not $process -or $process.Name -ine 'dotnet.exe') { return $false }
    $args = @(Split-Arguments $process.CommandLine)
    if ($args.Count -ne 7 -or ($args[1..6] -join ' ') -cne 'watch run --project src\GameServer.Gateway --non-interactive --') { return $false }
    $parent = $script:byId[[int]$process.ParentProcessId]
    if (-not $parent -or $parent.Name -ine 'cmd.exe' -or $parent.CreationDate -gt $process.CreationDate) { return $false }
    $tail = 'dotnet watch run --project src\GameServer.Gateway --non-interactive -- 1>"' + (At 'logs\live-gateway.log') + '" 2>"' + (At 'logs\live-gateway.err') + '"'
    return $parent.CommandLine.TrimEnd() -imatch ('/c\s+' + [regex]::Escape($tail) + '$')
}
function Descends-From($process, $ancestor) {
    if (-not $process -or -not $ancestor) { return $false }
    $current = $process
    for ($i=0; $i -lt 8; $i++) {
        if ($current.ProcessId -eq $ancestor.ProcessId) { return $current.CreationDate -eq $ancestor.CreationDate }
        $parent = $script:byId[[int]$current.ParentProcessId]
        if (-not $parent -or $parent.CreationDate -gt $current.CreationDate) { return $false }
        $current = $parent
    }
    return $false
}
function Owned-WatchedGateway($process, $watcher) {
    return $process -and ((Same-Path $process.ExecutablePath (At 'src\GameServer.Gateway\bin\Debug\net10.0\GameServer.Gateway.exe')) -or
        (Same-Path $process.ExecutablePath (At 'src\GameServer.Gateway\bin\Release\net10.0\GameServer.Gateway.exe'))) -and (Descends-From $process $watcher)
}
# A LocalExile server or watcher, of this checkout or any other: what live.ps1 stops by name.
function Test-ServerProcess($process) {
    if (Test-GatewayToolMode $process) { return $false }
    if ($process.Name -notin @('dotnet.exe','cmd.exe','GameServer.Gateway.exe','GameServer.Auth.exe','GameServer.Patch.exe')) { return $false }
    return $process.CommandLine -match 'GameServer\.(Gateway|Auth|Patch)(\.dll|\.exe|[\\\s"]|$)' -and $process.CommandLine -notmatch '\s(build|test)\s|GameServer\.(Gateway|Auth|Patch)\.Tests'
}
# A server's port held by a process this checkout does not own: the message names the program. OtherProgram is a program
# that is no LocalExile server (Steam's helper on 8080, say): it blocks a start, but not a change of mods, modules, leagues
# or accounts, since it holds none of their files. A process Waypoint cannot name is never one.
function Get-PortConflict([int]$port, [string]$name, [int]$owner) {
    $holder = $script:byId[$owner]
    $named = $holder -and $holder.Name
    $message = if ($named) { "Port $port is used by $($holder.Name) (PID $owner). $name needs this port." }
               else { "Port $port is used by another program (PID $owner). $name needs this port." }
    return [pscustomobject]@{ Message=$message; OtherProgram=($named -and -not (Test-ServerProcess $holder)) }
}
function Get-Snapshot {
    Get-Inventory
    $conflicts = [Collections.Generic.List[string]]::new()
    $portsInUse = [Collections.Generic.List[string]]::new()
    $services = @()
    $watchers = @($script:processes | Where-Object { Owned-Watcher $_ })
    if ($watchers.Count -gt 1) { $conflicts.Add('Multiple Gateway watchers belong to this checkout.') }
    foreach ($name in $names) {
        $owned = @($script:processes | Where-Object { Owned-Server $_ $name })
        $watcher = $null
        if ($name -eq 'Gateway' -and $watchers.Count) {
            $watcher = $watchers[0]
            $owned += @($script:processes | Where-Object { Owned-WatchedGateway $_ $watcher })
        }
        if ($owned.Count -gt 1) { $conflicts.Add("Multiple $name processes belong to this checkout.") }
        $process = $owned | Select-Object -First 1
        $ready = $null -ne $process
        foreach ($port in $portMap[$name]) {
            $onPort = @($script:listeners | Where-Object { $_.LocalPort -eq $port })
            if (-not $onPort.Count) { $ready = $false }
            foreach ($connection in $onPort) {
                if (-not $process -or $connection.OwningProcess -ne $process.ProcessId) {
                    $held = Get-PortConflict $port $name ([int]$connection.OwningProcess)
                    $conflicts.Add($held.Message)
                    if ($held.OtherProgram) { $portsInUse.Add($held.Message) }
                    $ready = $false
                }
            }
        }
        $status = if ($ready) { 'Ready' } elseif ($process -or $watcher) { 'Starting' } else { 'Stopped' }
        $detail = if ($ready) { 'Owned process; all required ports listening' } elseif ($process -or $watcher) { 'Starting, rebuilding or restarting; inspect Gateway output for errors' } else { 'No verified process for this checkout' }
        if ($watcher) { $detail += " | hot reload watcher PID $($watcher.ProcessId)" }
        $row = New-Service $name $status $process $detail $portMap[$name]
        $row.WatchProcessId = if ($watcher) { [int]$watcher.ProcessId } else { 0 }
        $services += $row
    }
    # Upstream live.ps1 stops processes by name before launch, even before they hold a port.
    # Block foreign server/watch processes as well as foreign listeners so upstream cannot kill them.
    foreach ($p in $script:processes) {
        if (-not (Test-ServerProcess $p)) { continue }
        $ownedProcess = $false
        foreach ($s in $services) {
            if ($p.ProcessId -eq $s.ProcessId) { $ownedProcess = $true }
            if ($s.ProcessId -and $script:byId[$s.ProcessId].ParentProcessId -eq $p.ProcessId) { $ownedProcess = $true }
        }
        foreach ($w in $watchers) { if ((Descends-From $p $w) -or $p.ProcessId -eq $w.ParentProcessId) { $ownedProcess = $true } }
        if (-not $ownedProcess) { $conflicts.Add("Another server or watcher is running (PID $($p.ProcessId)). Stop it from its own installation before launching here.") }
    }
    $gamePath = At 'Client/Game.patched.exe'
    $games = @($script:processes | Where-Object { $_.Name -ieq 'Game.patched.exe' -or $_.Name -like 'PathOfExile*.exe' -or $_.Name -ieq 'Game.exe' })
    $ownedGame = @($games | Where-Object { Same-Path $_.ExecutablePath $gamePath })
    if ($games.Count -gt $ownedGame.Count -or $ownedGame.Count -gt 1) { $conflicts.Add('Another game client is running. Close it before launching or restarting services.') }
    $game = $ownedGame | Select-Object -First 1
    $services += New-Service 'Game' $(if ($game) { 'Running' } else { 'Stopped' }) $game $(if ($game) { 'Prepared client for this checkout' } else { 'Launches only through live.ps1 -ClientOnly' }) @()
    $requirements = @(
        @{ Name='.NET 10 SDK'; Ready=(Test-Sdk); Detail='Install .NET 10 SDK; check with dotnet --list-sdks' },
        @{ Name='Launch adapter'; Ready=((Test-Path -LiteralPath (At 'scripts/dev/live.ps1')) -and ((Get-Content -LiteralPath (At 'scripts/dev/live.ps1') -Raw) -match '\$ClientOnly')); Detail='scripts/dev/live.ps1 must support -ClientOnly and -Only' },
        @{ Name='Original client'; Ready=(Test-Path -LiteralPath (At 'Client/Game.exe')); Detail=(Get-ClientDetail) },
        @{ Name='Prepared client'; Ready=(Test-Path -LiteralPath $gamePath); Detail='Follow Agents/GettingStarted.md steps 4-5 to prepare Game.patched.exe' },
        @{ Name='Client archive'; Ready=((Get-ClientLayout) -eq 'Standalone' -or ((Get-ClientLayout) -eq 'Steam' -and (Test-SteamLayoutAccepted))); Detail=(Get-ArchiveDetail) },
        @{ Name='Login keys'; Ready=(Test-Path -LiteralPath (At 'data/login-keys.json')); Detail='data/login-keys.json must match the prepared client; never regenerate existing keys casually' },
        @{ Name='Python'; Ready=(Test-Python); Detail='Python 3.9+ is required for data extraction' },
        @{ Name='Node.js'; Ready=([bool](Get-Command node -ErrorAction SilentlyContinue)); Detail='Node.js is required for bundle decompression' },
        @{ Name='Bundle decompressor'; Ready=(Test-Path -LiteralPath (At 'Tools/ooz/node_modules/ooz-wasm')); Detail='From Tools/ooz run npm install' }
    )
    if ($script:profile -eq 'Local runtime wrapper') {
        $requirements += @{ Name='Existing save database'; Ready=(Test-Path -LiteralPath $script:savePath); Detail="Local runtime uses $script:savePath" }
    }
    $commit = ''; $branch = ''
    if ((Test-Path -LiteralPath (At '.git')) -and (Get-Command git -ErrorAction SilentlyContinue)) {
        $commit = [string](& git -C $script:root rev-parse HEAD 2>$null)
        $branch = [string](& git -C $script:root branch --show-current 2>$null)
    }
    $builds = @($names | ForEach-Object {
        $dll = At "src/GameServer.$_/bin/Debug/net10.0/GameServer.$_.dll"
        if (Test-Path -LiteralPath $dll) { "$_=" + (Get-Item -LiteralPath $dll).VersionInfo.ProductVersion } else { "$_=not built" }
    })
    $sourceLabel = $branch
    $selectionPath = Get-SourceSelectionPath
    if (-not $branch -and (Test-Path -LiteralPath $selectionPath)) {
        Assert-Physical $selectionPath
        try {
            if ((Get-Item -LiteralPath $selectionPath).Length -lt 32768) {
                $selection = Get-Content -LiteralPath $selectionPath -Raw | ConvertFrom-Json
                if ($selection.Commit -eq $commit -and $selection.Kind -eq 'PR' -and $selection.Value -match '^[1-9][0-9]{0,8}$') { $sourceLabel = "PR #$($selection.Value)" }
                elseif ($selection.Commit -eq $commit -and $selection.Kind -eq 'Remote' -and $selection.Value.StartsWith('refs/remotes/')) { $sourceLabel = $selection.Value.Substring('refs/remotes/'.Length) }
            }
        } catch { $sourceLabel = '' }
    }
    $accountBlock = ''
    try { Assert-AccountsStopped ([pscustomobject]@{ Conflicts=$conflicts.ToArray(); PortsInUse=$portsInUse.ToArray(); Services=$services }) }
    catch { $accountBlock = $_.Exception.Message }
    @{ Root=$script:root; Profile=$script:profile; SaveDatabase=$script:savePath; AuthDatabase=$script:authPath; EarlierSaveDatabase=$script:earlierSavePath; SourceCommit=$commit; SourceBranch=$branch; AccountWriteBlockedReason=$accountBlock;
       SourceLabel=$sourceLabel; BuildCommit=($builds -join '; '); Requirements=@($requirements); Services=@($services); Conflicts=@($conflicts.ToArray()); PortsInUse=@($portsInUse.ToArray()); ModEnvironment=(Get-ModEnvironment $services); Capture=(Get-CaptureSnapshot $services); Content=(Get-ContentEnvironment) }
}
function Get-SourceSelectionPath {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $key = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($script:root.ToLowerInvariant())))).Replace('-','') }
    finally { $sha.Dispose() }
    return Join-Path (Join-Path (Get-WaypointData) 'source-selections') ($key + '.json')
}
function Test-Sdk {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { return $false }
    $sdks = @(& dotnet --list-sdks)
    return [bool]($sdks | Where-Object { $_ -match '^10\.' })
}
# The Python the extraction would run (the checkout's .venv, else the one on PATH) must be a 3.9 or newer: a bare Get-Command
# would also count the Microsoft Store's python shortcut, which is no Python.
function Test-Python {
    $python = $null
    foreach ($candidate in @((At '.venv/Scripts/python.exe'), (At '.venv/bin/python'))) { if (Test-Path -LiteralPath $candidate) { $python = $candidate; break } }
    if (-not $python) { foreach ($name in 'python', 'python3') { $command = Get-Command $name -ErrorAction SilentlyContinue; if ($command) { $python = $command.Source; break } } }
    if (-not $python) { return $false }
    try { & $python -c 'import sys; sys.exit(sys.version_info < (3, 9))' 2>$null | Out-Null } catch { return $false }
    return $LASTEXITCODE -eq 0
}
function New-Service($name, $status, $process, $detail, $ports) {
    $memory = 0; $cpu = 0; $uptime = ''; $started = ''; $processId = 0
    if ($process) {
        $processId = [int]$process.ProcessId
        $started = $process.CreationDate.ToUniversalTime().ToString('o')
        $uptime = ((Get-Date) - $process.CreationDate).ToString('dd\.hh\:mm\:ss')
        try { $p = Get-Process -Id $processId; $memory = [math]::Round($p.WorkingSet64 / 1MB,1); $cpu = $p.TotalProcessorTime.TotalSeconds } catch {}
    }
    @{ Name=$name; Status=$status; ProcessId=$processId; StartedUtc=$started; Detail=$detail; Ports=@($ports); MemoryMb=$memory; CpuSeconds=$cpu; Uptime=$uptime }
}
function Assert-CanStart($snapshot) {
    Require (-not $snapshot.Conflicts.Count) ($snapshot.Conflicts -join "`n")
    $missing = @($snapshot.Requirements | Where-Object { -not $_.Ready } | ForEach-Object { "$($_.Name): $($_.Detail)" })
    Require (-not $missing.Count) ($missing -join "`n")
}
function Start-Services($snapshot, [string[]]$selected) {
    Assert-CanStart $snapshot
    if ($CaptureAreaLayouts -and 'Gateway' -in $selected) {
        $null = Check-CaptureDependencies
        $existing = @($snapshot.Services | Where-Object { $_.Name -eq 'Gateway' -and ($_.ProcessId -or $_.WatchProcessId) })
        Require (-not $existing.Count -or (Test-CaptureGatewayEnabled $snapshot.Services)) 'Close the game, then restart Gateway to enable capture.'
    }
    $missing = @($selected | Where-Object { $n = $_; -not ($snapshot.Services | Where-Object { $_.Name -eq $n -and $_.Status -eq 'Ready' }) })
    if (-not $missing.Count) { return }
    if ('Gateway' -in $missing) { Backup-Saves $snapshot }
    # live.ps1 rebuilds dependencies. Do not overwrite assemblies while any owned server is running.
    $running = @($snapshot.Services | Where-Object { $_.Name -ne 'Game' -and ($_.ProcessId -or $_.WatchProcessId) })
    if ($running.Count) {
        # A selected service that is alive but not ready should not be silently restarted.
        Require (-not @($running | Where-Object { $_.Name -in $missing }).Count) 'A selected service is still starting or unhealthy. Inspect its log, then stop it explicitly.'
        foreach ($n in $missing) {
            $dll = At "src/GameServer.$n/bin/Debug/net10.0/GameServer.$n.dll"
            Require (Test-Path -LiteralPath $dll) "Build $n first: stop servers, then click Build checkout."
            Require ($snapshot.SourceCommit -and (Get-Item -LiteralPath $dll).VersionInfo.ProductVersion.Contains($snapshot.SourceCommit)) 'Existing binaries do not match the selected commit. Stop servers, then Build checkout.'
        }
        & git -C $script:root diff --quiet HEAD --
        Require ($LASTEXITCODE -eq 0) 'The checkout has uncommitted changes. Stop servers and build before starting additional services.'
    }
    Set-Stage 'Extracting data' 'Checking the upstream extraction manifest; missing or outdated data will be generated.'
    # A LocalExile whose servers read the game data from client.db extracts only what they still read, as its live.ps1 does.
    $extract = At 'scripts/dev/extract-data.ps1'
    $extractArguments = @{}
    if ((Get-Content -LiteralPath $extract -Raw) -match '\[switch\]\$Servers\b') { $extractArguments.Servers = $true }
    & $extract @extractArguments
    if (-not $running.Count) {
        Set-Stage 'Building services' ($missing -join ', ')
        foreach ($name in $missing) {
            & dotnet build (At "src/GameServer.$name") --nologo -v minimal
            Require ($LASTEXITCODE -eq 0) "Build failed for $name. Open this operation's log."
        }
    }
    if ('Gateway' -in $missing) { Build-GatewayMods -NoDependencies:([bool]$running.Count) -AllowRetire -SourceCommit $snapshot.SourceCommit }
    $latest = Get-Snapshot
    Require (-not $latest.Conflicts.Count) ($latest.Conflicts -join "`n")
    Require (-not @($latest.Services | Where-Object { $_.Name -in $missing -and ($_.ProcessId -or $_.WatchProcessId) }).Count) 'A selected service started during preparation. Refresh and retry without restarting it.'
    Set-Stage 'Starting services' ($missing -join ', ')
    $liveText = Get-Content -LiteralPath (At 'scripts/dev/live.ps1') -Raw
    $watched = -not $NoHotReload -and $liveText.Contains('$NoHotReload') -and $liveText.Contains('watch')
    # Start only verified missing services, using upstream's standard commands and dedicated consoles.
    # Do not invoke live.ps1's broad name/port cleanup: it can force-kill a different checkout or a
    # restarting watch tree. Client launch still goes exclusively through its -ClientOnly workflow.
    $before = @{}
    foreach ($key in @('Game_GATEWAY_ENTER','Game_PACKET_DUMPS','Game_HOT_RELOAD_LOG','Game_WALKMAPS')) { $before[$key] = [Environment]::GetEnvironmentVariable($key) }
    try {
        if (-not $env:Game_GATEWAY_ENTER) { $env:Game_GATEWAY_ENTER = '1' }
        if (-not $env:Game_PACKET_DUMPS) { $env:Game_PACKET_DUMPS = 'logs\packets' }
        $env:Game_WALKMAPS = if ($CaptureAreaLayouts) { '1' } else { '0' }
        $env:Game_HOT_RELOAD_LOG = if ($watched) { At 'logs\live-gateway.err' } else { $null }
        $archive = At ('logs/archive/' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-launcher-' + [guid]::NewGuid().ToString('N').Substring(0,8))
        New-Item -ItemType Directory -Force -Path (At 'logs') | Out-Null
        foreach ($name in $missing) {
            $latest = Get-Snapshot
            Require (-not $latest.Conflicts.Count) ($latest.Conflicts -join "`n")
            Require (-not @($latest.Services | Where-Object { $_.Name -eq $name -and ($_.ProcessId -or $_.WatchProcessId) }).Count) "$name started during preparation. Refresh before retrying."
            foreach ($extension in @('log','err')) {
                $oldLog = At "logs/live-$($name.ToLower()).$extension"
                if (Test-Path -LiteralPath $oldLog) {
                    New-Item -ItemType Directory -Force -Path $archive | Out-Null
                    Move-Item -LiteralPath $oldLog -Destination (Join-Path $archive "live-$($name.ToLower()).$extension")
                }
            }
            Set-Stage 'Starting services' $name
            $command = Server-Command $name ($watched -and $name -eq 'Gateway')
            $line = '/c ' + $command + ' 1>"' + (At "logs\live-$($name.ToLower()).log") + '" 2>"' + (At "logs\live-$($name.ToLower()).err") + '"'
            Start-Process cmd.exe -ArgumentList $line -WorkingDirectory $script:root -WindowStyle Hidden
        }
    } finally {
        foreach ($key in $before.Keys) { [Environment]::SetEnvironmentVariable($key, $before[$key]) }
    }
    Set-Stage 'Waiting for services' 'Verifying ownership of every required listening port.'
    $deadline = (Get-Date).AddSeconds(60)
    do {
        $latest = Get-Snapshot
        Require (-not $latest.Conflicts.Count) ($latest.Conflicts -join "`n")
        $pending = @($latest.Services | Where-Object { $_.Name -in $selected -and $_.Status -ne 'Ready' })
        if (-not $pending.Count) {
            if ('Gateway' -in $missing) { Record-CaptureGateway $latest.Services }
            return
        }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)
    throw 'Servers did not become ready within 60 seconds. Review logs/live-*.log and logs/live-*.err. Partial starts remain visible; use Stop servers to clean up.'
}
function Build-GatewayMods([switch]$NoDependencies, [switch]$AllowRetire, [string]$SourceCommit = '') {
    # Match upstream's pre-Gateway mod build without invoking live.ps1's broad process cleanup.
    # Older revisions have no mod source folder. Binary-only mods and mod-state.txt are not modified here.
    $source = At 'Mods/Source'
    if ($AllowRetire) { Retire-RemovedManagedMods }
    if (-not (Test-Path -LiteralPath $source -PathType Container)) { return }
    Assert-Physical $source
    $projects = @(@(
        foreach ($modDir in Get-ChildItem -LiteralPath $source -Directory) {
            Assert-Physical $modDir.FullName
            Get-ChildItem -LiteralPath $modDir.FullName -Filter *.csproj -File
            $serverDir = Join-Path $modDir.FullName 'Server'
            if (Test-Path -LiteralPath $serverDir -PathType Container) {
                Assert-Physical $serverDir
                Get-ChildItem -LiteralPath $serverDir -Filter *.csproj -File
            }
        }
    ) | Sort-Object FullName)
    foreach ($project in $projects) {
        Assert-Physical $project.FullName
        Set-Stage 'Building mods' $project.BaseName
        $arguments = @('build', $project.FullName, '--nologo', '-v', 'minimal')
        # Beside existing services, reuse the already-built API instead of rebuilding shared assemblies.
        # If an input is missing, the build fails and the user can stop services and build the checkout.
        if ($NoDependencies) { $arguments += '--no-dependencies' }
        & dotnet @arguments
        Require ($LASTEXITCODE -eq 0) "Build failed for mod $($project.BaseName). Gateway was not started; older mod binaries were not accepted as a fallback. Open this operation's log, fix the error, then retry. If dependencies need rebuilding, stop servers and use Build checkout first."
        Record-ModBuild $project.FullName $SourceCommit
    }
}
function Server-Command([string]$name, [bool]$watched) {
    Require ($name -in @('Patch','Gateway','Auth')) 'Unknown service command.'
    if ($name -eq 'Gateway' -and $watched) { return 'dotnet watch run --project src\GameServer.Gateway --non-interactive --' }
    return "dotnet src\GameServer.$name\bin\Debug\net10.0\GameServer.$name.dll" + $(if ($name -eq 'Auth') { ' serve' })
}
function Stop-Services($snapshot, [string[]]$selected) {
    Require (-not @($snapshot.Services | Where-Object { $_.Name -eq 'Game' -and $_.ProcessId }).Count) 'Close the game first using Close game, then stop or restart services.'
    if ('Gateway' -in $selected) { Stop-Capture }
    foreach ($name in @('Gateway','Auth','Patch')) {
        if ($name -notin $selected) { continue }
        Get-Inventory
        $targets = @($script:processes | Where-Object { Owned-Server $_ $name })
        if ($name -eq 'Gateway') { $targets += @($script:processes | Where-Object { Owned-Watcher $_ }) }
        foreach ($target in $targets) {
            Set-Stage 'Stopping services' $name
            $tree = @($script:processes | Where-Object { Descends-From $_ $target })
            # Attach only to the dedicated cmd console verified by Owned-Server. Ctrl+C lets Gateway save.
            # Console attachment must happen in a disposable helper: detaching this PowerShell would invalidate
            # its host handles and break transcript/output handling for the remainder of this operation.
            $helper = Join-Path $PSScriptRoot 'ConsoleSignal.ps1'
            $signalArguments = @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',('"' + $helper + '"'),
                '-TargetId', [string]$target.ProcessId, '-ParentId', [string]$target.ParentProcessId,
                '-StartedUtc', $target.CreationDate.ToUniversalTime().ToString('o'))
            $signal = Start-Process (Join-Path $PSHOME 'powershell.exe') -ArgumentList $signalArguments -WindowStyle Hidden -PassThru
            $null = $signal.Handle
            $signal.WaitForExit()
            Require ($signal.ExitCode -eq 0) "Could not signal $name gracefully. No force termination was attempted."
            $deadline = (Get-Date).AddSeconds(20)
            do {
                $remaining = @($tree | Where-Object {
                    $p = Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue
                    $p -and [math]::Abs(($p.StartTime.ToUniversalTime() - $_.CreationDate.ToUniversalTime()).TotalMilliseconds) -lt 1
                })
                if (-not $remaining.Count) { break }
                Start-Sleep -Milliseconds 250
            } while ((Get-Date) -lt $deadline)
            Require (-not $remaining.Count) "$name's process tree did not stop in 20 seconds. No force termination was attempted."
            Write-Host "$name stopped."
        }
    }
}

function Assert-SetupStopped($snapshot) {
    Require (-not $snapshot.Conflicts.Count) ($snapshot.Conflicts -join "`n")
    Require (-not @($snapshot.Services | Where-Object { $_.ProcessId -or $_.WatchProcessId }).Count) 'Close the game and stop services before preparing the installation or creating an account.'
}
function Assert-Physical([string]$path) {
    $current = [IO.Path]::GetFullPath($path)
    while ($current) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
        Require (-not $item -or -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) "Refusing a redirected save/backup path: $current"
        $current = Split-Path -Parent $current
    }
}
function Get-Python {
    $venv = At '.venv/Scripts/python.exe'
    if (Test-Path -LiteralPath $venv) { return $venv }
    $bundled = At 'Tools/python/python.exe'
    if ($script:isRelease -and (Test-Path -LiteralPath $bundled)) { return $bundled }
    # Skip Microsoft Store's WindowsApps python.exe stub by verifying the executable actually runs Python 3.9+.
    foreach ($command in @(Get-Command python.exe -All -CommandType Application -ErrorAction SilentlyContinue)) {
        try {
            & $command.Source -c 'import sys; sys.exit(sys.version_info < (3, 9))' 2>$null | Out-Null
            if ($LASTEXITCODE -eq 0) { return $command.Source }
        } catch {}
    }
    throw 'Python is required to make a consistent save backup. Install Python or disable automatic backups explicitly.'
}
function Backup-Saves($snapshot) {
    # Bringing another LocalExile's saves in replaces every character here, so it is backed up whatever the preference.
    if ($NoBackup -and $Action -notin @('Backup','ImportSaves')) { Write-Host 'Automatic save backup is disabled.'; return }
    $files = @(Get-SaveFiles)
    if (-not $files.Count) { Write-Host 'No save database exists yet; nothing to back up.'; return }
    $destination = Join-Path (Get-BackupDirectory) ((Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
    Assert-Physical $destination
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Set-Stage 'Backing up saves' 'Creating a consistent SQLite snapshot and checking its integrity.'
    Require (Copy-SaveFiles $files $destination) 'Save backup failed. The requested change was not started. Read the operation log.'
    $lastBuild = ''
    $historyPath = Join-Path (Get-BackupDirectory) 'last-launch.json'
    if (Test-Path -LiteralPath $historyPath) {
        Assert-Physical $historyPath
        try { $lastBuild = (Get-Content -LiteralPath $historyPath -Raw | ConvertFrom-Json).GatewayCommit } catch {}
    }
    # SaveDatabase names what was copied: saves.db (an unmigrated one too), or characters.db with auth.db (AuthDatabase).
    $saved = if ($files[0].Name -eq 'saves.db') { $files[0].Path } else { $script:savePath }
    $metadata = @{ Repository=$script:root; SaveDatabase=$saved; AuthDatabase=$script:authPath; Files=@($files | ForEach-Object { $_.Name }); SourceCommit=$snapshot.SourceCommit; SourceBranch=$snapshot.SourceBranch; SourceLabel=$snapshot.SourceLabel;
       LastBuildCommit=$lastBuild; RequestedKind=$SourceKind; RequestedSource=$SourceValue; StartFresh=[bool]$StartFresh; CreatedUtc=[datetime]::UtcNow.ToString('o'); Mods=(Get-ModBackupMetadata $snapshot) } |
        ConvertTo-Json -Depth 9
    Require ($metadata.Length -lt 4 * 1024 * 1024) 'Backup metadata exceeds its size limit; the requested change was not started.'
    $metadata | Set-Content -LiteralPath (Join-Path $destination 'backup.json') -Encoding UTF8
    Write-Host "Save backup verified: $destination"
}
# Waypoint's data folder and backups folder, as Waypoint names them to the adapter (Settings: Folders and tools); without them,
# where every Waypoint before the choice kept them.
function Get-WaypointData {
    if ($env:WAYPOINT_DATA) { return $env:WAYPOINT_DATA }
    return Join-Path $env:LOCALAPPDATA 'EmulatorWorkspaceLauncher'
}
function Get-WaypointBackups {
    if ($env:WAYPOINT_BACKUPS) { return $env:WAYPOINT_BACKUPS }
    return Join-Path (Get-WaypointData) 'backups'
}
function Get-BackupDirectory {
    # A split LocalExile's default saves keep the backup folder of the saves.db they came from, so its older backups stay listed.
    $identity = if ($script:earlierSavePath) { $script:earlierSavePath } else { $script:savePath }
    $base = Get-WaypointBackups
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $key = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($identity.ToLowerInvariant())))).Replace('-','').Substring(0,16) }
    finally { $sha.Dispose() }
    return Join-Path $base $key
}
function Record-SaveLaunch($snapshot) {
    $dll = At 'src/GameServer.Gateway/bin/Debug/net10.0/GameServer.Gateway.dll'
    $commit = ''
    if ((Test-Path -LiteralPath $dll) -and (Get-Item -LiteralPath $dll).VersionInfo.ProductVersion -match '\b([0-9a-f]{40}([0-9a-f]{24})?)\b') { $commit = $Matches[1] }
    $directory = Get-BackupDirectory
    Assert-Physical $directory
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
    $path = Join-Path $directory 'last-launch.json'
    Assert-Physical $path
    @{ GatewayCommit=$commit; SourceCommit=$snapshot.SourceCommit; LaunchedUtc=[datetime]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath $path -Encoding UTF8
}
# The databases in a backup or in another LocalExile's data folder: characters.db with auth.db, or saves.db. @{ Name; Path } each.
function Get-SaveSet([string]$folder) {
    $names = if (Test-Path -LiteralPath (Join-Path $folder 'characters.db')) { @('characters.db','auth.db') } else { @('saves.db') }
    foreach ($name in $names) { Assert-Physical (Join-Path $folder $name) }
    return @($names | Where-Object { Test-Path -LiteralPath (Join-Path $folder $_) -PathType Leaf } | ForEach-Object { @{ Name=$_; Path=(Join-Path $folder $_) } })
}
# Where a set of databases goes in this LocalExile. A split one takes characters.db and auth.db as they are, and an older
# saves.db as data/saves.db, which its servers migrate at the next start; an older LocalExile cannot read the split files.
function Get-SaveTargets($set) {
    if (@($set | Where-Object { $_.Name -eq 'characters.db' }).Count) {
        Require $script:splitSaves 'These saves are from a newer LocalExile, with accounts and characters in their own databases. Switch to that version first.'
        return @($set | ForEach-Object { @{ Name=$_.Name; Path=$(if ($_.Name -eq 'auth.db') { $script:authPath } else { $script:savePath }) } })
    }
    $target = if ($script:splitSaves) { $script:earlierSavePath } else { $script:savePath }
    Require $target 'Saves from before the database split go to data/saves.db, which this LocalExile does not use: its characters database is set elsewhere.'
    return @(@{ Name='saves.db'; Path=$target })
}
function Get-SelectedBackup {
    Require ($BackupId -match '^\d{8}-\d{6}-[0-9a-f]{8}$') 'Select a backup from this installation.'
    $path = Join-Path (Get-BackupDirectory) $BackupId
    Assert-Physical $path
    Assert-Physical (Join-Path $path 'backup.json')
    Require (Test-Path -LiteralPath (Join-Path $path 'backup.json')) 'Backup metadata is missing.'
    Require ((Get-Item -LiteralPath (Join-Path $path 'backup.json')).Length -lt 4 * 1024 * 1024) 'Backup metadata exceeds its size limit.'
    $meta = Get-Content -LiteralPath (Join-Path $path 'backup.json') -Raw | ConvertFrom-Json
    Require ((Same-Path $meta.SaveDatabase $script:savePath) -or (Same-Path $meta.SaveDatabase $script:earlierSavePath)) 'This backup belongs to a different save database.'
    Require (@(Get-SaveSet $path).Count) 'Backup database is missing.'
    return $path
}
# Checked copies of a set of databases in a new folder of this operation, made before anything current is touched; null
# when they could not be made.
function Stage-Saves($set, [string]$name) {
    $staged = Join-Path (Split-Path $ResultPath) $name
    New-Item -ItemType Directory -Path $staged | Out-Null
    if (-not (Copy-SaveFiles $set $staged)) { return $null }
    return @($set | ForEach-Object { @{ Name=$_.Name; Path=(Join-Path $staged $_.Name) } })
}
function Install-Saves($staged, $targets) {
    foreach ($target in $targets) {
        $file = @($staged | Where-Object { $_.Name -eq $target.Name })[0]
        Assert-Physical $target.Path
        New-Item -ItemType Directory -Force -Path (Split-Path $target.Path) | Out-Null
        Move-Item -LiteralPath $file.Path -Destination $target.Path
    }
}
function Restore-SaveBackup($snapshot) {
    $path = Get-SelectedBackup
    $targets = Get-SaveTargets (Get-SaveSet $path)
    Require (-not $snapshot.Conflicts.Count) ($snapshot.Conflicts -join "`n")
    Require (-not @($snapshot.Services | Where-Object { $_.Name -eq 'Game' -and $_.ProcessId }).Count) 'Close the game before restoring saves. Owned servers will be stopped gracefully.'
    Stop-Services $snapshot $names
    Assert-SetupStopped (Get-Snapshot)
    # Stage and validate the selected snapshot before touching current saves.
    Set-Stage 'Checking restore' 'Verifying the selected SQLite backup.'
    $staged = Stage-Saves (Get-SaveSet $path) 'restore'
    Require $staged 'The selected backup could not be validated. Current saves were not changed.'
    Backup-Saves $snapshot
    Set-Stage 'Restoring saves' 'Replacing only this installation''s saves; source, client and keys are unchanged.'
    Move-PreviousSaves
    Install-Saves $staged $targets
    # This database has not yet been launched with the currently selected build.
    $history = Join-Path (Get-BackupDirectory) 'last-launch.json'
    Assert-Physical $history
    if (Test-Path -LiteralPath $history) { Remove-Item -LiteralPath $history }
    Write-Host 'Save restored. Source was not changed; choose the matching branch/PR before Play if needed.'
}
function Import-Saves($snapshot) {
    # Another LocalExile's saves into this checkout. That folder is only read: an online backup holds what is still in its WAL.
    Require ([IO.Path]::IsPathRooted($SaveSource)) 'Choose the LocalExile folder to bring the saves from.'
    $source = [IO.Path]::GetFullPath($SaveSource).TrimEnd('\')
    $set = @(Get-SaveSet (Join-Path $source 'data'))
    Require $set.Count 'That LocalExile folder has no saves.'
    Require (-not @($set | Where-Object { (Same-Path $_.Path $script:savePath) -or (Same-Path $_.Path $script:earlierSavePath) }).Count) 'Those are this LocalExile''s own saves.'
    $targets = Get-SaveTargets $set
    Assert-SetupStopped $snapshot
    $inside = $source + '\'
    Require (-not @($script:processes | Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($inside, [StringComparison]::OrdinalIgnoreCase) }).Count) 'Close the game and stop your current LocalExile first.'
    Set-Stage 'Checking your saves' 'Making a consistent copy of your saves and checking it. The originals are not changed.'
    $staged = Stage-Saves $set 'import'
    Require $staged 'Your saves could not be read. Nothing was changed.'
    Backup-Saves $snapshot
    Set-Stage 'Bringing your characters' 'Copying them into this LocalExile; anything already here is set aside.'
    Move-PreviousSaves
    Install-Saves $staged $targets
    $history = Join-Path (Get-BackupDirectory) 'last-launch.json'
    Assert-Physical $history
    if (Test-Path -LiteralPath $history) { Remove-Item -LiteralPath $history }
    # A source copy takes the mod choices of the release its characters come from. A release keeps its own: it has
    # its own mods, and a copy's list would turn them on and off unasked.
    $choices = Join-Path $source 'Mods\Binaries\mod-state.txt'
    if (-not $script:isRelease -and (Test-Path -LiteralPath $choices -PathType Leaf)) {
        New-Item -ItemType Directory -Force -Path (At 'Mods/Binaries') | Out-Null
        Copy-Item -LiteralPath $choices -Destination (At 'Mods/Binaries/mod-state.txt') -Force
    }
    # Last, and what says it is done: a guide run again must not copy over the progress made here since.
    @{ From=$source; CopiedUtc=[datetime]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path (Split-Path $script:savePath) 'saves-brought.json') -Encoding UTF8
    Write-Host "Saves copied from $source."
}
function Move-PreviousSaves {
    $recovery = Join-Path (Split-Path $ResultPath) 'previous-saves'
    New-Item -ItemType Directory -Path $recovery | Out-Null
    $paths = @(Get-SavePaths)
    foreach ($path in $paths) { Assert-Physical $path }
    foreach ($path in $paths) {
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $destination = Join-Path $recovery (Split-Path $path -Leaf)
        if (Test-Path -LiteralPath $destination) { $destination = Join-Path $recovery ([guid]::NewGuid().ToString('N').Substring(0,8) + '-' + (Split-Path $path -Leaf)) }
        Move-Item -LiteralPath $path -Destination $destination
    }
    Write-Host "Previous database retained for recovery: $recovery"
}
# Empty save databases where a fresh start leaves them: LocalExile's servers create their tables at the next start.
function New-EmptySaves {
    $helper = Get-WaypointHelper
    foreach ($path in @($script:savePath, $script:authPath) | Where-Object { $_ }) {
        New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
        if ($helper) {
            $res = Invoke-WaypointHelper $helper @('empty-db', $path)
            Require ($res.ExitCode -eq 0) 'Could not create the fresh save database. Previous saves remain in the recovery folder shown above.'
        } else {
            & (Get-Python) -c 'import sqlite3,sys; sqlite3.connect(sys.argv[1]).close()' $path
            Require ($LASTEXITCODE -eq 0) 'Could not create the fresh save database. Previous saves remain in the recovery folder shown above.'
        }
    }
}
function Reload-GameData($snapshot) {
    Require (-not $snapshot.Conflicts.Count) ($snapshot.Conflicts -join "`n")
    Require ([bool]@($snapshot.Services | Where-Object { $_.Name -eq 'Game' -and $_.ProcessId }).Count) 'Enter the game with this installation before reloading game-data overrides.'
    Require ([bool]@($snapshot.Services | Where-Object { $_.Name -eq 'Gateway' -and $_.Status -eq 'Ready' }).Count) 'Gateway must be ready before reloading game data.'
    # A split LocalExile reads its game data from world.db, which /reload reads again; before it, /game_data reload.
    $command = if ($script:splitSaves) { '/reload' } else { '/game_data reload' }
    Require (Test-Path -LiteralPath (At 'scripts/dev/client_control.py')) "This revision has no supported native client-control helper. Use $command in game if supported."
    Backup-Saves $snapshot
    Set-Stage 'Reloading game-data overrides' "Sending $command through the selected checkout's native client helper; waiting for Gateway confirmation."
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = Get-Python
    $info.Arguments = '"' + (At 'scripts/dev/client_control.py') + '" command "' + $command + '"'
    $info.WorkingDirectory = $script:root; $info.UseShellExecute = $false; $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    $p = [Diagnostics.Process]::Start($info)
    try {
        $output = $p.StandardOutput.ReadToEndAsync(); $errorOutput = $p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit(30000)) { $p.Kill(); throw 'Native helper timed out; only the disposable helper was stopped. Check Gateway logs to see whether the command applied.' }
        Require ($p.ExitCode -eq 0) "Native client helper failed. Check that this checkout's Python has Frida installed, the supported client is in game, and native control is available. You can enter $command in game."
        $reply = $output.Result | ConvertFrom-Json
        $confirmed = @($reply.result.replies | Where-Object { $_ -match '^Game data reloaded: revision [0-9]+(\.?$|;)' })
        Require ($reply.ok -eq $true -and $confirmed.Count -gt 0) 'Command sent, but Gateway did not confirm a game-data revision. Check Gateway logs; no success was assumed.'
        Write-Host ($confirmed -join "`n")
    } finally { $p.Dispose() }
}
function Invoke-Git([string[]]$arguments) {
    & git -c core.hooksPath=NUL -c core.fsmonitor=false -c submodule.recurse=false -C $script:root @arguments
    Require ($LASTEXITCODE -eq 0) 'Git operation failed. Nothing was forced or discarded. Read the operation output.'
}
function Switch-Source($snapshot) {
    Require (-not $snapshot.Conflicts.Count) ($snapshot.Conflicts -join "`n")
    Require (-not @($snapshot.Services | Where-Object { $_.Name -eq 'Game' -and $_.ProcessId }).Count) 'Close the game before switching source. The launcher will stop owned servers gracefully.'
    Require (Test-Sdk) 'Install .NET 10 SDK first.'
    # Refuse tracked edits and untracked source. Never force checkout, reset, clean or stash owner work.
    & git -c core.fsmonitor=false -C $script:root diff --no-ext-diff --no-textconv --quiet --cached HEAD --
    Require ($LASTEXITCODE -eq 0) 'This checkout has local changes. Commit or move them before switching; the launcher will not discard or stash them.'
    & git -c core.fsmonitor=false -C $script:root diff --no-ext-diff --no-textconv --quiet --
    Require ($LASTEXITCODE -eq 0) 'This checkout has local changes. Commit or move them before switching; the launcher will not discard or stash them.'
    # Pre-mod revisions do not gitignore Mods/Binaries. Preserve those runtime files across a round trip.
    # Tracked changes there are still caught above; every other untracked source path remains a blocker.
    $untracked = @(& git -c core.fsmonitor=false -C $script:root ls-files --others --exclude-standard -- . ':(top,icase,exclude)Mods/Binaries/**')
    Require ($LASTEXITCODE -eq 0 -and -not $untracked.Count) 'This checkout has local changes. Commit or move them before switching; the launcher will not discard or stash them.'
    $target = ''
    if ($SourceKind -eq 'PR') {
        Require ($SourceValue -match '^[1-9][0-9]{0,8}$') 'Enter a positive PR number.'
        Set-Stage 'Fetching pull request' "PR #$SourceValue from LocalExile/LocalExile"
        Invoke-Git @('-c','credential.helper=','fetch','--no-tags','--no-recurse-submodules','https://github.com/LocalExile/LocalExile.git',("+refs/pull/$SourceValue/head:refs/launcher/pr/$SourceValue"))
        $target = "refs/launcher/pr/$SourceValue"
    } else {
        $prefix = if ($SourceKind -eq 'Branch') { 'refs/heads/' } else { 'refs/remotes/' }
        Require ($SourceValue.StartsWith($prefix) -and -not $SourceValue.EndsWith('/HEAD')) 'Select a local or fetched remote branch from the list.'
        $null = & git check-ref-format $SourceValue
        Require ($LASTEXITCODE -eq 0) 'Invalid Git branch reference.'
        $target = $SourceValue
    }
    $commit = [string](& git -C $script:root rev-parse --verify ($target + '^{commit}') 2>$null)
    Require ($LASTEXITCODE -eq 0 -and $commit -match '^[0-9a-f]{40}([0-9a-f]{24})?$') 'The selected revision is unavailable. Refresh branches first.'
    # Reject unrelated repositories before stopping services or altering saves/source.
    foreach ($path in @('GameServer.slnx','scripts/dev/live.ps1','src/GameServer.Gateway/GameServer.Gateway.csproj')) {
        $null = & git -C $script:root cat-file -e ($commit + ':' + $path) 2>$null
        Require ($LASTEXITCODE -eq 0) 'The selected revision is not a supported LocalExile source tree.'
    }
    $profileChanges = @(& git -C $script:root diff --name-only --no-ext-diff --no-textconv HEAD $commit -- 'config/runtime.local.ps1' 'scripts/dev/live.local.ps1')
    Require ($LASTEXITCODE -eq 0 -and -not $profileChanges.Count) 'This revision changes runtime-profile files. Review/select that profile separately before activation; save/profile migration is not automatic.'
    Stop-Services $snapshot $names
    $stopped = Get-Snapshot
    Assert-SetupStopped $stopped
    Backup-Saves $stopped
    Set-Stage 'Switching source' "$SourceKind $SourceValue"
    if ($SourceKind -eq 'Branch') { Invoke-Git @('switch','--no-guess','--', $SourceValue.Substring('refs/heads/'.Length)) }
    else { Invoke-Git @('switch','--detach',$commit) }
    # A local branch may move externally between selection and checkout. Show failure rather than build the wrong revision.
    $actual = [string](& git -C $script:root rev-parse HEAD)
    Require ($LASTEXITCODE -eq 0 -and $actual -eq $commit) 'The branch changed during activation. Refresh and retry; source is switched but services remain stopped.'
    $selectionPath = Get-SourceSelectionPath
    Assert-Physical $selectionPath
    Assert-Physical ($selectionPath + '.tmp')
    New-Item -ItemType Directory -Force -Path (Split-Path $selectionPath) | Out-Null
    @{ Kind=$SourceKind; Value=$SourceValue; Commit=$commit } | ConvertTo-Json | Set-Content -LiteralPath ($selectionPath + '.tmp') -Encoding UTF8
    Move-Item -LiteralPath ($selectionPath + '.tmp') -Destination $selectionPath -Force
    Retire-RemovedManagedMods
    Set-Stage 'Building selected revision' 'Services remain stopped. A failed build preserves the save database.'
    & dotnet build (At 'GameServer.slnx') --nologo -v minimal
    Require ($LASTEXITCODE -eq 0) 'Source switched, but the new revision did not build. Saves were preserved and services remain stopped. Review the build output or switch back.'
    # The revision decides where its saves are (saves.db, or auth.db and characters.db).
    Resolve-SaveLayout
    if ($StartFresh -and @(Get-SaveFiles).Count) {
        # A stopped SQLite database can still have committed WAL pages. Move the complete set aside together;
        # recovery files are retained locally even when automatic backup was disabled. No owner data is deleted.
        Move-PreviousSaves
        New-EmptySaves
        $history = Join-Path (Get-BackupDirectory) 'last-launch.json'
        Assert-Physical $history
        if (Test-Path -LiteralPath $history) { Remove-Item -LiteralPath $history }
    }
    Write-Host 'Revision prepared. Press Play when ready. Existing client files and login keys were reused.'
}
function Start-FreshSaves($snapshot) {
    Assert-SetupStopped $snapshot
    if (-not @(Get-SaveFiles).Count) { Write-Host 'No save database exists yet; the next start creates one.'; return }
    Backup-Saves $snapshot
    Set-Stage 'Starting fresh' 'Moving this installation''s saves aside; nothing is deleted.'
    Move-PreviousSaves
    New-EmptySaves
    $history = Join-Path (Get-BackupDirectory) 'last-launch.json'
    Assert-Physical $history
    if (Test-Path -LiteralPath $history) { Remove-Item -LiteralPath $history }
}
# How Client holds the game's files, told apart as LocalExile does (its ClientFiles.Resolve): a Content.ggpk first, else the
# loose files of a Steam install, known by Bundles2/_.index.bin. '' when it holds neither.
function Get-ClientLayout {
    if (Test-Path -LiteralPath (At 'Client/Content.ggpk') -PathType Leaf) { return 'Standalone' }
    if (Test-Path -LiteralPath (At 'Client/Bundles2/_.index.bin') -PathType Leaf) { return 'Steam' }
    return ''
}
# Whether this checkout's LocalExile runs a Steam install: its own live.ps1 says so, by accepting Bundles2\_.index.bin in
# place of Content.ggpk. An older checkout refuses such a client at every start.
function Test-SteamLayoutAccepted {
    $live = At 'scripts/dev/live.ps1'
    return (Test-Path -LiteralPath $live -PathType Leaf) -and ((Get-Content -LiteralPath $live -Raw) -match 'Bundles2\\_\.index\.bin')
}
function Get-ArchiveDetail {
    if ((Get-ClientLayout) -eq 'Steam' -and -not (Test-SteamLayoutAccepted)) { return 'This LocalExile runs only a standalone client. A client from Steam needs a newer LocalExile.' }
    return 'Client needs Content.ggpk (standalone) or Bundles2\_.index.bin (Steam)'
}
function Get-ClientDetail {
    $client = Get-Item -LiteralPath (At 'Client') -Force -ErrorAction SilentlyContinue
    if (-not $client -or -not ($client.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return 'Client/Game.exe: a copy of PathOfExile.exe (Steam: PathOfExileSteam.exe)' }
    $target = @($client.Target)[0]
    if (Test-Path -LiteralPath (At 'Client/Game.exe')) { return "Linked to $target" }
    return "Client links to $target, which has no client. Run the setup guide to replace the link."
}
function Prepare-Client($snapshot) {
    Assert-SetupStopped $snapshot
    Require (Test-Sdk) 'Install .NET 10 SDK first.'
    # A linked client is used as it is. Other checkouts may share it, and its patched executable trusts one set of keys, so
    # preparing it here could break them.
    $client = Get-Item -LiteralPath (At 'Client') -Force -ErrorAction SilentlyContinue
    if ($client -and ($client.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        $target = @($client.Target)[0]
        Require ((Test-Path -LiteralPath (At 'Client/Game.patched.exe')) -and (Test-Path -LiteralPath (At 'data/login-keys.json'))) "Client is a link to $target, and other copies of LocalExile may share that folder, so Waypoint will not change it. Prepare it there, or run the setup guide to put a client here."
        Write-Host "Client is a link to $target and is already prepared: nothing to do."
        return
    }
    $layout = Get-ClientLayout
    Require $layout 'Copy the complete game client into Client first.'
    Require ($layout -ne 'Steam' -or (Test-SteamLayoutAccepted)) (Get-ArchiveDetail)
    foreach ($relative in @('Client/Content.ggpk','Client/Bundles2','Client/Bundles2/_.index.bin','Client/gateway_list.txt','Client/Game.exe','Client/PathOfExile.exe','Client/PathOfExileSteam.exe','Client/Game.patched.exe','data','data/login-keys.json')) {
        $item = Get-Item -LiteralPath (At $relative) -ErrorAction SilentlyContinue
        Require (-not $item -or -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) "Preparation refuses redirected files or folders: $relative"
    }
    $keys = Test-Path -LiteralPath (At 'data/login-keys.json')
    $patched = Test-Path -LiteralPath (At 'Client/Game.patched.exe')
    Require ($keys -or -not $patched) 'A prepared executable exists without keys. Preserve it and recover its matching keys, or prepare a new client copy.'
    $game = At 'Client/Game.exe'
    $prepared = At 'Client/Game.patched.exe'
    $gameHash = if (Test-Path -LiteralPath $game) { (Get-FileHash -LiteralPath $game -Algorithm SHA256).Hash } else { '' }
    # Only a fingerprint from ClientLocator for this checkout's declared build authorizes a repair: one for each executable
    # GGG shipped under the build's name (a hotfix keeps the name), comma-separated.
    # Small launchers, future builds and a different checkout's build cannot replace an existing executable, and a
    # Game.exe that is one of the build's own executables is valid as it is: the build's other one does not replace it.
    $clientHashes = @($ClientExecutableHash -split ',' | Where-Object { $_ })
    # The game's own executable, in LocalExile's order (its ClientInstall): PathOfExile.exe, or a Steam install's
    # PathOfExileSteam.exe, which is the same file. PathOfExile.exe can be the small launcher, so one that is the build's
    # goes first; without one, the first that is there, as before.
    $originals = @(@('PathOfExile.exe','PathOfExileSteam.exe') | Where-Object { Test-Path -LiteralPath (At "Client/$_") -PathType Leaf } |
        ForEach-Object { @{ Name=$_; Hash=(Get-FileHash -LiteralPath (At "Client/$_") -Algorithm SHA256).Hash } })
    $chosen = @(@($originals | Where-Object { $clientHashes -contains $_.Hash }) + $originals) | Select-Object -First 1
    $originalName = if ($chosen) { $chosen.Name } elseif ($layout -eq 'Steam') { 'PathOfExileSteam.exe' } else { 'PathOfExile.exe' }
    $original = At "Client/$originalName"
    $originalHash = if ($chosen) { $chosen.Hash } else { '' }
    $refresh = $originalHash -and $clientHashes -contains $originalHash -and $gameHash -and $clientHashes -notcontains $gameHash
    Write-Host "Client/Game.exe SHA-256: $gameHash"
    Write-Host "Client/$originalName SHA-256: $originalHash"
    Set-Stage 'Building preparation tools' 'Auth and Patch'
    foreach ($name in @('Auth','Patch')) {
        & dotnet build (At "src/GameServer.$name") --nologo -v minimal
        Require ($LASTEXITCODE -eq 0) "Build failed for $name."
    }
    Set-Stage 'Preparing client' 'Checking the client executables and retaining existing login keys.'
    $auth = At 'src/GameServer.Auth/bin/Debug/net10.0/GameServer.Auth.dll'
    $stagedGame = $null; $stagedPatch = $null
    try {
        if (-not $gameHash) {
            Require (Test-Path -LiteralPath $original) 'Client/PathOfExile.exe (Steam: PathOfExileSteam.exe) or Client/Game.exe is required.'
            Copy-Item -LiteralPath $original -Destination $game
            $gameHash = (Get-FileHash -LiteralPath $game -Algorithm SHA256).Hash
        }
        $inputGame = $game
        if ($refresh) {
            $stagedGame = At ('Client/.waypoint-game-' + [guid]::NewGuid().ToString('N') + '.exe')
            [IO.File]::Copy($original, $stagedGame, $false)
            Require ((Get-FileHash -LiteralPath $stagedGame -Algorithm SHA256).Hash -eq $originalHash) 'The client changed during preparation. Close its official launcher and try again.'
            $inputGame = $stagedGame
        }
        if (-not $keys) {
            & dotnet $auth keygen $inputGame
            Require ($LASTEXITCODE -eq 0) 'Key generation failed. Check that the original executable is a version this LocalExile runs.'
        }
        $knownGame = $refresh -or ($gameHash -and $clientHashes -contains $gameHash)
        $stalePatch = $patched -and $knownGame -and (
            (Get-Item -LiteralPath $prepared).Length -ne (Get-Item -LiteralPath $inputGame).Length -or
            (Get-Item -LiteralPath $prepared).LastWriteTimeUtc -lt (Get-Item -LiteralPath $inputGame).LastWriteTimeUtc -or
            (Get-Item -LiteralPath $prepared).LastWriteTimeUtc -lt (Get-Item -LiteralPath (At 'data/login-keys.json')).LastWriteTimeUtc)
        if (-not $patched -or $refresh -or $stalePatch) {
            $stagedPatch = At ('Client/.waypoint-patched-' + [guid]::NewGuid().ToString('N') + '.exe')
            & dotnet $auth patch $inputGame $stagedPatch
            Require ($LASTEXITCODE -eq 0) 'Client preparation failed. Existing keys were preserved.'
            Require ((Test-Path -LiteralPath $stagedPatch) -and (Get-Item -LiteralPath $stagedPatch).Length -eq (Get-Item -LiteralPath $inputGame).Length) 'Client preparation did not produce a complete executable. Previous client files were preserved.'
            Assert-Physical $stagedPatch
            $backup = $null
            if ($patched -or $refresh) {
                $backup = At ('data/client-preparation-backups/' + [guid]::NewGuid().ToString('N'))
                Assert-Physical $backup
                New-Item -ItemType Directory -Path $backup | Out-Null
                # Copy both old files before publishing either replacement. A failed copy changes neither executable.
                if ($refresh) { [IO.File]::Copy($game, (Join-Path $backup 'Game.exe'), $false) }
                if ($patched) { [IO.File]::Copy($prepared, (Join-Path $backup 'Game.patched.exe'), $false) }
                Write-Host "Previous client executables: $backup"
            }
            # Publish the patch first: if replacing Game.exe then fails, the next preparation still sees the
            # old Game.exe fingerprint and retries the whole repair. Failed patching never replaces Game.exe.
            if ($patched) { [IO.File]::Replace($stagedPatch, $prepared, (Join-Path $backup 'Game.patched.exe')) }
            else { [IO.File]::Move($stagedPatch, $prepared) }
            if ($refresh) { [IO.File]::Replace($stagedGame, $game, (Join-Path $backup 'Game.exe')) }
        }
    } finally {
        foreach ($temp in @($stagedGame, $stagedPatch)) {
            if ($temp -and (Test-Path -LiteralPath $temp)) { Remove-Item -LiteralPath $temp -Force }
        }
    }
    # The login list is in the GGPK, or a Steam install's loose Client/gateway_list.txt: LocalExile's own tool finds it in
    # the client folder (its live.ps1 gives it the folder). A standalone client still gets its archive named, which every
    # LocalExile takes.
    Set-Stage 'Selecting local gateway' $(if ($layout -eq 'Steam') { 'Only the copied client''s gateway list is updated.' } else { 'Only the copied client archive is updated.' })
    & dotnet (At 'src/GameServer.Patch/bin/Debug/net10.0/GameServer.Patch.dll') gateway $(if ($layout -eq 'Steam') { At 'Client' } else { At 'Client/Content.ggpk' }) --login '127.0.0.1:20493'
    Require ($LASTEXITCODE -eq 0) 'Local gateway setup failed. Close all clients and inspect the operation log.'
}
function Register-Account($snapshot) {
    Assert-AccountsStopped $snapshot
    Require ($script:isRelease -or (Test-Sdk)) 'Install .NET 10 SDK first.'
    Require (-not ($ResultPath -match '[&|<>^%!"\r\n]')) 'Account setup needs a launcher data path without command-shell metacharacters.'
    Require ((-not $env:Game_DEV_PORT -or $env:Game_DEV_PORT -eq '7000') -and (-not $env:Game_DEV_BIND -or $env:Game_DEV_BIND -eq '127.0.0.1')) 'Account setup requires the default localhost account-service address.'
    Require (-not @($script:listeners | Where-Object LocalPort -eq 7000).Count) 'Port 7000 is in use. Stop the existing account service first; it will not be adopted.'
    # This request arrives through stdin, never a command argument or file. Do not transcribe this action.
    [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
    try { $request = [Console]::In.ReadLine() | ConvertFrom-Json } catch { throw 'Could not read local account request.' }
    Require ($request.Name -is [string] -and $request.Name -match '^[A-Za-z0-9_-]{3,32}$') 'Account name must be 3-32 letters, digits, underscores or hyphens.'
    Require ($request.Password -is [string] -and $request.Password.Length -ge 4 -and $request.Password.Length -le 1024) 'Password must contain 4-1024 characters.'
    Assert-AccountDatabase $request $false
    Backup-Saves $snapshot
    if ($script:isRelease) {
        # LocalExile.exe reads standard input in the console's code page: anything but ASCII could become another password.
        Require ($request.Password -cmatch '^[\x20-\x7E]+$') 'The password can only use English letters, digits and common symbols.'
        Set-Stage 'Creating local account' 'Using this installation only. Credentials are not saved by the launcher.'
        $OutputEncoding = [Text.ASCIIEncoding]::new()
        $lines = @($request.Password | & (At 'LocalExile.exe') account create $request.Name --password-stdin --json)
        $code = $LASTEXITCODE
        $failure = @($lines | ForEach-Object { try { $_ | ConvertFrom-Json } catch { $null } } | Where-Object { $_.event -eq 'error' } | Select-Object -First 1)
        Require ($code -eq 0) $(if ($failure.Count) { [string]$failure[0].message } else { "LocalExile.exe could not create the account (exit $code)." })
        return
    }
    Set-Stage 'Building account service' 'Preparing the local account service for this checkout.'
    & dotnet build (At 'src/GameServer.Host') --nologo -v minimal | Out-Null
    Require ($LASTEXITCODE -eq 0) 'Account service build failed. Run Build checkout to inspect compiler output.'
    Assert-AccountsStopped (Get-Snapshot)
    $log = Join-Path (Split-Path $ResultPath) 'account-service.log'
    $err = Join-Path (Split-Path $ResultPath) 'account-service.err'
    $line = '/c dotnet src\GameServer.Host\bin\Debug\net10.0\GameServer.Host.dll 1>"' + $log + '" 2>"' + $err + '"'
    $parent = Start-Process cmd.exe -ArgumentList $line -WorkingDirectory $script:root -WindowStyle Hidden -PassThru
    $target = $null; $client = $null; $registered = $false; $failureStage = $null
    try {
        Set-Stage 'Creating local account' 'Using this installation only. Credentials are not saved by the launcher.'
        $deadline = (Get-Date).AddSeconds(20)
        do {
            Start-Sleep -Milliseconds 200
            Get-Inventory
            $targets = @($script:processes | Where-Object { $_.Name -ieq 'dotnet.exe' -and $_.ParentProcessId -eq $parent.Id -and $_.CommandLine -match '^dotnet\s+src\\GameServer.Host\\bin\\Debug\\net10.0\\GameServer.Host.dll\s*$' })
            if ($targets.Count -eq 1) { $target = $targets[0] }
            $listeners = @($script:listeners | Where-Object LocalPort -eq 7000)
            Require (-not @($listeners | Where-Object { -not $target -or $_.OwningProcess -ne $target.ProcessId }).Count) 'Another process took account-service port 7000.'
            if ($target -and $listeners.Count) { break }
        } while ((Get-Date) -lt $deadline)
        Require ($target -and $listeners.Count) 'The temporary account service did not become ready.'
        $client = [Net.Sockets.TcpClient]::new()
        $client.ReceiveTimeout = 15000; $client.SendTimeout = 15000
        $client.Connect('127.0.0.1',7000)
        $stream = $client.GetStream()
        $writer = [IO.StreamWriter]::new($stream, [Text.UTF8Encoding]::new($false), 4096, $true)
        $writer.AutoFlush = $true
        $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8, $false, 4096, $true)
        try {
            $payload = @{op='register';name=$request.Name;password=$request.Password} | ConvertTo-Json -Compress
            $writer.WriteLine($payload)
            $reply = $reader.ReadLine() | ConvertFrom-Json
            Require ($reply.ok -eq $true) 'The account could not be created. The name may already exist, or it may not meet the server rules. No password was changed.'
            $registered = $true
        } finally { $reader.Dispose(); $writer.Dispose(); $payload = $null }
    } catch {
        $failureStage = $script:stage
        throw
    } finally {
        $request = $null
        if ($client) { $client.Dispose() }
        # Always stop this action's dedicated account service, including failed registrations.
        if (-not $target) {
            $target = Get-CimInstance Win32_Process | Where-Object { $_.Name -ieq 'dotnet.exe' -and $_.ParentProcessId -eq $parent.Id -and $_.CommandLine -match '^dotnet\s+src\\GameServer.Host\\bin\\Debug\\net10.0\\GameServer.Host.dll\s*$' } | Select-Object -First 1
        }
        if ($target) {
            Set-Stage 'Closing account service' 'Allowing the temporary local service to shut down.'
            $signalArgs = @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',('"' + (Join-Path $PSScriptRoot 'ConsoleSignal.ps1') + '"'),'-TargetId',[string]$target.ProcessId,'-ParentId',[string]$parent.Id,'-StartedUtc',$target.CreationDate.ToUniversalTime().ToString('o'))
            $signal = Start-Process (Join-Path $PSHOME 'powershell.exe') -ArgumentList $signalArgs -WindowStyle Hidden -PassThru
            $null = $signal.Handle; $signal.WaitForExit()
            Require ($signal.ExitCode -eq 0) "Account setup could not stop its temporary service (PID $($target.ProcessId)). No force termination was attempted."
            $deadline = (Get-Date).AddSeconds(20)
            while ((Get-Process -Id $target.ProcessId -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
            Require (-not (Get-Process -Id $target.ProcessId -ErrorAction SilentlyContinue)) "The temporary account service (PID $($target.ProcessId)) is still running."
        }
        if ($failureStage) { $script:stage = $failureStage }
    }
    Require $registered 'Account registration did not finish.'
}

# After every function above: LinuxBridge.ps1 replaces those that cannot work on Linux. Windows PowerShell has no $IsLinux.
if ($IsLinux) { . (Join-Path $PSScriptRoot 'LinuxBridge.ps1') }

try {
    Require ([IO.Path]::IsPathRooted($ResultPath)) 'ResultPath must be absolute.'
    $script:root = (Resolve-Path -LiteralPath $RepoRoot).Path.TrimEnd('\')
    Require (-not ($script:root -match '[&|<>^%!"\r\n]')) 'This checkout path contains characters unsupported by upstream live.ps1 command handling. Use a plain path (spaces are supported).'
    # A release install has no source and no live.ps1: its saves, mods and accounts are where a checkout has them.
    $script:isRelease = (Test-Path -LiteralPath (At $(if ($IsLinux) { 'LocalExile' } else { 'LocalExile.exe' }))) -and (Test-Path -LiteralPath (At 'release.json')) -and -not (Test-Path -LiteralPath (At 'GameServer.slnx'))
    if (-not $script:isRelease) {
        Require (Test-Path -LiteralPath (At 'GameServer.slnx')) 'Choose the LocalExile repository root containing GameServer.slnx.'
        Require (Test-Path -LiteralPath (At 'scripts/dev/live.ps1')) 'The checkout has no scripts/dev/live.ps1.'
    }
    Set-Location -LiteralPath $script:root
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
public static class NativeRuntime {
  [DllImport("shell32.dll", SetLastError=true)] static extern IntPtr CommandLineToArgvW([MarshalAs(UnmanagedType.LPWStr)] string line, out int count);
  [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern uint GetFinalPathNameByHandle(IntPtr handle, System.Text.StringBuilder path, uint size, uint flags);
  public static string FinalPath(string path) {
    using (var stream = System.IO.File.OpenRead(path)) {
      var buffer = new System.Text.StringBuilder(32768);
      uint size = GetFinalPathNameByHandle(stream.SafeFileHandle.DangerousGetHandle(), buffer, (uint)buffer.Capacity, 0);
      if (size == 0 || size >= buffer.Capacity) throw new System.IO.IOException("Could not resolve capture executable identity.");
      string value = buffer.ToString();
      if (value.StartsWith(@"\\?\UNC\")) return @"\\" + value.Substring(8);
      return value.StartsWith(@"\\?\") ? value.Substring(4) : value;
    }
  }
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool AttachConsole(uint pid);
  [DllImport("kernel32.dll")] static extern bool FreeConsole();
  [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);
  [DllImport("kernel32.dll", SetLastError=true)] static extern uint GetConsoleProcessList([Out] uint[] list, uint count);
  public static string[] Arguments(string line) {
    if (String.IsNullOrEmpty(line)) return new string[0];
    int count; var memory = CommandLineToArgvW(line, out count);
    if (memory == IntPtr.Zero) return new string[0];
    try { var args = new string[count]; for (int i=0;i<count;i++) args[i]=Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory,i*IntPtr.Size)); return args; }
    finally { LocalFree(memory); }
  }
  public static bool Interrupt(int pid, int parent) { return Interrupt(pid, parent, new int[] { pid, parent }); }
  public static bool Interrupt(int pid, int parent, int[] allowed) {
    FreeConsole(); if (!AttachConsole((uint)pid)) return false;
    try {
      // A dedicated upstream console contains cmd + dotnet + this helper. Do not broadcast into a shared terminal.
      var ids = new uint[256]; uint count = GetConsoleProcessList(ids, (uint)ids.Length);
      uint helper = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
      if (count < 3 || count > ids.Length || Array.IndexOf(ids,(uint)pid)<0 || Array.IndexOf(ids,(uint)parent)<0 || Array.IndexOf(ids,helper)<0) return false;
      for (int i=0; i<count; i++) if (ids[i]!=helper && Array.IndexOf(allowed,(int)ids[i])<0) return false;
      SetConsoleCtrlHandler(IntPtr.Zero, true);
      bool sent = GenerateConsoleCtrlEvent(0,0); Thread.Sleep(300); return sent;
    } finally { FreeConsole(); }
  }
}
'@
    Import-RuntimeProfile
    $modRecoveryProblem = $null
    $readOnly = $Action -in @('Inspect','QueryAccounts')
    if (-not $readOnly) {
        # One writer across all launcher instances/checkouts: upstream has fixed shared ports.
        $mutex = [Threading.Mutex]::new($false, 'Local\EmulatorWorkspaceLauncher.Runtime.v1')
        try { $hasLock = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $hasLock = $true }
        Require $hasLock 'Another launcher operation is in progress. Wait for it to finish.'
        if (Test-Path -LiteralPath (At 'Mods/.waypoint-pending')) { Restore-PendingMods }
        if ($Action -notin @('Register','ManageAccount')) {
            Start-Transcript -LiteralPath (Join-Path (Split-Path $ResultPath) 'operation.log') -Force | Out-Null
            $transcribing = $true
        }
    } elseif (Test-Path -LiteralPath (At 'Mods/.waypoint-pending')) {
        $recoveryMutex = [Threading.Mutex]::new($false, 'Local\EmulatorWorkspaceLauncher.Runtime.v1')
        $acquired = $false
        try {
            try { $acquired = $recoveryMutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $acquired = $true }
            if (-not $acquired) {
                $modRecoveryProblem = 'A mod operation is in progress.'
            } elseif (Test-Path -LiteralPath (At 'Mods/.waypoint-pending')) {
                try { Restore-PendingMods }
                catch { $modRecoveryProblem = "Could not recover the pending mod operation. Check Mods/.waypoint-pending and the configured mods folder. $($_.Exception.Message)" }
            }
        } finally {
            if ($acquired) { try { $recoveryMutex.ReleaseMutex() } catch {} }
            $recoveryMutex.Dispose()
        }
    }
    Set-Stage 'Checking setup' 'Checking prerequisites, process ownership and selected installation.'
    $snapshot = Get-Snapshot
    if ($modRecoveryProblem) { $snapshot.Conflicts = @($snapshot.Conflicts) + $modRecoveryProblem }
    $selected = if ($Service -eq 'All') { $names } else { @($Service) }
    switch ($Action) {
        'CheckCapture' { $null = Check-CaptureDependencies }
        'SetupCapture' { Setup-CaptureDependencies }
        'StartCapture' { Start-Capture $snapshot }
        'StopCapture' { Stop-Capture }
        'QueryAccounts' { $script:accountData = Invoke-AccountData @{ Action='List' } }
        'ManageAccount' { Manage-Account $snapshot }
        { $_ -in @('SaveContentSettings','SaveLeagueModules','CreateLeague','SetLeagueVisibility','SetDisabledLeagues') } { Save-ContentFile $snapshot }
        { $_ -in @('BuildMod','BuildMods','EnableMod','DisableMod','ReloadMod','QueryMods','RestoreModChoices','InstallMod','SaveModSettings','UninstallMod') } { Invoke-ModOperation $snapshot }
        'Switch' { Switch-Source $snapshot }
        'FreshSaves' { Start-FreshSaves $snapshot }
        'Fetch' {
            Set-Stage 'Refreshing remote branches' 'Fetching Git objects only; source files, saves and running services are unchanged.'
            $remotes = @(& git -C $script:root remote)
            Require ($LASTEXITCODE -eq 0 -and $remotes.Count) 'No Git remotes are configured.'
            foreach ($remote in $remotes) { Invoke-Git @('fetch','--no-tags','--no-recurse-submodules','--',$remote) }
        }
        'ReloadData' { Reload-GameData $snapshot }
        'Backup' { Backup-Saves $snapshot }
        'RestoreBackup' { Restore-SaveBackup $snapshot }
        'ImportSaves' { Import-Saves $snapshot }
        'DeleteBackup' {
            $path = Get-SelectedBackup
            Set-Stage 'Deleting backup' $BackupId
            $files = @(Get-SaveSet $path)
            Require (@(Get-ChildItem -LiteralPath $path -Force).Count -eq $files.Count + 1) 'The backup folder contains extra files. Open the folder and review them before deleting this backup.'
            # Only the known files and an empty, physically verified backup directory are removed.
            foreach ($file in $files) { Remove-Item -LiteralPath $file.Path }
            Remove-Item -LiteralPath (Join-Path $path 'backup.json')
            Remove-Item -LiteralPath $path
        }
        'PrepareClient' { Prepare-Client $snapshot }
        'Dependencies' {
            Assert-SetupStopped $snapshot
            Require ([bool](Get-Command npm.cmd -ErrorAction SilentlyContinue)) 'Install Node.js first, then reopen the launcher.'
            Require (Test-Path -LiteralPath (At 'Tools/ooz/package-lock.json')) 'The checkout has no locked extraction dependency.'
            Set-Stage 'Installing extraction dependency' 'npm ci in this checkout''s Tools/ooz directory'
            Push-Location -LiteralPath (At 'Tools/ooz')
            try { & npm.cmd ci --ignore-scripts --no-audit --no-fund; Require ($LASTEXITCODE -eq 0) 'Dependency installation failed. Read the operation log.' }
            finally { Pop-Location }
        }
        'Register' { Register-Account $snapshot }
        'Build' {
            Require (-not $script:isRelease) 'This folder is a LocalExile release: it comes built, and has no source code to build.'
            Require (-not @($snapshot.Services | Where-Object { $_.Name -ne 'Game' -and ($_.ProcessId -or $_.WatchProcessId) }).Count) 'Stop this checkout''s services before rebuilding their assemblies.'
            Require (Test-Sdk) 'Install the .NET 10 SDK first.'
            Backup-Saves $snapshot
            Set-Stage 'Building checkout' 'Building the selected LocalExile solution.'
            & dotnet build (At 'GameServer.slnx') --nologo
            Require ($LASTEXITCODE -eq 0) 'LocalExile build failed. Read the operation output.'
        }
        'Start' { Start-Services $snapshot $selected; if ('Gateway' -in $selected) { Record-SaveLaunch (Get-Snapshot); if ($CaptureAreaLayouts) { Start-Capture (Get-Snapshot) } } }
        'Play' {
            Assert-CanStart $snapshot
            if (-not @($snapshot.Services | Where-Object { $_.Name -eq 'Game' -and $_.ProcessId }).Count) {
                Start-Services $snapshot $names
                if ($CaptureAreaLayouts) { Start-Capture (Get-Snapshot) }
                if (-not @($snapshot.Services | Where-Object { $_.Name -eq 'Gateway' -and ($_.ProcessId -or $_.WatchProcessId) }).Count) { Record-SaveLaunch (Get-Snapshot) }
                $entry = if ($script:profile -eq 'Local runtime wrapper') { At 'scripts/dev/live.local.ps1' } else { At 'scripts/dev/live.ps1' }
                Set-Stage 'Opening game' 'Launching the prepared client through live.ps1 -ClientOnly.'
                & $entry -ClientOnly
                Start-Sleep -Milliseconds 700
                $after = Get-Snapshot
                Require ([bool]@($after.Services | Where-Object { $_.Name -eq 'Game' -and $_.ProcessId }).Count) 'The game exited during startup. Review Client/logs/Client.txt.'
            }
        }
        'Stop' { Stop-Services $snapshot $selected }
        'Restart' {
            # Validate optional dependencies before stopping a working Gateway.
            if ($CaptureAreaLayouts -and 'Gateway' -in $selected) { $null = Check-CaptureDependencies }
            Stop-Services $snapshot $selected; Start-Services (Get-Snapshot) $selected
            if ('Gateway' -in $selected) { Record-SaveLaunch (Get-Snapshot); if ($CaptureAreaLayouts) { Start-Capture (Get-Snapshot) } }
        }
        'CloseGame' {
            $game = $snapshot.Services | Where-Object { $_.Name -eq 'Game' -and $_.ProcessId }
            if ($game) {
                Set-Stage 'Closing game' 'Waiting for the game window to close without force termination.'
                $p = Get-Process -Id $game.ProcessId
                Require (Same-Path $p.Path (At 'Client/Game.patched.exe')) 'Game identity changed. Refresh before closing it.'
                $null = $p.Handle
                # CIM timestamps have microsecond precision; Process.StartTime retains 100 ns ticks.
                Require ([math]::Abs(($p.StartTime.ToUniversalTime() - [datetime]::Parse($game.StartedUtc).ToUniversalTime()).TotalMilliseconds) -lt 1) 'Game process identity changed.'
                Require ($p.CloseMainWindow()) 'The game did not accept a close request. Close its window manually.'
                Require ($p.WaitForExit(20000)) 'The game is still closing. No force termination was attempted.'
            }
        }
    }
    if ($Action -notin @('Inspect','QueryAccounts')) { $snapshot = Get-Snapshot }
    Set-Stage 'Completed' "$Action completed."
    $result = @{ Ok=$true; Message=$(if ($Action -eq 'Inspect') { 'Environment checked.' } elseif ($Action -eq 'Register') { 'Local account created. Sign in inside the game, then create a character there.' } elseif ($Action -eq 'ManageAccount') { 'Account data updated.' } elseif ($Action -eq 'QueryAccounts') { 'Accounts refreshed.' } else { "$Action completed." }); Snapshot=$snapshot; AccountData=$script:accountData }
} catch {
    $result = @{ Ok=$false; Message=$_.Exception.Message; Snapshot=$null; FailedStage=$script:stage }
} finally {
    if ($transcribing) { Stop-Transcript | Out-Null }
    if ($hasLock -and $mutex) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
    if ($result) { Write-Result $result }
}
if (-not $result.Ok) { exit 1 }
