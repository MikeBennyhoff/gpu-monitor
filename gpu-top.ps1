<#
  gpu-top.ps1 - live view of NVIDIA GPU use in a terminal.

  Per GPU: busy %, memory, temperature, power (from nvidia-smi).
  Per app: GPU memory and busy % (from Windows GPU performance counters via
  WMI raw classes, because nvidia-smi shows N/A per process under Windows WDDM).
  No admin needed.

  WHY raw WMI classes: Get-Counter on '\GPU Engine(*)' takes ~20 s (1000+
  instances) and the formatted WMI class ~100 s; the raw class reads in ~0.3 s
  and we compute busy % ourselves from two samples.

  Usage:
    .\gpu-top.ps1                 # refresh every 2 s, Ctrl+C to stop
    .\gpu-top.ps1 -Interval 5 -Top 15
    .\gpu-top.ps1 -Once           # print one snapshot and exit
    .\gpu-top.ps1 -GpuName 3090   # only cards whose name contains this (default: every card)
#>
param(
    [int]$Interval = 2,
    [int]$Top = 10,
    [string]$GpuName = '',       # only show GPUs whose name contains this; '' = all
    [switch]$Once
)

$ErrorActionPreference = 'Stop'
$NvidiaSmi = 'C:\Windows\System32\nvidia-smi.exe'
if (-not (Test-Path 'C:\Windows\System32\nvidia-smi.exe')) { throw "nvidia-smi not found at $NvidiaSmi" }

$LabelCache = @{}          # pid -> app label
$PrevEngine = @{}          # engine instance name -> previous raw sample

function Get-Label($p) {
    $name = [IO.Path]::GetFileNameWithoutExtension($p.Name)
    $cmd  = "$($p.Name) $($p.ExecutablePath) $($p.CommandLine)"
    switch -Regex ($cmd) {
        'ollama|llama-server'          { return 'Ollama' }
        'ComfyUI'                      { return 'ComfyUI' }
        '^msedge(webview2)?\.exe'      { return 'Edge / WebView' }
        '^claude\.exe'                 { return 'Claude app' }
        '^ms-teams\.exe'               { return 'Teams' }
        '^Slack\.exe'                  { return 'Slack' }
        '^dwm\.exe'                    { return 'Windows desktop (dwm)' }
    }
    return $name
}

# One bulk WMI call, only when a pid we have not seen shows up.
function Update-Labels([int[]]$ProcessIds) {
    $missing = $ProcessIds | Where-Object { -not $LabelCache.ContainsKey($_) }
    if (-not $missing) { return }
    $all = @{}
    Get-CimInstance Win32_Process -Property ProcessId, Name, ExecutablePath, CommandLine |
        ForEach-Object { $all[[int]$_.ProcessId] = $_ }
    foreach ($id in $missing) {
        $LabelCache[$id] = if ($all.ContainsKey($id)) { Get-Label $all[$id] } else { "pid $id (ended)" }
    }
}

function Get-GpuCards {
    $rows = & $NvidiaSmi --query-gpu=index,name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw,power.limit --format=csv,noheader,nounits
    foreach ($r in $rows) {
        $f = $r -split ',\s*'
        [pscustomobject]@{
            # a value a card does not report arrives as [N/A]: -as gives $null (shown as 0) instead of stopping
            Index = [int]$f[0]; Name = $f[1]; Util = [int]($f[2] -as [int])
            MemUsed = [int]($f[3] -as [int]); MemTotal = [int]($f[4] -as [int]); Temp = [int]($f[5] -as [int])
            Power = $f[6]; PowerLimit = $f[7]
        }
    }
}

