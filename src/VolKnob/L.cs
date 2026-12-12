using System.Globalization;

namespace VolKnob;

/// <summary>
/// Minimal localization: English by default, Russian when the Windows display language is Russian.
/// Usage: L.T("English text", "Русский текст").
/// </summary>
internal static class L
{
    // VOLKNOB_LANG=en or ru overrides the Windows display language.
    public static bool IsRussian { get; } =
        (Environment.GetEnvironmentVariable("VOLKNOB_LANG") is { Length: > 0 } forced
            ? forced
            : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)
        .Equals("ru", StringComparison.OrdinalIgnoreCase);

    public static string T(string en, string ru) => IsRussian ? ru : en;
}
