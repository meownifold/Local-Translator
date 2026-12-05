using Lingua;

namespace LocalTranslator.Service;

internal static class ShortLanguageDetector
{
    private const double MinimumScore = 0.20;
    private const double MinimumLead = 0.10;
    private static readonly Lazy<LanguageDetector> Detector = new(() =>
        LanguageDetectorBuilder.FromAllLanguages().Build());

    public static string? TryDetect(string text)
    {
        // Single words often have different meanings in different languages.
        text = text.Trim();
        if (text.Length > 120 || !text.Any(char.IsWhiteSpace) || text.Count(char.IsLetter) < 5)
            return null;

        var candidates = Detector.Value.ComputeLanguageConfidenceValues(text).Take(2).ToArray();
        if (candidates.Length < 2 || candidates[0].Key == Language.Unknown ||
            candidates[0].Value < MinimumScore || candidates[0].Value - candidates[1].Value < MinimumLead)
            return null;

        return candidates[0].Key.IsoCode6391().ToString().ToLowerInvariant();
    }
}
