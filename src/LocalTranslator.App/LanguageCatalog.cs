namespace LocalTranslator.App;

internal sealed record LanguageOption(string? Code, string EnglishName);

internal static class LanguageCatalog
{
    public static LanguageOption Auto { get; } = new(null, "Automatic");

    public static string GetDetectedLabel(string? code, Localization text)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Equals("und", StringComparison.OrdinalIgnoreCase))
            return text["notDetected"];

        var normalized = code.ToLowerInvariant() switch
        {
            "zh" or "zh-hans" => "zh-CN",
            "zh-hant" => "zh-TW",
            _ => code
        };
        var separator = normalized.IndexOf('-');
        var baseCode = separator < 0 ? normalized : normalized[..separator];
        var options = Common.Concat(Other);
        var match = options.FirstOrDefault(option => string.Equals(option.Code, normalized, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault(option => string.Equals(option.Code, baseCode, StringComparison.OrdinalIgnoreCase));
        if (match is null) return code;
        var key = "language_" + match.Code!.Replace('-', '_');
        var label = text[key];
        return label == key ? match.EnglishName : label;
    }

    public static IReadOnlyList<LanguageOption> Common { get; } =
    [
        new("en", "English"), new("zh-CN", "Simplified Chinese"),
        new("zh-TW", "Traditional Chinese"), new("ja", "Japanese"),
        new("ko", "Korean"), new("fr", "French"), new("de", "German"),
        new("es", "Spanish"), new("pt", "Portuguese"), new("ru", "Russian"),
        new("it", "Italian"), new("ar", "Arabic"), new("vi", "Vietnamese"),
        new("th", "Thai"), new("id", "Indonesian"), new("hi", "Hindi")
    ];

    public static IReadOnlyList<LanguageOption> Other { get; } =
    [
        new("bn", "Bengali"), new("cs", "Czech"), new("da", "Danish"),
        new("nl", "Dutch"), new("fa", "Persian"), new("fi", "Finnish"),
        new("el", "Greek"), new("he", "Hebrew"), new("hu", "Hungarian"),
        new("km", "Khmer"), new("ms", "Malay"), new("my", "Burmese"),
        new("nb", "Norwegian"), new("pl", "Polish"), new("ro", "Romanian"),
        new("sv", "Swedish"), new("tl", "Filipino"), new("tr", "Turkish"),
        new("uk", "Ukrainian"), new("ur", "Urdu"), new("yue", "Cantonese")
    ];
}
