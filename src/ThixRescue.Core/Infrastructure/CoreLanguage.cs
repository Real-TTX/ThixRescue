using System.Globalization;

namespace ThixRescue.Core.Infrastructure;

/// <summary>
/// The texts of the core library that reach a person (a business exception, a status text), in German and English (MatDesign docs/LANGUAGES.md). The program chooses the
/// language once at its start (MatDesktop's <c>MatLanguage.Apply</c> sets the UI culture of the process); this library has no MatDesktop and reads the same culture, so both decide the same.
/// Every file of the core library has <c>T</c> and <c>F</c> (a global static using in the project).
/// </summary>
public static class CoreLanguage
{
    /// <summary>True when the program speaks German: the UI culture of the process first (MatDesktop 0.6.1), so work begun on a thread before the choice speaks it too.</summary>
    public static bool IsGerman => (CultureInfo.DefaultThreadCurrentUICulture ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName.Equals("de", StringComparison.OrdinalIgnoreCase);

    /// <summary>A text in the language in force, German first.</summary>
    public static string T(string de, string en) => IsGerman ? de : en;

    /// <summary>A text with values (<c>{0}</c>), formatted in the culture in force.</summary>
    public static string F(string de, string en, params object?[] values) => string.Format(CultureInfo.DefaultThreadCurrentCulture ?? CultureInfo.CurrentCulture, T(de, en), values);
}
