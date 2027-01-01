using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Needle;

// The one voice: Mesm-TTS v5.9, run in this process by needle-cs (the git submodule).
// Nothing here touches the network. install.sh downloads the voice files once, checks their
// SHA-256, and from then on selected text never leaves the computer.
public static class LocalVoice
{
    public static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "readaloud", "mesm");

    private static string LexiconPath => Path.Combine(Dir, "web", "v5", "frontend", "us_neon.plx3");

    private static string ModelPath(Settings s) => Path.Combine(Dir, "web", "v5", "models",
        s.Voice == "heart-turbo" ? "v59_turbo.pdn5" : "v59_hq.pdn5");

    public static string Label(Settings s) => s.Voice == "heart-turbo" ? "Heart Turbo" : "Heart";

    public static bool Installed(Settings s) => File.Exists(ModelPath(s)) && File.Exists(LexiconPath);

    public static string StatusLine(Settings s) => Installed(s)
        ? Label(s) + " voice (local)"
        : "Voice files missing — run install.sh";

    // Reads the text aloud, one chunk at a time. Returns false if it could not be read.
    public static bool Speak(string text, Settings s)
    {
        if (!Installed(s))
        {
            SpeakStatus.Alert(StatusLine(s));
            return false;
        }

        try
        {
            using var synth = new Synth(s);
            var chunks = TextChunks.Split(text).ToList();
            Task<float[]>? next = null;
            try
            {
                for (int i = 0; i < chunks.Count; i++)
                {
                    float[] pcm = next?.GetAwaiter().GetResult() ?? synth.Say(chunks[i]);
                    string? ahead = i + 1 < chunks.Count ? chunks[i + 1] : null;
                    next = ahead is null ? null : Task.Run(() => synth.Say(ahead));

                    // re-read the settings per chunk so a tray click on Speed or Pitch lands at the
                    // next sentence, even in the middle of a long read
                    Settings live = Settings.Load();
                    SpeakStatus.Set("play", chunks.Count == 1
                        ? $"{Label(s)} · playing"
                        : $"{Label(s)} · playing {i + 1}/{chunks.Count}", 10_000);
                    Player.Play(pcm, live.Speed, live.Pitch);
                }
            }
            finally
            {
                next?.ContinueWith(_ => { }).Wait(); // never free the voice under a running synth
            }

            SpeakStatus.Clear();
            return true;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"voice failed: {e}");
            SpeakStatus.Alert("Voice failed: " + e.Message);
            return false;
        }
    }

    // Same voice, natural speed, into a WAV file instead of the speakers.
    public static double Write(string text, string path, Settings s)
    {
        using var synth = new Synth(s);
        var pcm = new List<float>();
        foreach (string chunk in TextChunks.Split(text))
        {
            pcm.AddRange(synth.Say(chunk));
        }

        Wav.Write(path, pcm.ToArray(), MesmModel.SampleRate);
        return pcm.Count / (double)MesmModel.SampleRate;
    }

    private sealed class Synth : IDisposable
    {
        private readonly Plx3Lexicon lexicon;
        private readonly MesmModel model;
        private readonly MesmStream stream;

        public Synth(Settings s)
        {
            lexicon = Plx3Lexicon.Load(LexiconPath);
            model = MesmModel.Load(ModelPath(s));
            stream = new MesmStream(model);
        }

        public float[] Say(string text)
        {
            string phonemes = lexicon.Phonemize(text);
            return phonemes.Length == 0 ? [] : stream.Synthesize(MesmTokenizer.Encode(phonemes));
        }

        public void Dispose()
        {
            stream.Dispose();
            model.Dispose();
        }
    }
}

