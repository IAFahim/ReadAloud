# ReadAloud for Windows - one-liner setup:
#
#   irm https://raw.githubusercontent.com/IAFahim/ReadAloud/master/windows/setup.ps1 | iex
#
# Installs the .NET 10 SDK (winget) if missing, clones/updates the repo into $HOME\ReadAloud,
# publishes windows\ReadAloud.Windows.csproj to a single exe, drops a Start Menu + Startup
# shortcut. Every step says what it did. Safe to re-run.
#
# *** HONESTY: this script was written on Linux and has NEVER been executed on Windows. ***
# It is deliberately Windows PowerShell 5.1 compatible (no ternaries, no -AsHashtable), because
# `irm ... | iex` usually lands in 5.1. Read it before you trust it.

$ErrorActionPreference = 'Stop'

$RepoUrl = 'https://github.com/IAFahim/ReadAloud'
$RepoDir = Join-Path $HOME 'ReadAloud'
$Project = Join-Path $RepoDir 'windows\ReadAloud.Windows.csproj'
$OutDir = Join-Path $RepoDir 'windows\publish'
$Exe = Join-Path $OutDir 'ReadAloud.exe'

function Have($name) {
    return [bool](Get-Command $name -ErrorAction SilentlyContinue)
}

function Update-Path {
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = "$machine;$user"
}

Write-Host ''
Write-Host 'ReadAloud (Windows) setup' -ForegroundColor Cyan
Write-Host '-------------------------'

# ---- 1. .NET 10 SDK ----------------------------------------------------------------
$hasSdk = $false
if (Have 'dotnet') {
    $hasSdk = [bool]((dotnet --list-sdks) -match '^10\.')
}

if ($hasSdk) {
    Write-Host '[ok]   .NET 10 SDK already installed.'
}
elseif (Have 'winget') {
    Write-Host '[..]   Installing the .NET 10 SDK with winget...'
    winget install --id Microsoft.DotNet.SDK.10 --exact --source winget `
        --accept-package-agreements --accept-source-agreements
    Update-Path
    Write-Host '[ok]   .NET 10 SDK installed.'
}
else {
    Write-Host '[!!]   No .NET 10 SDK and no winget on this machine.' -ForegroundColor Yellow
    Write-Host '       Install it by hand, then re-run this script:'
    Write-Host '       https://dotnet.microsoft.com/download/dotnet/10.0'
    return
}

# ---- 2. the repo -------------------------------------------------------------------
if (-not (Have 'git')) {
    if (Have 'winget') {
        Write-Host '[..]   Installing git with winget...'
        winget install --id Git.Git --exact --source winget `
            --accept-package-agreements --accept-source-agreements
        Update-Path
    }
    else {
        Write-Host '[!!]   git is missing. Install it, then re-run:' -ForegroundColor Yellow
        Write-Host '       https://git-scm.com/download/win'
        return
    }
}

if (Test-Path (Join-Path $RepoDir '.git')) {
    Write-Host "[..]   Updating $RepoDir ..."
    git -C $RepoDir pull --ff-only
    Write-Host '[ok]   Repo updated.'
}
else {
    Write-Host "[..]   Cloning into $RepoDir ..."
    git clone $RepoUrl $RepoDir
    Write-Host '[ok]   Repo cloned.'
}

# ---- 3. build ----------------------------------------------------------------------
Write-Host '[..]   Publishing ReadAloud.exe ...'
dotnet publish $Project -c Release -o $OutDir
if (-not (Test-Path $Exe)) {
    throw "publish finished but $Exe is missing"
}
Write-Host "[ok]   Built $Exe"

# ---- 3b. the offline voice (Piper) -------------------------------------------------
# Windows normally speaks through SAPI, but a lot of machines have no SAPI voice at all
# (stripped images, Server, some fresh installs) and then System.Speech throws
# "No voice installed on the system". Piper is a portable offline neural voice that needs no
# admin rights and no cloud, so the app has something to talk with either way.
# SAPI is still preferred when the machine has one.
$PiperDir = Join-Path $RepoDir 'piper'
$PiperExe = Join-Path $PiperDir 'piper\piper.exe'
$PiperVoiceDir = Join-Path $PiperDir 'voices'
$PiperUrl = 'https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip'
$VoiceBase = 'https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/amy/medium/en_US-amy-medium.onnx'

