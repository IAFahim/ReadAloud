using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

// Speech engines. Program.cs picks one from Settings.Engine and falls back to spd when it goes quiet.
public interface ISpeechEngine
{
    // true = the text came out (possibly partly via a fallback); false = nothing was spoken at all
    bool Speak(string text, Settings s);
}

// Engine whose first chunk takes seconds to arrive (cloud neural TTS: ~2s HeyGen,
// ~4s MiMo). Hybrid pairs it with an ILeadInEngine so long reads open instantly
// instead of dead air, and the cloud engines back each other up mid-read.
public interface ISlowStartEngine : ISpeechEngine
{
    // stable health-file key ("heygen", "mimo")
    string EngineId { get; }
    double FirstChunkLatencySeconds { get; }
    // false = hybrid skips straight to the lead for the whole read (no key, quota out…)
    bool IsUsable(Settings s);
    // Start synthesizing chunks[start..start+count) NOW, in parallel with the lead's
    // playback. Opaque handle — the engine decides what it stashes; null = nothing warmed.
    object? Prewarm(IList<string> chunks, int start, int count, Settings s);
    // Speak chunks[start..], consuming a handle from Prewarm. Returns how many chunks
    // actually played — a backup engine resumes at start + that. Nothing here falls
    // back itself: cascading (and the offline last resort) is the Hybrid's job.
    int SpeakFrom(IList<string> chunks, int start, Settings s, object? warm);
}

// Engine cheap enough to have audio playing in under a second — the hybrid's opener.
public interface ILeadInEngine : ISpeechEngine
{
    // Play chunks[0..take). Returns how many actually played; -1 = the first chunk never
    // arrived (nothing heard, caller falls back). Failing mid-lead hands the lead
    // remainder to the offline voice rather than dropping it.
    int SpeakLead(IList<string> chunks, int take, Settings s);
}

// Circuit breaker for the cloud voices: a promo ending, an expired key, or a busy free
// pool makes an engine fail on every call. After 3 consecutive failed reads it sits
// out 30 minutes (the cascade skips it entirely — no wasted prewarm latency), then
// gets one quiet retry; failing again re-benches it. Any success clears the streak.
// Lives in health.json so a voice that died yesterday doesn't stall today's first read.
internal static class EngineHealth
{
    private sealed record Entry(int Fails, string? CoolUntil);

    private static string FilePath =>
        Path.Combine(Settings.Dir, "health.json");

    private static readonly object Lock = new();

    public static bool CoolingDown(string id)
    {
        lock (Lock)
        {
            Entry? e = Load().GetValueOrDefault(id);
            return e?.CoolUntil != null
                   && DateTime.TryParse(e.CoolUntil, CultureInfo.InvariantCulture,
                       DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                       out var until)
                   && until > DateTime.UtcNow;
        }
    }

    public static void RecordFailure(string id)
    {
        lock (Lock)
        {
            var d = Load();
            Entry e = d.GetValueOrDefault(id, new Entry(0, null));
            int fails = e.Fails + 1;
            string? cool = fails >= 3
                ? DateTime.UtcNow.AddMinutes(30).ToString("o", CultureInfo.InvariantCulture)
                : e.CoolUntil;
            d[id] = new Entry(fails, cool);
            Save(d);
        }
    }

    public static void RecordSuccess(string id)
    {
        lock (Lock)
        {
            var d = Load();
            if (d.ContainsKey(id) && d[id].Fails == 0 && d[id].CoolUntil == null)
            {
                return; // already clean: skip the rewrite
            }

            d[id] = new Entry(0, null);
            Save(d);
        }
    }

    private static Dictionary<string, Entry> Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(FilePath))
                   ?? new Dictionary<string, Entry>();
        }
        catch (Exception)
        {
            return new Dictionary<string, Entry>(); // missing or corrupt: everyone healthy
        }
    }

    private static void Save(Dictionary<string, Entry> d)
    {
        try
        {
            Directory.CreateDirectory(Settings.Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // unwritable state must never break a read
        }
    }
}

// The hybrid hand-off, in three parts:
//
//   [lead engine: opening chunks play NOW] → [primary: prewarmed chunks, ready] → [primary: streams the rest]
//
// Redundant by design: the cloud engines form a cascade in preference order (chosen
// engine first). When one dies mid-read the next picks up at the exact chunk — the
// listener just hears the voice change — and the offline robot is always the last
// resort. Short reads (over before the slow engine would even speak) skip the clouds
// entirely. Any engine can join: implement ISlowStartEngine (primary) or
// ILeadInEngine (opener), and Hybrid picks it up.
internal static class Hybrid
{
    private static readonly ILeadInEngine[] Leads = [new GoogleEngine()];

    // cloud slow-start voices, preference order — each backs the others up
    private static readonly ISlowStartEngine[] Clouds = [new HeygenEngine(), new MimoEngine()];

    public static bool UsesLeadIn(ISpeechEngine primary) =>
        primary is ISlowStartEngine && FindLead(primary) != null;

    public static bool Speak(ISpeechEngine primary, string text, Settings s)
    {
        ILeadInEngine lead = FindLead(primary)!;
        var chunks = TextChunks.Split(text).ToList();
        if (chunks.Count == 0)
        {
            return true;
        }

        List<ISlowStartEngine> cascade = Cascade(primary, s);
        if (cascade.Count == 0)
        {
            return lead.Speak(text, s); // its own offline chain still applies
        }

        // would the whole read be over before the first engine's initial chunk (+ margin)?
        if (EstimatedSeconds(chunks, s.Speed) <= cascade[0].FirstChunkLatencySeconds + 5)
        {
            return lead.Speak(text, s);
        }

        int take = LeadCount(chunks, cascade[0].FirstChunkLatencySeconds, s.Speed);

        // fire the first engine's synths NOW — they land while the lead is still playing
        object? warm = cascade[0].Prewarm(chunks, take, 3, s);
        int played = lead.SpeakLead(chunks, take, s);
        int from = played < 0 ? 0 : take; // lead dead before a sound: cascade from the top
        bool heard = played >= 0;

        // one voice at a time; on failure the next starts at the same chunk
        for (int k = 0; k < cascade.Count && from < chunks.Count; k++)
        {
            ISlowStartEngine engine = cascade[k];
            object? w = k == 0 ? warm : engine.Prewarm(chunks, from, 2, s);
            int spoke = engine.SpeakFrom(chunks, from, s, w);
            heard |= spoke > 0;
            if (spoke >= chunks.Count - from)
            {
                EngineHealth.RecordSuccess(engine.EngineId);
                return true;
            }

            EngineHealth.RecordFailure(engine.EngineId);
            from += Math.Max(spoke, 0);
        }

        if (from < chunks.Count)
        {
            SpeakStatus.Alert(heard ? "Cloud voices failed — finishing offline" : "Cloud voices failed — reading offline");
            new SpdEngine().Speak(string.Join(" ", chunks.Skip(from)), s);
        }

        return heard;
    }

