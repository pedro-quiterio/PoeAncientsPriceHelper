using PoeAncientsPriceHelper;

namespace PoeAncientsPriceHelper.Tests;

public class OcrPackHelpTests
{
    [Theory]
    [InlineData(null, "en-US")]
    [InlineData("en", "en-US")]
    [InlineData("de", "de-DE")]
    [InlineData("fr", "fr-FR")]
    [InlineData("pt", "pt-BR")]
    [InlineData("ru", "ru-RU")]
    [InlineData("sp", "es-ES")]      // the app's own code for Spanish
    [InlineData("zh-TW", "zh-TW")]
    [InlineData("nonsense", "en-US")]
    public void InstallCommand_NamesTheRegionalPack(string? gameLanguage, string pack) =>
        Assert.Equal($"Add-WindowsCapability -Online -Name \"Language.OCR~~~{pack}~0.0.1.0\"",
            OcrPackHelp.InstallCommand(gameLanguage));

    [Fact]
    public void EveryShippedLocale_HasItsOwnPack()
    {
        foreach (var locale in NameTranslator.AvailableLocales())
            Assert.NotEqual("en-US", OcrPackHelp.PackTag(locale.Code));
    }

    [Fact]
    public void Message_IncludesTheCommand() =>
        Assert.Contains("THE COMMAND", OcrPackHelp.Message("THE COMMAND"));
}