if ($env:READALOUD_SKIP_PIPER -eq '1') {
    Write-Host '[--]   Skipping the Piper voice (READALOUD_SKIP_PIPER=1).'
}
elseif (Test-Path $PiperExe) {
    Write-Host '[ok]   Piper voice already downloaded.'
}
else {
    try {
        Write-Host '[..]   Downloading the offline voice (Piper, ~85 MB) ...'
        $zip = Join-Path $env:TEMP 'piper_windows_amd64.zip'
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $PiperUrl -OutFile $zip -UseBasicParsing
        New-Item -ItemType Directory -Path $PiperDir -Force | Out-Null
        Expand-Archive -Path $zip -DestinationPath $PiperDir -Force
        Remove-Item $zip -ErrorAction SilentlyContinue

        New-Item -ItemType Directory -Path $PiperVoiceDir -Force | Out-Null
        Invoke-WebRequest -Uri $VoiceBase -OutFile (Join-Path $PiperVoiceDir 'en_US-amy-medium.onnx') -UseBasicParsing
        Invoke-WebRequest -Uri ($VoiceBase + '.json') -OutFile (Join-Path $PiperVoiceDir 'en_US-amy-medium.onnx.json') -UseBasicParsing
        Write-Host '[ok]   Piper voice ready (used when Windows has no SAPI voice).'
    }
    catch {
        Write-Host '[!!]   Could not download the Piper voice - continuing.' -ForegroundColor Yellow
        Write-Host '       Windows voices (if any) will be used instead.' -ForegroundColor Yellow
    }
}

# ---- 4. shortcuts ------------------------------------------------------------------
function Set-Shortcut($linkPath, $target) {
    $dir = Split-Path $linkPath
    if (-not (Test-Path $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut($linkPath)
    $link.TargetPath = $target
    $link.WorkingDirectory = Split-Path $target
    $link.Description = 'ReadAloud - speak the selected text (Ctrl+Win+S)'
    $link.Save()
}

$startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\ReadAloud.lnk'
$startup = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Startup\ReadAloud.lnk'
Set-Shortcut $startMenu $Exe
Set-Shortcut $startup $Exe
Write-Host '[ok]   Start Menu shortcut + Startup shortcut (runs at every login).'

# (No Claude Code hook: auto-speaking every agent reply gets chaotic with several
# sessions open. Wiggle or Ctrl+Win+S read on demand — that's the designed flow.
# The exe still supports --claude-hook if someone wants to wire it by hand.)

# ---- 5. settings seed (do not clobber an existing file) ----------------------------
$SettingsDir = Join-Path $HOME '.config\readaloud'
$SettingsFile = Join-Path $SettingsDir 'settings.json'
if (-not (Test-Path $SettingsFile)) {
    New-Item -ItemType Directory -Path $SettingsDir -Force | Out-Null
    # defaults match Linux Settings.cs "normal" wiggle feel
    $seed = @'
{
  "Speed": 2.5,
  "Pitch": 1.0,
  "Engine": "spd",
  "GoogleLang": "en",
  "SpdRate": 0,
  "MuteClaude": true,
  "WiggleEnabled": true,
  "WigglePop": true,
  "WiggleFeel": "normal",
  "WiggleFlips": 5,
  "WiggleWindowMs": 500,
  "WiggleMinPx": 25,
  "WiggleCooldownMs": 1800,
  "WiggleInConsole": true,
  "WiggleMinIntervalMs": 2000,
  "WiggleRepeatSec": 5,
  "UseCopyKey": true,
  "Shortcut": "<Control><Super>s"
}
'@
    Set-Content -Path $SettingsFile -Value $seed -Encoding UTF8
    Write-Host "[ok]   Seeded $SettingsFile"
}
else {
    Write-Host "[ok]   Settings already present: $SettingsFile"
}

# ---- 6. self-check + run -----------------------------------------------------------
Write-Host '[..]   Running --self-check ...'
& $Exe --self-check
if ($LASTEXITCODE -ne 0) {
    Write-Host '[!!]   self-check reported failures (continuing anyway)' -ForegroundColor Yellow
}

if (Get-Process -Name 'ReadAloud' -ErrorAction SilentlyContinue) {
    Write-Host '[--]   ReadAloud is already running - quit it from the tray icon to load the new build.'
}
else {
    # resident process: tray + hotkey + wiggle (no --tray flag on Windows)
    Start-Process $Exe
    Write-Host '[ok]   ReadAloud started (speaker icon in the tray).'
}

Write-Host ''
Write-Host 'Done. Select text anywhere and press Ctrl+Win+S (or Ctrl+Alt+S if that one was taken),' -ForegroundColor Green
Write-Host '      or shake the mouse left-right over the selection.'
Write-Host "  Exe:      $Exe"
Write-Host "  Settings: $SettingsFile  (tray menu writes speed / wiggle feel)"
Write-Host '  Wiggle feel: Sensitive / Normal / Firm / Stubborn  (edit WiggleFeel in settings, or tray when available)'
Write-Host '  Console: the selection is read out of cmd / PowerShell / Windows Terminal without'
Write-Host '           pressing Ctrl+C there, so a running command is never interrupted.'
Write-Host ('  Problems: powershell -ExecutionPolicy Bypass -File "' + (Join-Path $RepoDir 'doctor.ps1') + '"')
Write-Host ''