    // chosen engine first, the other cloud voices behind it — skipping engines with no
    // key and ones the circuit breaker has benched. If EVERYTHING is benched, try them
    // anyway: a read beats silence.
    private static List<ISlowStartEngine> Cascade(ISpeechEngine primary, Settings s)
    {
        var all = new List<ISlowStartEngine>();
        if (primary is ISlowStartEngine p && p.IsUsable(s))
        {
            all.Add(p);
        }

        foreach (ISlowStartEngine c in Clouds)
        {
            // identity by EngineId: Program.cs hands us a fresh instance, Clouds holds another
            if (!all.Any(e => e.EngineId == c.EngineId) && c.IsUsable(s))
            {
                all.Add(c);
            }
        }

        var healthy = all.Where(e => !EngineHealth.CoolingDown(e.EngineId)).ToList();
        return healthy.Count > 0 ? healthy : all;
    }

    private static ILeadInEngine? FindLead(ISpeechEngine primary) =>
        Leads.FirstOrDefault(l => !ReferenceEquals(l, primary));

    // fetches to keep in flight so synthesis throughput beats playback: at speed v a
    // chunk plays ~len/(15·v) seconds but takes latencySec to synth. depth 3 means a
    // chunk lands every ~latencySec/3 — headroom at any speed. Capped at 4 to stay
    // polite to free endpoints (100 req/min).
    internal static int WindowDepth(IList<string> chunks, int start, double speed, double latencySec)
    {
        double perSec = 15.0 * Math.Clamp(speed, 0.5, 3.0);
        int remaining = chunks.Count - start;
        double playSec = remaining > 0
            ? chunks.Skip(start).Sum(c => c.Length) / remaining / perSec
            : 1.0;
        return Math.Clamp((int)Math.Ceiling(latencySec / Math.Max(playSec, 0.5)) + 1, 2, 4);
    }

    // ~15 chars/sec is a comfortable English TTS pace; playback speed scales it.
    private static double EstimatedSeconds(IList<string> chunks, double speed) =>
        chunks.Sum(c => c.Length) / (15.0 * Math.Clamp(speed, 0.5, 3.0));

    // enough opening chunks that the lead probably still plays when the primary's first
    // chunk lands (latency + margin) — but always leave the primary at least one chunk,
    // else there is no handoff and the lead may as well read everything
    private static int LeadCount(IList<string> chunks, double latencySec, double speed)
    {
        double perSec = 15.0 * Math.Clamp(speed, 0.5, 3.0);
        double need = latencySec + 1.5;
        double t = 0;
        int n = 0;
        foreach (string c in chunks)
        {
            t += c.Length / perSec;
            n++;
            if (t >= need)
            {
                break;
            }
        }

        return Math.Min(n, Math.Max(1, chunks.Count - 1));
    }
}

// Free Google Translate voice: one MP3 per sentence chunk, played by ffplay. Needs internet.
// Sub-second first chunk makes it the hybrid's opener (ILeadInEngine).
public sealed class GoogleEngine : ISpeechEngine, ILeadInEngine
{
    private const int SampleRate = 24000; // translate_tts always returns 24 kHz MP3

    public bool Speak(string text, Settings s)
    {
        var chunks = TextChunks.Split(text).ToList();
        if (chunks.Count == 0)
        {
            return true;
        }

        return SpeakLead(chunks, chunks.Count, s) >= 0;
    }

    public int SpeakLead(IList<string> chunks, int take, Settings s)
    {
        bool opening = take < chunks.Count; // hybrid lead: opener for the next engine, not the whole read
        int total = take;

        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        http.Timeout = TimeSpan.FromSeconds(10);

        string Label(int i) => opening
            ? $"Google · opening {i + 1}/{total}…"
            : total == 1 ? "Google · fetching…" : $"Google · fetching {i + 1}/{total}…";

        SpeakStatus.Set("fetch", Label(0), 6_000);

        Task<byte[]>? next = Fetch(http, chunks[0], s.GoogleLang);
        for (int i = 0; i < take; i++)
        {
            byte[] mp3;
            try
            {
                mp3 = next!.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // offline or rate-limited mid-read: NEVER drop the rest — the offline voice finishes it
                if (i == 0)
                {
                    SpeakStatus.Alert("Google voice unreachable");
                    return -1; // nothing spoken yet: the caller picks up the whole text
                }

                SpeakStatus.Alert($"Google failed at {i + 1}/{total} — finishing offline");
                new SpdEngine().Speak(string.Join(" ", chunks.Skip(i).Take(total - i)), s);
                return i;
            }

            // prefetch while this plays — but never past the lead range
            next = i + 1 < total ? Fetch(http, chunks[i + 1], s.GoogleLang) : null;

            string f = Path.Combine(Path.GetTempPath(), $"readaloud-{i}.mp3");
            File.WriteAllBytes(f, mp3);

            // re-read speed/pitch per chunk so a tray click lands at the NEXT sentence,
            // even in the middle of a long read — not on some future read
            Settings live = Settings.Load();
            string filter = Filter(live.Speed, live.Pitch);
            SpeakStatus.Set("play",
                opening ? $"Google · opening {i + 1}/{total}" : total == 1 ? "Google · playing" : $"Google · playing {i + 1}/{total}",
                10_000);
            string[] play = ["-nodisp", "-autoexit", "-loglevel", "quiet", f];
            Sh.Run("ffplay", filter.Length == 0 ? play : ["-af", filter, .. play]);
            try { File.Delete(f); } catch (Exception) { }
        }

        SpeakStatus.Clear();
        return total;
    }

