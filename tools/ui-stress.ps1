# UI stress test: exercises the window, pages, mode changes, theme, tray menu and forces UI garbage collections while
# music plays, then prints dropout counters. Expect glitches=0 underruns=0 and engineGC unchanged.
# Usage: powershell -File tools\ui-stress.ps1 [-Exe <path to BassSplit.exe, default app\BassSplit.exe>]
param([string]$Exe = "C:\Program Files\BassSplit\app\BassSplit.exe")
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
$lab = "C:\Program Files\BassSplit\tools\BassSplit.Lab\bin\Release\net8.0-windows\win-x64\BassSplit.Lab.exe"
function St { (& $lab app status | Out-String | ConvertFrom-Json) }
function Rep($name) { $s = St; "{0,-16} glitches={1} underruns={2} uiGC={3}/{4}/{5} uiPause={6:N1}ms engineGC={7}/{8}/{9}" -f $name, $s.stats.OutputGlitches, $s.stats.Underruns, $s.gc.gen0, $s.gc.gen1, $s.gc.gen2, $s.gc.pauseMs, $s.engineGc.gen0, $s.engineGc.gen1, $s.engineGc.gen2 }
Rep "baseline"
Start-Sleep 10; Rep "idle 10s"
& $Exe --cmd show | Out-Null; Start-Sleep 3; Rep "first show"
Start-Sleep 15; Rep "open 15s"
for ($i = 0; $i -lt 16; $i++) { & $Exe --cmd "page $($i % 4)" | Out-Null; Start-Sleep -Milliseconds 600 }
Rep "page switches"
for ($i = 0; $i -lt 6; $i++) { & $Exe --cmd "mode $(@('full','bass')[$i % 2])" | Out-Null; Start-Sleep -Milliseconds 600 }
Rep "mode switches"
& $Exe --cmd hide | Out-Null; Start-Sleep 1; & $Exe --cmd show | Out-Null; Start-Sleep 2; Rep "hide/show"
& $Exe --cmd "theme light" | Out-Null; Start-Sleep 2; & $Exe --cmd "theme dark" | Out-Null; Start-Sleep 2; Rep "theme x2"
& $Exe --cmd "menu" | Out-Null; Start-Sleep 1; & $Exe --cmd "closemenu" | Out-Null; Start-Sleep 1; Rep "menu"
for ($i = 0; $i -lt 10; $i++) { & $Exe --cmd gc; Start-Sleep -Milliseconds 700 }
Rep "10 induced gen0"
& $Exe --cmd hide | Out-Null
((& $lab app events) -split ' \| ') | Where-Object { $_ -match "glitch|host" }
