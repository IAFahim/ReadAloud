# ReadAloud

Select text anywhere, press **Ctrl+Super+S** — or just **wiggle the mouse** — and hear it.

**Fully local.** The voice is made on your own computer. No cloud, no account, no API key, and
it keeps working with the network unplugged. What you read never leaves the machine.

- **Linux (this folder)**: [Mesm-TTS v5.9](https://huggingface.co/mesmertech/mesm-tts), run in
  C# by [needle-cs](https://github.com/IAFahim/needle-cs). Top-bar tray, wiggle-to-read.
- **[windows/](windows/)** — built-in Windows voice (or a bundled offline neural voice when the
  machine has none), system-tray icon, Ctrl+Win+S, wiggle via mouse hook, and it reads your
  selection in cmd / PowerShell / Windows Terminal too.
  **Windows one-liner:**
  ```powershell
  irm https://raw.githubusercontent.com/IAFahim/ReadAloud/master/windows/setup.ps1 | iex
  ```
  It installs the .NET 10 SDK if you do not have it, clones the repo into your home folder,
  downloads the offline voice, builds a single `ReadAloud.exe`, adds a Start Menu shortcut and a
  Startup shortcut so it runs at every login. Safe to run again — that is how you update.
  See **[windows/README.md](windows/README.md)** for what it does and how to install by hand.
- **[macos/](macos/)** — built-in `say` voices, clipboard-safe Cmd+C capture.
  One-liner: `bash <(curl -fsSL https://raw.githubusercontent.com/IAFahim/ReadAloud/master/macos/setup-mac.sh)`

The ports compile clean and pass their logic self-checks, but were written on Linux —
**not yet run on real Windows/macOS**. First thing to run there: `ReadAloud --self-check`.
On Windows, `ReadAloud.exe --self-check` is the same idea (and it is what the setup script runs
for you).

- Press again with a new selection: interrupts and reads the new one.
- Press with nothing selected: stops talking.
- Check that everything is ready: `publish/ReadAloud --check`
- Save speech to a file: `publish/ReadAloud --wav out.wav < text.txt`
- Want Claude Code replies auto-spoken? Deliberately NOT installed by default — with several
  agent sessions open the voices trample each other. Select + wiggle instead. To opt in
  anyway, add a Stop hook running `publish/ReadAloud --claude-hook` (timeout 600, async).

## The voice

English, one speaker, two sizes. Pick one in the tray under **Voice**:

| Voice | Model file | For |
|---|---:|---|
| **Heart** *(default)* | 1.06 MB | the best sound |
| **Heart Turbo** | 0.66 MB | the lightest |

On a 2017 desktop processor (Ryzen 5 1600, no graphics card used) Heart makes 15 seconds of
speech in about half a second, and that includes starting the program and loading the model.

- `needle-cs/` is a git submodule, so every build uses the same engine version.
- `install.sh` downloads the voice once from Hugging Face into `~/.local/share/readaloud/mesm`,
  at a fixed revision, and checks the SHA-256 of every file. That is the only download.
- CI makes speech inside a sandbox that has no network.
- The voice is Apache-2.0. Its `LICENSE` and `NOTICE` are downloaded next to it.

Windows and macOS use offline voices too, but not this one yet: Windows has its built-in voice or
Piper, macOS has `say`.

**Coming from an older version?** HeyGen, MiMo, Google, Inflect and the `spd-say` robot are gone.
Your speed, pitch and wiggle settings stay. Old API keys are removed from `settings.json` by
`install.sh`; revoke them at the provider if you no longer need them. You can delete
`~/.local/share/readaloud/inflect-*`.

## Top-bar controls

A speaker icon sits in the GNOME top bar (`ReadAloud --tray`, started at login by
`~/.config/autostart/readaloud-tray.desktop`). Click it for:

- **Stop speaking** — shuts the voice up right now.
- **Speed** — 1.0x to 3.0x, the current one is ticked.
- **Pitch** — Lower / Natural / Higher.
- **Voice** — Heart (best) / Heart Turbo (lightest).
- **Wiggle to read** — select text, shake the mouse left-right, it speaks (with a little pop).
  Needs one-time access: `sudo usermod -aG input $USER`, then log out and back in.
  Sensitivity is on the tray (**Wiggle → Sensitive / Normal / Firm / Stubborn**). Too twitchy?
  pick **Firm** or **Stubborn**. Fine-tune the four knobs in `settings.json` if you want.
- **Open settings file** — opens `~/.config/readaloud/settings.json` in your editor.
- **Quit** — removes the icon until next login.

Every click writes that file, and every read picks it up, so nothing needs a restart.
Edit the file by hand if you prefer; the menu re-reads it each time you open it.

## Hack it

Speaker logic in `Program.cs` + `Voice.cs`, top-bar icon in `Tray.cs`, shared knobs in
`Settings.cs` → `~/.config/readaloud/settings.json` (speed, pitch, voice, shortcut).
Rebuild after edits:

```bash
dotnet publish -c Release -o publish
```

The shortcut runs `publish/ReadAloud`; change the key in Settings → Keyboard → Custom Shortcuts.

## New PC setup — one line

```bash
bash <(curl -fsSL https://raw.githubusercontent.com/IAFahim/ReadAloud/master/setup.sh)
```

Installs everything: packages, .NET 10, the app, the shortcut, the top-bar icon,
autostart, and mouse permission for wiggle. Or manually:

```bash
git clone --recurse-submodules --shallow-submodules https://github.com/IAFahim/ReadAloud
cd ReadAloud && ./install.sh
```

`install.sh` builds, registers the shortcut (the `Shortcut` field in
`~/.config/readaloud/settings.json`, default Ctrl+Super+S), installs the tray autostart entry,
downloads the voice, and starts the tray.
No Claude Code hook is installed.

## Omarchy / Hyprland

Works on Arch-based Hyprland setups too (tested on Omarchy). `setup.sh` installs
the packages via pacman, and when GNOME media-keys aren't available `install.sh`
appends `o.bind("SUPER + CTRL + M", "ReadAloud", …)` to `~/.config/hypr/bindings.lua`
(`SUPER+CTRL+S` is Omarchy's Share key) and the tray to `autostart.lua` — both
marker-guarded and idempotent. Wiggle still needs the `input` group plus a
re-login. Re-running `install.sh` restarts the tray; on Hyprland give the fresh
tray mouse access with `sudo setpriv --reuid $USER --regid $(id -g) --init-groups
env HOME=$HOME WAYLAND_DISPLAY=$WAYLAND_DISPLAY XDG_RUNTIME_DIR=$XDG_RUNTIME_DIR
DBUS_SESSION_BUS_ADDRESS=$DBUS_SESSION_BUS_ADDRESS setsid --fork
publish/ReadAloud --tray` if you don't want to wait for the next login.

## Where next

See `IDEAS.md` — 15 ranked upgrades (speech daemon, per-agent Piper voices,
gist-first summaries, OCR, dictation with the speech-to-text in needle-cs, karaoke overlay…).
