#!/bin/bash
# One-shot setup on a Linux PC (Hyprland/Omarchy or GNOME). Needs: git, curl, dotnet 10 SDK,
# ffplay, wl-paste or xclip. Downloads the voice (2 MB, checksummed) once; after that
# ReadAloud works with no network at all.
#
#   ./install.sh
#
# Idempotent: re-run after `git pull` to rebuild, re-bind the shortcut, refresh autostart, restart tray.
set -euo pipefail
cd "$(dirname "$0")"
ROOT="$(pwd -P)"
BIN="$ROOT/publish/ReadAloud"
SHARE="$HOME/.local/share/readaloud"
SETTINGS="$HOME/.config/readaloud/settings.json"
AUTOSTART="${XDG_CONFIG_HOME:-$HOME/.config}/autostart/readaloud-tray.desktop"
BASE=org.gnome.settings-daemon.plugins.media-keys
KB_PATH=/org/gnome/settings-daemon/plugins/media-keys/custom-keybindings/readaloud/

die() { echo "install: $*" >&2; exit 1; }
have() { command -v "$1" >/dev/null 2>&1; }

echo "==> preflight"
have dotnet || die "dotnet SDK missing (need 10.x). Run setup.sh, or: https://dotnet.microsoft.com/download"
dotnet --list-sdks 2>/dev/null | grep -q '^10\.' \
  || die "dotnet is present but not 10.x — install the .NET 10 SDK"
have ffplay || die "ffplay missing (package: ffmpeg)"
have git || die "git missing"
have curl || die "curl missing"
have notify-send || echo "  warn: notify-send missing (package: libnotify-bin) — progress toasts won't show"
if ! have wl-paste && ! have xclip; then
  die "need wl-paste (wl-clipboard) or xclip to read the selection"
fi

echo "==> voice engine (needle-cs submodule)"
git submodule update --init --depth 1 needle-cs

echo "==> publish"
dotnet publish -c Release -o publish
[[ -x "$BIN" ]] || die "publish produced no binary at $BIN"

echo "==> voice files"
MESM_V59_DIR="$SHARE/mesm" bash needle-cs/tools/fetch-mesm-v59.sh

echo "==> self-check"
"$BIN" --self-check
"$BIN" --check

# creates the file or fills in what an older one lacks; your own values stay
echo "==> settings"
BINDING="$("$BIN" --init-settings)"
echo "  $SETTINGS"

# GNOME shortcut (absolute path so moving the repo doesn't silently break it)
echo "==> shortcut + autostart"
HYP_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/hypr"
HYP=0
if have gsettings && gsettings list-schemas 2>/dev/null | grep -qx "$BASE"; then
  cur=$(gsettings get "$BASE" custom-keybindings)
  if [[ "$cur" != *readaloud* ]]; then
    if [[ "$cur" == "@as []" || "$cur" == "[]" ]]; then
      new="['$KB_PATH']"
    else
      new="${cur%]}, '$KB_PATH']"
    fi
    gsettings set "$BASE" custom-keybindings "$new"
  fi
  gsettings set "$BASE.custom-keybinding:$KB_PATH" name 'Read Aloud selection'
  gsettings set "$BASE.custom-keybinding:$KB_PATH" command "$BIN"
  gsettings set "$BASE.custom-keybinding:$KB_PATH" binding "$BINDING"
  # verify
  got=$(gsettings get "$BASE.custom-keybinding:$KB_PATH" command | tr -d "'")
  [[ "$got" == "$BIN" ]] || die "gsettings command mismatch: got $got"
  echo "  bound $BINDING → $BIN"
elif have hyprctl && [[ -f "$HYP_DIR/bindings.lua" ]]; then
  HYP=1
  # Omarchy / Hyprland: append marker-guarded bind + tray autostart (idempotent).
  # SUPER+CTRL+S is Omarchy's "Share", so use a different key; M = mouth.
  HYP_KEY='SUPER + CTRL + M'
  if ! grep -q 'ReadAloud' "$HYP_DIR/bindings.lua"; then
    cat >> "$HYP_DIR/bindings.lua" <<EOF

