// ReadAloud for Windows — the little "pop" that says "wiggle caught".
//
// Upstream used SystemSounds.Asterisk, which is the Windows ERROR sound: harsh, loud and it
// sounds like something broke. This writes a short soft blip (a 55 ms sine chirp with a fast
// decay) to a temp WAV once and plays it through SoundPlayer, non-blocking.
//
// Wrapped in #if READALOUD_WINDOWS: the repo-root ReadAloud.csproj globs **/*.cs.
#if READALOUD_WINDOWS

using System.Media;

internal static class PopSound
{
    private static readonly object Gate = new();
    private static string? cachedPath;
    private static SoundPlayer? player;

    /// <summary>Plays the pop. Never blocks, never throws.</summary>
    public static void Play()
    {
        try
        {
            lock (Gate)
            {
                player ??= new SoundPlayer(Path());
                player.Play(); // async: the caller (the mouse hook) must not wait
            }
        }
        catch (Exception)
        {
            // no audio device, file locked, whatever: a missing pop is not a problem
        }
    }

    private static string Path()
    {
        if (cachedPath != null)
        {
            return cachedPath;
        }

        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "readaloud-pop.wav");
        Write(path);
        cachedPath = path;
        return path;
    }

    // 16-bit mono PCM WAV: a 660 Hz -> 1000 Hz chirp with an exponential decay, so it reads as
    // a soft "tick" instead of a beep.
    private static void Write(string path)
    {
        const int rate = 44100;
        const double seconds = 0.055;
        int count = (int)(rate * seconds);
        var samples = new short[count];
        for (int i = 0; i < count; i++)
        {
            double t = i / (double)rate;
            double env = Math.Exp(-t * 55.0);
            double freq = 660 + 340 * Math.Min(1.0, t / 0.02);
            samples[i] = (short)(Math.Sin(2 * Math.PI * freq * t) * env * 9000);
        }

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        bw.Write(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
        bw.Write(36);
        bw.Write(rate * 2);
        bw.Write(2);
        bw.Write((short)16);
        bw.Write((byte)1);
        bw.Write(new byte[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
        bw.Write(4);
        bw.Write((short)16);
        bw.Write(new byte[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
        bw.Write(count * 2);
        foreach (short s in samples)
        {
            bw.Write(s);
        }
    }
}

#endif