    // ffplay -af chain; empty string = play the file untouched.
    // atempo only accepts 0.5..2.0 per stage, so anything bigger is a chain of stages.
    // Pitch shifts by resampling (asetrate), which drags tempo along with it, so the tempo
    // chain divides that back out: net tempo = speed, net pitch = pitch.
    // sampleRate must match the file — asetrate on the wrong rate detunes the read.
    public static string Filter(double speed, double pitch, int sampleRate = SampleRate)
    {
        bool shift = Math.Abs(pitch - 1.0) > 0.001;
        var parts = new List<string>();
        if (shift)
        {
            parts.Add($"asetrate={(int)Math.Round(sampleRate * pitch)}");
        }

        parts.AddRange(Atempo(shift ? speed / pitch : speed));
        if (shift)
        {
            parts.Add($"aresample={sampleRate}");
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

    // `ReadAloud --print-filter` runs this; returns false if the chain builder drifted.
    public static bool SelfCheck()
    {
        (double Speed, double Pitch, string Want)[] cases =
        [
            (0.75, 1.0, "atempo=0.75"),
            (1.0, 1.0, ""),
            (2.0, 1.0, "atempo=2.0"),
            (2.5, 1.0, "atempo=2.0,atempo=1.25"),
            (3.0, 1.0, "atempo=2.0,atempo=1.5"),
            (0.25, 1.0, "atempo=0.5,atempo=0.5"),
            (2.5, 1.2, "asetrate=28800,atempo=2.0,atempo=1.0417,aresample=24000"),
        ];

        bool ok = true;
        foreach (var (speed, pitch, want) in cases)
        {
            string got = Filter(speed, pitch);
            bool pass = got == want;
            ok &= pass;
            Console.WriteLine($"{(pass ? "PASS" : "FAIL")} speed={speed} pitch={pitch} -> \"{got}\""
                              + (pass ? "" : $" (want \"{want}\")"));
        }

        // same speed knob, offline engine: spd-say -r
        (double Speed, int SpdRate, int Want)[] rates =
        [
            (0.5, 0, -100),
            (1.0, 0, 0),
            (1.0, 30, 30),
            (2.5, 0, 75),
            (3.0, 0, 100),
            (0.75, 20, -40),
        ];

        foreach (var (speed, spdRate, want) in rates)
        {
            int got = SpdEngine.Rate(new Settings { Speed = speed, SpdRate = spdRate });
            bool pass = got == want;
            ok &= pass;
            Console.WriteLine($"{(pass ? "PASS" : "FAIL")} speed={speed} SpdRate={spdRate} -> spd -r {got}"
                              + (pass ? "" : $" (want {want})"));
        }

        return ok;
    }

    private static Task<byte[]> Fetch(HttpClient http, string chunk, string lang) =>
        http.GetByteArrayAsync("https://translate.google.com/translate_tts?ie=UTF-8&client=tw-ob"
                               + $"&tl={lang}&q={Uri.EscapeDataString(chunk)}");
}

// HeyGen Voice Turbo (api.heygen.com, free through Nov 30 2026): REST TTS that returns
// a URL to a finished 44.1 kHz WAV (~2s to first audio). Ranks #1 on the Artificial
// Analysis blind TTS leaderboard, so it's the default engine. Body: model + voice_id +
// text (5000 char cap — we chunk smaller so playback stays progressive). Key from
// HEYGEN_API_KEY env or HeygenApiKey in settings.json; voice from HeygenVoiceId (any
// id from GET /v2/voices, e.g. the narrator used here). The free pool is shared: when
// it's full the API 429s — we retry once, then the usual Google/spd chain takes over.
public sealed class HeygenEngine : ISpeechEngine, ISlowStartEngine
{
    private const string Endpoint = "https://api.heygen.com/v3/models/audio/tts";
    private const string Model = "heygen-voice-1-turbo-free";
    public const int SampleRate = 44100; // output WAV rate — the pitch filter must match
    private const int ChunkMax = 300;    // API allows 5000; smaller = smoother speed changes

    // "Deirdre - Gentle & Instructive", English female narrator from the catalog —
    // female to match the Google lead-in voice so the handoff doesn't jump gender
    public const string DefaultVoice = "84bc506c91674034aa1d32e22903f627";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public static string ApiKey(Settings s) =>
        (Environment.GetEnvironmentVariable("HEYGEN_API_KEY") ?? "").Trim() is { Length: > 0 } env
            ? env
            : (s.HeygenApiKey ?? "").Trim();

    public static bool HasKey(Settings s) => ApiKey(s).Length > 0;

    public string EngineId => "heygen";

    public bool Speak(string text, Settings s)
    {
        var chunks = TextChunks.Split(text, ChunkMax).ToList();
        return chunks.Count == 0
               || PlayFrom(chunks, 0, s, null, FirstChunkLatencySeconds) >= chunks.Count;
    }

    // ---- hybrid plumbing (see Hybrid) ----

    public double FirstChunkLatencySeconds => 2.2; // ~1.9s synth + URL download, measured

    public bool IsUsable(Settings s) => HasKey(s);

    public object? Prewarm(IList<string> chunks, int start, int count, Settings s)
    {
        if (!HasKey(s))
        {
            return null;
        }

        string key = ApiKey(s);
        string voice = VoiceId(s);
        var tasks = new Task<byte[]>?[count];
        for (int i = 0; i < count && start + i < chunks.Count; i++)
        {
            tasks[i] = Fetch(chunks[start + i], key, voice);
        }

        return tasks;
    }

    public int SpeakFrom(IList<string> chunks, int start, Settings s, object? warm) =>
        PlayFrom(chunks, start, s, warm as Task<byte[]>?[], FirstChunkLatencySeconds);

    private static string VoiceId(Settings s) =>
        string.IsNullOrWhiteSpace(s.HeygenVoiceId) ? DefaultVoice : s.HeygenVoiceId.Trim();

    // HeyGen's voices run fast; the user slows just this engine down without touching
    // the global tempo (Google lead and MiMo keep their pace).
    private static double EffectiveSpeed(Settings s) =>
        Math.Clamp(s.Speed * (s.HeygenSpeedFactor > 0 ? s.HeygenSpeedFactor : 0.7), 0.5, 3.0);

    private static int PlayFrom(IList<string> chunks, int start, Settings s, Task<byte[]>?[]? warm, double latencySec)
    {
        string key = ApiKey(s);
        if (key.Length == 0)
        {
            SpeakStatus.Alert("HeyGen: no API key — falling back");
            return 0; // nothing spoken: the cascade picks up here
        }

        int total = chunks.Count;
        if (start >= total)
        {
            return 0;
        }

        string voice = VoiceId(s);
        double speed = EffectiveSpeed(s); // starvation math must match actual playback pace

        // sliding window of fetches in flight — same starvation math as MiMo (see Hybrid)
        int depth = Hybrid.WindowDepth(chunks, start, speed, latencySec);
        var inFlight = new Queue<Task<byte[]>>(depth + 1);
        int nextFetch = start;
        if (warm != null)
        {
            foreach (Task<byte[]>? t in warm)
            {
                if (t != null)
                {
                    inFlight.Enqueue(t);
                    nextFetch++;
                }
            }
        }

        void TopUp()
        {
            while (inFlight.Count < depth && nextFetch < total)
            {
                inFlight.Enqueue(Fetch(chunks[nextFetch++], key, voice));
            }
        }

        TopUp();

        SpeakStatus.Set("fetch",
            total - start == 1 ? "HeyGen · fetching…" : $"HeyGen · fetching {start + 1}/{total}…",
            8_000);

        for (int i = start; i < total; i++)
        {
            byte[] wav;
            try
            {
                wav = inFlight.Dequeue().GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("heygen: " + e.Message);
                SpeakStatus.Alert(i == start
                    ? "HeyGen unavailable (free pool may be busy)"
                    : $"HeyGen failed at {i + 1}/{total}");
                return i - start; // what played; the cascade takes it from here
            }

            TopUp(); // refill the window while this chunk plays

            string f = Path.Combine(Path.GetTempPath(), $"readaloud-heygen-{Environment.ProcessId}-{i}.wav");
            File.WriteAllBytes(f, wav);

            // re-read speed/pitch per chunk so a tray click lands at the NEXT sentence
            Settings live = Settings.Load();
            string filter = GoogleEngine.Filter(EffectiveSpeed(live), live.Pitch, SampleRate);
            SpeakStatus.Set("play",
                total == 1 ? "HeyGen · playing" : $"HeyGen · playing {i + 1}/{total}",
                10_000);
            string[] play = ["-nodisp", "-autoexit", "-loglevel", "quiet", f];
            Sh.Run("ffplay", filter.Length == 0 ? play : ["-af", filter, .. play]);
            try { File.Delete(f); } catch (Exception) { }
        }

        SpeakStatus.Clear();
        return total - start;
    }

    // POST the text, then download the returned audio URL — two round trips per chunk.
    // Docs mark 429 (shared free pool full) and 502 as retryable, so try twice.
    private static Task<byte[]> Fetch(string chunk, string key, string voice)
    {
        string body = JsonSerializer.Serialize(new
        {
            model = Model,
            voice_id = voice,
            text = chunk,
        });

        return Task.Run(async () =>
        {
            Exception? last = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint);
                    req.Headers.Add("x-api-key", key);
                    req.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                    using var resp = await Http.SendAsync(req);
                    string json = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null)
                    {
                        string msg = err.TryGetProperty("message", out var m)
                            ? m.GetString() ?? "unknown error"
                            : "unknown error";
                        throw new HttpRequestException($"HeyGen API (HTTP {(int)resp.StatusCode}): {msg}");
                    }

                    string url = doc.RootElement.GetProperty("data").GetProperty("audio_url").GetString()
                        ?? throw new HttpRequestException("HeyGen response had no audio_url");
                    return await Http.GetByteArrayAsync(url);
                }
                catch (Exception e) when (attempt == 0)
                {
                    last = e;
                    await Task.Delay(1500); // 429/502 often clear quickly
                }
            }

            throw last!;
        });
    }

    private static string Preview(string s)
    {
        s = s.Replace('\n', ' ').Trim();
        return s.Length <= 120 ? s : s[..117] + "…";
    }
}

