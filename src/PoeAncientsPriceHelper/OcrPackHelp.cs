namespace PoeAncientsPriceHelper;

// What to tell the user when Windows has no OCR language pack (#72, #75). The PowerShell command is
// given instead of a click path because the Settings pages differ between Windows versions.
internal static class OcrPackHelp
{
    // The Windows OCR pack for the app's Game-language code. Packs are regional, so a bare "de" needs a
    // region; anything unknown gets the English pack, the app's default recognizer.
    public static string PackTag(string? gameLanguage) => OcrScanner.OcrLanguageTag(gameLanguage) switch
    {
        "de" => "de-DE",
        "es" => "es-ES",
        "fr" => "fr-FR",
        "pt" => "pt-BR",
        "ru-RU" => "ru-RU",
        "zh-tw" => "zh-TW",
        _ => "en-US",
    };

    public static string InstallCommand(string? gameLanguage) =>
        $"Add-WindowsCapability -Online -Name \"Language.OCR~~~{PackTag(gameLanguage)}~0.0.1.0\"";

    public static string Message(string command) => Steps(command,
        "Windows is missing the text recognition (OCR) language pack this app uses to read the game, " +
        "so it can't show prices yet.");

    // Another pack is installed, but for a different alphabet (#84): prices work, with gaps.
    public static string WrongAlphabetMessage(string command) => Steps(command,
        "Windows is missing the text recognition (OCR) language pack for your game language. The app is " +
        "using a pack for another alphabet, so some items will show no price.");

    private static string Steps(string command, string problem) =>
        problem + "\n\n" +
        "To install it:\n" +
        "1. Right click the Start button and open Terminal (Admin) or PowerShell (Admin).\n" +
        "2. Paste this command and press Enter:\n\n" +
        command + "\n\n" +
        "3. When it finishes, restart this app.\n\n" +
        "Click OK to copy the command.";
}
