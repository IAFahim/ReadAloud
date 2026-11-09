# ReadAloud

Select text anywhere, press **Ctrl+Super+S** — or just **wiggle the mouse** — and hear it.

Three platforms, each the native way:

- **Linux (this folder)** — the original, fully tested: Google voice + offline fallback,
  top-bar tray, wiggle-to-read.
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
- Voice engines (tray → **Engine**):
  - **HeyGen** *(default)* — [HeyGen Voice Turbo](https://docs.heygen.com), free through
    Nov 30 2026, no card needed. Topped the Artificial Analysis blind TTS leaderboard.
    Needs an API key once: tray → **Engine → Set HeyGen API key…** (or
    `publish/ReadAloud --set-heygen-key [key]`, or `HEYGEN_API_KEY` env var — settings
    wins over env so hotkey/autostart launches work). Voice defaults to Deirdre (female,
    to match the Google opener); change `HeygenVoiceId` in settings.json (ids via
    `GET /v2/voices`). HeyGen's voices run fast — `HeygenSpeedFactor` (default 0.7)
    slows just this engine without touching the global tempo.
  - **MiMo** — Xiaomi's cloud TTS (free for now, OpenAI-compatible), kept as a
    one-flag switch away when HeyGen's promo ends: tray → **Engine → MiMo voice**.
    Key via tray → **Set MiMo API key…** / `--set-mimo-key [key]` / `MIMO_API_KEY`.
    Optional delivery hint via `MimoStyle` ("calm documentary narrator").

  The cloud voices are redundant: HeyGen and MiMo back each other up mid-read —
  if one dies the next starts at the exact sentence, Google and the offline robot
  finish whatever's left. A circuit breaker (`~/.config/readaloud/health.json`)
  benches an engine after 3 consecutive failed reads for 30 minutes (e.g. a promo
  that ran out), so dead voices stop costing startup latency; one quiet retry per
  cooldown, any success resets the streak. `--engine-check` shows who's benched.
  - **Google** — free Translate voice (needs internet); falls back if it fails.
  - **Inflect** — local neural voice ([Inflect-Micro-v2](https://huggingface.co/owensong/Inflect-Micro-v2)),
    ~40 MB ONNX under `~/.local/share/readaloud/`. Warm worker keeps the model loaded.
    English, one fixed voice. Install once: `publish/ReadAloud --install-inflect`
    (or tray → **Inflect** → Install / update). Needs `uv` + `hf` once.
  - **Offline** — `spd-say` robot, always available, never pretty.
- Check what is wired: `publish/ReadAloud --engine-check`
- Want Claude Code replies auto-spoken? Deliberately NOT installed by default — with several
  agent sessions open the voices trample each other. Select + wiggle instead. To opt in
  anyway, add a Stop hook running `publish/ReadAloud --claude-hook` (timeout 600, async).

## Top-bar controls

A speaker icon sits in the GNOME top bar (`ReadAloud --tray`, started at login by
`~/.config/autostart/readaloud-tray.desktop`). Click it for:

- **Stop speaking** — shuts the voice up right now.
- **Speed** — 1.0x to 3.0x, the current one is ticked.
- **Pitch** — Lower / Natural / Higher.
- **Engine** — HeyGen (Turbo, default) / MiMo / Google / Inflect (local neural) / Offline.
- **Inflect** — Install / update, Warm up, Stop worker, Steady / Natural / Expressive delivery.
- **Wiggle to read** — select text, shake the mouse left-right, it speaks (with a little pop).
  Needs one-time access: `sudo usermod -aG input $USER`, then log out and back in.
  Sensitivity is on the tray (**Wiggle → Sensitive / Normal / Firm / Stubborn**). Too twitchy?
  pick **Firm** or **Stubborn**. Fine-tune the four knobs in `settings.json` if you want.
- **Open settings file** — opens `~/.config/readaloud/settings.json` in your editor.
- **Quit** — removes the icon (and stops the Inflect worker) until next login.

Every click writes that file, and every read picks it up, so nothing needs a restart.
Edit the file by hand if you prefer; the menu re-reads it each time you open it.

## Hack it

Speaker logic in `Program.cs` + `Engines.cs`, top-bar icon in `Tray.cs`, shared knobs in
`Settings.cs` → `~/.config/readaloud/settings.json` (speed, pitch, engine, language, shortcut).
Rebuild after edits:

```bash
dotnet publish -c Release -o publish
```

The GNOME shortcut runs `publish/ReadAloud`; change the key in Settings → Keyboard → Custom Shortcuts.

## New PC setup — one line

```bash
bash <(curl -fsSL https://raw.githubusercontent.com/IAFahim/ReadAloud/master/setup.sh)
```

Installs everything: packages, .NET 10, the app, the shortcut, the top-bar icon,
autostart, and mouse permission for wiggle. Or manually:

```bash
git clone https://github.com/IAFahim/ReadAloud
cd ReadAloud && ./install.sh
```

`install.sh` builds, registers the shortcut (the `Shortcut` field in
`~/.config/readaloud/settings.json`, default Ctrl+Super+S), installs the tray autostart entry,
downloads the Inflect voice (skip with `READALOUD_SKIP_INFLECT=1`), and starts the tray.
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
gist-first summaries, OCR, dictation, karaoke overlay…).
