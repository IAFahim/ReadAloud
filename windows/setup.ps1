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
$PiperModel = Join-Path $PiperVoiceDir 'en_US-amy-medium.onnx'
$PiperConfig = "$PiperModel.json"
$PiperUrl = 'https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip'
$VoiceBase = 'https://huggingface.co/rhasspy/piper-voices/resolve/7e394cbe8861b97c4b4bccbae60f2ce57dcd916f/en/en_US/amy/medium/en_US-amy-medium.onnx'
$ModelLength = 63221984
$ModelSha256 = 'cf9ccdec59f05adee47173f6fb4d89e8b0c5f30c178748d2572fe4efd1d2724c'
$ConfigLength = 6289
$ConfigSha256 = '27490c2197e3e7b566b051fc0b1dae21200e72b44c209731419effdbbe0789e5'

function Test-PiperFile($Path, [long]$Length = 0, [string]$Sha256 = '') {
    $file = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($null -eq $file -or $file.PSIsContainer -or $file.Length -le 0) { return $false }
    if ($Length -eq 0 -and !$Sha256) { return $true }
    if ($file.Length -ne $Length -or !$Sha256) { return $false }
    try { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Sha256 }
    catch { return $false }
}

function Install-PiperVoiceFile($Uri, $Path, [long]$Length, [string]$Sha256) {
    if (Test-PiperFile $Path $Length $Sha256) { return }
    $dir = Split-Path -Parent $Path
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $temp = Join-Path $dir ('.readaloud-download-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        Invoke-WebRequest -Uri $Uri -OutFile $temp -UseBasicParsing
        if (-not (Test-PiperFile $temp $Length $Sha256)) { throw "Piper voice download does not match the expected size and hash: $Uri" }
        Move-Item -LiteralPath $temp -Destination $Path -Force
        if (-not (Test-PiperFile $Path $Length $Sha256)) { throw "Installed Piper voice does not match the expected size and hash: $Path" }
    }
    finally {
        Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
    }
}

function Install-PiperExecutable($Uri, $Path) {
    if (Test-PiperFile $Path) { return }
    $dest = Split-Path -Parent $Path
    $root = Split-Path -Parent $dest
    $stage = Join-Path $root ('.readaloud-piper-' + [Guid]::NewGuid().ToString('N'))
    try {
        New-Item -ItemType Directory -Path $stage -Force | Out-Null
        $zip = Join-Path $stage 'piper.zip'
        Invoke-WebRequest -Uri $Uri -OutFile $zip -UseBasicParsing
        if (-not (Test-PiperFile $zip)) { throw 'Empty Piper archive' }
        Expand-Archive -LiteralPath $zip -DestinationPath $stage
        $source = Join-Path $stage 'piper'
        $exe = Join-Path $source 'piper.exe'
        if (-not (Test-PiperFile $exe)) { throw 'Piper archive is missing its executable' }

        New-Item -ItemType Directory -Path $dest -Force | Out-Null
        Get-ChildItem -LiteralPath $source -Force | Where-Object { $_.Name -ne 'piper.exe' } | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $dest -Recurse -Force
        }
        Move-Item -LiteralPath $exe -Destination $Path -Force
        if (-not (Test-PiperFile $Path)) { throw 'Piper executable was not installed' }
    }
    finally {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($env:READALOUD_SKIP_PIPER -eq '1') {
    Write-Host '[--]   Skipping the Piper voice (READALOUD_SKIP_PIPER=1).'
}
elseif ((Test-PiperFile $PiperExe) -and (Test-PiperFile $PiperModel $ModelLength $ModelSha256) -and (Test-PiperFile $PiperConfig $ConfigLength $ConfigSha256)) {
    Write-Host '[ok]   Piper voice already downloaded.'
}
else {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Write-Host '[..]   Checking missing parts of the offline Piper voice ...'
    try { Install-PiperExecutable $PiperUrl $PiperExe }
    catch { Write-Host "[!!]   Piper executable unavailable: $_" -ForegroundColor Yellow }
    try { Install-PiperVoiceFile $VoiceBase $PiperModel $ModelLength $ModelSha256 }
    catch { Write-Host "[!!]   Piper model unavailable: $_" -ForegroundColor Yellow }
    try { Install-PiperVoiceFile ($VoiceBase + '.json') $PiperConfig $ConfigLength $ConfigSha256 }
    catch { Write-Host "[!!]   Piper model config unavailable: $_" -ForegroundColor Yellow }
    if ((Test-PiperFile $PiperExe) -and (Test-PiperFile $PiperModel $ModelLength $ModelSha256) -and (Test-PiperFile $PiperConfig $ConfigLength $ConfigSha256)) {
        Write-Host '[ok]   Piper voice ready (used when Windows has no SAPI voice).'
    }
    else {
        Write-Host '[!!]   Piper voice incomplete. Re-run setup to retry files missing or failing verification.' -ForegroundColor Yellow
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
