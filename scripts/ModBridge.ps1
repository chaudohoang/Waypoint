# LocalExile mod control uses its files and chat commands. No mod assembly is loaded into Waypoint.
function Test-ModChildPath([string]$path, [string]$parent) {
    $separator = [IO.Path]::DirectorySeparatorChar
    $comparison = if ($separator -eq '/') { [StringComparison]::Ordinal } else { [StringComparison]::OrdinalIgnoreCase }
    $prefix = [IO.Path]::GetFullPath($parent).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + $separator
    return [IO.Path]::GetFullPath($path).StartsWith($prefix, $comparison)
}
function Get-ModFolder {
    if ($env:Game_MODS_FOLDER) { return [IO.Path]::GetFullPath((Join-Relative $env:Game_MODS_FOLDER)) }
    return At 'Mods/Binaries'
}
function Assert-ModFolderSafe {
    $folder = Get-ModFolder
    $source = At 'Mods/Source'
    $binaries = At 'Mods/Binaries'
    if (Same-Path $folder $binaries) { return }
    Require (-not (Same-Path $folder $source) -and -not (Test-ModChildPath $folder $source) -and -not (Test-ModChildPath $source $folder) -and -not (Test-ModChildPath $folder $binaries)) 'The selected mod folder overlaps the default Mods/Source or Mods/Binaries tree. Choose a separate mod folder.'
}
function Get-ModCachePath { return (Get-SourceSelectionPath) + '.mods.json' }
function Get-ModFileHash([string]$path) {
    # The desktop's Windows PowerShell child may not inherit a usable Get-FileHash module search path.
    Assert-Physical $path
    $stream = [IO.File]::OpenRead($path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose(); $stream.Dispose() }
}
function Read-ManagedMods {
    $path = (Get-SourceSelectionPath) + '.managed-mods.json'
    Assert-Physical $path
    if (-not (Test-Path -LiteralPath $path)) { return @() }
    Require ((Get-Item -LiteralPath $path).Length -lt 262144) 'Managed mod history exceeds its limit; review it before continuing.'
    $record = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    Require ($record.Version -eq 1 -and (Same-Path $record.Root $script:root)) 'Managed mod history does not match this checkout.'
    return @($record.Entries)
}
function Write-ManagedMods([object[]]$entries) {
    $path = (Get-SourceSelectionPath) + '.managed-mods.json'
    Assert-Physical $path
    New-Item -ItemType Directory -Path (Split-Path $path) -Force | Out-Null
    $temporary = $path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    @{ Version=1; Root=$script:root; Entries=@($entries) } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $temporary -Encoding UTF8
    Move-Item -LiteralPath $temporary -Destination $path -Force
}
function Record-ModBuild([string]$project, [string]$commit = '') {
    # Own only the standard first-party output files this build produced. Never claim a third-party folder wholesale.
    $id = [IO.Path]::GetFileNameWithoutExtension($project).ToLowerInvariant()
    Assert-ModId $id
    $folder = At "Mods/Binaries/$id"
    if (-not (Test-Path -LiteralPath (Join-Path $folder "$id.dll")) -or -not (Test-Path -LiteralPath (Join-Path $folder 'mod.json'))) { return }
    Assert-Physical $folder
    $files = @{}
    foreach ($name in @('mod.json', "$id.dll", "$id.pdb")) {
        $path = Join-Path $folder $name
        if (Test-Path -LiteralPath $path) { $files[$name] = Get-ModFileHash $path }
    }
    $relative = $project.Substring($script:root.Length).TrimStart('\','/')
    Require ($relative.StartsWith('Mods\Source\', [StringComparison]::OrdinalIgnoreCase) -or $relative.StartsWith('Mods/Source/', [StringComparison]::OrdinalIgnoreCase)) 'Mod build history requires a project under Mods/Source.'
    $entries = @(Read-ManagedMods | Where-Object { $_.Id -cne $id })
    $entries += @{ Id=$id; Project=$relative; SourceCommit=$commit; BuiltUtc=[datetime]::UtcNow.ToString('o'); Files=$files }
    Write-ManagedMods $entries
}
function Retire-RemovedManagedMods {
    $entries = @(Read-ManagedMods)
    $remaining = @()
    foreach ($entry in $entries) {
        Assert-ModId $entry.Id
        $project = [IO.Path]::GetFullPath((At $entry.Project))
        Require (Test-ModChildPath $project (At 'Mods/Source')) 'Managed mod source path is outside Mods/Source.'
        if (Test-Path -LiteralPath $project -PathType Leaf) { $remaining += $entry; continue }
        $folder = At ("Mods/Binaries/" + $entry.Id)
        Assert-Physical $folder
        $files = @($entry.Files.PSObject.Properties)
        foreach ($file in $files) {
            Require ($file.Name -cin @('mod.json', ($entry.Id + '.dll'), ($entry.Id + '.pdb')) -and $file.Value -cmatch '^[a-f0-9]{64}$') 'Invalid managed mod file history.'
            $path = Join-Path $folder $file.Name
            Assert-Physical $path
            if (Test-Path -LiteralPath $path) { Require ((Get-ModFileHash $path) -ieq $file.Value) "The source for managed mod $($entry.Id) was removed, but its output was changed outside the recorded build. Review Mods/Binaries/$($entry.Id) before starting; no output was discarded." }
        }
        $recovery = Join-Path (Join-Path (Get-WaypointData) 'retired-mods') ([guid]::NewGuid().ToString('N') + '/' + $entry.Id)
        Assert-Physical $recovery
        Set-Stage 'Retiring removed source mods' $entry.Id
        foreach ($file in $files) {
            $path = Join-Path $folder $file.Name
            if (Test-Path -LiteralPath $path) {
                New-Item -ItemType Directory -Path $recovery -Force | Out-Null
                Move-Item -LiteralPath $path -Destination (Join-Path $recovery $file.Name)
            }
        }
        Write-Host "Removed source mod $($entry.Id) will not load; its recorded outputs are retained at $recovery. Other files and mods were preserved."
    }
    if ($remaining.Count -ne $entries.Count) { Write-ManagedMods $remaining }
}
function Get-ModInventoryStamp {
    $folder = Get-ModFolder
    if (-not (Test-Path -LiteralPath $folder -PathType Container)) { return '' }
    Assert-Physical $folder
    $files = @()
    foreach ($directory in @(Get-ChildItem -LiteralPath $folder -Directory | Select-Object -First 512)) {
        Assert-Physical $directory.FullName
        $files += @(Get-ChildItem -LiteralPath $directory.FullName -File | Where-Object { $_.Extension -in @('.dll','.json','.pdb') })
    }
    $state = Join-Path $folder 'mod-state.txt'
    if (Test-Path -LiteralPath $state) { $files += Get-Item -LiteralPath $state }
    $lines = @($files | Sort-Object FullName | ForEach-Object { Assert-Physical $_.FullName; $_.FullName + '|' + $_.Length + '|' + $_.LastWriteTimeUtc.Ticks })
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($lines -join "`n")))).Replace('-','') }
    finally { $sha.Dispose() }
}
function Get-ModEnvironment($services) {
    # The server moved Program.Mods.cs into Modding/ on 2026-10-31; older revisions keep it in the Gateway's root.
    $modHost = @('src/GameServer.Gateway/Modding/Program.Mods.cs','src/GameServer.Gateway/Program.Mods.cs') | Where-Object { Test-Path -LiteralPath (At $_) }
    $supported = if ($script:isRelease) { (Test-Path -LiteralPath (Get-ModFolder)) -or -not (Test-LegacyReleaseMods) }
                 else { [bool]((Test-Path -LiteralPath (At 'src/GameServer.Modding/GameServer.Modding.csproj')) -and $modHost) }
    $result = @{ Supported=[bool]$supported; Folder=(Get-ModFolder); Enabled=($env:Game_MODS -ne '0'); RuntimeReport=''; CheckedUtc='' }
    if (-not $supported) { return $result }
    $gateway = $services | Where-Object { $_.Name -eq 'Gateway' -and $_.Status -eq 'Ready' }
    $cache = Get-ModCachePath
    if ($gateway -and (Test-Path -LiteralPath $cache)) {
        try {
            Assert-Physical $cache
            Require ((Get-Item -LiteralPath $cache).Length -lt 262144) 'Mod status cache exceeds its limit.'
            $saved = Get-Content -LiteralPath $cache -Raw | ConvertFrom-Json
            if ($saved.ProcessId -eq $gateway.ProcessId -and $saved.StartedUtc -eq $gateway.StartedUtc -and $saved.Stamp -eq (Get-ModInventoryStamp) -and ([datetime]::UtcNow - [datetime]::Parse($saved.CheckedUtc).ToUniversalTime()).TotalSeconds -lt 120) {
                $result.RuntimeReport = [string]$saved.Report; $result.CheckedUtc = [string]$saved.CheckedUtc
            }
        } catch { Write-Verbose 'Mod status cache was not usable; runtime status remains unknown.' }
    }
    return $result
}
function Assert-ModId([string]$id) {
    Require ($id -cmatch '^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$' -and -not $id.EndsWith('.') -and $id -ine 'mod-state.txt' -and $id -inotmatch '^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|$)') 'Select a mod with a supported ID.'
}
function Get-ModBinaryFolder([string]$id) {
    Assert-ModId $id
    $path = Join-Path (Get-ModFolder) $id
    Assert-Physical $path
    Require (Test-Path -LiteralPath (Join-Path $path 'mod.json') -PathType Leaf) 'Build or install this mod first; its binary manifest is missing.'
    Assert-Physical (Join-Path $path 'mod.json')
    return $path
}
function Write-ModChoices([string[]]$lines) {
    if ($null -eq $lines) { $lines = @() }
    $folder = Get-ModFolder
    Assert-Physical $folder
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    $path = Join-Path $folder 'mod-state.txt'
    Assert-Physical $path
    $temporary = Join-Path $folder ('waypoint-choices-' + [guid]::NewGuid().ToString('N') + '.tmp')
    [IO.File]::WriteAllLines($temporary, $lines, [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $temporary -Destination $path -Force
}
function Invoke-ModClientCommands([string[]]$commands, $snapshot) {
    Require ([bool]@($snapshot.Services | Where-Object { $_.Name -eq 'Game' -and $_.ProcessId }).Count) 'Enter the game to use live mod controls. Otherwise stop Gateway and change its saved choices, or use the shown command in game.'
    Require ([bool]@($snapshot.Services | Where-Object { $_.Name -eq 'Gateway' -and $_.Status -eq 'Ready' }).Count) 'Gateway must be ready for live mod controls.'
    Require ($env:Game_MODS -ne '0') 'Mods are disabled by Game_MODS=0. Stop Gateway and change the launch profile first.'
    $helper = At 'scripts/dev/client_control.py'
    Require (Test-Path -LiteralPath $helper) 'This revision has no native client helper. Use the shown mod command in game.'
    Set-Stage 'Checking live mods' ($commands -join '; ')
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = Get-Python
    $info.Arguments = '"' + $helper + '" --stdio'
    $info.WorkingDirectory = $script:root; $info.UseShellExecute = $false; $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true; $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    # Under a UTF-8 console a started process's stdin begins with a byte-order mark, which the helper cannot read as JSON.
    [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
    $process = [Diagnostics.Process]::Start($info)
    try {
        $errors = $process.StandardError.ReadToEndAsync()
        foreach ($command in $commands) { $process.StandardInput.WriteLine((@{ command='command'; text=$command; wait=1.5 } | ConvertTo-Json -Compress)) }
        $process.StandardInput.Close()
        $replies = @()
        $deadline = [datetime]::UtcNow.AddSeconds(45)
        foreach ($command in $commands) {
            $line = $process.StandardOutput.ReadLineAsync()
            $remaining = [math]::Max(1, [int]($deadline - [datetime]::UtcNow).TotalMilliseconds)
            if (-not $line.Wait($remaining)) { throw 'Native mod helper timed out. The command may have applied. Check /mod in game before retrying.' }
            Require ($null -ne $line.Result) 'Native mod control ended without a reply. Check Python/Frida setup and enter the game, or use the shown command in game. A submitted change may already have applied.'
            $replies += $line.Result | ConvertFrom-Json
        }
        $failed = @($replies | Where-Object { $_.ok -ne $true })
        $reason = if ($failed.Count) { [string]$failed[0].error } else { '' }
        if ($reason.Length -gt 512) { $reason = $reason.Substring(0,512) }
        Require ($replies.Count -eq $commands.Count -and -not $failed.Count) ('Native helper did not confirm every request. ' + $reason + ' Check /mod in game; a submitted change may already have applied.')
        $report = (@($replies[-1].result.replies) -join "`n")
        Require ($report -match '(?m)^(--- Mods in .+/ ---|No mods in .+/ \(Agents/docs/dev/modding.md\)\.)$') 'Gateway did not return a mod list. Enter a playable area and try Check live status, or enter /mod in game.'
        $gateway = $snapshot.Services | Where-Object Name -eq 'Gateway'
        $cache = Get-ModCachePath
        Assert-Physical $cache
        New-Item -ItemType Directory -Path (Split-Path $cache) -Force | Out-Null
        @{ ProcessId=$gateway.ProcessId; StartedUtc=$gateway.StartedUtc; Stamp=(Get-ModInventoryStamp); CheckedUtc=[datetime]::UtcNow.ToString('o'); Report=$report } | ConvertTo-Json | Set-Content -LiteralPath $cache -Encoding UTF8
        Write-Host $report
        return $report
    } finally {
        # Frida can delay detach after flushing confirmed replies. Bound cleanup of this disposable helper only.
        if (-not $process.HasExited -and -not $process.WaitForExit(2000)) { $process.Kill(); Write-Host 'Native helper cleanup exceeded two seconds; the disposable helper was stopped.' }
        $process.Dispose()
    }
}
function Get-ModBackupMetadata($snapshot) {
    $environment = Get-ModEnvironment $snapshot.Services
    if (-not $environment.Supported) { return $null }
    $folder = Get-ModFolder
    $choices = ''
    $path = Join-Path $folder 'mod-state.txt'
    if (Test-Path -LiteralPath $path) {
        Assert-Physical $path
        Require ((Get-Item -LiteralPath $path).Length -lt 131072) 'Mod choices exceed the backup limit.'
        $choices = [IO.File]::ReadAllText($path)
    }
    $inventory = @()
    if (Test-Path -LiteralPath $folder -PathType Container) {
        Assert-Physical $folder
        foreach ($directory in @(Get-ChildItem -LiteralPath $folder -Directory | Select-Object -First 512)) {
            $manifest = Join-Path $directory.FullName 'mod.json'
            if (-not (Test-Path -LiteralPath $manifest)) { continue }
            Assert-Physical $manifest
            Require ((Get-Item -LiteralPath $manifest).Length -lt 131072) 'Mod manifest exceeds the backup limit.'
            $dlls = @{}
            foreach ($dll in @(Get-ChildItem -LiteralPath $directory.FullName -Filter *.dll -File)) { $dlls[$dll.Name] = Get-ModFileHash $dll.FullName }
            $inventory += @{ Id=$directory.Name; Manifest=[IO.File]::ReadAllText($manifest); Assemblies=$dlls }
        }
    }
    return @{ Folder=$folder; Enabled=$environment.Enabled; Choices=$choices; Inventory=$inventory; RuntimeReport=$environment.RuntimeReport; CheckedUtc=$environment.CheckedUtc }
}
function Get-StagedModPath([string]$path, [switch]$File) {
    # Only what Waypoint checked into its own downloads folder; never a path elsewhere on the disk.
    Require ($path -and [IO.Path]::IsPathRooted($path)) 'The mod was not prepared by Waypoint.'
    $downloads = Join-Path (Get-WaypointData) 'mod-downloads'
    $full = [IO.Path]::GetFullPath($path)
    Require (Test-ModChildPath $full $downloads) 'The mod was not prepared by Waypoint.'
    Assert-Physical $full
    if ($File) { Require (Test-Path -LiteralPath $full -PathType Leaf) 'The prepared mod file is missing.' }
    else { Require (Test-Path -LiteralPath $full -PathType Container) 'The prepared mod folder is missing.' }
    return $full
}
# Resolve journal entries from a fixed set of slots. Never use a path supplied by a package or journal.
function Get-ModSlot([string]$kind, [string]$id) {
    Assert-ModId $id
    switch -CaseSensitive ($kind) {
        'Binaries' { return Join-Path (Get-ModFolder) $id }
        'Source' { return At "Mods/Source/$id" }
        'Client' { return At "Client/Mods/$id" }
        'Ledger' { return At 'Client/Mods/.nativemods-ledger.json' }
        'Enabled' { return At 'Client/Mods/.client-mod-state.json' }
        'Choices' { return Join-Path (Get-ModFolder) 'mod-state.txt' }
        'OriginBinaries' { return Join-Path (Get-ModSlot 'Binaries' $id) '.waypoint-origin' }
        'OriginSource' { return At "Mods/Source/$id/.waypoint-origin" }
        default { throw 'Invalid mod recovery slot.' }
    }
}
function Get-ModStamp([string]$folder) {
    Assert-Physical $folder
    if (-not (Test-Path -LiteralPath $folder)) { return 'absent' }
    Require (Test-Path -LiteralPath $folder -PathType Container) 'Mod destination is not a folder.'
    $parts = foreach ($name in 'mod.json','.waypoint-origin') {
        $file = Join-Path $folder $name
        if (Test-Path -LiteralPath $file) {
            Require ((Get-Item -LiteralPath $file -Force).Length -le 131072) 'Mod metadata exceeds its limit.'
            Get-ModFileHash $file
        } else { '-' }
    }
    return ($parts -join ':')
}
function Move-ModSlot([string]$from, [string]$to) {
    Assert-Physical $from
    Assert-Physical $to
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to)) | Out-Null
    if ([IO.Directory]::Exists($from)) { [IO.Directory]::Move($from,$to) }
    else { [IO.File]::Move($from,$to) }
}
function Get-ModArchive([string]$stamp, [string]$kind) {
    if ($kind -cin @('Binaries','OriginBinaries','Choices') -and -not (Same-Path (Get-ModFolder) (At 'Mods/Binaries'))) {
        return Join-Path (Get-ModFolder) ".replaced/$stamp"
    }
    return At "Mods/.replaced/$stamp"
}
function Restore-PendingMods {
    $file = At 'Mods/.waypoint-pending'
    if (-not (Test-Path -LiteralPath $file)) { return }
    Assert-Physical $file
    Require ((Get-Item -LiteralPath $file -Force).Length -lt 1048576) 'Review the pending mod transaction.'
    $journal = [IO.File]::ReadAllText($file) | ConvertFrom-Json
    Require ($journal.Stamp -cmatch '^[a-f0-9]{32}$' -and (Same-Path $journal.Folder (Get-ModFolder))) 'Review the pending mod transaction and mod folder.'
    $archive = At "Mods/.replaced/$($journal.Stamp)"
    $slots = @($journal.Slots)
    Require ($slots.Count -gt 0 -and (Test-Path -LiteralPath $archive -PathType Container)) 'Missing mod recovery data.'
    foreach ($slot in $slots) {
        Require ($slot.New -is [bool]) 'Invalid mod recovery slot.'
        $null = Get-ModSlot $slot.Kind $slot.Id
        $storage = Get-ModArchive $journal.Stamp $slot.Kind
        Assert-Physical $storage
        Require (Test-Path -LiteralPath $storage -PathType Container) 'Reconnect the original mod archive before retrying recovery.'
    }
    [array]::Reverse($slots)
    foreach ($slot in $slots) {
        $live = Get-ModSlot $slot.Kind $slot.Id
        $archive = Get-ModArchive $journal.Stamp $slot.Kind
        $rel = "$($slot.Kind)/$($slot.Id)"
        $old = Join-Path $archive $rel
        $next = Join-Path $archive ".next/$rel"
        # A missing prepared item means the rename completed. Never delete either copy.
        if ($slot.New -and -not (Test-Path -LiteralPath $next) -and (Test-Path -LiteralPath $live)) {
            Move-ModSlot $live $next
        }
        if (Test-Path -LiteralPath $old) { Move-ModSlot $old $live }
    }
    [IO.File]::Delete($file)
}
function New-ModChange([string]$kind, [string]$id, [string]$from = '', [string]$marker = '') {
    $live = Get-ModSlot $kind $id
    Assert-Physical $live
    if ($from -or $marker -or (Test-Path -LiteralPath $live)) {
        [pscustomobject]@{ Kind=$kind; Id=$id; From=$from; Marker=$marker; New=[bool]($from -or $marker) }
    }
}
function Test-UniqueModTokens([string[]]$values) {
    $comparer = if ([IO.Path]::DirectorySeparatorChar -eq '/') { [StringComparer]::Ordinal } else { [StringComparer]::OrdinalIgnoreCase }
    $seen = [Collections.Generic.HashSet[string]]::new($comparer)
    foreach ($value in $values) { if (-not $seen.Add($value)) { return $false } }
    return $true
}
function Commit-ModChanges($changes, $ids) {
    $destinations = @($changes | ForEach-Object { Get-ModSlot $_.Kind $_.Id })
    Require (Test-UniqueModTokens $destinations) 'Duplicate mod transaction destination.'
    $stamp = [guid]::NewGuid().ToString('N')
    $rootArchive = At "Mods/.replaced/$stamp"
    $file = At 'Mods/.waypoint-pending'
    Assert-Physical $rootArchive
    Assert-Physical $file
    [IO.Directory]::CreateDirectory($rootArchive) | Out-Null
    foreach ($change in $changes) {
        # Even a removal-only slot needs a reachable archive when recovery begins.
        $storage = Get-ModArchive $stamp $change.Kind
        Assert-Physical $storage
        [IO.Directory]::CreateDirectory($storage) | Out-Null
        if (-not $change.New) { continue }
        $next = Join-Path $storage ".next/$($change.Kind)/$($change.Id)"
        Assert-Physical $next
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($next)) | Out-Null
        if ($change.From) { Copy-Item -LiteralPath $change.From -Destination $next -Recurse -Force -ErrorAction Stop }
        if ($change.Marker) {
            $marker = if ($change.From) { Join-Path $next '.waypoint-origin' } else { $next }
            [IO.File]::WriteAllText($marker, $change.Marker, [Text.Encoding]::ASCII)
        }
    }
    $journal = @{ Stamp=$stamp; Folder=(Get-ModFolder); Slots=@($changes | Select-Object Kind,Id,New) }
    $temp = Join-Path $rootArchive 'pending.json'
    [IO.File]::WriteAllText($temp, ($journal | ConvertTo-Json -Depth 5))
    [IO.File]::Move($temp, $file)
    $archived = [Collections.Generic.List[string]]::new()
    try {
        foreach ($change in $changes) {
            $live = Get-ModSlot $change.Kind $change.Id
            $slotArchive = Get-ModArchive $stamp $change.Kind
            $rel = "$($change.Kind)/$($change.Id)"
            if (Test-Path -LiteralPath $live) {
                Move-ModSlot $live (Join-Path $slotArchive $rel)
                if ($slotArchive -cnotin $archived) { $archived.Add($slotArchive) }
            }
            if ($change.New) { Move-ModSlot (Join-Path $slotArchive ".next/$rel") $live }
        }
        if (-not $script:isRelease -and $ids.Count -and (Same-Path (Get-ModFolder) (At 'Mods/Binaries'))) {
            Write-ManagedMods @(Read-ManagedMods | Where-Object { $_.Id -cnotin $ids })
        }
        [IO.File]::Delete($file)
    } catch {
        $commitError = $_
        try { Restore-PendingMods }
        catch { throw "$($commitError.Exception.Message) Recovery also failed: $($_.Exception.Message)" }
        throw $commitError
    }
    if ($archived.Count) { Write-Host "Mod changes committed. Previous files are kept at $($archived -join ', ')." }
    else { Write-Host 'Mod changes committed.' }
}
function Get-ModServerKey {
    $path = [IO.Path]::GetFullPath($script:root).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ([IO.Path]::DirectorySeparatorChar -ne '/') { $path = $path.ToUpperInvariant() }
    return Get-ModTextHash $path
}
function Get-ModTextHash([string]$text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
# Match ModCatalog's runtime fingerprint. A legacy script can have neither a manifest nor a marker.
function Get-ModPayloadHash([string]$folder, [string]$assembly) {
    Require ($assembly -imatch '^[^/\\:]+[.]dll\z') 'Invalid mod assembly.'
    $dll = Join-Path $folder $assembly
    if ([IO.File]::Exists($dll)) { return Get-ModFileHash $dll }
    $files = [Collections.Generic.List[string]]::new()
    foreach ($dir in $folder,(Join-Path $folder 'Server')) {
        if (-not [IO.Directory]::Exists($dir)) { continue }
        Assert-Physical $dir
        foreach ($file in [IO.Directory]::EnumerateFiles($dir, '*.cs')) {
            Require ($files.Count -lt 256) 'Too many scripts to verify the installed mod.'
            $files.Add($file)
        }
    }
    if (-not $files.Count) { return '' }
    $files.Sort([StringComparer]::Ordinal)
    $lines = foreach ($file in $files) {
        $file.Substring($folder.Length + 1).Replace('\','/') + '|' + (Get-ModFileHash $file)
    }
    return Get-ModTextHash ($lines -join [char]10)
}
function Read-ModOrigin([string]$key, [string]$id, [string]$target) {
    Require ($key -cmatch '^[a-f0-9]{64}\z') 'Invalid origin marker.'
    $record = Join-Path (Get-WaypointData) "mod-origins/$key.json"
    Assert-Physical $record
    Require ((Get-Item -LiteralPath $record).Length -le 16384 -and (Get-ModFileHash $record) -ceq $key) 'The installation origin could not be verified.'
    $receipt = [IO.File]::ReadAllText($record) | ConvertFrom-Json
    Require ($receipt.Schema -eq 1 -and $receipt.Id -ceq $id -and $receipt.Target -ceq $target -and
        $receipt.Server -ceq (Get-ModServerKey) -and $receipt.Version) 'Invalid installation origin.'
    if ($receipt.Kind -cne 'folder') {
        Require ($receipt.Publisher.RepositoryId -gt 0 -and $receipt.Publisher.OwnerId -gt 0 -and
            $receipt.Publisher.Source.Branch -and $receipt.Publisher.Source.SourceOnly -is [bool]) 'Missing mod publisher.'
    }
    return $receipt
}
function Assert-ModPublisher($receipt, [string]$target) {
    $marker = Get-ModSlot ("Origin" + $target) $receipt.Id
    Assert-Physical $marker
    Require ((Test-Path -LiteralPath $marker -PathType Leaf) -and (Get-Item -LiteralPath $marker -Force).Length -eq 64) 'Choose an update source in Browse first.'
    $old = (Read-ModOrigin ([IO.File]::ReadAllText($marker)) $receipt.Id $target).Publisher
    $new = $receipt.Publisher
    Require ($old -and $new -and $old.RepositoryId -eq $new.RepositoryId -and $old.OwnerId -eq $new.OwnerId -and
        $old.Source.Branch -ceq $new.Source.Branch -and $old.Source.SourceOnly -eq $new.Source.SourceOnly) 'The mod publisher or branch changed. Review the source in Browse.'
}
function Test-SourceSlotOccupied([string]$id) {
    $sourceRoot = At 'Mods/Source'
    if (-not (Test-Path -LiteralPath $sourceRoot -PathType Container)) { return $false }
    Assert-Physical $sourceRoot
    foreach ($dir in @(Get-ChildItem -LiteralPath $sourceRoot -Directory | Select-Object -First 512)) {
        Assert-Physical $dir.FullName
        if ($dir.Name -ieq $id) { return $true }
        $projects = @(Get-ChildItem -LiteralPath $dir.FullName -Filter *.csproj -File)
        $serverDir = Join-Path $dir.FullName 'Server'
        if (Test-Path -LiteralPath $serverDir -PathType Container) {
            Assert-Physical $serverDir
            $projects += @(Get-ChildItem -LiteralPath $serverDir -Filter *.csproj -File)
        }
        foreach ($project in @($projects | Select-Object -First 8)) {
            $fallback = $project.BaseName.ToLowerInvariant()
            $found = $fallback
            $manifest = Join-Path $dir.FullName 'mod.json'
            if (Test-Path -LiteralPath $manifest -PathType Leaf) {
                Assert-Physical $manifest
                if ((Get-Item -LiteralPath $manifest -Force).Length -le 131072) {
                    $raw = [IO.File]::ReadAllText($manifest)
                    try {
                        $parsed = $raw | ConvertFrom-Json
                        if ($parsed -and $parsed.id) { $found = [string]$parsed.id }
                    } catch {
                        if ($raw -match '(?i)"id"\s*:\s*"([^"]+)"') { $found = $Matches[1] }
                    }
                }
            }
            if ($found -ieq $id -or $fallback -ieq $id) { return $true }
        }
    }
    return $false
}
function Get-InstallChanges($mod) {
    $id = $mod.Id
    $work = Split-Path $mod.Staged
    $plan = Join-Path $work '.waypoint-install.json'
    $defaultBinaries = Same-Path (Get-ModFolder) (At 'Mods/Binaries')
    $checkSource = $defaultBinaries -or $mod.Target -eq 'Source'
    $binary = Get-ModStamp (Get-ModSlot 'Binaries' $id)
    $source = if ($checkSource) { Get-ModStamp (Get-ModSlot 'Source' $id) } else { 'absent' }
    $key = ''
    $client = $null
    if (Test-Path -LiteralPath $plan) {
        Assert-Physical $plan
        Require ((Get-Item -LiteralPath $plan -Force).Length -lt 16384) 'Invalid installation plan.'
        $request = [IO.File]::ReadAllText($plan) | ConvertFrom-Json
        Require ($request.Id -ceq $id -and $request.Binary -ceq $binary -and $request.Source -ceq $source) 'The installed mod changed. Refresh and try again.'
        if ($request.Assembly) {
            $actual = Get-ModPayloadHash (Get-ModSlot 'Binaries' $id) $request.Assembly
            Require ($actual -ceq $request.Fingerprint) 'The installed mod changed. Refresh and try again.'
        }
        $key = $request.Key
        $receipt = Read-ModOrigin $key $id $request.Target
        if ($mod.Target -eq 'Origin') {
            Require ($receipt.Selected -and $receipt.Publisher -and $request.Target -cin @('Source','Binaries') -and (Test-Path -LiteralPath (Get-ModSlot $request.Target $id))) 'Missing installed mod.'
            if ($request.Target -ceq 'Source' -and $defaultBinaries -and $binary -ne 'absent') {
                $bp = $binary -split ':'; $sp = $source -split ':'
                Require ($bp[1] -ceq '-' -and $sp[0] -cne '-' -and $bp[0] -ceq $sp[0]) 'Another publisher or branch already uses this mod ID.'
            }
            New-ModChange ("Origin" + $request.Target) $id '' $key
            return
        }
        Require (-not $receipt.Selected -and $mod.Target -ceq $request.Target) 'Wrong package destination.'
        Require ($request.Package -ceq (Get-ModStamp $mod.Staged)) 'The staged package changed.'
        if ($checkSource -and $source -ne 'absent') {
            Assert-ModPublisher $receipt 'Source'
            if ($defaultBinaries -and $binary -ne 'absent') {
                $bp = $binary -split ':'; $sp = $source -split ':'
                if ($bp[1] -cne '-') { Assert-ModPublisher $receipt 'Binaries' }
                else { Require ($sp[0] -cne '-' -and $sp[0] -ceq $bp[0]) 'The installed binary does not match its source project. Review the source in Browse.' }
            }
        }
        elseif ($binary -ne 'absent') { Assert-ModPublisher $receipt 'Binaries' }
        elseif ($checkSource) { Require (-not (Test-SourceSlotOccupied $id)) 'Another source project already uses this mod ID.' }
        $client = $request.Client
    } else {
        Require ($binary -eq 'absent' -and $source -eq 'absent' -and $mod.Target -ne 'Origin' -and (-not $checkSource -or -not (Test-SourceSlotOccupied $id))) 'Choose an update source in Browse first.'
    }
    Require (-not (Test-Path -LiteralPath (Join-Path $mod.Staged '.waypoint-origin'))) 'A package cannot supply its own origin.'
    if ($client) {
        Require ((Test-Path -LiteralPath (Get-ModSlot 'Client' $id)) -eq $client.Present) 'The installed client mod changed. Refresh and try again.'
        $clientWork = Join-Path $work '.waypoint-native/Client/Mods'
        foreach ($kind in 'Ledger','Enabled') {
            $path = Get-ModSlot $kind $id
            $hash = if (Test-Path -LiteralPath $path) { Get-ModFileHash $path } else { '-' }
            Require ($hash -ceq $client.$kind) 'Client mods changed. Refresh and try again.'
            $prepared = Join-Path $clientWork (Split-Path -Leaf $path)
            if (Test-Path -LiteralPath $prepared) { New-ModChange $kind $id $prepared }
        }
        $payload = Join-Path $clientWork $id
        if (Test-Path -LiteralPath $payload) { New-ModChange 'Client' $id $payload }
        else { New-ModChange 'Client' $id }
    }
    if ($mod.Target -eq 'Binaries' -and $defaultBinaries) { New-ModChange 'Source' $id }
    elseif ($mod.Target -eq 'Source' -and $defaultBinaries) { New-ModChange 'Binaries' $id }
    New-ModChange $mod.Target $id $mod.Staged $key
}

function Install-StagedMod($snapshot) {
    # -ModIds, -ModStageds and -ModTargets (';'-separated, in the same order) install several with one backup; every one is
    # checked before any is copied.
    $ids = @(if ($ModIds) { $ModIds -split ';' } else { $ModId })
    $stageds = @(if ($ModIds) { $ModStageds -split ';' } else { $ModStaged })
    $targets = @(if ($ModIds) { $ModTargets -split ';' } else { $ModTarget })
    Require ($ids.Count -eq $stageds.Count -and $ids.Count -eq $targets.Count) 'Each mod to install needs its prepared folder and target.'
    Assert-ModFolderSafe
    $mods = @(for ($i = 0; $i -lt $ids.Count; $i++) {
        $id = $ids[$i]; $target = $targets[$i]
        Assert-ModId $id
        Require ($target -cin @('Binaries','Source','Origin')) 'Choose where the mod goes.'
        Require (-not $script:isRelease -or $target -ne 'Source') 'A release install cannot build a mod from source. Install a release of this mod instead.'
        Require ($target -ne 'Source' -or (Same-Path (Get-ModFolder) (At 'Mods/Binaries'))) 'Source mods build into Mods/Binaries. Select the normal mod folder before installing source mods.'
        $staged = Get-StagedModPath $stageds[$i]
        Require ((Split-Path $staged -Leaf) -ceq $id) 'The prepared mod folder does not match its id.'
        if ($target -eq 'Origin') { Require (-not $ModIds) 'Select one mod at a time.' }
        elseif ($target -eq 'Source') {
            # Installed only: the player builds it (BuildMod), or live.ps1 does before it starts a Gateway.
            $serverDir = Join-Path $staged 'Server'
            $hasProject = [bool]@(Get-ChildItem -LiteralPath $staged -Filter *.csproj -File).Count -or ((Test-Path -LiteralPath $serverDir -PathType Container) -and [bool]@(Get-ChildItem -LiteralPath $serverDir -Filter *.csproj -File).Count)
            Require $hasProject 'Only a project mod is installed as source.'
        } else {
            $serverDir = Join-Path $staged 'Server'
            $hasScripts = [bool]@(Get-ChildItem -LiteralPath $staged -Filter *.cs -File).Count -or ((Test-Path -LiteralPath $serverDir -PathType Container) -and [bool]@(Get-ChildItem -LiteralPath $serverDir -Filter *.cs -File).Count)
            Require ((Test-Path -LiteralPath (Join-Path $staged 'mod.json') -PathType Leaf) -or $hasScripts) "The prepared mod $id has no mod.json and no scripts."
        }
        [pscustomobject]@{ Id = $id; Target = $target; Staged = $staged }
    })
    Backup-Saves $snapshot
    Set-Stage $(if ($mods.Count -eq 1) { 'Installing mod' } else { 'Installing mods' }) (($mods | ForEach-Object { "$($_.Id) into Mods/$($_.Target)" }) -join ', ')
    Require (Test-UniqueModTokens $ids) 'Duplicate mod destination.'
    $changes = @(foreach ($mod in $mods) { Get-InstallChanges $mod })
    $changed = @($mods | Where-Object Target -ne 'Origin' | ForEach-Object Id)
    Commit-ModChanges $changes $changed
    foreach ($mod in $mods) {
        Remove-Item -LiteralPath $mod.Staged -Recurse -Force -ErrorAction SilentlyContinue
    }
}
function Save-ModSettings($snapshot) {
    Assert-ModId $ModId
    $staged = Get-StagedModPath $ModStaged -File
    Require ((Get-Item -LiteralPath $staged).Length -lt 262144) 'Mod settings exceed their size limit.'
    $json = [IO.File]::ReadAllText($staged)
    $parsed = $json | ConvertFrom-Json
    Require ($parsed -is [Management.Automation.PSCustomObject]) 'Mod settings must be a JSON object.'
    Backup-Saves $snapshot
    Set-Stage 'Saving mod settings' $ModId
    $folder = At 'data/mods'
    Assert-Physical $folder
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    $path = Join-Path $folder "$ModId.json"
    Assert-Physical $path
    if ($ModExpectedHash) {
        $hash = if (Test-Path -LiteralPath $path -PathType Leaf) { Get-ModFileHash $path } else { 'missing' }
        Require ($hash -ceq $ModExpectedHash) 'Settings changed since they were opened. Refresh before saving.'
    }
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $history = Join-Path (Get-WaypointData) ('config-history/' + [guid]::NewGuid().ToString('N'))
        Assert-Physical $history
        New-Item -ItemType Directory -Path $history -Force | Out-Null
        Copy-Item -LiteralPath $path -Destination (Join-Path $history ($ModId + '.json'))
    }
    $temporary = Join-Path $folder ('waypoint-' + [guid]::NewGuid().ToString('N') + '.tmp')
    [IO.File]::WriteAllText($temporary, $json, [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $temporary -Destination $path -Force
    Remove-Item -LiteralPath $staged -Force
    Write-Host "Saved the settings of $ModId; a running Gateway reloads the mod."
}
function Uninstall-Mod($snapshot) {
    # A running Gateway unloads a folder that disappears.
    # -ModIds (';'-separated) uninstalls several with one backup; every one is checked before any moves.
    $ids = @(if ($ModIds) { $ModIds -split ';' | Where-Object { $_ } } else { $ModId })
    Require ($ids.Count -gt 0) 'Select a mod with a supported ID.'
    Assert-ModFolderSafe
    $mods = @(foreach ($id in $ids) {
        Assert-ModId $id
        $binary = Join-Path (Get-ModFolder) $id
        $source = At "Mods/Source/$id"
        $client = At "Client/Mods/$id"
        $clientRoot = At 'Client'
        $clientIsLink = (Test-Path -LiteralPath $clientRoot) -and (((Get-Item -LiteralPath $clientRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)
        $hasSource = (-not $script:isRelease) -and (Same-Path (Get-ModFolder) (At 'Mods/Binaries')) -and (Test-Path -LiteralPath $source)
        $hasClient = (-not $clientIsLink) -and (Test-Path -LiteralPath $client -PathType Container)
        Require ((Test-Path -LiteralPath $binary) -or $hasSource -or $hasClient) "No mod $id is installed."
        [pscustomobject]@{ Id = $id; Binary = $binary; Source = $source; Client = $client; HasSource = $hasSource; HasClient = $hasClient }
    })
    Backup-Saves $snapshot
    Set-Stage $(if ($mods.Count -eq 1) { 'Uninstalling mod' } else { 'Uninstalling mods' }) ($ids -join ', ')
    $changes = @(foreach ($mod in $mods) {
        if ($mod.HasSource) { New-ModChange 'Source' $mod.Id }
        if ($mod.HasClient) { New-ModChange 'Client' $mod.Id }
        New-ModChange 'Binaries' $mod.Id
    })
    $state = Join-Path (Get-ModFolder) 'mod-state.txt'
    $temp = $null
    try {
        if (Test-Path -LiteralPath $state) {
            Assert-Physical $state
            Require ((Get-Item -LiteralPath $state).Length -lt 131072) 'Mod choices exceed their size limit.'
            $lines = @([IO.File]::ReadAllLines($state) | Where-Object { $line = $_; -not ($ids | Where-Object { $line -cmatch ('^' + [regex]::Escape($_) + ' +(on|off) *$') }) })
            $temp = $state + '.' + [guid]::NewGuid().ToString('N')
            [IO.File]::WriteAllLines($temp, [string[]]$lines, [Text.UTF8Encoding]::new($false))
            $changes += New-ModChange 'Choices' $ids[0] $temp
        }
        Commit-ModChanges $changes $ids
    } finally { if ($temp) { [IO.File]::Delete($temp) } }
    Write-Host ("Uninstalled " + ($ids -join ', ') + '.')
}
# A release before 0.2.0-beta keeps the mods it shipped with, built for an older mod API; 0.2.0-beta was the first to ship
# an empty Mods\Binaries for downloaded mods. A release.json without a readable version counts as the older kind.
function Test-LegacyReleaseMods {
    if (-not $script:isRelease) { return $false }
    try { $version = [string](Get-Content -LiteralPath (At 'release.json') -Raw | ConvertFrom-Json).version } catch { return $true }
    if ($version -notmatch '^[vV]?(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+.*)?$') { return $true }
    $core = [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])"
    if ($core -ne [version]'0.2.0') { return $core -lt [version]'0.2.0' }
    # 0.2.0 itself: an alpha came before the beta.
    return $Matches[4] -and $Matches[4] -like 'alpha*'
}
# A release whose version is above this one (its prerelease part aside): what it ships came after that release.
function Test-ReleaseAfter([string]$version) {
    if (-not $script:isRelease) { return $false }
    try { $own = [string](Get-Content -LiteralPath (At 'release.json') -Raw | ConvertFrom-Json).version } catch { return $false }
    if ($own -notmatch '^[vV]?(\d+)\.(\d+)\.(\d+)') { return $false }
    return [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])" -gt [version]$version
}
function Invoke-ModOperation($snapshot) {
    if ($Action -in @('InstallMod','SaveModSettings','UninstallMod')) {
        Require (-not (Test-LegacyReleaseMods)) 'This release does not declare compatibility with downloadable mods. Use a current source checkout to install or update mods.'
    }
    # A port held by a program that is no LocalExile server (PortsInUse) blocks a start, not this change of files.
    $blocking = @($snapshot.Conflicts | Where-Object { $_ -notin @($snapshot.PortsInUse) })
    Require (-not $blocking.Count) ($blocking -join "`n")
    $environment = Get-ModEnvironment $snapshot.Services
    Require $environment.Supported 'This LocalExile revision has no supported mod host.'
    $gateway = $snapshot.Services | Where-Object Name -eq 'Gateway'
    $gatewayRunning = $gateway.ProcessId -or $gateway.WatchProcessId
    if ($Action -eq 'QueryMods') { $null = Invoke-ModClientCommands @('/mod') $snapshot; return }
    if ($Action -eq 'RestoreModChoices') {
        Require (-not $gatewayRunning) 'Stop Gateway before restoring saved mod choices. No mod DLLs or saves will be replaced.'
        $backup = Get-SelectedBackup
        $metadata = Get-Content -LiteralPath (Join-Path $backup 'backup.json') -Raw | ConvertFrom-Json
        Require ($null -ne $metadata.Mods) 'This backup has no recorded mod choices.'
        Require (Same-Path $metadata.Mods.Folder (Get-ModFolder)) 'This backup recorded a different mod folder. Review its choices manually; none were changed.'
        $lines = @(([string]$metadata.Mods.Choices) -split "`n" | Where-Object { $_.Trim() })
        foreach ($line in $lines) { Require ($line.TrimEnd("`r") -cmatch '^[A-Za-z0-9][A-Za-z0-9_.-]{0,127} (on|off)$') 'The saved mod choices have an unsupported format; no choices were changed.' }
        Backup-Saves $snapshot
        Set-Stage 'Restoring mod choices' 'Replacing saved enable/disable overrides only; no mod binaries or save restore.'
        Write-ModChoices $lines
        return
    }
    if ($Action -eq 'SaveModSettings') { Save-ModSettings $snapshot; return }
    if ($Action -eq 'UninstallMod') { Uninstall-Mod $snapshot; return }
    if ($Action -eq 'InstallMod') { Install-StagedMod $snapshot; return }
    if ($Action -in @('EnableMod','DisableMod','ReloadMod')) { $null = Get-ModBinaryFolder $ModId }
    # Loaded; or a mod of the leagues that list it, which is on and loads once a league lists it.
    $confirmed = '(?m)^' + [regex]::Escape($ModId) + '( .+ - (feature|league|script), [0-9]+ hook\(s\)$| - not loaded, no league lists it)'
    if ($Action -eq 'ReloadMod') {
        Backup-Saves $snapshot
        $report = Invoke-ModClientCommands @("/mod_reload $ModId", '/mod') $snapshot
        Require ($report -match $confirmed) 'Gateway did not confirm this mod loaded. Its error is visible on Mods; a reload can reset dependent mods too.'
        return
    }
    if ($Action -in @('EnableMod','DisableMod')) {
        if ($gatewayRunning) {
            Backup-Saves $snapshot
            $verb = if ($Action -eq 'EnableMod') { 'enable' } else { 'disable' }
            $report = Invoke-ModClientCommands @("/mod_$verb $ModId", '/mod') $snapshot
            if ($Action -eq 'EnableMod') { Require ($report -match $confirmed) 'The command was sent, but Gateway did not confirm this mod loaded. See Mods for the reason.' }
            else { Require ($report -match ('(?m)^' + [regex]::Escape($ModId) + ' - not loaded, disabled$')) 'Gateway did not confirm this mod disabled. Check /mod before retrying.' }
        } else {
            Backup-Saves $snapshot
            Set-Stage 'Saving mod choice' 'Gateway is stopped; the choice takes effect on its next start.'
            $path = Join-Path (Get-ModFolder) 'mod-state.txt'
            $lines = @()
            if (Test-Path -LiteralPath $path) {
                Assert-Physical $path
                Require ((Get-Item -LiteralPath $path).Length -lt 131072) 'Mod choices exceed their size limit.'
                $lines = @([IO.File]::ReadAllLines($path) | Where-Object { $_ -cnotmatch ('^' + [regex]::Escape($ModId) + ' +(on|off) *$') })
            }
            $lines += $ModId + $(if ($Action -eq 'EnableMod') { ' on' } else { ' off' })
            Write-ModChoices $lines
        }
        return
    }
    Require (Test-Sdk) 'Install the .NET 10 SDK to build mods.'
    Require (Same-Path (Get-ModFolder) (At 'Mods/Binaries')) 'Source mods build into Mods/Binaries, but this profile selects another mod folder. Select the normal mod folder before using launcher builds; no files were copied between folders.'
    $running = @($snapshot.Services | Where-Object { $_.Name -ne 'Game' -and ($_.ProcessId -or $_.WatchProcessId) })
    if ($gatewayRunning) { Require ($gateway.Status -eq 'Ready') 'Wait for Gateway to finish starting/restarting before building mods.' }
    if ($Action -eq 'BuildMod') {
        # -ModProjects (';'-separated) builds several at once: one backup, and one MSBuild run that builds them in parallel
        # and their shared references once (two dotnet builds side by side would race on those references).
        $names = @(if ($ModProjects) { $ModProjects -split ';' | Where-Object { $_ } } else { $ModProject })
        $projects = @(foreach ($name in $names) {
            Require ($name -and -not [IO.Path]::IsPathRooted($name)) 'Select a source mod project from this checkout.'
            $project = [IO.Path]::GetFullPath((At $name))
            Require ((Test-ModChildPath $project (At 'Mods/Source')) -and $project.EndsWith('.csproj', [StringComparison]::OrdinalIgnoreCase)) 'The mod project must be inside this checkout''s Mods/Source folder.'
            Assert-Physical $project
            Require (Test-Path -LiteralPath $project -PathType Leaf) "The mod project $name is missing."
            $project
        })
        Backup-Saves $snapshot
        Set-Stage $(if ($projects.Count -eq 1) { 'Building mod' } else { 'Building mods' }) ($names -join ', ')
        if ($projects.Count -eq 1) {
            $arguments = @('build', $projects[0], '--nologo', '-v', 'minimal')
            if ($running.Count) { $arguments += '--no-dependencies' }
            & dotnet @arguments
        } else {
            $list = [Security.SecurityElement]::Escape(($projects -join ';'))
            $references = if ($running.Count) { 'false' } else { 'true' }
            $traversal = Join-Path ([IO.Path]::GetTempPath()) ('waypoint-mods-' + [guid]::NewGuid().ToString('N') + '.proj')
            [IO.File]::WriteAllText($traversal, @"
<Project>
  <Target Name="Build">
    <MSBuild Projects="$list" Targets="Restore" Properties="MSBuildRestoreSessionId=`$([System.Guid]::NewGuid())" BuildInParallel="true" />
    <MSBuild Projects="$list" Targets="Build" Properties="BuildProjectReferences=$references" BuildInParallel="true" />
  </Target>
</Project>
"@)
            try { & dotnet msbuild $traversal -m -nologo -v:minimal }
            finally { Remove-Item -LiteralPath $traversal -Force -ErrorAction SilentlyContinue }
        }
        Require ($LASTEXITCODE -eq 0) 'Mod build failed. A successful previous build does not prove the new mod applied. See compiler output; stop servers and Build checkout if dependencies need rebuilding.'
        foreach ($project in $projects) { Record-ModBuild $project $snapshot.SourceCommit }
    } else {
        Backup-Saves $snapshot
        Build-GatewayMods -NoDependencies:([bool]$running.Count) -AllowRetire:(-not $gatewayRunning) -SourceCommit $snapshot.SourceCommit
    }
    if ($gateway.Status -eq 'Ready' -and @($snapshot.Services | Where-Object { $_.Name -eq 'Game' -and $_.ProcessId }).Count) {
        Start-Sleep -Milliseconds 600
        $null = Invoke-ModClientCommands @('/mod') (Get-Snapshot)
    } else { Write-Host 'Mod build completed. Live load status is unconfirmed; enter the game and use Check live status or /mod.' }
}
