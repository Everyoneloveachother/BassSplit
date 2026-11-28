# Logs BassSplit engine status and CPU every few seconds (CSV) while you exercise the app.
# Usage: powershell -File tools\monitor.ps1 -Seconds 600 -Out monitor.csv
param([int]$Seconds = 300, [int]$Every = 5, [string]$Out = "monitor.csv")
$lab = Join-Path $PSScriptRoot "BassSplit.Lab\bin\Release\net8.0-windows\win-x64\BassSplit.Lab.exe"
if (-not $env:DOTNET_ROOT) { $env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet" }
"time,state,mode,playing,levelMs,targetMs,marginMs,delayMs,driftPpm,corrPpm,underruns,outGlitches,idle,resyncs,disc,maxGapMs,cpuPct,output,message" | Set-Content $Out
$proc = Get-Process BassSplit -ErrorAction SilentlyContinue
$lastCpu = if ($proc) { $proc.TotalProcessorTime.TotalSeconds } else { 0 }
$lastT = Get-Date
$end = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $end) {
    Start-Sleep -Seconds $Every
    $now = Get-Date
    $proc = Get-Process BassSplit -ErrorAction SilentlyContinue
    $cpu = ""
    if ($proc) {
        $c = $proc.TotalProcessorTime.TotalSeconds
        $cpu = [math]::Round(100 * ($c - $lastCpu) / ($now - $lastT).TotalSeconds / [Environment]::ProcessorCount, 3)
        $lastCpu = $c
    }
    $lastT = $now
    $raw = & $lab app status
    if (-not $raw -or $raw -notlike "{*") { "$($now.ToString('HH:mm:ss')),not-running" | Add-Content $Out; continue }
    $s = $raw | ConvertFrom-Json
    $t = $s.stats
    $msg = ($s.message -replace ',', ';')
    if ($t) {
        "{0},{1},{2},{3},{4:F2},{5:F2},{6:F1},{7:F2},{8:F1},{9:F1},{10},{11},{12},{13},{14},{15:F1},{16},{17},{18}" -f $now.ToString("HH:mm:ss"), $s.state, $s.mode, $t.Playing, $t.LevelMs, $t.TargetLevelMs, $t.MarginMs, $t.DelayMs, $t.DriftPpm, $t.CorrectionPpm, $t.Underruns, $t.OutputGlitches, $t.IdleResumes, $t.Resyncs, $t.Discontinuities, $t.MaxPacketGapMs, $cpu, ($t.OutputFormat -replace ',', ';'), $msg | Add-Content $Out
    } else {
        "{0},{1},{2},,,,,,,,,,,,{3},,{4}" -f $now.ToString('HH:mm:ss'), $s.state, $s.mode, $cpu, $msg | Add-Content $Out
    }
}
