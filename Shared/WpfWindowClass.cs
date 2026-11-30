namespace Snoop;

using System.Text.RegularExpressions;

internal static class WpfWindowClass
{
    // WPF's HwndWrapper creates top-level window classes with three semicolon-separated fields.
    private static readonly Regex NamePattern = new(@"^HwndWrapper\[.*;.*;.*\]$", RegexOptions.Compiled);

    public static bool IsMatch(string className) => NamePattern.IsMatch(className);
}
