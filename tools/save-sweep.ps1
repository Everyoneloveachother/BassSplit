# Keeps the last room measurement: the app overwrites room-last.wav on every run.
# Copies it to data\measurements\room\<date>-<Name>\<time>.wav with its full curve (.csv), the Lab's analysis (.txt) and
# the app's settings at that moment, and adds a row to data\measurements\room\index.csv.
# Usage: powershell -File tools\save-sweep.ps1 -Name seat-new-foams -Note "mic at ear height, volume knob 11 o'clock"
param([Parameter(Mandatory)][string]$Name, [string]$Note = "")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$lab = Join-Path $PSScriptRoot "BassSplit.Lab\bin\Release\net8.0-windows\win-x64\BassSplit.Lab.exe"
if (-not $env:DOTNET_ROOT) { $env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet" }

# Inside a Claude session %APPDATA% can show a private copy instead of the file the app wrote (see CLAUDE.md,
# "AppData trap"). WMI sees the real one; take whichever is newer.
$mine = Join-Path $env:APPDATA "BassSplit\room-last.wav"
$real = Get-CimInstance CIM_DataFile -Filter ("Name='" + $mine.Replace('\', '\\') + "'") -ErrorAction SilentlyContinue
$mineTime = if (Test-Path -LiteralPath $mine) { (Get-Item -LiteralPath $mine).LastWriteTime } else { [datetime]::MinValue }
$realTime = if ($real) { $real.LastModified } else { [datetime]::MinValue }
$time = if ($realTime -gt $mineTime) { $realTime } else { $mineTime }
if ($time -eq [datetime]::MinValue) { throw "No room-last.wav: run a measurement first." }
$dir = Join-Path $root ("data\measurements\room\{0:yyyy-MM-dd}-{1}" -f $time, $Name)
$base = Join-Path $dir ("{0:HHmmss}" -f $time)
if (Test-Path -LiteralPath "$base.wav") { throw "$base.wav exists already: this run was saved before." }
New-Item -ItemType Directory -Force $dir | Out-Null
if ($realTime -gt $mineTime) {
    $r = Invoke-CimMethod -InputObject $real -MethodName Copy -Arguments @{ FileName = "$base.wav" }
    if ($r.ReturnValue -ne 0) { throw "Copy failed (WMI code $($r.ReturnValue))." }
} else { Copy-Item -LiteralPath $mine -Destination "$base.wav" }

# Settings come from the running app, not from settings.json.
$raw = & $lab app status
if (-not $raw -or "$raw" -notlike '{*') { throw "BassSplit is not running: the recording is saved, but its settings are not known ($base.wav)." }
$s = "$raw" | ConvertFrom-Json
$inv = [Globalization.CultureInfo]::InvariantCulture
$fc = ([double]$s.CrossoverHz).ToString($inv)
$out = & $lab roomfile "$base.wav" --mode $s.mode --fc $fc --csv "$base.csv"
[IO.File]::WriteAllLines("$base.txt", [string[]]$out)
$eq = if (-not $s.roomEq.enabled) { 'off' } elseif (@($s.roomEq.bands).Count -eq 0) { 'on, no cuts' } else { (@($s.roomEq.bands) | ForEach-Object { "$_" }) -join ' + ' }
$index = Join-Path $root "data\measurements\room\index.csv"
[pscustomobject]@{
    when = $time.ToString('yyyy-MM-dd HH:mm:ss'); file = "$(Split-Path $dir -Leaf)\$(Split-Path $base -Leaf).wav"; mode = $s.mode; crossoverHz = $fc
    gainDb = $s.GainDb; roomEq = $eq; result = (($out | Select-String '^delay|^fit') -join ' | '); note = $Note
} | Export-Csv -LiteralPath $index -Append -NoTypeInformation -Encoding UTF8
"saved $base.wav"; $out | Select-String '^delay|^fit'
