// ReadAloud for Windows — Piper fallback voice.
//
// WHY THIS FILE EXISTS (not upstream):
// The Windows port assumes SAPI (System.Speech) always has a voice installed. Plenty of Windows
// machines do not: this one is a stripped Windows 11 image with no SAPI5 tokens
// (HKLM\SOFTWARE\Microsoft\Speech\Voices\Tokens missing) and no OneCore voices either.
// System.Speech then throws PlatformNotSupportedException("No voice installed on the system"),
// and because that happened on a background thread the whole resident app died on the first read.
//
// So: when SAPI has no voice, ReadAloud speaks through Piper instead — a portable, offline,
// neural TTS (ONNX). piper.exe renders the text to a WAV, which we play with SoundPlayer.
// No cloud, no API key, no admin rights, no Windows component needed.
//
// Piper also gives us the speed control for free: --length_scale stretches the phonemes
// (1.0 = the voice's natural pace, >1 slower, <1 faster), which is the same trick SAPI's Rate
// does, just expressed the other way round.
//
// Layout used by default (the repo checkout this came from):
//   <repo>\piper\piper\piper.exe      the binary
//   <repo>\piper\voices\*.onnx        the voice model (+ .onnx.json config)
//
// Wrapped in #if READALOUD_WINDOWS: the repo-root ReadAloud.csproj globs **/*.cs and would
// otherwise pull this file into the Linux build.
#if READALOUD_WINDOWS

using System.Diagnostics;
using System.Globalization;
using System.Media;

internal static class PiperVoice
{
    private static readonly object Gate = new();
    private static Process? proc;   // synthesis in flight
    private static SoundPlayer? player; // audio in flight

    // ---- locating piper ----

    private static string? cachedExe;
    private static string? cachedModel;

    /// <summary>Path of the piper binary, or null when it is not installed.</summary>
    public static string? PiperExe()
    {
        if (cachedExe != null)
        {
            return cachedExe.Length == 0 ? null : cachedExe;
        }

        string? found = null;
        string env = Environment.GetEnvironmentVariable("READALOUD_PIPER") ?? "";
        if (env.Length > 0 && File.Exists(env))
        {
            found = env;
        }

        if (found == null)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string baseDir = AppContext.BaseDirectory; // ...\ReadAloud\windows\publish\
            foreach (string root in new[]
                     {
                         Path.Combine(home, "ReadAloud", "piper"),
                         Path.GetFullPath(Path.Combine(baseDir, "..", "..", "piper")),
                         Path.Combine(baseDir, "piper"),
                     })
            {
                // the zip nests the binary one level deeper: piper\piper\piper.exe
                foreach (string candidate in new[]
                         {
                             Path.Combine(root, "piper.exe"),
                             Path.Combine(root, "piper", "piper.exe"),
                         })
                {
                    if (File.Exists(candidate))
                    {
                        found = candidate;
                        break;
                    }
                }

                if (found != null)
                {
                    break;
                }
            }
        }

        cachedExe = found ?? "";
        return found;
    }

    /// <summary>Path of the voice model (*.onnx), or null when it is not installed.</summary>
    public static string? VoiceModel()
    {
        if (cachedModel != null)
        {
            return cachedModel.Length == 0 ? null : cachedModel;
        }

        string? found = null;
        string? exe = PiperExe();
        if (exe != null)
        {
            // voices live next to the binary: <piper>\voices\*.onnx  (the zip nests the
            // binary one level deeper, so check the parent folder too)
            string exeDir = Path.GetDirectoryName(exe) ?? "";
            string parentDir = Path.GetDirectoryName(exeDir) ?? "";
            foreach (string dir in new[]
                     {
                         Path.Combine(exeDir, "voices"),
                         Path.Combine(parentDir, "voices"),
                         Path.Combine(parentDir, "piper", "voices"),
                     })
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                found = Directory.GetFiles(dir, "*.onnx").OrderBy(f => f).FirstOrDefault();
                if (found != null)
                {
                    break;
                }
            }
        }

        cachedModel = found ?? "";
        return found;
    }

    public static bool Available => PiperExe() != null && VoiceModel() != null;

    // ---- speaking ----

    /// <summary>
    /// Renders <paramref name="text"/> with Piper and plays it. Blocking — call it from a
    /// background thread. Piper renders the whole utterance to a WAV first (it is ~20x faster
    /// than real time, so this is barely noticeable) and SoundPlayer then plays that file.
    /// </summary>
    public static void Speak(string text, double speed)
    {
        string? exe = PiperExe();
        string? model = VoiceModel();
        if (exe == null || model == null || text.Trim().Length == 0)
        {
            return;
        }

        Stop();

        string wav = Path.Combine(Path.GetTempPath(), $"readaloud-{Guid.NewGuid():N}.wav");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--model");
        psi.ArgumentList.Add(model);
        psi.ArgumentList.Add("--output_file");
        psi.ArgumentList.Add(wav);
        // length_scale is the inverse of the tempo multiplier: 2.5x faster -> 0.4
        double lengthScale = Math.Clamp(1.0 / Math.Max(0.1, speed), 0.35, 3.0);
        psi.ArgumentList.Add("--length_scale");
        psi.ArgumentList.Add(lengthScale.ToString("0.###", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--quiet");

        WinReadAloud.Log($"piper: start (len {text.Length}, length_scale {lengthScale:0.###})");

        try
        {
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("piper did not start");
            lock (Gate)
            {
                proc = p;
            }

            // Drain both pipes: piper logs to stderr, and a full pipe buffer would block it
            // forever (we never read these streams otherwise).
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            p.StandardInput.Write(text.Replace("\r\n", "\n"));
            p.StandardInput.Write('\n');
            p.StandardInput.Close();
            p.WaitForExit();

            lock (Gate)
            {
                if (ReferenceEquals(proc, p))
                {
                    proc = null;
                }
            }

            if (!File.Exists(wav))
            {
                WinReadAloud.Log("piper: no wav produced");
                return; // piper failed (bad model, missing espeak data) — stay silent, do not crash
            }

            var sp = new SoundPlayer(wav);
            lock (Gate)
            {
                player = sp;
            }

            sp.PlaySync();
            WinReadAloud.Log("piper: playback finished");

            lock (Gate)
            {
                if (ReferenceEquals(player, sp))
                {
                    player = null;
                }
            }
        }
        catch (Exception ex)
        {
            // piper missing, model broken, audio device gone: never take the resident app down
            WinReadAloud.Log($"piper failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(wav))
                {
                    File.Delete(wav);
                }
            }
            catch (IOException)
            {
                // temp file left behind; Windows will clear %TEMP% eventually
            }
        }
    }

    /// <summary>Silences whatever Piper is doing right now.</summary>
    public static void Stop()
    {
        lock (Gate)
        {
            try
            {
                player?.Stop();
            }
            catch (Exception)
            {
                // no player, or the audio device is gone
            }

            try
            {
                if (proc != null && !proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // already gone
            }
        }
    }
}

#endif
