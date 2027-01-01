using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

// ReadAloud — speak the current text selection, stdin, or Claude's last reply.
//
// Usage:
//   ReadAloud                speak the currently selected text (press again to interrupt)
//   ReadAloud --stdin        speak text piped in
//   ReadAloud --claude-hook  Claude Code Stop hook mode: reads the hook JSON on stdin,
//                            finds the transcript, speaks Claude's last reply
//   ReadAloud --wav file     speak stdin into a WAV file instead of the speakers
//   ReadAloud --check        is everything ready? times the voice too
//   ReadAloud --init-settings  create or tidy settings.json, print the shortcut
//   ReadAloud --self-check   logic tests, no sound
//   select nothing + run = stop talking
//   touch ~/.claude/tts-off  = mute the Claude hook (rm the file to unmute)
//
// Knobs (speed, pitch, voice, MuteClaude) live in ~/.config/readaloud/settings.json —
// see Settings.cs. The tray writes it, every run reads it fresh.

if (args.Contains("--tray"))
{
    Tray.Run();
    return;
}

if (args.Contains("--stop"))
{
    StopPrevious(isHook: false); // manual stop kills whatever is playing
    ForgetLastRead();
    SpeakStatus.Clear();
    return;
}

if (args.Contains("--self-check"))
{
    Environment.Exit(SelfCheck.Run() ? 0 : 1);
}

var settings = Settings.Load();

if (args.Contains("--init-settings"))
{
    settings.Save();
    Console.WriteLine(settings.Shortcut);
    return;
}

if (args.Contains("--check"))
{
    bool ready = LocalVoice.Installed(settings) && Sh.Has("ffplay");
    Console.WriteLine("voice:   " + LocalVoice.StatusLine(settings) + "  (" + LocalVoice.Dir + ")");
    Console.WriteLine("ffplay:  " + (Sh.Has("ffplay") ? "ready" : "missing"));
    if (LocalVoice.Installed(settings))
    {
        string probe = Path.GetTempFileName();
        var clock = Stopwatch.StartNew();
        double seconds = LocalVoice.Write("Every word is spoken on this computer.", probe, settings);
        Console.WriteLine($"speed:   {seconds:0.0} s of speech made in {clock.ElapsedMilliseconds} ms, loading included");
        File.Delete(probe);
    }

    string live = SpeakStatus.CurrentDetail();
    if (live.Length > 0)
    {
        Console.WriteLine("live:    " + live);
    }

    Environment.Exit(ready ? 0 : 1);
}

if (args.Contains("--wav"))
{
    int at = Array.IndexOf(args, "--wav");
    if (at + 1 >= args.Length)
    {
        Console.Error.WriteLine("usage: ReadAloud --wav out.wav < text");
        Environment.Exit(2);
    }

    double length = LocalVoice.Write(Clean(Console.In.ReadToEnd()), args[at + 1], settings);
    Console.WriteLine($"{length:0.0} s of speech in {args[at + 1]}");
    return;
}

string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
bool isHook = args.Contains("--claude-hook");
bool isWiggle = args.Contains("--wiggle"); // coarse gesture: may stop, may read, never surprises

string text;
if (isHook)
{
    if (settings.MuteClaude || File.Exists(Path.Combine(home, ".claude", "tts-off")))
    {
        return;
    }
    text = LastAssistantText(Console.In.ReadToEnd());
}
else if (args.Contains("--stdin"))
{
    text = Console.In.ReadToEnd();
}
else
{
    text = GetSelection();
}

// Wiggle while something is already talking = stop only (don't restart the same line).
// Clear last-read so the *next* wiggle on that selection plays again instead of
// looking "broken" — SameAsLastRead used to swallow that second gesture.
if (isWiggle && IsSpeaking())
{
    StopPrevious(isHook: false);
    ForgetLastRead();
    SpeakStatus.Clear();
    return;
}

StopPrevious(isHook); // manual use interrupts anything; hook mode waits its turn behind a manual read

text = Clean(text);
if (string.IsNullOrWhiteSpace(text))
{
    return; // nothing to say: we just silenced the old speech, done
}

// Same selection plays again on purpose (select-again, shortcut, or idle wiggle).
// Accidental double-fire is handled by the wiggle detector's 1.5s cooldown, not by
// forever-blocking the last hash — that felt like the app was broken.

