// ReadAloud for Windows — the same tool as the Linux original, with every native part swapped:
//
//   speech    System.Speech (SAPI, offline, ships with Windows)  <- Google Translate TTS + ffplay / spd-say
//   selection preserve clipboard -> SendInput Ctrl+C -> read      <- wl-paste/xclip PRIMARY selection
//   hotkey    RegisterHotKey Ctrl+Win+S                           <- a GNOME custom keybinding
//   wiggle    WH_MOUSE_LL hook -> the SHARED WiggleDetector       <- /dev/input evdev reader
//   tray      NotifyIcon                                          <- a D-Bus StatusNotifierItem
//
// Shared with Linux byte for byte: Settings.cs (same ~/.config/readaloud/settings.json, which
// resolves under %USERPROFILE% here) and WiggleDetector in Wiggle.cs (pure maths, no I/O).
//
// *** HONESTY BANNER ***
// This file has never been RUN. It was written and compile-verified on Linux
// (dotnet build -c Release -p:EnableWindowsTargeting=true, 0 errors). Everything below is
// best-effort until the owner starts it on a real Windows box. Lines marked UNTESTED: are the
// ones most likely to need a tweak in front of a real desktop.
//
// The whole file is wrapped in #if READALOUD_WINDOWS: the repo-root ReadAloud.csproj compiles
// **/*.cs and sweeps this folder up too, so without the guard these Windows-only types would
// break the Linux build. Only windows/ReadAloud.Windows.csproj defines the symbol.
#if READALOUD_WINDOWS
// The next two blocks are normally generated into obj/ by the SDK; this project generates nothing
// (see the csproj — obj/*.cs lands in the Linux build's source glob) so they live here by hand.
// These cover this file AND the two shared Linux sources compiled alongside it.
global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;

using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Media;
using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;

// The SDK normally derives this from the net10.0-windows TFM. Without it every WinForms/SAPI call
// raises CA1416 "this call site is reachable on all platforms".
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows7.0")]

// One resident process does everything (tray + hotkey + wiggle), unlike Linux where the shortcut
// spawns a one-shot speaker. The only short-lived process is --claude-hook, which Claude Code spawns.
internal static class WinReadAloud
{
    private const int HotkeyId = 1; // ids are per-window and this window is ours alone
    private static readonly SpeechSynthesizer Synth = new();
    private static readonly WiggleDetector Detector = new(); // shared logic, ../Wiggle.cs

    private static Settings cfg = Settings.Load();
    private static NotifyIcon? tray;
    private static HotkeyWindow? hotkeyWindow;
    private static Native.HookProc? mouseProc; // a field, not a local: the hook holds a raw pointer to it
    private static nint mouseHook;
    private static int lastX = int.MinValue;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--self-check"))
        {
            Native.AttachConsole(-1); // WinExe has no console of its own; borrow the caller's
            return SelfCheck() ? 0 : 1;
        }

        if (args.Contains("--console-self-check"))
        {
            Native.AttachConsole(-1);
            return ConsoleSelfCheck() ? 0 : 1;
        }

        // --pop: play the wiggle acknowledgement sound and exit (handy for tuning it).
        if (args.Contains("--pop"))
        {
            Native.AttachConsole(-1);
            PopSound.Play();
            Thread.Sleep(400);
            return 0;
        }

        // --read: read the selection in the focused window once and exit (same code path as the
        // hotkey, without needing a key press - handy for testing).
        if (args.Contains("--read"))
        {
            Native.FreeConsole();
            DoRead(waitForSpeech: true);
            return 0;
        }

        // --say "some text": speak once and exit. Handy for testing the voice without a
        // selection (and for scripting).
        int sayAt = Array.IndexOf(args, "--say");
        if (sayAt >= 0)
        {
            Native.AttachConsole(-1);
            string text = string.Join(" ", args.Skip(sayAt + 1));
            SpeakBlocking(text);
            return 0;
        }

