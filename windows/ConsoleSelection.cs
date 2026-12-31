#if READALOUD_WINDOWS

using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;

internal static class ConsoleSelection
{
    public enum Flavor
    {
        Unknown,
        Desktop,
        Classic,
        Terminal,
        ClipboardTerminal,
    }

    public static Flavor Classify(string className)
    {
        if (className.Length == 0)
        {
            return Flavor.Unknown;
        }

        if (className.Equals("ConsoleWindowClass", StringComparison.OrdinalIgnoreCase)
            || className.Equals("PseudoConsoleWindow", StringComparison.OrdinalIgnoreCase))
        {
            return Flavor.Classic;
        }

        if (className.Equals("CASCADIA_HOSTING_WINDOW_CLASS", StringComparison.OrdinalIgnoreCase)
            || className.Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase))
        {
            return Flavor.Terminal;
        }

        if (className.Equals("mintty", StringComparison.OrdinalIgnoreCase)
            || className.Equals("VirtualConsoleClass", StringComparison.OrdinalIgnoreCase))
        {
            return Flavor.ClipboardTerminal;
        }

        return Flavor.Desktop;
    }

    public static string? Capture(Flavor flavor, bool readInConsole, bool useCopyKey,
        Func<string> copyDesktop, Func<Flavor, string> readConsole, Func<string> readClipboard)
    {
        if (flavor is Flavor.Classic or Flavor.Terminal or Flavor.ClipboardTerminal)
        {
            if (!readInConsole)
            {
                return null;
            }

            return flavor == Flavor.ClipboardTerminal || (flavor == Flavor.Terminal && !useCopyKey)
                ? readClipboard()
                : readConsole(flavor);
        }

        if (!useCopyKey)
        {
            return readClipboard();
        }

        return flavor == Flavor.Desktop ? copyDesktop() : "";
    }

    public static bool CanCopyDesktop(nint target, nint foreground, string className) =>
        target != 0 && target == foreground && Classify(className) == Flavor.Desktop;

    public static string Read(nint hwnd, Flavor flavor) =>
        Task.Run(() => ReadSelection(hwnd, flavor)).GetAwaiter().GetResult();

    private static string ReadSelection(nint hwnd, Flavor flavor)
    {
        try
        {
            AutomationElement window = AutomationElement.FromHandle(hwnd);
            var textPattern = new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true);
            AutomationElement? textArea = flavor == Flavor.Classic
                ? window.FindFirst(TreeScope.Children, textPattern)
                : FindTerminalPane(window, textPattern);

            if (textArea?.TryGetCurrentPattern(TextPattern.Pattern, out object pattern) != true)
            {
                return "";
            }

            var ranges = ((TextPattern)pattern).GetSelection() ?? [];
            return JoinSelection(ranges.Select(range => range.GetText(-1)));
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or ExternalException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException)
        {
            return "";
        }
    }

    private static AutomationElement? FindTerminalPane(AutomationElement window, Condition textPattern)
    {
        var paneClass = new OrCondition(
            new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl"),
            new PropertyCondition(AutomationElement.ClassNameProperty, "TermCtrl2"));
        var visible = new PropertyCondition(AutomationElement.IsOffscreenProperty, false);
        AutomationElementCollection panes = window.FindAll(TreeScope.Descendants,
            new AndCondition(paneClass, textPattern, visible));
        int index = ChoosePane(panes.Count, i => panes[i].Current.HasKeyboardFocus);
        return index < 0 ? null : panes[index];
    }

    internal static int ChoosePane(int count, Func<int, bool> hasFocus)
    {
        if (count == 1)
        {
            return 0;
        }

        for (int i = 0; i < count; i++)
        {
            if (hasFocus(i))
            {
                return i;
            }
        }

        return -1;
    }

    internal static string JoinSelection(IEnumerable<string> ranges) =>
        string.Join(Environment.NewLine, ranges.Where(range => range.Length > 0)).Trim();
}

#endif