// Raw samples into ffplay, which also does tempo and pitch.
public static class Player
{
    public static void Play(float[] pcm, double speed, double pitch)
    {
        if (pcm.Length == 0)
        {
            return;
        }

        var psi = new ProcessStartInfo("ffplay") { RedirectStandardInput = true };
        string filter = Filter(speed, pitch);
        string[] args =
        [
            "-nodisp", "-autoexit", "-loglevel", "error",
            .. filter.Length == 0 ? Array.Empty<string>() : ["-af", filter],
            "-f", "f32le", "-ar", MesmModel.SampleRate.ToString(CultureInfo.InvariantCulture),
            "-ch_layout", "mono", "-i", "pipe:0",
        ];
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        try
        {
            p.StandardInput.BaseStream.Write(MemoryMarshal.AsBytes(pcm.AsSpan()));
            p.StandardInput.Close();
        }
        catch (IOException)
        {
            // ffplay quit before it had everything; the exit code below says whether that is a problem
        }

        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffplay exited with {p.ExitCode}");
        }
    }

    // ffplay -af chain; empty string = play the samples untouched.
    // atempo only accepts 0.5..2.0 per stage, so anything bigger is a chain of stages.
    // Pitch shifts by resampling (asetrate), which drags tempo along with it, so the tempo
    // chain divides that back out: net tempo = speed, net pitch = pitch.
    public static string Filter(double speed, double pitch)
    {
        bool shift = Math.Abs(pitch - 1.0) > 0.001;
        var parts = new List<string>();
        if (shift)
        {
            parts.Add($"asetrate={(int)Math.Round(MesmModel.SampleRate * pitch)}");
        }

        parts.AddRange(Atempo(shift ? speed / pitch : speed));
        if (shift)
        {
            parts.Add($"aresample={MesmModel.SampleRate}");
        }

        return string.Join(",", parts);
    }

    private static IEnumerable<string> Atempo(double f)
    {
        while (f > 2.0)
        {
            yield return "atempo=2.0";
            f /= 2.0;
        }

        while (f < 0.5)
        {
            yield return "atempo=0.5";
            f /= 0.5;
        }

        if (Math.Abs(f - 1.0) > 0.001)
        {
            yield return "atempo=" + f.ToString("0.0###", CultureInfo.InvariantCulture);
        }
    }
}

// `ReadAloud --self-check`: the pure logic, no sound and no voice files needed.
internal static class SelfCheck
{
    public static bool Run()
    {
        bool ok = true;
        void Check(string name, string got, string want)
        {
            bool pass = got == want;
            ok &= pass;
            Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {name}" + (pass ? "" : $": got \"{got}\", want \"{want}\""));
        }

        Check("speed 0.75", Player.Filter(0.75, 1.0), "atempo=0.75");
        Check("speed 1.0", Player.Filter(1.0, 1.0), "");
        Check("speed 2.0", Player.Filter(2.0, 1.0), "atempo=2.0");
        Check("speed 2.5", Player.Filter(2.5, 1.0), "atempo=2.0,atempo=1.25");
        Check("speed 3.0", Player.Filter(3.0, 1.0), "atempo=2.0,atempo=1.5");
        Check("speed 0.25", Player.Filter(0.25, 1.0), "atempo=0.5,atempo=0.5");
        Check("speed 2.5 pitch 1.2", Player.Filter(2.5, 1.2), "asetrate=28800,atempo=2.0,atempo=1.0417,aresample=24000");

        string Split(string s, int max) => string.Join("|", TextChunks.Split(s, max));
        Check("short sentences share a chunk", Split("One. Two. Three.", 180), "One. Two. Three.");
        Check("a full chunk breaks at a sentence", Split("One two. Three four.", 12), "One two.|Three four.");
        Check("a long sentence breaks at a space", Split("alpha beta gamma delta", 12), "alpha beta|gamma delta");
        Check("a word longer than a chunk is cut", Split("abcdefghij", 4), "abcd|efgh|ij");
        return ok & WiggleDetector.SelfCheck();
    }
}

// Sentences, grouped so that short ones flow together and long ones break between words.
internal static class TextChunks
{
    public static IEnumerable<string> Split(string s, int max = 180)
    {
        string cur = "";
        foreach (string part in Regex.Split(s, @"(?<=[.!?;:])\s+"))
        {
            string p = part;
            while (p.Length > max)
            {
                if (cur.Length > 0) { yield return cur; cur = ""; }
                int cut = p.LastIndexOf(' ', max);
                yield return cut > 0 ? p[..cut] : p[..max];
                p = cut > 0 ? p[(cut + 1)..] : p[max..];
            }
            if (cur.Length + p.Length + 1 > max)
            {
                if (cur.Length > 0) yield return cur;
                cur = p;
            }
            else
            {
                cur = cur.Length == 0 ? p : cur + " " + p;
            }
        }
        if (cur.Length > 0)
        {
            yield return cur;
        }
    }
}

internal static class Sh
{
    public static void Run(string cmd, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(cmd);
            foreach (string a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var p = Process.Start(psi);
            p?.WaitForExit();
        }
        catch (Exception)
        {
            // tool missing, ignore
        }
    }

    public static bool Has(string cmd) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
        .Any(d => d.Length > 0 && File.Exists(Path.Combine(d, cmd)));
}