// Xiaomi MiMo voice (api.xiaomimimo.com, free for now): OpenAI-style chat endpoint that
// returns base64 MP3 in choices[0].message.audio.data. The text to speak goes in an
// assistant message, a delivery hint in a user message. Needs internet + an API key —
// MIMO_API_KEY env, or MimoApiKey in settings.json (autostart/shortcut launches never
// see a shell env, so the settings fallback is what makes it work from the tray).
// Slow to first chunk (~3-5s), so it's an ISlowStartEngine: Hybrid opens long reads
// with Google while MiMo synthesizes ahead.
public sealed class MimoEngine : ISpeechEngine, ISlowStartEngine
{
    private const string Endpoint = "https://api.xiaomimimo.com/v1/chat/completions";
    private const string Model = "mimo-v2.5-tts";
    private const string DefaultStyle = "Read aloud clearly, at a natural steady pace.";

    public string EngineId => "mimo";

    // one shared client — the hybrid fires two synths in parallel while the lead plays,
    // and socket reuse shaves latency off every chunk
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public static string ApiKey(Settings s) =>
        (Environment.GetEnvironmentVariable("MIMO_API_KEY") ?? "").Trim() is { Length: > 0 } env
            ? env
            : (s.MimoApiKey ?? "").Trim();

    public static bool HasKey(Settings s) => ApiKey(s).Length > 0;

    public bool Speak(string text, Settings s)
    {
        var chunks = TextChunks.Split(text).ToList();
        return chunks.Count == 0
               || PlayFrom(chunks, 0, s, null, FirstChunkLatencySeconds) >= chunks.Count;
    }

    // ---- hybrid plumbing (see Hybrid) ----

    public double FirstChunkLatencySeconds => 4.0; // measured 3-5s request → first audio

    public bool IsUsable(Settings s) => HasKey(s);

    public object? Prewarm(IList<string> chunks, int start, int count, Settings s)
    {
        if (!HasKey(s))
        {
            return null;
        }

