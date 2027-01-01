using System.Globalization;
using System.Resources;

namespace Pigeon.Desktop;

internal static class Ui
{
    private const string LanguageFile = "language.txt";
    private static readonly ResourceManager Strings = new("Pigeon.Desktop.Strings", typeof(Ui).Assembly);

    public static bool English => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";

    public static string Text(string name) => Strings.GetString(name, CultureInfo.CurrentUICulture)
        ?? throw new MissingManifestResourceException(name);

    public static string Format(string name, params object?[] values) =>
        string.Format(CultureInfo.CurrentUICulture, Text(name), values);

    public static void Load(string directory)
    {
        try
        {
            var path = Path.Combine(directory, LanguageFile);
            var language = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            if (language is "ru" or "en")
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Недоступность пользовательской настройки не мешает запуску.
        }

        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(English ? "en" : "ru");
    }

    public static void Save(string directory, bool english)
    {
        var value = english ? "en" : "ru";
        var path = Path.Combine(directory, LanguageFile);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, value);
            File.Move(temporary, path, overwrite: true);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(value);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
