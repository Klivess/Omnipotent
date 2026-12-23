<#
Prepares Demiurge's data for a server build from before December 2026 (61031d9 or older).
Run it with the server stopped, before starting the old build. Running it twice changes nothing more.

  powershell -NoProfile -ExecutionPolicy Bypass -File demiurge-rollback.ps1 -DataFolder <server folder>\SavedData\Demiurge

1. Desktops: empties the VNC password in every Steward desktop, running or stopped, and restarts the
   running ones. The old build connects without a password; an empty file means none is asked for.
2. Artifacts: writes <id>.index.json, the only index the old build reads, from the two .jsonl files.
3. Stimuli: removes delivered events from the queue journals; the old build would deliver them again.
#>
param(
    [Parameter(Mandatory = $true)][string]$DataFolder,
    [switch]$SkipDesktops
)
$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$failures = 0

$DataFolder = (Resolve-Path -LiteralPath $DataFolder).ProviderPath.TrimEnd('\', '/')
if (-not (Test-Path -LiteralPath (Join-Path $DataFolder 'stewards.json'))) {
    throw "$DataFolder has no stewards.json, so it is not Demiurge's data folder. Nothing was changed."
}
foreach ($process in @(Get-Process -Name Omnipotent -ErrorAction SilentlyContinue)) {
    $folder = if ($process.Path) { (Split-Path -Parent $process.Path).TrimEnd('\') } else { $null }
    if (-not $folder -or $DataFolder.StartsWith($folder + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Omnipotent is running (process $($process.Id)). Stop the server first. Nothing was changed."
    }
}

function Read-Record([string]$line) {
    try { $record = ConvertFrom-Json -InputObject $line } catch { return $null }
    if ($record -is [System.Management.Automation.PSCustomObject]) { $record } else { $null }
}

function Save-Text([string]$path, [string]$text) {
    $tmp = "$path.$([Guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($tmp, $text, $utf8)
    if (Test-Path -LiteralPath $path) { [IO.File]::Replace($tmp, $path, [NullString]::Value) } else { [IO.File]::Move($tmp, $path) }
}

# -- 2. Artifacts --
$artifacts = Join-Path $DataFolder 'Artifacts'
if (Test-Path -LiteralPath $artifacts) {
    $owners = @(Get-ChildItem -LiteralPath $artifacts -File |
        Where-Object { $_.Name -match '^(.+)\.(?:index|degraded)\.jsonl$' } |
        ForEach-Object { $_.Name -replace '\.(?:index|degraded)\.jsonl$', '' } | Sort-Object -Unique)
    foreach ($owner in $owners) {
        try {
            $records = New-Object System.Collections.Specialized.OrderedDictionary
            $used = @()
            # Live records last, so they win; within a file the last line of an artifact wins.
            foreach ($kind in 'degraded', 'index') {
                $path = Join-Path $artifacts "$owner.$kind.jsonl"
                if (-not (Test-Path -LiteralPath $path)) { continue }
                $used += $path
                foreach ($line in [IO.File]::ReadAllLines($path)) {
                    if (-not $line.Trim()) { continue }
                    $record = Read-Record $line
                    if ($record -and $record.ArtifactID) { $records[[string]$record.ArtifactID] = $line.Trim() }
                }
            }
            Save-Text (Join-Path $artifacts "$owner.index.json") ("[`r`n" + (@($records.Values) -join ",`r`n") + "`r`n]")
            $stamp = [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff')
            $moved = @()
            try { foreach ($path in $used) { [IO.File]::Move($path, "$path.before-rollback-$stamp"); $moved += $path } }
            catch {
                # Both files or neither: a second run that found only one would write an index without the other's records.
                foreach ($path in $moved) { [IO.File]::Move("$path.before-rollback-$stamp", $path) }
                throw
            }
            Write-Output "Artifacts of ${owner}: $($records.Count) records written to the old index."
        }
        catch { $failures++; Write-Warning "Artifacts of ${owner}: $($_.Exception.Message)" }
    }
}

# -- 3. Stimulus journals --
$stimulus = Join-Path $DataFolder 'Stimulus'
if (Test-Path -LiteralPath $stimulus) {
    foreach ($file in @(Get-ChildItem -LiteralPath $stimulus -File | Where-Object { $_.Name.EndsWith('.queue.jsonl') })) {
        try {
            $lines = @([IO.File]::ReadAllLines($file.FullName) | Where-Object { $_.Trim() })
            $ids = New-Object 'string[]' $lines.Count
            $delivered = New-Object 'System.Collections.Generic.HashSet[string]'
            for ($i = 0; $i -lt $lines.Count; $i++) {
                $record = Read-Record $lines[$i]
                if (-not $record -or -not $record.Envelope) { continue }
                $ids[$i] = [string]$record.Envelope.EnvelopeID
                if ($record.Delivered -eq $true) { [void]$delivered.Add($ids[$i]) }
            }
            if ($delivered.Count -eq 0) { continue }
            # A line that cannot be read has no ID and stays.
            $kept = @(for ($i = 0; $i -lt $lines.Count; $i++) { if (-not $ids[$i] -or -not $delivered.Contains($ids[$i])) { $lines[$i] } })
            if ($kept.Count -eq 0) { [IO.File]::Delete($file.FullName) }
            else { Save-Text $file.FullName (($kept -join "`r`n") + "`r`n") }
            Write-Output "Stimuli in $($file.Name): $($delivered.Count) delivered removed, $($kept.Count) lines left."
        }
        catch { $failures++; Write-Warning "Stimuli in $($file.Name): $($_.Exception.Message)" }
    }
}

# -- 1. Desktops, last: they need Docker, and the steps above must not wait for it --
if (-not $SkipDesktops) {
    $empty = [IO.Path]::GetTempFileName()
    try {
        $containers = @{}
        foreach ($label in 'demiurge', 'projects') {
            $listed = @(docker ps -a --no-trunc --filter "label=omnipotent.owner=$label" --format '{{.ID}} {{.State}}')
            if ($LASTEXITCODE -ne 0) { throw 'Docker did not answer. Start Docker Desktop and run this script again.' }
            foreach ($entry in $listed) { if ($entry) { $id, $state = $entry -split ' ', 2; $containers[$id] = $state } }
        }
        foreach ($id in $containers.Keys) {
            docker cp $empty "${id}:/etc/klive-vnc.passwd" | Out-Null
            $ok = $LASTEXITCODE -eq 0
            if ($ok -and $containers[$id] -ne 'exited' -and $containers[$id] -ne 'created') {
                docker restart $id | Out-Null
                $ok = $LASTEXITCODE -eq 0
            }
            if ($ok) { Write-Output "Desktop $($id.Substring(0, 12)): VNC password cleared." }
            else { $failures++; Write-Warning "Desktop $($id.Substring(0, 12)): could not be changed; the old build cannot show its screen." }
        }
    }
    catch { $failures++; Write-Warning "Desktops: $($_.Exception.Message)" }
    finally { Remove-Item -LiteralPath $empty -Force }
}

if ($failures) { Write-Output "$failures step(s) failed; see the warnings, then run this script again."; exit 1 }
Write-Output 'Done. The old build can be started now.'
