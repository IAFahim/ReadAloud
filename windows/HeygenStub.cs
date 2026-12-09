// Windows-only stub.
//
// Settings.cs (shared with the Linux build) references HeygenEngine.DefaultVoice as the
// default value of Settings.HeygenVoiceId. HeygenEngine itself lives in the Linux-only
// Engines.cs, which this project does not compile, so the shared file failed to build here.
//
// Windows speaks through SAPI (System.Speech) and never calls HeyGen, so this stub only has
// to carry the same default voice id for the settings file to stay compatible with the
// Linux one. Kept byte-identical to Engines.cs:455 so a settings.json copied between
// machines means the same thing.
//
// Wrapped in #if READALOUD_WINDOWS because the repo-root ReadAloud.csproj globs **/*.cs
// and would otherwise compile this stub into the Linux build next to the real HeyGenEngine.
#if READALOUD_WINDOWS

public static class HeygenEngine
{
    public const string DefaultVoice = "84bc506c91674034aa1d32e22903f627";
}

#endif