# Windows counters name GPUs by LUID, nvidia-smi by index. Pair them by
# closest memory-in-use (reliable with two very different cards; adapters
# with 0 bytes in use are the Microsoft basic/software adapter).
function Get-LuidMap($cards, $adapters) {
    $map = @{}
    $free = [System.Collections.ArrayList]@($cards)
    foreach ($a in ($adapters | Where-Object DedicatedUsage -gt 0 | Sort-Object DedicatedUsage -Descending)) {
        if ($free.Count -eq 0) { break }
        if ($a.Name -notmatch '(luid_0x[0-9a-f]+_0x[0-9a-f]+)') { continue }
        $mb = $a.DedicatedUsage / 1MB
        $best = $free | Sort-Object { [math]::Abs($_.MemUsed - $mb) } | Select-Object -First 1
        $map[$Matches[1].ToLower()] = $best
        [void]$free.Remove($best)
    }
    return $map
}

function Show-Bar([double]$pct, [int]$width = 20) {
    $pct = [math]::Max(0, [math]::Min(100, $pct))
    $n = [int][math]::Round($pct / 100 * $width)
    return '[' + ('#' * $n) + ('.' * ($width - $n)) + ']'
}

function Read-Engines {
    Get-CimInstance Win32_PerfRawData_GPUPerformanceCounters_GPUEngine -Property Name, UtilizationPercentage, Timestamp_Sys100NS
}

function Get-Snapshot {
    $cards    = @(Get-GpuCards)
    $adapters = Get-CimInstance Win32_PerfRawData_GPUPerformanceCounters_GPUAdapterMemory -Property Name, DedicatedUsage
    $procMem  = Get-CimInstance Win32_PerfRawData_GPUPerformanceCounters_GPUProcessMemory -Property Name, DedicatedUsage
    $engines  = Read-Engines
    $luidMap  = Get-LuidMap $cards $adapters

    $apps = @{}   # "pid|luid" -> @{ MemMB; Eng = @{ engtype = busy% } }
    foreach ($s in $procMem) {
        if ($s.Name -notmatch '^pid_(\d+)_(luid_0x[0-9a-f]+_0x[0-9a-f]+)') { continue }
        $k = "$($Matches[1])|$($Matches[2].ToLower())"
        if (-not $apps[$k]) { $apps[$k] = @{ MemMB = 0.0; Eng = @{} } }
        $apps[$k].MemMB += $s.DedicatedUsage / 1MB
    }
    foreach ($s in $engines) {
        $prev = $PrevEngine[$s.Name]
        $PrevEngine[$s.Name] = $s
        if (-not $prev) { continue }
        $dt = [double]$s.Timestamp_Sys100NS - $prev.Timestamp_Sys100NS
        if ($dt -le 0) { continue }
        $busy = 100.0 * ([double]$s.UtilizationPercentage - $prev.UtilizationPercentage) / $dt
        if ($busy -le 0) { continue }
        if ($s.Name -notmatch '^pid_(\d+)_(luid_0x[0-9a-f]+_0x[0-9a-f]+)_phys_\d+_eng_\d+_engtype_(.+)$') { continue }
        $k = "$($Matches[1])|$($Matches[2].ToLower())"
        if (-not $apps[$k]) { $apps[$k] = @{ MemMB = 0.0; Eng = @{} } }
        $t = $Matches[3]
        $apps[$k].Eng[$t] = [double]$apps[$k].Eng[$t] + $busy
    }

    Update-Labels @($apps.Keys | ForEach-Object { [int]($_ -split '\|')[0] } | Select-Object -Unique)

    # Group pids into app labels per GPU. Busy % = busiest engine type, as Task Manager shows it.
    $grouped = @{}
    foreach ($k in $apps.Keys) {
        $procId, $luid = $k -split '\|'
        $card = $luidMap[$luid]
        if (-not $card) { continue }
        $busy = 0.0
        if ($apps[$k].Eng.Count) { $busy = ($apps[$k].Eng.Values | Measure-Object -Maximum).Maximum }
        $label = $LabelCache[[int]$procId]
        $gk = "$($card.Index)|$label"
        if (-not $grouped[$gk]) { $grouped[$gk] = [pscustomobject]@{ Gpu = $card.Index; App = $label; MemMB = 0.0; Busy = 0.0; Procs = 0 } }
        $grouped[$gk].MemMB += $apps[$k].MemMB
        $grouped[$gk].Busy  += $busy
        $grouped[$gk].Procs += 1
    }
    # All cards are needed above to pair LUIDs; filter only what is shown.
    $shown = @($cards | Where-Object { -not $GpuName -or $_.Name -like "*$GpuName*" })
    $ids = $shown.Index
    return [pscustomobject]@{ Cards = $shown; Apps = @($grouped.Values | Where-Object { $ids -contains $_.Gpu }) }
}

