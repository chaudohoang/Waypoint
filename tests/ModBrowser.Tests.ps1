# Portable, real mod file operations in a disposable checkout. No game, server, downloads or user saves.
$ErrorActionPreference = 'Stop'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('Waypoint-mod-browser-' + [guid]::NewGuid().ToString('N'))
$script:root = Join-Path $fixture 'checkout with spaces'
$script:isRelease = $false
$script:backups = 0
$script:failBackup = $false
$script:passed = 0
$previousModFolder = $env:Game_MODS_FOLDER
$env:Game_MODS_FOLDER = $null
. (Join-Path $PSScriptRoot '../scripts/ModBridge.ps1')
# Use the production guards without running RuntimeBridge's startup or process inspection.
$tokens = $null; $parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot '../scripts/RuntimeBridge.ps1'), [ref]$tokens, [ref]$parseErrors)
foreach ($name in 'Require','Assert-Physical','Same-Path') {
    $function = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
    . ([scriptblock]::Create($function.Extent.Text))
}
function Join-Relative([string]$path) { if ([IO.Path]::IsPathRooted($path)) { $path } else { At $path } }
function At([string]$path) { Join-Path $script:root $path }
function Get-WaypointData { Join-Path $fixture 'waypoint data' }
function Get-SourceSelectionPath { Join-Path $fixture 'history/selection.json' }
function Backup-Saves($snapshot) { if ($script:failBackup) { throw 'fixture backup failed' }; $script:backups++ }
function Set-Stage($name, $detail) { }
function Check($condition, $message) {
    if (-not $condition) { throw "FAIL: $message" }
    $script:passed++; Write-Host "PASS: $message"
}
function Refused([scriptblock]$run, [string]$message, [string]$expected = '') {
    $failed = $false
    $errorText = ''
    try { & $run | Out-Null } catch { $failed = $true; $errorText = $_.Exception.Message }
    Check ($failed -and (-not $expected -or $errorText.Contains($expected))) $message
}
function Stage([string]$id, [string]$version) {
    $folder = Join-Path (Get-WaypointData) ('mod-downloads/' + [guid]::NewGuid().ToString('N') + '/' + $id)
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $folder 'mod.json'), ('{"id":"' + $id + '","version":"' + $version + '"}'))
    [IO.File]::WriteAllText((Join-Path $folder ($id + '.dll')), ('inert fixture ' + $version))
    return $folder
}
function Operation([string]$action, [string]$id = '', [string]$staged = '', [string]$target = '') {
    $script:Action = $action; $script:ModId = $id; $script:ModStaged = $staged; $script:ModTarget = $target
    Invoke-ModOperation $snapshot
}
try {
    New-Item -ItemType Directory -Force (At 'src/GameServer.Gateway/Modding'), (At 'src/GameServer.Modding'), (At 'Mods/Binaries') | Out-Null
    Set-Content -LiteralPath (At 'src/GameServer.Gateway/Modding/Program.Mods.cs') '// fixture'
    Set-Content -LiteralPath (At 'src/GameServer.Modding/GameServer.Modding.csproj') '<Project />'
    $snapshot = [pscustomobject]@{ Conflicts=@(); Services=@([pscustomobject]@{ Name='Gateway'; Status='Stopped'; ProcessId=0; WatchProcessId=0 }); SourceCommit='fixture' }
    $staged = Stage 'alpha' '1'
    Check ((Get-StagedModPath $staged) -ceq [IO.Path]::GetFullPath($staged)) 'native paths with spaces pass the staging guard'
    $downloads = Join-Path (Get-WaypointData) 'mod-downloads'
    Check (-not (Test-ModChildPath $downloads $downloads)) 'the downloads directory itself is not a staged child'
    Check (-not (Test-ModChildPath ($downloads + '-outside/alpha') $downloads)) 'a sibling sharing the prefix is rejected'
    Refused { Get-StagedModPath (Join-Path $downloads '../outside') } 'parent traversal is rejected'
    Refused { Get-StagedModPath 'relative/alpha' } 'relative staging paths are rejected'
    if ([IO.Path]::DirectorySeparatorChar -eq '/') {
        Check (-not (Test-ModChildPath ($downloads.ToUpperInvariant() + '/alpha') $downloads)) 'Linux containment is case-sensitive'
        Check (-not (Same-Path (At 'Mods/Binaries') (At 'Mods/binaries'))) 'Linux Same-Path distinguishes mod folder casing'
        Check (Same-Path ((At 'Mods/Binaries') + '/') (At 'Mods/Binaries')) 'Linux Same-Path normalizes trailing slashes'
    } else {
        Check (Same-Path (At 'Mods/Binaries') (At 'Mods/binaries')) 'Windows Same-Path ignores casing'
    }
    $link = Join-Path $downloads 'redirect'
    $kind = if ([IO.Path]::DirectorySeparatorChar -eq '/') { 'SymbolicLink' } else { 'Junction' }
    New-Item -ItemType $kind -Path $link -Target $script:root | Out-Null
    try { Refused { Get-StagedModPath $link } 'redirected staging folders are rejected' }
    finally { [IO.Directory]::Delete($link) }
    Operation 'InstallMod' 'alpha' $staged 'Binaries'
    Check ((Test-Path -LiteralPath (At 'Mods/Binaries/alpha/alpha.dll')) -and -not (Test-Path -LiteralPath $staged)) 'install copies the prepared mod and consumes staging'
    Check ($script:backups -eq 1) 'install backs up before writing'
    Set-Content -LiteralPath (At 'Mods/Binaries/mod-state.txt') "alpha off`nbeta on"
    $settings = Join-Path (Get-WaypointData) 'mod-downloads/settings/alpha.json'
    New-Item -ItemType Directory -Force (Split-Path $settings) | Out-Null
    [IO.File]::WriteAllText($settings, '{"quantity":2,"ownerValue":"keep"}')
    Operation 'SaveModSettings' 'alpha' $settings
    Check ((Get-Content -LiteralPath (At 'data/mods/alpha.json') -Raw | ConvertFrom-Json).quantity -eq 2) 'settings save accepts native staging paths'
    Check (-not (Test-Path -LiteralPath $settings)) 'settings staging is consumed after saving'
    [IO.File]::WriteAllText($settings, '[]')
    Refused { Operation 'SaveModSettings' 'alpha' $settings } 'non-object settings are refused'
    Check ([IO.File]::ReadAllText((At 'data/mods/alpha.json')).Contains('ownerValue')) 'refused settings preserve the previous values'
    New-Item -ItemType Directory -Force (At 'Mods/Source/alpha') | Out-Null
    Set-Content -LiteralPath (At 'Mods/Source/alpha/owner.cs') 'owner source'
    Copy-Item -LiteralPath (At 'Mods/Binaries/alpha/mod.json') -Destination (At 'Mods/Source/alpha/mod.json')
    $scripts = At 'Mods/Binaries/loose'
    [IO.Directory]::CreateDirectory($scripts) | Out-Null
    [IO.File]::WriteAllText((Join-Path $scripts 'test.cs'), '// first')
    $firstHash = Get-ModPayloadHash $scripts 'loose.dll'
    [IO.File]::WriteAllText((Join-Path $scripts 'test.cs'), '// replaced')
    Check ($firstHash -cne (Get-ModPayloadHash $scripts 'loose.dll')) 'script-only replacements invalidate a legacy confirmation'
    $update = Stage 'alpha' '2'
    Refused { Operation 'InstallMod' 'alpha' $update 'Binaries' } 'a bare adapter call cannot overwrite an occupied slot'
    function Prepare-Update($path, $choose = $false, $owner = 123) {
        $record = Join-Path (Get-WaypointData) 'mod-origins/temp'
        [IO.Directory]::CreateDirectory((Split-Path $record)) | Out-Null
        $publisher = @{ RepositoryId=42; OwnerId=$owner; Source=@{ Owner='alice'; Name='mods'; Branch='main'; SourceOnly=$false } }
        $version = ([IO.File]::ReadAllText((Join-Path $path 'mod.json')) | ConvertFrom-Json).version
        $target = if ($choose) { 'Source' } else { 'Binaries' }
        $origin = @{ Schema=1; Id='alpha'; Target=$target; Selected=$choose; Kind='manual'; Version=$version; Publisher=$publisher; Server=(Get-ModServerKey) }
        [IO.File]::WriteAllText($record, ($origin | ConvertTo-Json -Depth 5))
        $key = Get-ModFileHash $record
        Move-Item -LiteralPath $record -Destination "$($record.Substring(0,$record.Length-4))$key.json" -Force
        $plan = @{ Id='alpha'; Target=$target; Key=$key; Package=(Get-ModStamp $path); Assembly='alpha.dll'; Fingerprint=(Get-ModPayloadHash (At 'Mods/Binaries/alpha') 'alpha.dll'); Binary=(Get-ModStamp (At 'Mods/Binaries/alpha')); Source=(Get-ModStamp (At 'Mods/Source/alpha')); Client=$null }
        $planPath = Join-Path (Split-Path $path) '.waypoint-install.json'
        if ([IO.File]::Exists($planPath)) { [IO.File]::Delete($planPath) }
        [IO.File]::WriteAllText($planPath, ($plan | ConvertTo-Json))
        if ([IO.Path]::DirectorySeparatorChar -ne '/') {
            [IO.File]::SetAttributes($planPath, ([IO.File]::GetAttributes($planPath) -bor [IO.FileAttributes]::Hidden))
        }
    }
    Prepare-Update $update
    Refused { Operation 'InstallMod' 'alpha' $update 'Binaries' } 'a plan alone cannot take over a legacy slot' 'Choose an update source in Browse first.'
    $selection = Stage 'alpha' '1'
    Prepare-Update $selection $true
    Operation 'InstallMod' 'alpha' $selection 'Origin'
    Check ([IO.File]::ReadAllText((At 'Mods/Binaries/alpha/alpha.dll')) -eq 'inert fixture 1') 'choosing a source does not replace any package files'
    Prepare-Update $update $false 456
    Refused { Operation 'InstallMod' 'alpha' $update 'Binaries' } 'even a fresh plan cannot install from a competing publisher'
    # A competing binary marker or mismatched manifest beside Mods/Source/alpha must block Source from taking over Binaries.
    $otherBinOrigin = @{ Schema=1; Id='alpha'; Target='Binaries'; Selected=$false; Kind='manual'; Version='1'; Publisher=@{ RepositoryId=99; OwnerId=999; Source=@{ Owner='bob'; Name='mods'; Branch='main'; SourceOnly=$false } }; Server=(Get-ModServerKey) }
    $otherRec = Join-Path (Get-WaypointData) 'mod-origins/other-bin-tmp'
    [IO.File]::WriteAllText($otherRec, ($otherBinOrigin | ConvertTo-Json -Depth 5))
    $otherKey = Get-ModFileHash $otherRec
    Move-Item -LiteralPath $otherRec -Destination (Join-Path (Get-WaypointData) "mod-origins/$otherKey.json") -Force
    [IO.File]::WriteAllText((At 'Mods/Binaries/alpha/.waypoint-origin'), $otherKey)
    Prepare-Update $update
    Refused { Operation 'InstallMod' 'alpha' $update 'Binaries' } 'a source project cannot overwrite an independently marked binary from another publisher'
    Remove-Item -LiteralPath (At 'Mods/Binaries/alpha/.waypoint-origin') -Force
    $origBinManifest = [IO.File]::ReadAllText((At 'Mods/Binaries/alpha/mod.json'))
    [IO.File]::WriteAllText((At 'Mods/Binaries/alpha/mod.json'), '{"id":"alpha","version":"1","author":"other"}')
    Prepare-Update $update
    Refused { Operation 'InstallMod' 'alpha' $update 'Binaries' } 'a source project cannot overwrite an unmarked binary with a different manifest'
    [IO.File]::WriteAllText((At 'Mods/Binaries/alpha/mod.json'), $origBinManifest)
    Prepare-Update $update
    Operation 'InstallMod' 'alpha' $update 'Binaries'
    Check ((Get-Content -LiteralPath (At 'Mods/Binaries/alpha/mod.json') -Raw | ConvertFrom-Json).version -eq '2') 'update installs the new version'
    Check (-not (Test-Path -LiteralPath (At 'Mods/Source/alpha'))) 'binary update retires the source that could overwrite it'
    Check (@(Get-ChildItem -LiteralPath (At 'Mods/.replaced') -Recurse -Filter owner.cs).Count -eq 1) 'retired source remains recoverable'
    Check (@(Get-ChildItem -LiteralPath (At 'Mods/.replaced') -Recurse -Filter alpha.dll | Where-Object { [IO.File]::ReadAllText($_.FullName) -eq 'inert fixture 1' }).Count -eq 1) 'previous binary remains recoverable'
    Check ([IO.File]::ReadAllText((At 'Mods/Binaries/mod-state.txt')).Contains('alpha off')) 'update preserves disabled choices'
    $marker = At 'Mods/Binaries/alpha/.waypoint-origin'
    $saved = [IO.File]::ReadAllText($marker)
    Check ($saved -cmatch '^[0-9a-f]{64}$') 'the package and origin marker are activated together'
    $stale = Stage 'alpha' '3'
    Prepare-Update $stale
    $dll = At 'Mods/Binaries/alpha/alpha.dll'
    [IO.File]::WriteAllText($dll, 'changed payload')
    Refused { Operation 'InstallMod' 'alpha' $stale 'Binaries' } 'a queued update cannot overwrite a DLL changed under the same manifest'
    [IO.File]::WriteAllText($dll, 'inert fixture 2')
    [IO.File]::WriteAllText($marker, 'changed')
    Refused { Operation 'InstallMod' 'alpha' $stale 'Binaries' } 'a queued update cannot replace a newly chosen publisher'
    [IO.File]::WriteAllText($marker, $saved)

    # Force an error after the directory swaps, while persisting managed build history.
    $managed = (Get-SourceSelectionPath) + '.managed-mods.json'
    $oldHistory = [IO.File]::ReadAllBytes($managed)
    [IO.File]::WriteAllText($managed, '{')
    Refused { Operation 'InstallMod' 'alpha' $stale 'Binaries' } 'a failed history write rolls the package back'
    [IO.File]::WriteAllBytes($managed, $oldHistory)
    Check (([IO.File]::ReadAllText($marker) -ceq $saved) -and [IO.File]::ReadAllText((At 'Mods/Binaries/alpha/alpha.dll')) -eq 'inert fixture 2') 'rollback restores both the old origin and files'
    Check (-not (Test-Path -LiteralPath (At 'Mods/.waypoint-pending'))) 'successful rollback clears pending recovery'

    # Restart after both renames, before the commit point. Also cover an interrupted first install.
    $stamp = [guid]::NewGuid().ToString('N')
    $pending = At 'Mods/.waypoint-pending'
    $aside = At "Mods/.replaced/$stamp/Binaries/alpha"
    $slots = @(@{ Kind='Binaries'; Id='alpha'; New=$true }, @{ Kind='Binaries'; Id='newmod'; New=$true })
    $journal = @{ Stamp=$stamp; Folder=(Get-ModFolder); Slots=$slots }
    [IO.File]::WriteAllText($pending, ($journal | ConvertTo-Json -Depth 5))
    Move-ModSlot (At 'Mods/Binaries/alpha') $aside
    Move-ModSlot (Stage 'alpha' '3') (At 'Mods/Binaries/alpha')
    Move-ModSlot (Stage 'newmod' '1') (At 'Mods/Binaries/newmod')
    Restore-PendingMods
    Restore-PendingMods
    Check (([IO.File]::ReadAllText($marker) -ceq $saved) -and -not (Test-Path (At 'Mods/Binaries/newmod'))) 'restart recovery restores the previous package and deactivates an interrupted new install'
    Check ([IO.File]::ReadAllText((At 'data/mods/alpha.json')).Contains('ownerValue')) 'recovery leaves user settings intact'

    $script:Action = 'RestoreModChoices'
    function Get-SelectedBackup { return $fixture }
    $metadata = @{ Mods=@{ Folder=(Get-ModFolder); Choices="alpha off" + [char]10 + "beta on" } }
    [IO.File]::WriteAllText((Join-Path $fixture 'backup.json'), ($metadata | ConvertTo-Json))
    Invoke-ModOperation $snapshot
    Check ([IO.File]::ReadAllText($marker) -ceq $saved) 'restoring mod choices does not change package trust'

    $script:failBackup = $true
    $blocked = Stage 'alpha' '3'
    Refused { Operation 'InstallMod' 'alpha' $blocked 'Binaries' } 'backup failure blocks an update'
    Check ([IO.File]::ReadAllText((At 'Mods/Binaries/alpha/alpha.dll')) -eq 'inert fixture 2') 'failed backup preserves installed files'
    $script:failBackup = $false
    $script:ModIds = 'beta;gamma'
    $script:ModStageds = (Stage 'beta' '1') + ';' + (Stage 'gamma' '1')
    $script:ModTargets = 'Binaries;Invalid'
    Refused { Operation 'InstallMod' } 'an invalid batch is refused before installing its first mod'
    Check (-not (Test-Path -LiteralPath (At 'Mods/Binaries/beta'))) 'batch validation leaves the first destination untouched'
    $script:ModTargets = 'Binaries;Binaries'
    $before = $script:backups
    Operation 'InstallMod'
    Check ((Test-Path -LiteralPath (At 'Mods/Binaries/beta/beta.dll')) -and (Test-Path -LiteralPath (At 'Mods/Binaries/gamma/gamma.dll')) -and $script:backups -eq $before + 1) 'batch install installs both mods with one backup'
    $script:ModIds = ''; $script:ModStageds = ''; $script:ModTargets = ''
    New-Item -ItemType Directory -Force (At 'Client/Mods/alpha') | Out-Null
    Set-Content -LiteralPath (At 'Client/Mods/alpha/alpha.Client.dll') 'client fixture'
    Operation 'UninstallMod' 'alpha'
    Check (-not (Test-Path -LiteralPath (At 'Mods/Binaries/alpha'))) 'uninstall removes the active folder'
    Check (-not (Test-Path -LiteralPath (At 'Client/Mods/alpha'))) 'uninstall moves any NativeMods client folder aside'
    Check (@(Get-ChildItem -LiteralPath (At 'Mods/.replaced') -Recurse -Filter 'alpha.Client.dll').Count -eq 1) 'uninstalled NativeMods client payload remains recoverable in Mods/.replaced'
    Check ((Test-Path -LiteralPath (At 'data/mods/alpha.json')) -and [IO.File]::ReadAllText((At 'data/mods/alpha.json')).Contains('ownerValue')) 'uninstall retains the player settings'
    Check ([IO.File]::ReadAllText((At 'Mods/Binaries/mod-state.txt')).Trim() -eq 'beta on') 'uninstall removes only its own choice'
    Check (@(Get-ChildItem -LiteralPath (At 'Mods/.replaced') -Recurse -Filter alpha.dll | Where-Object { [IO.File]::ReadAllText($_.FullName) -eq 'inert fixture 2' }).Count -eq 1) 'uninstalled binary remains recoverable'
    Operation 'InstallMod' 'alpha' (Stage 'alpha' '4') 'Binaries'
    Check (-not (Test-Path -LiteralPath $marker)) 'a reinstall does not inherit the uninstalled source'
    Check ([IO.File]::ReadAllText((At 'data/mods/alpha.json')).Contains('ownerValue')) 'reinstall preserves settings'
    $env:Game_MODS_FOLDER = 'Mods/Binaries/'
    Operation 'InstallMod' 'trailing' (Stage 'trailing' '1') 'Binaries'
    Check (Test-Path (At 'Mods/Binaries/trailing/trailing.dll')) 'a trailing separator still selects the default folder'
    $env:Game_MODS_FOLDER = (At 'Mods/Binaries') + [IO.Path]::DirectorySeparatorChar
    New-Item -ItemType Directory -Force (At 'Client/Mods') | Out-Null
    Set-Content -LiteralPath (At 'Client/Mods/trailing') 'unrelated file'
    Operation 'UninstallMod' 'trailing'
    Check (Test-Path -LiteralPath (At 'Client/Mods/trailing') -PathType Leaf) 'uninstall ignores a regular file with the same name as a client mod'
    Check (-not (Test-Path (At 'Mods/Binaries/trailing'))) 'an absolute default folder with a trailing separator permits uninstall'
    $env:Game_MODS_FOLDER = $null

    $before = $script:backups
    $script:ModIds = ';;'
    try { Refused { Operation 'UninstallMod' } 'an empty uninstall batch is refused' 'Select a mod' }
    finally { $script:ModIds = '' }
    Check ($script:backups -eq $before -and -not (Test-Path $pending)) 'empty uninstalls stop before backup or journaling'

    $project = At 'Mods/Source/custom/custom.csproj'
    New-Item -ItemType Directory -Force (Split-Path $project), (At 'Mods/Binaries/custom') | Out-Null
    Set-Content -LiteralPath $project '<Project />'
    Set-Content -LiteralPath (At 'Mods/Binaries/custom/custom.dll') 'default build'
    Set-Content -LiteralPath (At 'Mods/Binaries/custom/mod.json') '{"id":"custom"}'
    Record-ModBuild $project
    [IO.File]::WriteAllText((At 'Mods/Source/custom/mod.json'), '{"id":"custom","version":"1"}')
    foreach ($overlap in @('Mods/Source', 'Mods/Source/custom', 'Mods', 'Mods/Binaries/nested')) {
        $env:Game_MODS_FOLDER = $overlap
        $before = $script:backups
        $overlapStage = Stage 'custom' '1'
        Refused { Operation 'InstallMod' 'custom' $overlapStage 'Binaries' } "overlapping custom folder $overlap is refused on install" 'overlaps the default'
        Refused { Operation 'UninstallMod' 'custom' } "overlapping custom folder $overlap is refused on uninstall" 'overlaps the default'
        Check ($script:backups -eq $before) "overlapping custom folder $overlap stops before backup"
        Remove-Item -LiteralPath (Split-Path $overlapStage) -Recurse -Force -ErrorAction SilentlyContinue
    }
    Check ((Test-Path -LiteralPath $project) -and (Test-Path -LiteralPath (At 'Mods/Binaries/custom/custom.dll')) -and @(Read-ManagedMods | Where-Object Id -eq 'custom').Count -eq 1) 'refused overlapping folder keeps default project, DLL and build record'
    $env:Game_MODS_FOLDER = Join-Path $fixture 'custom mods'
    $freshMessages = Operation 'InstallMod' 'custom' (Stage 'custom' '1') 'Binaries' 6>&1 | Out-String -Width 4096
    Check ($freshMessages.Contains('Mod changes committed.') -and -not $freshMessages.Contains('Previous files are kept at')) 'fresh custom install does not claim previous files were archived'
    Check (@(Read-ManagedMods | Where-Object Id -eq 'custom').Count -eq 1) 'custom install keeps the default build record'
    Check (Test-Path -LiteralPath (At 'Mods/Source/custom/mod.json')) 'installing into a custom binaries folder preserves Mods/Source/<id>'
    $srcStage = Join-Path (Get-WaypointData) ('mod-downloads/' + [guid]::NewGuid().ToString('N') + '/srcmod')
    New-Item -ItemType Directory -Path $srcStage -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $srcStage 'srcmod.csproj'), '<Project />')
    [IO.File]::WriteAllText((Join-Path $srcStage 'mod.json'), '{"id":"srcmod","version":"1"}')
    Refused { Operation 'InstallMod' 'srcmod' $srcStage 'Source' } 'source installs are refused while a custom binaries folder is selected' 'Source mods build into'
    Remove-Item -LiteralPath (Split-Path $srcStage) -Recurse -Force -ErrorAction SilentlyContinue
    $stamp = [guid]::NewGuid().ToString('N')
    $journal = @{ Stamp=$stamp; Folder=(Get-ModFolder); Slots=@(@{ Kind='Binaries'; Id='custom'; New=$true }) }
    [IO.Directory]::CreateDirectory((At "Mods/.replaced/$stamp")) | Out-Null
    [IO.File]::WriteAllText($pending, ($journal | ConvertTo-Json -Depth 5))
    Refused { Restore-PendingMods } 'recovery waits for a missing custom archive'
    Check ((Test-Path $pending) -and (Test-Path (Get-ModSlot 'Binaries' 'custom'))) 'recovery cannot retire live files when a volume is missing'
    $next = Join-Path (Get-ModArchive $stamp 'Binaries') '.next/Binaries/custom'
    [IO.Directory]::CreateDirectory($next) | Out-Null
    Restore-PendingMods
    Check (-not (Test-Path $pending)) 'recovery resumes when the archive returns'
    New-Item -ItemType Directory -Force (At 'Client/Mods/custom') | Out-Null
    Set-Content -LiteralPath (At 'Client/Mods/custom/custom.Client.dll') 'custom client'
    $messages = Operation 'UninstallMod' 'custom' 6>&1 | Out-String -Width 4096
    $serverArchived = @(Get-ChildItem -LiteralPath (Join-Path $env:Game_MODS_FOLDER '.replaced') -Recurse -Filter custom.dll)
    $clientArchived = @(Get-ChildItem -LiteralPath (At 'Mods/.replaced') -Recurse -Filter 'custom.Client.dll')
    Check ($serverArchived.Count -eq 1 -and $clientArchived.Count -eq 1) 'a custom dual-side uninstall archives server and client payloads on their own volumes'
    $serverStamp = $serverArchived[0].Directory.Parent.Parent.Name
    $clientStamp = $clientArchived[0].Directory.Parent.Parent.Name
    Check ($serverStamp -ceq $clientStamp) 'custom server and client archives share one transaction stamp'
    Check ($messages.Contains((Get-ModArchive $serverStamp 'Binaries')) -and $messages.Contains((Get-ModArchive $clientStamp 'Client'))) 'mixed uninstall reports both exact recovery archive paths'
    Check (@(Read-ManagedMods | Where-Object Id -eq 'custom').Count -eq 1) 'custom uninstall keeps the default build record'
    Check (Test-Path -LiteralPath (At 'Mods/Source/custom/mod.json')) 'uninstalling from a custom binaries folder preserves Mods/Source/<id>'
    Remove-Item -LiteralPath (At 'Mods/Source/custom') -Recurse -Force
    $env:Game_MODS_FOLDER = $null
    Check ((Test-Path -LiteralPath (At 'Mods/Binaries/custom/custom.dll')) -and [IO.File]::ReadAllText((At 'Mods/Binaries/custom/custom.dll')).Trim() -eq 'default build') 'default build DLL stays intact before retirement'
    Retire-RemovedManagedMods
    Check (-not (Test-Path (At 'Mods/Binaries/custom/custom.dll'))) 'removed default project still retires its recorded DLL'
    New-Item -ItemType Directory -Force (At 'Mods/Source/AltSlotProject') | Out-Null
    [IO.File]::WriteAllText((At 'Mods/Source/AltSlotProject/AltSlotProject.csproj'), '<Project />')
    [IO.File]::WriteAllText((At 'Mods/Source/AltSlotProject/mod.json'), '{"id":"altslot","version":"1"}')
    Refused { Operation 'InstallMod' 'altslot' (Stage 'altslot' '1') 'Binaries' } 'fresh install cannot bypass a source project under another directory name'
    Remove-Item -LiteralPath (At 'Mods/Source/AltSlotProject') -Recurse -Force
    Refused { Assert-ModId 'con' } 'Windows reserved device names are rejected as mod IDs'
    Refused { Assert-ModId 'NUL.mod' } 'Windows reserved device names with extensions are rejected as mod IDs'
    # Verify hidden dot-file staging (.waypoint-install.json and .waypoint-native) commits client files, ledger and state.
    $dual = Stage 'dualhidden' '1'
    $dualWork = Split-Path $dual
    $dualClientWork = Join-Path $dualWork '.waypoint-native/Client/Mods'
    [IO.Directory]::CreateDirectory((Join-Path $dualClientWork 'dualhidden')) | Out-Null
    [IO.File]::WriteAllText((Join-Path $dualClientWork 'dualhidden/client.dll'), 'client payload')
    $dualLedger = Join-Path $dualClientWork '.nativemods-ledger.json'
    $dualState = Join-Path $dualClientWork '.client-mod-state.json'
    [IO.File]::WriteAllText($dualLedger, '{"mods":["dualhidden"]}')
    [IO.File]::WriteAllText($dualState, '{"dualhidden":true}')
    $dualOrigin = @{ Schema=1; Id='dualhidden'; Target='Binaries'; Selected=$false; Kind='manual'; Version='1'; Publisher=@{ RepositoryId=77; OwnerId=88; Source=@{ Owner='alice'; Name='mods'; Branch='main'; SourceOnly=$false } }; Server=(Get-ModServerKey) }
    $dualRec = Join-Path (Get-WaypointData) 'mod-origins/dual-tmp'
    [IO.File]::WriteAllText($dualRec, ($dualOrigin | ConvertTo-Json -Depth 5))
    $dualKey = Get-ModFileHash $dualRec
    Move-Item -LiteralPath $dualRec -Destination (Join-Path (Get-WaypointData) "mod-origins/$dualKey.json") -Force
    $dualPlanPath = Join-Path $dualWork '.waypoint-install.json'
    $dualPlan = @{ Id='dualhidden'; Target='Binaries'; Key=$dualKey; Package=(Get-ModStamp $dual); Assembly=''; Fingerprint=''; Binary='absent'; Source='absent'; Client=@{ Present=$false; Ledger='-'; Enabled='-' } }
    [IO.File]::WriteAllText($dualPlanPath, ($dualPlan | ConvertTo-Json -Depth 5))
    if ([IO.Path]::DirectorySeparatorChar -ne '/') {
        foreach ($hiddenPath in (Join-Path $dualWork '.waypoint-native'), $dualPlanPath, $dualLedger, $dualState) {
            [IO.File]::SetAttributes($hiddenPath, ([IO.File]::GetAttributes($hiddenPath) -bor [IO.FileAttributes]::Hidden))
        }
    }
    Operation 'InstallMod' 'dualhidden' $dual 'Binaries'
    Check ((Test-Path -LiteralPath (At 'Client/Mods/dualhidden/client.dll')) -and [IO.File]::ReadAllText((At 'Client/Mods/.nativemods-ledger.json')).Contains('dualhidden') -and [IO.File]::ReadAllText((At 'Client/Mods/.client-mod-state.json')).Contains('dualhidden')) 'hidden dot-file staging commits client payload, ledger and state'
    Operation 'UninstallMod' 'dualhidden'
    Remove-Item -LiteralPath (At 'Client/Mods/.nativemods-ledger.json'), (At 'Client/Mods/.client-mod-state.json') -Force -ErrorAction SilentlyContinue
    if ([IO.Path]::DirectorySeparatorChar -ne '/') {
        # Verify Inspect reports a conflict instead of failing while another operation holds the runtime mutex during a mod commit.
        $busyResult = Join-Path $fixture 'inspect-busy.json'
        New-Item -ItemType Directory -Force (At 'scripts/dev') | Out-Null
        [IO.File]::WriteAllText((At 'GameServer.slnx'), '<Solution />')
        [IO.File]::WriteAllText((At 'scripts/dev/live.ps1'), '')
        [IO.File]::WriteAllText($pending, '{"Stamp":"00000000000000000000000000000000","Folder":"","Slots":[]}')
        $holder = [Threading.Mutex]::new($false, 'Local\EmulatorWorkspaceLauncher.Runtime.v1')
        $held = $false
        try {
            $held = $holder.WaitOne(5000)
            Check $held 'test acquired the runtime mutex'
            $bridgeScript = Join-Path $PSScriptRoot '../scripts/RuntimeBridge.ps1'
            $shell = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
            & $shell -NoProfile -ExecutionPolicy Bypass -File $bridgeScript -Action Inspect -RepoRoot $script:root -ResultPath $busyResult | Out-Null
            Check ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $busyResult)) 'Inspect succeeds without throwing when a mod commit holds the runtime mutex'
            $inspectJson = [IO.File]::ReadAllText($busyResult) | ConvertFrom-Json
            Check ($inspectJson.Ok -and (@($inspectJson.Snapshot.Conflicts) -contains 'A mod operation is in progress.')) 'Inspect surfaces a mod-in-progress conflict while the mutex is held'
        } finally {
            if ($held) { try { $holder.ReleaseMutex() } catch {} }
            $holder.Dispose()
            Remove-Item -LiteralPath $pending, $busyResult, (At 'GameServer.slnx'), (At 'scripts') -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    $script:ModIds = 'beta;gamma'
    $before = $script:backups
    Operation 'UninstallMod'
    Check (-not (Test-Path -LiteralPath (At 'Mods/Binaries/beta')) -and -not (Test-Path -LiteralPath (At 'Mods/Binaries/gamma')) -and $script:backups -eq $before + 1) 'batch uninstall removes both with one backup'
    $script:ModIds = ''
    Check (-not (Test-LegacyReleaseMods)) 'a source checkout is never a legacy release'
    $script:isRelease = $true
    try {
        foreach ($case in @(@('0.1.0-beta', $true), @('0.2.0-alpha', $true), @('0.2.0-beta', $false), @('0.2.0', $false), @('0.3.1', $false), @('nonsense', $true))) {
            [IO.File]::WriteAllText((At 'release.json'), '{ "version": "' + $case[0] + '" }')
            Check ((Test-LegacyReleaseMods) -eq $case[1]) "release $($case[0]) legacy mods: $($case[1])"
        }
        # Fresh modern release installs (before the first server start creates Mods/Binaries) still support mod installs.
        Remove-Item -LiteralPath (At 'Mods/Binaries') -Recurse -Force -ErrorAction SilentlyContinue
        [IO.File]::WriteAllText((At 'release.json'), '{ "version": "0.7.2-beta" }')
        Check ((Get-ModEnvironment @()).Supported) 'a modern release supports mods even before Mods/Binaries exists'
        Operation 'InstallMod' 'freshmod' (Stage 'freshmod' '1') 'Binaries'
        Check (Test-Path -LiteralPath (At 'Mods/Binaries/freshmod/freshmod.dll')) 'installing a mod on a fresh release creates Mods/Binaries'
        Remove-Item -LiteralPath (At 'Mods/Binaries') -Recurse -Force -ErrorAction SilentlyContinue
        [IO.File]::WriteAllText((At 'release.json'), '{ "version": "0.1.0-beta" }')
        Check (-not (Get-ModEnvironment @()).Supported) 'a legacy release without Mods/Binaries does not report mod support'
    } finally { $script:isRelease = $false; Remove-Item -LiteralPath (At 'release.json') -ErrorAction SilentlyContinue }
    Write-Host "$script:passed mod browser checks passed."
} finally {
    $env:Game_MODS_FOLDER = $previousModFolder
    $resolved = [IO.Path]::GetFullPath($fixture)
    if ((Test-ModChildPath $resolved ([IO.Path]::GetTempPath())) -and (Split-Path $resolved -Leaf) -match '^Waypoint-mod-browser-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