RememberLastRead(text);
File.WriteAllText(PidFile(), $"{Environment.ProcessId} {(isHook ? "hook" : "manual")}");

Environment.ExitCode = LocalVoice.Speak(text, settings) ? 0 : 1;

static string PidFile() => Path.Combine(Path.GetTempPath(), "readaloud.pid");

static bool IsSpeaking()
{
    try
    {
        string[] parts = File.ReadAllText(PidFile()).Trim().Split(' ');
        int pid = int.Parse(parts[0]);
        var p = Process.GetProcessById(pid);
        if (p.HasExited)
        {
            return false;
        }

        // published binary is "ReadAloud"; be loose — a recycled pid of something else
        // is rare and StopPrevious is still guarded the same way
        string name = p.ProcessName;
        return name.Contains("ReadAloud", StringComparison.OrdinalIgnoreCase)
               || name.Contains("readaloud", StringComparison.OrdinalIgnoreCase);
    }
    catch (Exception)
    {
        return false; // no pidfile, dead pid, or pid reused by something else
    }
}

static string LastReadFile() => Path.Combine(Path.GetTempPath(), "readaloud.last");

static void RememberLastRead(string text)
{
    try
    {
        File.WriteAllText(LastReadFile(), Hash(text));
    }
    catch (Exception)
    {
    }
}

static void ForgetLastRead()
{
    try
    {
        if (File.Exists(LastReadFile()))
        {
            File.Delete(LastReadFile());
        }
    }
    catch (Exception)
    {
    }
}

// stable across processes (string.GetHashCode is randomized per run)
static string Hash(string s) =>
    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)));

static void StopPrevious(bool isHook)
{
    try
    {
        string[] parts = File.ReadAllText(PidFile()).Trim().Split(' ');
        int pid = int.Parse(parts[0]);
        string mode = parts.Length > 1 ? parts[1] : "manual";
        var p = Process.GetProcessById(pid);
        if (p.ProcessName.Contains("ReadAloud"))
        {
            if (isHook && mode == "manual")
            {
                // a human asked for that read — never talk over it, wait for it to finish
                while (!p.HasExited)
                {
                    Thread.Sleep(200);
                }
            }
            else
            {
                p.Kill(entireProcessTree: true); // takes the running ffplay down with it
            }
        }
    }
    catch (Exception)
    {
        // no previous instance, already dead, or pid was reused by something else
    }
}

// Claude Code hook JSON -> transcript path -> last assistant message text
static string LastAssistantText(string hookJson)
{
    try
    {
        using var hook = JsonDocument.Parse(hookJson);
        string? path = hook.RootElement.TryGetProperty("transcript_path", out var tp) ? tp.GetString() : null;
        if (path is null || !File.Exists(path))
        {
            return "";
        }

        string last = "";
        foreach (string line in File.ReadLines(path))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var t) && t.GetString() == "assistant"
                    && !(root.TryGetProperty("isSidechain", out var sc) && sc.ValueKind == JsonValueKind.True)
                    && root.TryGetProperty("message", out var msg)
                    && msg.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.Array)
                {
                    string joined = string.Join(" ",
                        content.EnumerateArray()
                            .Where(c => c.TryGetProperty("type", out var ct) && ct.GetString() == "text")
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

static string GetSelection()
{
    // wl-paste covers native Wayland apps, xclip covers X11/XWayland apps. First one that answers wins.
    var sources = new (string Cmd, string Args)[]
    {
        ("wl-paste", "--primary --no-newline"),
        ("xclip", "-o -selection primary"),
    };

    foreach (var (cmd, cmdArgs) in sources)
    {
        try
        {
            var psi = new ProcessStartInfo(cmd, cmdArgs)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                return output;
            }
        }
        catch (Exception)
        {
            // tool not installed, try the next one
        }
    }

    return "";
}

static string Clean(string s)
{
    // make markdown and code listenable instead of torture
    s = Regex.Replace(s, @"```.*?```", " code block. ", RegexOptions.Singleline);
    s = Regex.Replace(s, @"`([^`]*)`", "$1");
    s = Regex.Replace(s, @"\[([^\]]*)\]\([^)]*\)", "$1"); // [text](url) -> text
    s = Regex.Replace(s, @"https?://\S+", " link ");
    s = Regex.Replace(s, @"[#*_>|~]", " ");
    return Regex.Replace(s, @"\s+", " ").Trim();
}