        string key = ApiKey(s);
        string style = Style(s);
        var tasks = new Task<byte[]>?[count];
        for (int i = 0; i < count && start + i < chunks.Count; i++)
        {
            tasks[i] = Fetch(chunks[start + i], style, key);
        }

        return tasks;
    }

    public int SpeakFrom(IList<string> chunks, int start, Settings s, object? warm) =>
        PlayFrom(chunks, start, s, warm as Task<byte[]>?[], FirstChunkLatencySeconds);

    private static string Style(Settings s) =>
        string.IsNullOrWhiteSpace(s.MimoStyle) ? DefaultStyle : s.MimoStyle.Trim();

    private static int PlayFrom(IList<string> chunks, int start, Settings s, Task<byte[]>?[]? warm, double latencySec)
    {
        string key = ApiKey(s);
        if (key.Length == 0)
        {
            SpeakStatus.Alert("MiMo: no API key — falling back");
            return 0; // nothing spoken: the cascade picks up here
        }

        int total = chunks.Count;
        if (start >= total)
        {
            return 0;
        }

        string style = Style(s);

        // Playback consumes a chunk every ~len/(15·speed) seconds while synthesis needs
        // FirstChunkLatencySeconds per chunk — at 2.5x a chunk plays in ~3.7s but takes
        // ~4s to synth, so one-ahead prefetch starves and every boundary gaps out.
        // Keep a window of fetches in flight instead: parallel requests make the
        // pipeline produce a chunk every latency/depth seconds, faster than playback.
        int depth = Hybrid.WindowDepth(chunks, start, s.Speed, latencySec);
        var inFlight = new Queue<Task<byte[]>>(depth + 1);
        int nextFetch = start;
        if (warm != null)
        {
            foreach (Task<byte[]>? t in warm)
            {
                if (t != null)
                {
                    inFlight.Enqueue(t);
                    nextFetch++;
                }
            }
        }

        void TopUp()
        {
            while (inFlight.Count < depth && nextFetch < total)
            {
                inFlight.Enqueue(Fetch(chunks[nextFetch++], style, key));
            }
        }

        TopUp();

        SpeakStatus.Set("fetch",
            total - start == 1 ? "MiMo · fetching…" : $"MiMo · fetching {start + 1}/{total}…",
            8_000);

        for (int i = start; i < total; i++)
        {
            byte[] mp3;
            try
            {
                mp3 = inFlight.Dequeue().GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("mimo: " + e.Message);
                SpeakStatus.Alert(i == start ? "MiMo unreachable" : $"MiMo failed at {i + 1}/{total}");
                return i - start; // what played; the cascade takes it from here
            }

            TopUp(); // refill the window while this chunk plays

            string f = Path.Combine(Path.GetTempPath(), $"readaloud-mimo-{Environment.ProcessId}-{i}.mp3");
            File.WriteAllBytes(f, mp3);

            // re-read speed/pitch per chunk so a tray click lands at the NEXT sentence
            Settings live = Settings.Load();
            string filter = GoogleEngine.Filter(live.Speed, live.Pitch); // MiMo is also 24 kHz
            SpeakStatus.Set("play",
                total == 1 ? "MiMo · playing" : $"MiMo · playing {i + 1}/{total}",
                10_000);
            string[] play = ["-nodisp", "-autoexit", "-loglevel", "quiet", f];
            Sh.Run("ffplay", filter.Length == 0 ? play : ["-af", filter, .. play]);
            try { File.Delete(f); } catch (Exception) { }
        }

        SpeakStatus.Clear();
        return total - start;
    }

    private static Task<byte[]> Fetch(string chunk, string style, string key)
    {
        string body = JsonSerializer.Serialize(new
        {
            model = Model,
            messages = new object[]
            {
                new { role = "assistant", content = chunk }, // what MiMo reads
                new { role = "user", content = style },      // how it reads it
            },
            audio = new { format = "mp3" },
        });

        return Task.Run(async () =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint);
            req.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            req.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req);
            string json = await resp.Content.ReadAsStringAsync();
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    string msg = err.TryGetProperty("message", out var m)
                        ? m.GetString() ?? "unknown error"
                        : "unknown error";
                    throw new HttpRequestException($"MiMo API (HTTP {(int)resp.StatusCode}): {msg}");
                }

                string b64 = doc.RootElement.GetProperty("choices")[0]
                    .GetProperty("message").GetProperty("audio").GetProperty("data")
                    .GetString() ?? throw new HttpRequestException("MiMo response had no audio data");
                return Convert.FromBase64String(b64);
            }
            catch (JsonException)
            {
                throw new HttpRequestException(
                    $"MiMo returned non-JSON (HTTP {(int)resp.StatusCode}): {Preview(json)}");
            }
        });
    }

    private static string Preview(string s)
    {
        s = s.Replace('\n', ' ').Trim();
        return s.Length <= 120 ? s : s[..117] + "…";
    }
}

// Local neural voice: Inflect-Micro-v2 via its official ONNX package
// (https://huggingface.co/owensong/Inflect-Micro-v2). Needs python (uv-managed venv),
// ~40 MB of weights under ~/.local/share/readaloud/, and ffplay. A warm worker keeps
// the model loaded so each speak is fast after the first.
public sealed class InflectEngine : ISpeechEngine
{
    private const string HubId = "owensong/Inflect-Micro-v2-ONNX";

