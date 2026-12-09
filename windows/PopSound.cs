// ReadAloud for Windows — the little "pop" that says "wiggle caught".
//
// Upstream used SystemSounds.Asterisk, which is the Windows ERROR sound: harsh, loud and it
// sounds like something broke. This writes a short soft blip (a 55 ms sine chirp with a fast
// decay) to a WAV in memory once and plays it through SoundPlayer, non-blocking.
//
// Wrapped in #if READALOUD_WINDOWS: the repo-root ReadAloud.csproj globs **/*.cs.
#if READALOUD_WINDOWS

using System.Media;

internal static class PopSound
{
    private static readonly object Gate = new();
    private static SoundPlayer? player;

    /// <summary>Plays the pop. Never blocks, never throws.</summary>
    public static void Play()
    {
        try
        {
            lock (Gate)
            {
                player ??= new SoundPlayer(CreateWave());
                player.Play(); // async: the caller (the mouse hook) must not wait
            }
        }
        catch (Exception)
        {
            // no audio device, file locked, whatever: a missing pop is not a problem
        }
    }

    // 16-bit mono PCM WAV: a 660 Hz -> 1000 Hz chirp with an exponential decay, so it reads as
    // a soft "tick" instead of a beep.
    internal static MemoryStream CreateWave()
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

        var stream = new MemoryStream(44 + count * 2);
        using var bw = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        bw.Write("RIFF"u8);
        bw.Write(36 + count * 2);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((ushort)1);
        bw.Write((ushort)1);
        bw.Write(rate);
        bw.Write(rate * 2);
        bw.Write((ushort)2);
        bw.Write((ushort)16);
        bw.Write("data"u8);
        bw.Write(count * 2);
        foreach (short s in samples)
        {
            bw.Write(s);
        }

        bw.Flush();
        stream.Position = 0;
        return stream;
    }
}

#endif
