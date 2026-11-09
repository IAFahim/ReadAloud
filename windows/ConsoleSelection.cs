// ReadAloud for Windows — reading a selection out of a console, without touching the keyboard.
//
// WHY: Windows has no PRIMARY selection, so the normal trick is "save clipboard, press Ctrl+C
// in the focused app, read the clipboard, restore it". In cmd.exe / PowerShell / conhost that
// trick is destructive: Ctrl+C there is SIGINT, so it INTERRUPTS the command you are running,
// and the console copies nothing anyway. In Windows Terminal it copies nothing either.
//
// So when the focused window is a console, we ask the console itself what is selected
// (GetConsoleSelectionInfo + ReadConsoleOutputCharacter). No keystrokes, no interrupts, and
// nothing to break. Windows Terminal has no classic buffer to read, so there we press the
// harmless Ctrl+Shift+C (Terminal's own copy shortcut, it does not signal the program).
//
// Wrapped in #if READALOUD_WINDOWS: the repo-root ReadAloud.csproj globs **/*.cs.
#if READALOUD_WINDOWS

using System.Text;

internal static class ConsoleSelection
{
    public enum Flavor
    {
        None,
        Classic,  // conhost: cmd.exe, powershell.exe, python REPL, ...
        Terminal, // Windows Terminal (Cascadia)
    }

    /// <summary>Which kind of console window is this class name?</summary>
    public static Flavor Classify(string className)
    {
        if (className == "ConsoleWindowClass")
        {
            return Flavor.Classic;
        }

        if (className == "CASCADIA_HOSTING_WINDOW_CLASS" || className == "WindowsTerminal")
        {
            return Flavor.Terminal;
        }

        return Flavor.None;
    }

    /// <summary>
    /// The selected text in a console window, or "" when there is no selection (or the console
    /// refuses to answer). Never sends any key.
    /// </summary>
    public static string Read(IntPtr hwnd, Flavor flavor)
    {
        return flavor == Flavor.Classic ? ReadClassic(hwnd) : "";
    }

    private static string ReadClassic(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (!Native.AttachConsole((int)pid))
        {
            return ""; // not a console we may attach to
        }

        try
        {
            if (!Native.GetConsoleSelectionInfo(out Native.CONSOLE_SELECTION_INFO sel))
            {
                return ""; // no selection in the console
            }

            int x0 = Math.Min(sel.dwSelection.X, sel.dwSelectionAnchor.X);
            int y0 = Math.Min(sel.dwSelection.Y, sel.dwSelectionAnchor.Y);
            int x1 = Math.Max(sel.dwSelection.X, sel.dwSelectionAnchor.X);
            int y1 = Math.Max(sel.dwSelection.Y, sel.dwSelectionAnchor.Y);

            nint handle = Native.GetStdHandle(Native.STD_OUTPUT_HANDLE);
            if (handle == 0 || handle == -1)
            {
                return "";
            }

            var text = new StringBuilder();
            for (int y = y0; y <= y1; y++)
            {
                // first and last row start at the selection edge, rows in between start at the
                // left edge of the selection too (the selection is a rectangle in the buffer)
                int want = (y == y1) ? x1 - x0 + 1 : Math.Max(x1 - x0 + 1, 200);
                var buffer = new char[want];
                uint read;
                if (!Native.ReadConsoleOutputCharacter(
                        handle, buffer, (uint)want, new Native.COORD((short)x0, (short)y), out read)
                    || read == 0)
                {
                    continue;
                }

                text.AppendLine(new string(buffer, 0, (int)read).TrimEnd());
            }

            return text.ToString().Trim();
        }
        catch (Exception)
        {
            return "";
        }
        finally
        {
            Native.FreeConsole(); // we only borrowed the console
        }
    }
}

#endif