        return args.Contains("--claude-hook") ? ClaudeHook() : Resident();
    }

    // ---- resident app: tray icon + global hotkey + mouse wiggle ----

    private static int Resident()
    {
        Application.EnableVisualStyles();
        Application.SetHighDpiMode(HighDpiMode.SystemAware);

        if (!File.Exists(Settings.FilePath))
        {
            cfg.Save(); // so "Open settings file" always has something to open
        }

        tray = new NotifyIcon
        {
            Icon = SystemIcons.Information, // ponytail: a stock icon, no .ico asset to ship or lose
            Text = "ReadAloud",
            ContextMenuStrip = BuildMenu(),
            Visible = true,
        };

        hotkeyWindow = new HotkeyWindow(() => ReadSelection(false));
        bool hotkeyOk = Native.RegisterHotKey(hotkeyWindow.Handle, HotkeyId,
            Native.MOD_CONTROL | Native.MOD_WIN | Native.MOD_NOREPEAT, Native.VK_S);
        if (!hotkeyOk)
        {
            // Ctrl+Win+S is taken by something else on this machine (Windows, another app).
            // Fall back to Ctrl+Alt+S, which is almost never taken.
            hotkeyOk = Native.RegisterHotKey(hotkeyWindow.Handle, HotkeyId,
                Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, Native.VK_S);
            Log(hotkeyOk
                ? "hotkey Ctrl+Win+S taken by another program; using Ctrl+Alt+S instead"
                : "hotkey Ctrl+Win+S AND Ctrl+Alt+S are both taken");
        }

        if (!hotkeyOk)
        {
            tray.ShowBalloonTip(5000, "ReadAloud",
                "Ctrl+Win+S and Ctrl+Alt+S are already taken by another program. "
                + "The tray menu and mouse wiggle still work.",
                ToolTipIcon.Warning);
        }

        mouseProc = MouseHook;
        mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, Native.GetModuleHandle(null), 0);
        Log($"started: pid {Environment.ProcessId}, hook=0x{mouseHook:X}, sapiVoice={SapiHasVoice()}, piper={PiperVoice.Available}");

        try
        {
            Application.Run(); // pumps messages for the hotkey, the hook and the tray menu
        }
        finally
        {
            if (mouseHook != 0)
            {
                Native.UnhookWindowsHookEx(mouseHook);
            }

            Native.UnregisterHotKey(hotkeyWindow.Handle, HotkeyId);
            tray.Visible = false; // else the dead icon lingers in the tray until you hover it
            if (!PiperVoice.Shutdown(3000, CancelOtherSpeech)) Log("speech shutdown timed out or failed");
        }

        return 0;
    }

    // ---- tray menu (same items as the Linux one, minus Engine: Windows has exactly one voice) ----

    private static ContextMenuStrip BuildMenu()
    {
        var mute = new ToolStripMenuItem("Mute Claude replies", null, (_, _) => Edit(s => s.MuteClaude = !s.MuteClaude));
        var wiggleOn = new ToolStripMenuItem("Wiggle to read", null, (_, _) => Edit(s => s.WiggleEnabled = !s.WiggleEnabled));
        var wigglePop = new ToolStripMenuItem("Pop sound", null, (_, _) => Edit(s => s.WigglePop = !s.WigglePop));
        var wiggleConsole = new ToolStripMenuItem("Read in terminal windows", null,
            (_, _) => Edit(s => s.WiggleInConsole = !s.WiggleInConsole));
        var copyKey = new ToolStripMenuItem("Press Ctrl+C to copy (off = clipboard only)", null,
            (_, _) => Edit(s => s.UseCopyKey = !s.UseCopyKey));

        var speed = new ToolStripMenuItem("Speed");
        var speeds = new List<(double Value, ToolStripMenuItem Item)>();
        foreach (double preset in new[] { 1.0, 1.5, 2.0, 2.5, 3.0 })
        {
            double v = preset;
            // ponytail: ticked item, not a real radio glyph — ToolStripMenuItem has no radio style
            // and the tick already says "this is the one".
            var item = new ToolStripMenuItem($"{v:0.0}x", null, (_, _) => Edit(s => s.Speed = v));
            speeds.Add((v, item));
            speed.DropDownItems.Add(item);
        }

        var wiggle = new ToolStripMenuItem("Wiggle");
        wiggle.DropDownItems.AddRange([wiggleOn, wigglePop, wiggleConsole, copyKey]);

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            new ToolStripMenuItem("Stop speaking", null, (_, _) => Stop()),
            mute,
            speed,
            wiggle,
            new ToolStripMenuItem("Open settings file", null, (_, _) => OpenSettings()),
            new ToolStripMenuItem("Quit", null, (_, _) => Quit()),
        ]);

        menu.Opening += (_, _) =>
        {
            cfg = Settings.Load(); // the file is the source of truth; it may have been hand-edited
            mute.Checked = cfg.MuteClaude;
            wiggleOn.Checked = cfg.WiggleEnabled;
            wigglePop.Checked = cfg.WigglePop;
            wiggleConsole.Checked = cfg.WiggleInConsole;
            copyKey.Checked = cfg.UseCopyKey;
            foreach ((double value, ToolStripMenuItem item) in speeds)
            {
                item.Checked = Math.Abs(cfg.Speed - value) < 0.01;
            }
        };

        return menu;
    }

    private static void Edit(Action<Settings> change)
    {
        Settings s = Settings.Load(); // never save a stale copy over someone else's edit
        change(s);
        s.Save();
        cfg = s;
    }

    private static void OpenSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Settings.FilePath) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            MessageBox.Show($"Cannot open {Settings.FilePath}: {e.Message}", "ReadAloud");
        }
    }

    private static void Quit()
    {
        Application.ExitThread(); // unwinds Application.Run, so the finally block cleans up
    }

    // ---- speaking ----

    // Settings.Speed is a tempo multiplier (0.5 .. 3.0); SAPI wants Rate -10 .. 10, 0 = natural.
    // Straight lerp either side of 1.0, the same shape as the Linux spd-say mapping.
    // UNTESTED: SAPI's rate steps are roughly geometric, so 2.5x lands "about" at Rate 8 rather
    // than exactly 2.5x. Tune the presets by ear; the mapping is deliberately simple.
    internal static int RateFor(double speed) => (int)Math.Round(Math.Clamp(
        speed <= 1.0 ? (speed - 1.0) / 0.5 * 10.0 : (speed - 1.0) / 2.0 * 10.0, -10.0, 10.0));

    // Does this machine have any SAPI voice at all? Many Windows images (Server, stripped
    // OEM builds) ship with none, and System.Speech then throws
    // PlatformNotSupportedException("No voice installed on the system") the first time it is
    // touched. Probed once, with the exception swallowed on purpose.
    private static bool? sapiHasVoice;

    internal static bool SapiHasVoice()
    {
        if (sapiHasVoice == null)
        {
            try
            {
                sapiHasVoice = Synth.GetInstalledVoices().Count > 0;
            }
            catch (Exception)
            {
                sapiHasVoice = false;
            }
        }

        return sapiHasVoice.Value;
    }

    private static void Speak(string text, long request)
    {
        bool fallback = false;
        if (!PiperVoice.IfCurrent(request, () =>
        {
            StopHookProcess();
            if (SapiHasVoice())
            {
                try
                {
                    lock (Synth)
                    {
                        Synth.SpeakAsyncCancelAll();
                        Synth.Rate = RateFor(cfg.Speed);
                        Synth.SpeakAsync(text);
                    }
                    return;
                }
                catch (Exception) { }
            }
            fallback = true;
        })) return;

        if (fallback) PiperVoice.Speak(text, cfg.Speed, request);
    }

    /// <summary>Speaks and waits for the audio to finish (used by --say and the Claude hook).</summary>
    private static void SpeakBlocking(string text, long? request = null)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (!SapiHasVoice())
        {
            PiperVoice.Speak(text, cfg.Speed, request);
            return;
        }

        try
        {
            Synth.Rate = RateFor(cfg.Speed);
            Synth.Speak(text);
        }
        catch (Exception)
        {
            PiperVoice.Speak(text, cfg.Speed, request);
        }
    }

    private static void Stop()
    {
        long request = PiperVoice.Reserve();
        PiperVoice.IfCurrent(request, CancelOtherSpeech);
    }

    private static void CancelOtherSpeech()
    {
        try
        {
            lock (Synth) Synth.SpeakAsyncCancelAll();
        }
        catch (Exception) { }
        StopHookProcess();
    }

    // Clipboard juggling plus a wait of up to ~400ms must NOT run on the UI thread: Windows quietly
    // uninstalls a low-level mouse hook whose thread stops pumping messages (LowLevelHooksTimeout),
    // which would kill wiggle-to-read after the first use.
    private static void ReadSelection(bool wiggle)
    {
        // A speech failure must never take the resident app down: an unhandled exception on this
        // thread kills the whole process (tray icon, hotkey and wiggle included).
        var t = new Thread(() =>
        {
            try
            {
                DoRead(wiggle);
            }
            catch (Exception)
            {
                // swallow: the app stays alive, the next read may well work
            }
        })
        { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA); // Clipboard requires STA
        t.Start();
    }

    // One read at a time. Two overlapping reads mean two clipboard round-trips and two speech
    // engines fighting over the clipboard and the speakers, which is what makes Windows feel
    // like it is freezing.
    private static int readBusy;

    private static long? lastWiggleMs;
    private static string lastSpoken = "";
    private static long lastSpokenMs;

    private static bool TooSoon(bool wiggle, long now, long? previous, long interval) =>
        wiggle && previous.HasValue && now - previous.Value < interval;

    private static void DoRead(bool wiggle = false, bool waitForSpeech = false)
    {
        if (Interlocked.Exchange(ref readBusy, 1) == 1)
        {
            return; // a read is already running
        }

        string text;
        long request;
        try
        {
            long now = Environment.TickCount64;
            if (TooSoon(wiggle, now, lastWiggleMs, cfg.WiggleMinIntervalMs))
            {
                return; // too soon after the last one
            }

            if (wiggle)
            {
                lastWiggleMs = now;
            }

            IntPtr fg = Native.GetForegroundWindow();
            string cls = Native.ClassName(fg);
            ConsoleSelection.Flavor flavor = ConsoleSelection.Classify(cls);
            Log($"read start, foreground={cls} ({flavor})");

            string? got = ConsoleSelection.Capture(flavor, cfg.WiggleInConsole, cfg.UseCopyKey,
                () => GetSelection(fg), kind => ConsoleSelection.Read(fg, kind), FastClipboardText);
            if (got is null)
            {
                Log("terminal: skipped (Read in terminal windows is off)");
                return;
            }

            text = TextUtil.Clean(got);
            if (text.Length == 0)
            {
                lastSpoken = "";
                Stop();
                return;
            }

            if (text == lastSpoken && TooSoon(wiggle, now, lastSpokenMs, cfg.WiggleRepeatSec * 1000L))
            {
                Log("same text again, skipped");
                return; // the same text again right away: skip it
            }

            lastSpoken = text;
            lastSpokenMs = now;
            request = PiperVoice.Reserve();
        }
        finally
        {
            Interlocked.Exchange(ref readBusy, 0); // free the slot BEFORE speaking: speaking can
                                                    // take a minute and must not block new reads
        }

        Log($"speaking {text.Length} chars");

        if (wiggle && cfg.WigglePop)
        {
            // on its own thread: a sound device that is busy must never hold up the read
            var pop = new Thread(PopSound.Play) { IsBackground = true };
            pop.Start();
        }

        if (waitForSpeech)
        {
            if (PiperVoice.IfCurrent(request, StopHookProcess)) SpeakBlocking(text, request);
        }
        else Speak(text, request);
    }

    // ---- selection capture ----

    // Windows has no X11-style PRIMARY selection, so the standard trick is to borrow the clipboard:
    // save it, press Ctrl+C at the focused app, read it, put the old contents back.
    private static string GetSelection(nint target)
    {
        // NO Clipboard.Clear() here. Clearing (and then restoring) the clipboard on every wiggle
        // makes every app with a clipboard listener - Explorer, the browser, the editor, the RDP
        // client - re-read it and repaint, and when the clipboard is contended the .NET clipboard
        // calls block for a second at a time. That is what made the whole desktop feel like it
        // froze. Instead we watch the clipboard SEQUENCE NUMBER: if it changes, the focused app
        // copied something and we take it.
        string saved = FastClipboardText();
        uint seq0 = Native.GetClipboardSequenceNumber();

        Thread.Sleep(40);
        if (!Native.SendDesktopCopy(target))
        {
            return "";
        }

        string got = "";
        for (int i = 0; i < 25 && got.Length == 0; i++)
        {
            Thread.Sleep(20); // up to ~500ms for the focused app to answer the keystroke
            if (Native.GetClipboardSequenceNumber() != seq0)
            {
                got = FastClipboardText();
            }
        }

        Log($"selection: seq {seq0}->{Native.GetClipboardSequenceNumber()} got={got.Length} chars");

        if (got.Length > 0 && saved.Length > 0 && got != saved)
        {
            SetClipboardText(saved); // put the user's own clipboard back
        }

        return got;
    }

    // Reads CF_UNICODETEXT straight from the clipboard, with a short retry budget. The WinForms
    // Clipboard class blocks for ~1s per call when another app holds the clipboard open; this one
    // gives up after ~100ms instead of stalling the read.
    private static string FastClipboardText()
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (!Native.OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(15);
                continue;
            }

            try
            {
                nint data = Native.GetClipboardData(13); // CF_UNICODETEXT
                if (data == 0)
                {
                    return "";
                }

                nint locked = Native.GlobalLock(data);
                if (locked == 0)
                {
                    return "";
                }

                try
                {
                    // CF_UNICODETEXT is a null-terminated UTF-16 string
                    string s = Marshal.PtrToStringUni(locked) ?? "";
                    return s;
                }
                finally
                {
                    Native.GlobalUnlock(data);
                }
            }
            finally
            {
                Native.CloseClipboard();
            }
        }

        return ""; // someone else is holding the clipboard; carry on
    }

    private static string ClipboardText()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : "";
        }
        catch (ExternalException)
        {
            return ""; // clipboard locked by another process
        }
    }

    // Writes the clipboard back, but only when we actually changed it. Uses the WinForms API
    // (it is the only one that can set CF_UNICODETEXT properly) and never throws.
    private static void SetClipboardText(string s)
    {
        try
        {
            Clipboard.SetText(s);
        }
        catch (Exception)
        {
            // lost the race to restore it; the user keeps whatever the selection was
        }
    }

    // ---- diagnostics: a plain text log next to the app, so a hang can be found after the fact --

    private static readonly object LogGate = new();
    private static string LogPath =>
        Path.Combine(Path.GetTempPath(), "readaloud.log");

    internal static void Log(string message)
    {
        try
        {
            lock (LogGate)
            {
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 512 * 1024)
                {
                    info.Delete();
                }

                File.AppendAllText(
                    LogPath,
                    $"{DateTime.Now:HH:mm:ss.fff} [{Environment.ProcessId}] {message}{Environment.NewLine}");
            }
        }
        catch (Exception)
        {
            // logging must never break anything
        }
    }

    // ---- mouse wiggle ----

    // Feeds per-event horizontal deltas to the SAME WiggleDetector the Linux build uses. There the
    // deltas are raw evdev REL_X counts; here they are screen-pixel deltas, which is close enough
    // for a 15px minimum stroke. UNTESTED: at the very edge of the screen the pointer stops moving,
    // so deltas go to 0 and a wiggle there will not register.
    private static nint MouseHook(int code, nint wParam, nint lParam)
    {
        if (code >= 0 && wParam == Native.WM_MOUSEMOVE && cfg.WiggleEnabled)
        {
            int x = Marshal.ReadInt32(lParam); // MSLLHOOKSTRUCT starts with POINT pt
            bool flip = lastX != int.MinValue
                && Detector.Feed(x - lastX, Environment.TickCount64, cfg.WiggleFlips, cfg.WiggleWindowMs);

            // Wiggling means MOVING the mouse, and people usually do that while holding the left
            // button to drag out a selection. Reading at that moment presses Ctrl+C into an app
            // that is in the middle of a drag, and the mouse-up afterwards can start a
            // drag-and-drop - that is what makes editors and browsers hang or scramble.
            // So: only read when the button is UP.
            bool dragging = (Native.GetAsyncKeyState(Native.VK_LBUTTON) & 0x8000) != 0;

            if (flip && !dragging)
            {
                // NOTHING heavy in here: this callback runs on the UI thread (the one that owns
                // the tray icon and the message loop). Writing a log file or playing a sound
                // from here can stall the whole app, which looks exactly like "Windows hangs".
                // Hand the work to a background thread and log there.
                ReadSelection(true);
            }

            lastX = x;
        }

        return Native.CallNextHookEx(0, code, wParam, lParam);
    }

    // Invisible window that exists only to receive WM_HOTKEY. RegisterHotKey wants a real HWND.
    private sealed class HotkeyWindow : NativeWindow
    {
        private readonly Action onHotkey;

        public HotkeyWindow(Action onHotkey)
        {
            this.onHotkey = onHotkey;
            CreateHandle(new CreateParams());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312) // WM_HOTKEY
            {
                onHotkey();
            }

            base.WndProc(ref m);
        }
    }

    // ---- Claude Code Stop hook ----

    private static string PidFile => Path.Combine(Path.GetTempPath(), "readaloud.pid");

    private static int ClaudeHook()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (cfg.MuteClaude || File.Exists(Path.Combine(home, ".claude", "tts-off")))
        {
            return 0;
        }

        string text = TextUtil.Clean(TextUtil.LastAssistantText(Console.In.ReadToEnd()));
        if (text.Length == 0)
        {
            return 0;
        }

        // This short-lived process IS the voice, so "stop it" means "kill it" — the same pid-file
        // protocol as Linux. ponytail: the Linux build also makes a hook read WAIT politely behind a
        // manual read; that needs cross-process state we do not have here, so a reply simply loses
        // to any newer request instead.
        StopHookProcess();
        try
        {
            File.WriteAllText(PidFile, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }
        catch (IOException)
        {
            // no pid file means only "stop" cannot reach us; still worth speaking
        }

        if (!SapiHasVoice())
        {
            PiperVoice.Speak(text, cfg.Speed);
            return 0;
        }

        try
        {
            Synth.Rate = RateFor(cfg.Speed);
            Synth.Speak(text); // blocking on purpose: the process must outlive the speech
        }
        catch (Exception)
        {
            PiperVoice.Speak(text, cfg.Speed);
        }

        return 0;
    }

    private static void StopHookProcess()
    {
        try
        {
            int pid = int.Parse(File.ReadAllText(PidFile).Trim(), CultureInfo.InvariantCulture);
            using var p = Process.GetProcessById(pid);
            if (p.Id != Environment.ProcessId && p.ProcessName.Contains("ReadAloud", StringComparison.OrdinalIgnoreCase))
            {
                p.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // no previous hook, already exited, or the pid was recycled by something else
        }
    }

    // ---- self check: `ReadAloud.exe --self-check` (Windows only; cannot run on the build machine) ----

    private static bool SelfCheck()
    {
        bool ok = WiggleDetector.SelfCheck(); // the shared detector from ../Wiggle.cs

        void Check(string name, bool pass)
        {
            Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {name}");
            ok &= pass;
        }

        Check("console selection ranges preserve Unicode", ConsoleSelection.JoinSelection(["café 水"]) == "café 水");
        Check("single-row console selection", ConsoleSelection.JoinSelection(["  abc  "]) == "abc");
        Check("multiline console selection", ConsoleSelection.JoinSelection(["one\r\ntwo"]) == "one\r\ntwo");
        Check("no console selection", ConsoleSelection.JoinSelection([]) == ""
            && ConsoleSelection.JoinSelection([""]) == "");
        Check("wiggle debounce only", TooSoon(true, 5, 3, 10) && !TooSoon(false, 5, 3, 10)
            && !TooSoon(true, 2, null, 10) && !TooSoon(true, 13, 3, 10));
        int copyCalls = 0;
        string Copy()
        {
            copyCalls++;
            return "desktop";
        }
        string? Capture(string cls, bool useCopyKey) => ConsoleSelection.Capture(ConsoleSelection.Classify(cls),
            true, useCopyKey, Copy, _ => "terminal", () => "existing");
        Check("no-copy mode reads clipboard without key injection",
            Capture("CASCADIA_HOSTING_WINDOW_CLASS", false) == "existing"
            && Capture("Notepad", false) == "existing" && copyCalls == 0);
        Check("enabled copy mode selects the matching capture method",
            Capture("CASCADIA_HOSTING_WINDOW_CLASS", true) == "terminal"
            && Capture("Notepad", true) == "desktop" && copyCalls == 1);
        using var wave = PopSound.CreateWave();
        using var reader = new BinaryReader(wave);
        Check("PCM pop framing", reader.ReadUInt32() == 0x46464952 && reader.ReadInt32() == wave.Length - 8
            && reader.ReadUInt32() == 0x45564157 && reader.ReadUInt32() == 0x20746D66 && reader.ReadInt32() == 16
            && reader.ReadUInt16() == 1 && reader.ReadUInt16() == 1 && reader.ReadInt32() == 44100
            && reader.ReadInt32() == 88200 && reader.ReadUInt16() == 2 && reader.ReadUInt16() == 16
            && reader.ReadUInt32() == 0x61746164 && reader.ReadInt32() == wave.Length - 44 && wave.Length > 44);

        long old = PiperVoice.Reserve();
        long current = PiperVoice.Reserve();
        int staleActions = 0;
        PiperVoice.PlayCurrent(old, () => staleActions++, () => false, () => staleActions++);
        Check("superseded read cannot start speech", !PiperVoice.IfCurrent(old, () => staleActions++) && staleActions == 0);
        using var started = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        var voice = new Thread(() => PiperVoice.PlayCurrent(current, started.Set, () => true, closed.Set))
        { IsBackground = true };
        voice.Start();
        bool playing = started.Wait(TimeSpan.FromSeconds(10));
        long next = PiperVoice.Reserve();
        bool replacedAfterClose = false;
        PiperVoice.PlayCurrent(next, () => replacedAfterClose = closed.IsSet, () => false, () => { });
        Check("stop then replacement closes first playback", playing && voice.Join(10000) && replacedAfterClose);

        (double Speed, int Want)[] rates = [(0.5, -10), (1.0, 0), (1.5, 2), (2.0, 5), (2.5, 8), (3.0, 10)];
        foreach ((double speed, int want) in rates)
        {
            int got = RateFor(speed);
            bool pass = got == want;
            ok &= pass;
            Console.WriteLine($"{(pass ? "PASS" : "FAIL")} speed={speed} -> SAPI Rate {got}"
                              + (pass ? "" : $" (want {want})"));
        }

        using var ownerStarted = new ManualResetEventSlim();
        using var releaseOwner = new ManualResetEventSlim();
        using var ownerClosed = new ManualResetEventSlim();
        var owner = new Thread(() => PiperVoice.RunCurrent(next, () =>
        {
            ownerStarted.Set();
            releaseOwner.Wait(TimeSpan.FromSeconds(10));
            ownerClosed.Set();
        })) { IsBackground = true };
        owner.Start();
        bool entered = ownerStarted.Wait(TimeSpan.FromSeconds(10));
        bool bounded = !PiperVoice.Shutdown(50, () => { });
        bool admitted = false;
        PiperVoice.RunCurrent(PiperVoice.Reserve(), () => admitted = true);
        releaseOwner.Set();
        bool drained = PiperVoice.Shutdown(10000, () => { });
        Check("shutdown bounds wait, rejects new work and drains owner cleanup",
            entered && bounded && !admitted && drained && ownerClosed.IsSet && owner.Join(10000));
        return ok;
    }

    private static bool ConsoleSelfCheck()
    {
        bool ok = true;

        void Check(string name, bool pass)
        {
            Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {name}");
            ok &= pass;
        }

        const string classic = "ConsoleWindowClass";
        const string terminal = "CASCADIA_HOSTING_WINDOW_CLASS";
        var calls = new List<string>();

        string Record(string call, string result)
        {
            calls.Add(call);
            return result;
        }

        bool Captures(string cls, bool enabled, bool useCopyKey, string? expected, params string[] expectedCalls)
        {
            calls.Clear();
            string? result = ConsoleSelection.Capture(ConsoleSelection.Classify(cls), enabled, useCopyKey,
                () => Record("desktop copy", "desktop"),
                flavor => Record(flavor.ToString(), flavor == ConsoleSelection.Flavor.Classic ? "classic text" : ""),
                () => Record("clipboard", "saved"));
            return result == expected && calls.SequenceEqual(expectedCalls);
        }

        Check("classic console reads its text provider in either copy mode",
            Captures(classic, true, true, "classic text", "Classic")
            && Captures(classic, true, false, "classic text", "Classic"));
        Check("Terminal with an empty selection uses only its text provider",
            Captures(terminal, true, true, "", "Terminal") && Captures("WindowsTerminal", true, true, "", "Terminal"));
        Check("disabled terminal reading bypasses all capture methods",
            Captures(classic, false, true, null) && Captures(terminal, false, false, null));
        Check("ordinary windows keep their configured clipboard behavior",
            Captures("Notepad", false, true, "desktop", "desktop copy")
            && Captures("Notepad", false, false, "saved", "clipboard"));
        Check("a missing class cannot trigger a copy key", Captures("", true, true, ""));
        foreach (string cls in new[] { "mintty", "VirtualConsoleClass" })
        {
            Check($"{cls} reads the clipboard without injecting keys",
                Captures(cls, true, true, "saved", "clipboard")
                && Captures(cls, true, false, "saved", "clipboard")
                && Captures(cls, false, true, null)
                && !ConsoleSelection.CanCopyDesktop(1, 1, cls.ToUpperInvariant()));
        }
        Check("copy guard blocks a focus change and console classes",
            ConsoleSelection.CanCopyDesktop(1, 1, "Notepad")
            && !ConsoleSelection.CanCopyDesktop(1, 2, "Notepad")
            && !ConsoleSelection.CanCopyDesktop(1, 1, "")
            && !ConsoleSelection.CanCopyDesktop(1, 1, "consolewindowclass")
            && !ConsoleSelection.CanCopyDesktop(1, 1, "PseudoConsoleWindow")
            && !ConsoleSelection.CanCopyDesktop(1, 1, terminal)
            && !ConsoleSelection.CanCopyDesktop(1, 1, "WindowsTerminal"));
        Check("Terminal chooses the focused pane or the sole visible pane",
            ConsoleSelection.ChoosePane(3, i => i == 1) == 1
            && ConsoleSelection.ChoosePane(1, _ => false) == 0);
        Check("Terminal skips absent or ambiguous panes",
            ConsoleSelection.ChoosePane(0, _ => false) == -1
            && ConsoleSelection.ChoosePane(2, _ => false) == -1);
        Check("multiple selection ranges are separated and empty ranges are ignored",
            ConsoleSelection.JoinSelection(["first", "", "second"]) == "first" + Environment.NewLine + "second");
        return ok;
    }
}