function Format-Snapshot($snap) {
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("GPU use  $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')   (every ${Interval}s, Ctrl+C to stop)")
    $lines.Add('')
    foreach ($c in $snap.Cards) {
        $memPct = if ($c.MemTotal) { 100.0 * $c.MemUsed / $c.MemTotal } else { 0 }
        $power = if ($c.Power -match '^[\d.]+$') { '{0:N0} / {1:N0} W' -f [double]$c.Power, [double]$c.PowerLimit } else { 'n/a' }
        $lines.Add(('GPU {0}  {1}' -f $c.Index, $c.Name))
        $lines.Add(('  Busy   {0} {1,3}%   Temp {2} C   Power {3}' -f (Show-Bar $c.Util), $c.Util, $c.Temp, $power))
        $lines.Add(('  Memory {0} {1,3:N0}%   {2:N1} / {3:N1} GB' -f (Show-Bar $memPct), $memPct, ($c.MemUsed / 1024), ($c.MemTotal / 1024)))
        $lines.Add('')
    }
    $lines.Add('Top apps by GPU memory')
    $lines.Add(('  {0,-3} {1,-26} {2,10} {3,7} {4,6}' -f 'GPU', 'App', 'Memory', 'Busy', 'Procs'))
    $useful = $snap.Apps | Where-Object { $_.MemMB -ge 1 -or $_.Busy -ge 1 }
    foreach ($a in ($useful | Sort-Object MemMB -Descending | Select-Object -First $Top)) {
        $mem = if ($a.MemMB -ge 1024) { '{0:N1} GB' -f ($a.MemMB / 1024) } else { '{0:N0} MB' -f $a.MemMB }
        $app = if ($a.App.Length -gt 26) { $a.App.Substring(0, 25) + '~' } else { $a.App }
        $lines.Add(('  {0,-3} {1,-26} {2,10} {3,6:N0}% {4,6}' -f $a.Gpu, $app, $mem, [math]::Min(100, $a.Busy), $a.Procs))
    }
    return $lines
}

# Prime the engine counters so the first frame already has busy %.
Read-Engines | ForEach-Object { $PrevEngine[$_.Name] = $_ }
[System.Threading.Thread]::Sleep(1000)

if ($Once) { Format-Snapshot (Get-Snapshot) | ForEach-Object { $_ }; return }

try {
    [Console]::CursorVisible = $false
    Clear-Host
    $lastCount = 0
    while ($true) {
        $t0 = Get-Date
        $out = Format-Snapshot (Get-Snapshot)
        $w = [math]::Max(40, [Console]::WindowWidth - 1)
        [Console]::SetCursorPosition(0, 0)
        foreach ($l in $out) { Write-Host $l.PadRight($w).Substring(0, $w) }
        for ($i = $out.Count; $i -lt $lastCount; $i++) { Write-Host (' ' * $w) }   # wipe leftover rows
        $lastCount = $out.Count
        $wait = $Interval * 1000 - ((Get-Date) - $t0).TotalMilliseconds
        if ($wait -gt 0) { [System.Threading.Thread]::Sleep([int]$wait) }
    }
}
finally { [Console]::CursorVisible = $true }
