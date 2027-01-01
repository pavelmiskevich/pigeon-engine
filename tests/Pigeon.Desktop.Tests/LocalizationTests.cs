using System.Collections;
using System.Globalization;
using System.Resources;
using Pigeon.Core;

namespace Pigeon.Desktop.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void EnglishHasEveryResourceAndTheSamePlaceholders()
    {
        var manager = new ResourceManager("Pigeon.Desktop.Strings", typeof(Ui).Assembly);
        var russian = manager.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
        var english = manager.GetResourceSet(CultureInfo.GetCultureInfo("en"), true, false)!;
        Assert.NotNull(english);
        foreach (DictionaryEntry item in russian)
        {
            var translated = english.GetString((string)item.Key);
            Assert.False(string.IsNullOrWhiteSpace(translated), (string)item.Key);
            Assert.Equal(System.Text.CompositeFormat.Parse((string)item.Value!).MinimumArgumentCount,
                System.Text.CompositeFormat.Parse(translated).MinimumArgumentCount);
        }
    }

    [Theory]
    [InlineData(true, "Exit")]
    [InlineData(false, "Выход")]
    public void LanguageSurvivesRestart(bool english, string expected)
    {
        var initial = CultureInfo.CurrentUICulture;
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            Ui.Save(temp.FullName, english);
            Assert.Equal(expected, Ui.Text("Quit"));
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(english ? "ru" : "en");
            Ui.Load(temp.FullName);
            Assert.Equal(expected, Ui.Text("Quit"));
            foreach (var intent in Enum.GetValues<IntentKind>())
            {
                Assert.NotEmpty(Ui.Text("Intent" + intent));
            }

            foreach (var mood in Enum.GetValues<MoodLabel>())
            {
                Assert.NotEmpty(Ui.Text("Mood" + mood));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = initial;
            File.Delete(Path.Combine(temp.FullName, "language.txt"));
            temp.Delete();
        }
    }
}
