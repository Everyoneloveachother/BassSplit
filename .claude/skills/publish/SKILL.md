---
name: publish
description: Build and publish BassSplit to app\BassSplit.exe and restart it (exit, publish, start outside the Claude package, check). Use when a code change should go live on the owner's machine.
---

# Publish BassSplit

The app must stay **self-contained**: autostart can't find the per-user SDK runtime (the system has only .NET 6). The
running app locks `app\BassSplit.exe`, so exit it first. Music on the speakers stops for a few seconds: say so first.

1. Offline checks: build, then `selftest` (the `lab` skill).

```powershell
$dn = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
& $dn build "C:\Program Files\BassSplit\src\BassSplit\BassSplit.csproj" -c Release
```

2. Exit, publish:

```powershell
& "C:\Program Files\BassSplit\app\BassSplit.exe" --cmd exit
& $dn publish "C:\Program Files\BassSplit\src\BassSplit" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o "C:\Program Files\BassSplit\app"
```

3. Start it **outside** the Claude package. Never with `Start-Process`: the app would then read and write a private copy
   of its settings that vanishes from the owner's view at the next Windows start (CLAUDE.md, "AppData trap").

```powershell
Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = '"C:\Program Files\BassSplit\app\BassSplit.exe" --tray' }
```

   Done once (2026-11-28 19:45): right session and user, tray start, real settings file, engine running, 14.3 ms. Check after it that
   `app status` shows the owner's settings (compare with `HANDOFF.md`). Fallback: ask the owner to start it from Explorer.
   To change a setting no pipe command reaches: exit, back up, then copy the merged file over the real one with a WMI-started
   `cmd /c copy` (a write from this shell lands in the private folder), compare hashes, start.
   Music playing (K7 not silent) when the relay starts is the safe case for builds without the 2026-11-28 relay fix.

4. Check on the real devices what the change touches (the matrix in the `lab` skill), report the measured speaker-path
   latency, update `HANDOFF.md`. Commit or push only when the owner asks.

Notes: building the **solution** writes to `bin\x64\Release\...` (solution platform x64), building the projects to
`bin\Release\...`. Build the projects, so no stale second copy exists. `C:\Program Files\BassSplit` is writable by the
owner's account (Modify ACE granted with their consent); no elevation needed.