// Copied from the Linux Program.cs rather than shared: both are local functions inside its
// top-level statements, so <Compile Include> would drag the whole Linux entry point along.
internal static class TextUtil
{
    public static string Clean(string s)
    {
        // make markdown and code listenable instead of torture
        s = Regex.Replace(s, @"```.*?```", " code block. ", RegexOptions.Singleline);
        s = Regex.Replace(s, @"`([^`]*)`", "$1");
        s = Regex.Replace(s, @"\[([^\]]*)\]\([^)]*\)", "$1"); // [text](url) -> text
        s = Regex.Replace(s, @"https?://\S+", " link ");
        s = Regex.Replace(s, @"[#*_>|~]", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    // Claude Code hook JSON -> transcript path -> last assistant message text
    public static string LastAssistantText(string hookJson)
    {
        try
        {
            using JsonDocument hook = JsonDocument.Parse(hookJson);
            string? path = hook.RootElement.TryGetProperty("transcript_path", out JsonElement tp) ? tp.GetString() : null;
            if (path is null || !File.Exists(path))
            {
                return "";
            }

            string last = "";
            foreach (string line in File.ReadLines(path))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("type", out JsonElement t) && t.GetString() == "assistant"
                        && !(root.TryGetProperty("isSidechain", out JsonElement sc) && sc.ValueKind == JsonValueKind.True)
                        && root.TryGetProperty("message", out JsonElement msg)
                        && msg.TryGetProperty("content", out JsonElement content)
                        && content.ValueKind == JsonValueKind.Array)
                    {
                        string joined = string.Join(" ",
                            content.EnumerateArray()
                                .Where(c => c.TryGetProperty("type", out JsonElement ct) && ct.GetString() == "text")
                                .Select(c => c.GetProperty("text").GetString() ?? ""));
                        if (!string.IsNullOrWhiteSpace(joined))
                        {
                            last = joined;
                        }
                    }
                }
                catch (JsonException)
                {
                    // partial/foreign line in the transcript, skip it
                }
            }

            return last;
        }
        catch (Exception)
        {
            return "";
        }
    }
}