    public static string ShareDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "readaloud");

    public static string ModelDir => Path.Combine(ShareDir, "inflect-micro-v2");
    public static string VenvDir => Path.Combine(ShareDir, "inflect-venv");
    public static string Python => Path.Combine(VenvDir, "bin", "python");
    public static string InferScript => Path.Combine(ModelDir, "onnx", "inference_onnx.py");
    public static string MarkerPath => Path.Combine(ShareDir, "inflect.ready");
    public static string WorkerScript => Path.Combine(ShareDir, "inflect_worker.py");
    public static string WorkerPidPath => Path.Combine(ShareDir, "inflect-worker.pid");

    public static string SockPath
    {
        get
        {
            string? runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            string dir = !string.IsNullOrEmpty(runtime) ? runtime : Path.GetTempPath();
            return Path.Combine(dir, "readaloud-inflect.sock");
        }
    }

    // Ship path next to the published binary (install.sh / first EnsureReady copies it into ShareDir).
    public static string BundledWorker =>
        Path.Combine(AppContext.BaseDirectory, "inflect_worker.py");

    public bool Speak(string text, Settings s)
    {
        SpeakStatus.Set("prep", "Inflect · checking worker…", 4_000);
        if (!EnsureReady() || !EnsureWorker())
        {
            SpeakStatus.Alert("Inflect not ready — falling back");
            return false;
        }

        // Progressive like Google: one sentence (or ~180 chars) at a time so a long
        // paste starts talking in a few seconds instead of freezing until the whole
        // block has been synthesized. The worker is single-threaded, so no prefetch.
        var chunks = TextChunks.Split(text).ToList();
        if (chunks.Count == 0)
        {
            SpeakStatus.Clear();
            return true;
        }

        // Inflect's own speed is 0.5..2.0 (better than atempo). Past 2.0 / pitch ≠ 1 → ffplay.
        double modelSpeed = Math.Clamp(s.Speed, 0.5, 2.0);
        Settings live = Settings.Load();
        double variation = Math.Clamp(live.InflectVariation, 0.0, 1.0);
        int seed = live.InflectSeed;
        int total = chunks.Count;
        string prefix = Path.Combine(Path.GetTempPath(), $"readaloud-inflect-{Environment.ProcessId}");
        bool any = false;

        try
        {
            for (int i = 0; i < total; i++)
            {
                string wav = $"{prefix}-{i}.wav";
                try { if (File.Exists(wav)) File.Delete(wav); } catch (Exception) { }

                string preview = Preview(chunks[i]);
                SpeakStatus.Set("synth",
                    total == 1
                        ? $"Inflect · synthesizing… ({chunks[i].Length} chars)"
                        : $"Inflect · synthesizing {i + 1}/{total} — {preview}",
                    expireMs: 30_000);

                string req = JsonReq(chunks[i], wav, modelSpeed, variation, seed);
                int timeoutMs = SynthTimeoutMs(chunks[i].Length);
                if (!WorkerCall(req, timeoutMs))
                {
                    // worker may have died mid-flight — one restart, one retry on this chunk
                    SpeakStatus.Set("load", "Inflect · worker died, restarting…", 10_000);
                    StopWorker();
                    if (!EnsureWorker() || !WorkerCall(req, timeoutMs))
                    {
                        if (any)
                        {
                            // already spoke some: hand the rest to offline rather than silence
                            SpeakStatus.Alert($"Inflect failed at {i + 1}/{total} — finishing offline");
                            new SpdEngine().Speak(string.Join(" ", chunks.Skip(i)), s);
                            return true;
                        }

                        SpeakStatus.Alert("Inflect synth failed");
                        return false;
                    }
                }

                if (!File.Exists(wav) || new FileInfo(wav).Length < 44)
                {
                    if (any)
                    {
                        SpeakStatus.Alert($"Inflect empty audio at {i + 1}/{total} — finishing offline");
                        new SpdEngine().Speak(string.Join(" ", chunks.Skip(i)), s);
                        return true;
                    }

                    SpeakStatus.Alert("Inflect produced no audio");
                    return false;
                }

                live = Settings.Load(); // tray speed/pitch mid-read lands on this play
                string filter = GoogleEngine.Filter(live.Speed / modelSpeed, live.Pitch);
                SpeakStatus.Set("play",
                    total == 1
                        ? "Inflect · playing"
                        : $"Inflect · playing {i + 1}/{total} — {preview}",
                    expireMs: 15_000);
                string[] play = ["-nodisp", "-autoexit", "-loglevel", "quiet", wav];
                Sh.Run("ffplay", filter.Length == 0 ? play : ["-af", filter, .. play]);
                any = true;

                try { File.Delete(wav); } catch (Exception) { }
            }

            SpeakStatus.Clear();
            return true;
        }
        finally
        {
            // leave no pile of wavs if we were killed mid-loop
            for (int i = 0; i < total; i++)
            {
                try { File.Delete($"{prefix}-{i}.wav"); } catch (Exception) { }
            }
        }
    }

    private static string Preview(string s)
    {
        s = s.Replace('\n', ' ').Trim();
        return s.Length <= 42 ? s : s[..39] + "…";
    }

    // neural synth is roughly linear in chars; give headroom without hanging forever
    private static int SynthTimeoutMs(int chars) =>
        Math.Clamp(25_000 + chars * 100, 30_000, 180_000);

    private static string JsonReq(string text, string output, double speed, double variation, int seed)
    {
        // manual JSON so we don't pull System.Text.Json into a hot path with escaping traps —
        // text can contain quotes; use System.Text.Json for the one field that needs it.
        string t = System.Text.Json.JsonSerializer.Serialize(text);
        string o = System.Text.Json.JsonSerializer.Serialize(output);
        return "{\"text\":" + t
               + ",\"output\":" + o
               + ",\"speed\":" + speed.ToString("0.###", CultureInfo.InvariantCulture)
               + ",\"variation\":" + variation.ToString("0.###", CultureInfo.InvariantCulture)
               + ",\"seed\":" + seed.ToString(CultureInfo.InvariantCulture)
               + "}\n";
    }

    private static bool WorkerCall(string requestLine, int receiveTimeoutMs = 120_000)
    {
        try
        {
            using var client = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Unspecified);
            client.ReceiveTimeout = receiveTimeoutMs;
            client.SendTimeout = 10_000;
            client.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(SockPath));
            byte[] payload = System.Text.Encoding.UTF8.GetBytes(requestLine);
            client.Send(payload);

            var buf = new byte[4096];
            int n = client.Receive(buf);
            string resp = System.Text.Encoding.UTF8.GetString(buf, 0, n).Trim();
            if (resp.StartsWith("ok", StringComparison.Ordinal))
            {
                return true;
            }

            Console.Error.WriteLine("inflect worker: " + resp);
            return false;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("inflect worker: " + e.Message);
            return false;
        }
    }

    private static bool WorkerPing()
    {
        try
        {
            using var client = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Unspecified);
            client.ReceiveTimeout = 2_000;
            client.SendTimeout = 2_000;
            client.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(SockPath));
            client.Send(System.Text.Encoding.UTF8.GetBytes("{\"cmd\":\"ping\"}\n"));
            var buf = new byte[64];
            int n = client.Receive(buf);
            return System.Text.Encoding.UTF8.GetString(buf, 0, n).Trim()
                .StartsWith("ok", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static string ReadyFlagPath => SockPath + ".ready";

    public static bool EnsureWorker()
    {
        if (WorkerAlive())
        {
            return true;
        }

        try
        {
            SpeakStatus.Set("load", "Inflect · starting worker (model load can take ~30s)…", 60_000);
            InstallWorkerScript();
            try { if (File.Exists(SockPath)) File.Delete(SockPath); } catch (Exception) { }
            try { if (File.Exists(ReadyFlagPath)) File.Delete(ReadyFlagPath); } catch (Exception) { }

            string log = Path.Combine(ShareDir, "inflect-worker.log");
            // bash detaches fully so this C# process can exit without reaping/killing the worker
            string script =
                $"export READALOUD_INFLECT_MODEL={BashQuote(ModelDir)}; "
                + $"export READALOUD_INFLECT_SOCK={BashQuote(SockPath)}; "
                + $"export READALOUD_INFLECT_READY={BashQuote(ReadyFlagPath)}; "
                + $"setsid {BashQuote(Python)} {BashQuote(WorkerScript)} >>{BashQuote(log)} 2>&1 < /dev/null & echo $!";
            var psi = new ProcessStartInfo("bash")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-lc");
            psi.ArgumentList.Add(script);
            DecoratePath(psi);

            using var starter = Process.Start(psi)!;
            string pidText = starter.StandardOutput.ReadToEnd().Trim();
            starter.WaitForExit();
            if (!int.TryParse(pidText, out int pid))
            {
                Fail("could not start Inflect worker (no pid). See " + log);
                return false;
            }

            File.WriteAllText(WorkerPidPath, pid.ToString(CultureInfo.InvariantCulture));

            // wait for model load (ready flag) or process death, up to 2 minutes —
            // surface elapsed time so it never looks frozen
            var started = DateTime.UtcNow;
            var deadline = started.AddMinutes(2);
            int lastAnnounced = -1;
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(ReadyFlagPath) && File.Exists(SockPath) && WorkerPing())
                {
                    SpeakStatus.Set("ready", "Inflect · worker warm", 2_500);
                    return true;
                }

                try
                {
                    if (Process.GetProcessById(pid).HasExited)
                    {
                        break;
                    }
                }
                catch (Exception)
                {
                    break;
                }

                int sec = (int)(DateTime.UtcNow - started).TotalSeconds;
                if (sec >= 2 && sec / 3 != lastAnnounced)
                {
                    lastAnnounced = sec / 3;
                    SpeakStatus.Set("load",
                        $"Inflect · loading model… {sec}s (see {Path.GetFileName(log)})",
                        15_000);
                }

                Thread.Sleep(150);
            }

            Fail("Inflect worker failed to start. See " + log);
            StopWorker();
            return false;
        }
        catch (Exception e)
        {
            Fail(e.Message);
            return false;
        }
    }

    private static string BashQuote(string s) =>
        "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    public static void StopWorker()
    {
        try
        {
            if (File.Exists(SockPath))
            {
                // polite quit
                try
                {
                    using var client = new System.Net.Sockets.Socket(
                        System.Net.Sockets.AddressFamily.Unix,
                        System.Net.Sockets.SocketType.Stream,
                        System.Net.Sockets.ProtocolType.Unspecified);
                    client.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(SockPath));
                    client.Send(System.Text.Encoding.UTF8.GetBytes("{\"cmd\":\"quit\"}\n"));
                    client.Receive(new byte[64]);
                }
                catch (Exception)
                {
                }
            }

            if (File.Exists(WorkerPidPath)
                && int.TryParse(File.ReadAllText(WorkerPidPath).Trim(), out int pid))
            {
                try
                {
                    var p = Process.GetProcessById(pid);
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception)
                {
                }
            }
        }
        catch (Exception)
        {
        }

        try { if (File.Exists(WorkerPidPath)) File.Delete(WorkerPidPath); } catch (Exception) { }
        try { if (File.Exists(SockPath)) File.Delete(SockPath); } catch (Exception) { }
    }

    // PID + sock only. Do NOT ping here: the worker is single-threaded, so a ping during a
    // long synth would time out and look "dead", then we'd kill a healthy in-flight speak.
    private static bool WorkerAlive()
    {
        if (!File.Exists(SockPath) || !File.Exists(WorkerPidPath))
        {
            return false;
        }

        try
        {
            int pid = int.Parse(File.ReadAllText(WorkerPidPath).Trim(), CultureInfo.InvariantCulture);
            return !Process.GetProcessById(pid).HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void InstallWorkerScript()
    {
        Directory.CreateDirectory(ShareDir);
        // prefer the copy next to the published binary; fall back to already-installed share copy
        if (File.Exists(BundledWorker))
        {
            File.Copy(BundledWorker, WorkerScript, overwrite: true);
        }
        else if (!File.Exists(WorkerScript))
        {
            throw new FileNotFoundException(
                "inflect_worker.py missing — rebuild with `dotnet publish` so it is copied next to the binary.");
        }
    }

    // Fast check: files present + marker written after a successful install/import.
    public static bool IsReady() =>
        File.Exists(MarkerPath)
        && File.Exists(Python)
        && File.Exists(InferScript)
        && File.Exists(Path.Combine(ModelDir, "onnx", "duration.onnx"));

    // Download weights + private python env. Idempotent. Notifies via notify-send when work happens.
    public static bool EnsureReady()
    {
        try
        {
            if (IsReady() && ImportOk())
            {
                InstallWorkerScript();
                return true;
            }

            Directory.CreateDirectory(ShareDir);
            bool worked = false;

            if (!File.Exists(InferScript) || !File.Exists(Path.Combine(ModelDir, "onnx", "duration.onnx")))
            {
                Notify("ReadAloud", "Downloading Inflect voice (~40 MB)…");
                if (!EnsureHfCli())
                {
                    Fail(
                        "need the Hugging Face CLI once.\n"
                        + "  uv tool install huggingface_hub\n"
                        + $"  then: hf download {HubId} --local-dir {ModelDir}");
                    return false;
                }

                if (!RunOk("hf", ["download", HubId, "--local-dir", ModelDir])
                    && !RunOk("huggingface-cli", ["download", HubId, "--local-dir", ModelDir]))
                {
                    Fail($"download failed. Try: hf download {HubId} --local-dir {ModelDir}");
                    return false;
                }

                worked = true;
            }

            if (!File.Exists(Python) || !ImportOk())
            {
                Notify("ReadAloud", "Setting up Inflect python env…");
                if (!EnsureUv())
                {
                    Fail("need `uv` (https://docs.astral.sh/uv/). curl -LsSf https://astral.sh/uv/install.sh | sh");
                    return false;
                }

                if (!File.Exists(Python) && !RunOk("uv", ["venv", VenvDir]))
                {
                    Fail("uv venv failed.");
                    return false;
                }

                if (!RunOk("uv",
                    [
                        "pip", "install", "--python", Python,
                        "numpy>=1.26,<3", "onnxruntime>=1.18,<2", "soundfile>=0.13",
                        "phonemizer>=3.3", "espeakng-loader>=0.2.4",
                        "num2words>=0.5.14", "Unidecode>=1.3.8",
                    ]))
                {
                    Fail("python package install failed.");
                    return false;
                }

                worked = true;
            }

            if (!ImportOk())
            {
                Fail("onnxruntime/phonemizer import still broken after install.");
                return false;
            }

            InstallWorkerScript();
            File.WriteAllText(MarkerPath, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            if (worked)
            {
                Notify("ReadAloud", "Inflect voice is ready.");
            }

            return true;
        }
        catch (Exception e)
        {
            Fail(e.Message);
            return false;
        }
    }

    public static string StatusLine()
    {
        string live = SpeakStatus.CurrentDetail();
        if (live.Length > 0)
        {
            return live;
        }

        if (!IsReady())
        {
            return "Inflect: not installed";
        }

        // cheap pid/sock check for the tray (full ping can stall a menu open if wedged)
        bool warm = File.Exists(SockPath) && File.Exists(WorkerPidPath);
        if (warm)
        {
            try
            {
                int pid = int.Parse(File.ReadAllText(WorkerPidPath).Trim(), CultureInfo.InvariantCulture);
                warm = !Process.GetProcessById(pid).HasExited;
            }
            catch (Exception)
            {
                warm = false;
            }
        }

        return warm ? "Inflect: ready (warm)" : "Inflect: ready (cold — first speak loads model)";
    }

    private static bool ImportOk()
    {
        if (!File.Exists(Python))
        {
            return false;
        }

        return RunOk(Python, ["-c", "import onnxruntime,phonemizer,soundfile,numpy"]);
    }

    private static bool EnsureUv()
    {
        if (HasCmd("uv"))
        {
            return true;
        }

        Notify("ReadAloud", "Installing uv (python toolchain)…");
        return RunOk("bash",
            ["-lc", "curl -LsSf https://astral.sh/uv/install.sh | sh"]);
    }

    private static bool EnsureHfCli()
    {
        if (HasCmd("hf") || HasCmd("huggingface-cli"))
        {
            return true;
        }

        if (!EnsureUv())
        {
            return false;
        }

        Notify("ReadAloud", "Installing Hugging Face CLI…");
        return RunOk("uv", ["tool", "install", "huggingface_hub"])
               && (HasCmd("hf") || HasCmd("huggingface-cli"));
    }

    private static bool HasCmd(string cmd)
    {
        try
        {
            var psi = new ProcessStartInfo("bash", $"-lc \"command -v {cmd}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            DecoratePath(psi);
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 && o.Trim().Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void Notify(string title, string body) =>
        Sh.Run("notify-send", "--app-name=ReadAloud", "-i", "audio-volume-high-symbolic", title, body);

    private static void Fail(string msg)
    {
        Console.Error.WriteLine("inflect: " + msg);
        Notify("ReadAloud — Inflect", msg.Split('\n')[0]);
    }

    private static void DecoratePath(ProcessStartInfo psi)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        string local = Path.Combine(home, ".local", "bin");
        if (!path.Split(':').Contains(local))
        {
            psi.Environment["PATH"] = local + ":" + path;
        }
    }

    private static bool RunOk(string cmd, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(cmd)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            DecoratePath(psi);
            foreach (string a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var p = Process.Start(psi);
            if (p is null)
            {
                return false;
            }

            _ = p.StandardOutput.ReadToEnd();
            _ = p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

// Shared sentence splitter (Google + Inflect progressive play).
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
                yield return p[..max];
                p = p[max..];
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

// Offline speech-dispatcher robot. Always available, never pretty.
public sealed class SpdEngine : ISpeechEngine
{
    public bool Speak(string text, Settings s)
    {
        SpeakStatus.Set("play", "Offline · speaking…", 8_000);
        var psi = new ProcessStartInfo("spd-say") { RedirectStandardInput = true };
        psi.ArgumentList.Add("-e"); // pipe mode: text on stdin, no argv limits
        psi.ArgumentList.Add("-r");
        psi.ArgumentList.Add(Rate(s).ToString());
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(Pitch(s.Pitch).ToString());
        try
        {
            using var p = Process.Start(psi)!;
            p.StandardInput.Write(text);
            p.StandardInput.Close();
            p.WaitForExit();
            SpeakStatus.Clear();
            return true;
        }
        catch (Exception)
        {
            SpeakStatus.Alert("Offline voice missing (spd-say)");
            return false; // speech-dispatcher missing entirely: nothing sensible left to do
        }
    }

    // Speed is a tempo multiplier, spd-say wants -100..100. Speed 1.0 keeps the user's SpdRate,
    // 0.5 bottoms out, 3.0 tops out. ponytail: straight lerp either side of 1.0, good enough for a robot voice.
    internal static int Rate(Settings s) => Clamp(s.Speed <= 1.0
        ? -100 + ((s.Speed - 0.5) / 0.5 * (s.SpdRate + 100))
        : s.SpdRate + ((s.Speed - 1.0) / 2.0 * (100 - s.SpdRate)));

    internal static int Pitch(double pitch) => Clamp((pitch - 1.0) * 100);

    private static int Clamp(double v) => (int)Math.Round(Math.Clamp(v, -100, 100));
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
}
