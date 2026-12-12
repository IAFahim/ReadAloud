# ReadAloud for Windows

Select text anywhere, press **Ctrl plus Win plus S** — or just **wiggle the mouse** — and hear it.

> The port below was written on Linux and is now running on real Windows machines. What it does
> on your machine depends a little on what your Windows install ships with, so read
> [the voice section](#the-voice) — and if something misbehaves, run
> `doctor.ps1` (see [Troubleshooting](#troubleshooting)).

## Setup

Open PowerShell and paste one line.

```powershell
irm https://raw.githubusercontent.com/IAFahim/ReadAloud/master/windows/setup.ps1 | iex
```

That installs the .NET 10 SDK if you do not have it, clones the repo into your home folder,
downloads the offline voice, builds a single `ReadAloud.exe`, adds a Start Menu shortcut and a
Startup shortcut so it runs at every login. Run it again any time to update.

By hand:

```powershell
git clone https://github.com/IAFahim/ReadAloud
cd ReadAloud
dotnet publish windows\ReadAloud.Windows.csproj -c Release -o windows\publish
```

Then run `windows\publish\ReadAloud.exe` and add a shortcut to it yourself (Start Menu →
`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup` makes it start at every login).

## What it does

- **Ctrl plus Win plus S** reads the selected text out loud.
- **Press it again** with a new selection: the old speech stops, the new one starts.
- **Press it with nothing selected**: it stops talking.
- **Wiggle the mouse** left and right a few times over a selection: same thing, no keyboard. A
  small pop sound confirms the shake was caught.
- **Claude Code replies are read to you** automatically at whatever speed you picked, through a
  Stop hook in your Claude settings file (off by default — see below).

If **Ctrl+Win+S** is already taken by another program (Windows itself takes some combos), the
app falls back to **Ctrl+Alt+S** and says so in the log.

## The voice

Windows normally speaks through **SAPI** (the voices that ship with Windows). Plenty of
machines have none — stripped images, Server, some fresh installs — and then SAPI throws
"No voice installed on the system". So there are two voices available:

1. **SAPI** — used automatically when the machine has a voice. Offline, free, nothing to install.
2. **Piper** — a portable offline neural voice (ONNX, ~60 MB) that the setup script downloads
   into `ReadAloud\piper\`. Used automatically when SAPI has no voice at all, so the app still
   talks on a machine with no Windows voices. No cloud, no API key, no admin rights.

Piper voices are plain files: drop another `*.onnx` + `*.onnx.json` pair into
`ReadAloud\piper\voices\` and it is picked up (first file alphabetically wins).
[piper-voices on HuggingFace](https://huggingface.co/rhasspy/piper-voices) has plenty.

The speed control works on both: SAPI's rate for SAPI, and Piper's `--length_scale` for Piper.

## The tray icon

A speaker icon sits near the clock. Right click it for:

- **Stop speaking** — silence, right now.
- **Mute Claude replies** — stop auto reading Claude Code answers.
- **Speed** — one point zero up to three point zero. The current one is ticked.
- **Wiggle** — turn wiggle to read on or off, the pop sound on or off, **read in terminal
  windows** on or off, and **press Ctrl+C to copy** on or off (see below).
- **Open settings file** — opens the settings file in your editor.
- **Quit** — removes the icon until the next login.

## Reading in the command line

For the following terminals, ReadAloud reads the selection or clipboard without sending
copy shortcuts that can interrupt a running command.

- In **cmd.exe or PowerShell in a classic console window**, ReadAloud reads the console text area.
- In **Windows Terminal**, ReadAloud reads the active terminal pane. With **Press Ctrl+C to copy**
  turned off, Windows Terminal uses the existing clipboard instead.
- In **Git Bash (mintty), ConEmu and Cmder**, ReadAloud uses the existing clipboard in either
  copy mode. Copy the selection first if your terminal does not copy it automatically.

Turn the whole thing off with **Wiggle → Read in terminal windows**.

Terminals embedded in other apps, including VS Code, can still receive Ctrl+C when
**Press Ctrl+C to copy** is on. Turn it off to read from the clipboard in those apps.

## Pressing no keys at all

Turn off **Wiggle → Press Ctrl+C to copy** to read from the clipboard in ordinary apps and in
Windows Terminal. Copy the text yourself, then wiggle or press the ReadAloud hotkey. Classic
console windows always read their selection directly.

## Where the settings live

```
%USERPROFILE%\.config\readaloud\settings.json
```

Same path and same file format as the Linux version on purpose, so one settings file can be
copied between machines. Every menu click writes it and every read picks it up, so nothing needs
a restart. You can also edit it by hand; the menu re-reads it each time you open it.

To mute Claude replies without opening the menu, create an empty file at
`%USERPROFILE%\.claude\tts-off`. Delete it to unmute.

## Command line switches

| Switch | What it does |
|---|---|
| `ReadAloud.exe --self-check` | prints one PASS/FAIL line per logic case, exits 0 when all pass |
| `ReadAloud.exe --console-self-check` | checks console capture routing without interacting with desktop windows |
| `ReadAloud.exe --say "text"` | speaks that text once and exits (good for testing the voice) |
| `ReadAloud.exe --read` | reads the supported selection once, waits for speech, then exits |
| `ReadAloud.exe --pop` | plays the wiggle pop sound once and exits |

## Troubleshooting

Everything the app does is logged to `%TEMP%\readaloud.log`. Run:

```powershell
powershell -ExecutionPolicy Bypass -File "$env:USERPROFILE\ReadAloud\doctor.ps1"
```

It prints the running process, the settings, the last log lines, which voice is available and
speaks a test sentence.

Things that are worth knowing:

1. **Reading the selection.** In ordinary apps, the program saves the clipboard text, sends
   Ctrl+C to the focused app, reads the clipboard and puts the old text back. If an app does not
   answer Ctrl+C, nothing is read. Only clipboard text is restored.
2. **The hotkey.** If something else already owns Ctrl+Win+S, the app falls back to Ctrl+Alt+S.
3. **The speed mapping.** Speed one point zero to three point zero is mapped onto the voice rate
   of minus ten to plus ten by a straight line. The steps are not exactly proportional, so two
   point five times will sound close to, but not exactly, two and a half times. Tune it by ear
   in the settings file.
4. **Wiggle sensitivity.** The shake detector is the same code as the Linux version, but it is
   now fed screen pixels instead of raw mouse counts. If it triggers too easily or not easily
   enough, change `WiggleFlips` or `WiggleWindowMs` in the settings file, or pick a different
   feel in the tray (Sensitive / Normal / Firm / Stubborn). Wiggling at the very edge of the
   screen will not register, because the pointer stops moving there.
5. **Wiggling while selecting.** A read only happens when the mouse button is **up** — wiggling
   usually means moving the mouse while you drag out a selection, and pressing a key into an app
   mid-drag makes it hang.
6. **Registering the hotkey.** If both Ctrl+Win+S and Ctrl+Alt+S are taken, a warning balloon
   appears and only the tray menu and the wiggle will work.

## For the person maintaining this

`windows\Program.cs` is the whole port. It shares `Settings.cs` and the shake detector in
`Wiggle.cs` with the Linux build by direct file reference, so a fix to the shared logic lands on
both platforms at once.

| File | What is in it |
|---|---|
| `windows\Program.cs` | the port: hotkey, tray, wiggle, selection capture, speech |
| `windows\ConsoleSelection.cs` | reads the selection of a console window without pressing a key |
| `windows\PiperVoice.cs` | the offline neural voice, used when Windows has no SAPI voice |
| `windows\PopSound.cs` | the soft pop that acknowledges a wiggle |
| `windows\HeygenStub.cs` | keeps the shared `Settings.cs` compiling here (`HeygenEngine` lives in the Linux-only `Engines.cs`) |

Every file in `windows` is wrapped in `#if READALOUD_WINDOWS`, because the Linux project at the
repo root compiles every C sharp file it can find and would otherwise pull the Windows only code
into its build. For the same reason this project generates no files into its obj folder — the
usual generated ones are written by hand at the top of `Program.cs`.

Build it from any machine, including Linux:

```powershell
dotnet build -c Release -p:EnableWindowsTargeting=true
```