// win32 bits. Only what is actually used — no wrapper library, no interop package.
internal static class Native
{
    public const int WH_MOUSE_LL = 14;
    public const nint WM_MOUSEMOVE = 0x0200;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000; // holding the hotkey must not machine-gun reads
    public const ushort VK_SHIFT = 0x10;
    public const ushort VK_CONTROL = 0x11;
    public const ushort VK_MENU = 0x12;
    public const ushort VK_LWIN = 0x5B;
    public const ushort VK_RWIN = 0x5C;
    public const ushort VK_C = 0x43;
    public const ushort VK_LBUTTON = 0x01;
    public const uint VK_S = 0x53;
    public delegate nint HookProc(int code, nint wParam, nint lParam);

    public static bool SendDesktopCopy(nint target)
    {
        INPUT[] inputs =
        [
            Key(VK_LWIN, up: true), Key(VK_RWIN, up: true), Key(VK_MENU, up: true), Key(VK_SHIFT, up: true),
            Key(VK_CONTROL, up: false), Key(VK_C, up: false), Key(VK_C, up: true), Key(VK_CONTROL, up: true),
        ];
        int size = Marshal.SizeOf<INPUT>();
        nint foreground = GetForegroundWindow();
        return ConsoleSelection.CanCopyDesktop(target, foreground, ClassName(foreground))
            && GetForegroundWindow() == target
            && SendInput((uint)inputs.Length, inputs, size) == inputs.Length;
    }

    private static INPUT Key(ushort vk, bool up) => new()
    {
        type = 1,
        ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? 2u : 0u },
    };

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern nint SetWindowsHookEx(int idHook, HookProc lpfn, nint hMod, uint threadId);

    [DllImport("user32.dll")]
    public static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    public static extern nint CallNextHookEx(nint hhk, int code, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint GetModuleHandle(string? name);

    [DllImport("kernel32.dll")]
    public static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    public static extern bool FreeConsole();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern nint GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    [DllImport("kernel32.dll")]
    public static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll")]
    public static extern bool GlobalUnlock(nint hMem);

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    /// <summary>The window class of a handle, e.g. "ConsoleWindowClass".</summary>
    public static string ClassName(nint hwnd)
    {
        if (hwnd == 0)
        {
            return "";
        }

        var sb = new StringBuilder(256);
        int n = GetClassName(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : "";
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    // INPUT is 40 bytes on x64: 4 type + 4 padding + a 32-byte union whose largest member is
    // MOUSEINPUT. Declaring the size beats declaring a MOUSEINPUT we never touch. win-x64 only,
    // which is exactly what the csproj publishes.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT
    {
        [FieldOffset(0)]
        public uint type;

        [FieldOffset(8)]
        public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }
}
#endif