-- ReadAloud: speak the selected text (added by install.sh)
-- Note: Omarchy binds SUPER CTRL + S to "Share" — this uses a different key.
o.bind("$HYP_KEY", "ReadAloud", "$BIN")
EOF
    echo "  hyprland: added $HYP_KEY → $BIN in $HYP_DIR/bindings.lua"
  else
    echo "  hyprland: ReadAloud already bound in $HYP_DIR/bindings.lua"
  fi
  if [[ -f "$HYP_DIR/autostart.lua" ]] && ! grep -q 'ReadAloud' "$HYP_DIR/autostart.lua"; then
    cat >> "$HYP_DIR/autostart.lua" <<EOF

-- ReadAloud tray: speaker icon in the bar (added by install.sh)
o.launch_on_start("$BIN --tray")
EOF
    echo "  hyprland: added tray autostart to $HYP_DIR/autostart.lua"
  fi
  if have omarchy && omarchy menu keybindings --print 2>/dev/null | grep -F "$HYP_KEY" | grep -qv ReadAloud; then
    echo "  warn: $HYP_KEY is already bound to something else — edit $HYP_DIR/bindings.lua"
  fi
  hyprctl reload >/dev/null 2>&1 || true
  BINDING="$HYP_KEY"
  echo "  bound $HYP_KEY → $BIN (hyprland)"
else
  echo "  warn: gsettings/GNOME media-keys not available — bind a hotkey yourself to:"
  echo "        $BIN"
fi

if [[ "$HYP" == 1 ]]; then
  # Hyprland autostarts the tray via autostart.lua — drop the GNOME entry, else
  # both fire after a reboot and two wiggle listeners cancel each other out
  rm -f "$AUTOSTART"
  echo "  autostart → $HYP_DIR/autostart.lua (GNOME .desktop removed)"
else
  mkdir -p "$(dirname "$AUTOSTART")"
  cat > "$AUTOSTART" <<EOF
[Desktop Entry]
Type=Application
Name=ReadAloud tray
Comment=Top-bar controls for ReadAloud (speed, voice, wiggle feel)
Exec=$BIN --tray
X-GNOME-Autostart-enabled=true
NoDisplay=true
EOF
  # verify desktop Exec points at a real binary
  exec_bin=$(grep -E '^Exec=' "$AUTOSTART" | head -1 | cut -d= -f2- | awk '{print $1}')
  [[ -x "$exec_bin" ]] || die "autostart Exec not executable: $exec_bin"
  echo "  autostart → $AUTOSTART"
fi

# restart tray
echo "==> tray"
"$BIN" --stop  # an old reader must not keep talking after an update
pkill -f 'ReadAloud --tray' || true
sleep 0.5

# if the input group was granted but this login session predates it, sg gives the
# tray mouse access (wiggle) right now instead of waiting for the next login.
# Tray output goes to a log, not /dev/null — silent wiggle failures are miserable to debug.
TRAY_LOG="$SHARE/tray.log"
if grep -q "^input:.*\b${USER}\b" /etc/group 2>/dev/null && ! id -nG | tr ' ' '\n' | grep -qx input; then
  if have sg; then
    sg input -c "setsid '$BIN' --tray >>'$TRAY_LOG' 2>&1 < /dev/null &"
  elif have newgrp; then
    # Arch / Omarchy ship no sg but do have newgrp — feed it the command on stdin
    newgrp input <<EOF
setsid '$BIN' --tray >>'$TRAY_LOG' 2>&1 < /dev/null &
EOF
  else
    echo "  warn: no sg/newgrp — tray starts without wiggle until you log out and back in"
    setsid "$BIN" --tray >>"$TRAY_LOG" 2>&1 < /dev/null &
  fi
else
  setsid "$BIN" --tray >>"$TRAY_LOG" 2>&1 < /dev/null &
fi
echo "  tray log: $TRAY_LOG"
sleep 0.4
if ps -eo args= | grep -F -- "$BIN --tray" | grep -vq grep; then
  echo "  tray running"
else
  echo "  warn: tray may not have started — try: $BIN --tray"
fi

echo
echo "Done."
echo "  Speak:  $BINDING  (or wiggle the mouse over a selection)"
echo "  Tray:   top-bar speaker → Speed / Voice / Wiggle feel (Sensitive…Stubborn)"
echo "  Check:  $BIN --check"
echo "  Config: $SETTINGS"
if ! id -nG | tr ' ' '\n' | grep -qx input; then
  if grep -q "^input:.*\b${USER}\b" /etc/group 2>/dev/null; then
    echo "  Wiggle: input group is set — log out/in once so this session picks it up"
  else
    echo "  Wiggle: sudo usermod -aG input \$USER   (then log out and back in)"
  fi
fi
