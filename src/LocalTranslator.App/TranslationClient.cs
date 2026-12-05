using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LocalTranslator.App;

internal sealed class TranslationClient
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(10) };

    public async Task<TranslationResult> TranslateAsync(string text, string? sourceLanguage, string targetLanguage, int port)
    {
        var url = $"http://127.0.0.1:{port}/v3/projects/local:translateText";
        using var response = await Http.PostAsJsonAsync(url, new
        {
            contents = new[] { text }, mimeType = "text/plain",
            sourceLanguageCode = sourceLanguage, targetLanguageCode = targetLanguage
        });
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!response.IsSuccessStatusCode)
        {
            var message = document.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var errorMessage)
                ? errorMessage.GetString() : null;
            throw new TranslationException(message ?? $"Translation failed with HTTP {(int)response.StatusCode}.", response.StatusCode);
        }
        var translation = document.RootElement.GetProperty("translations")[0];
        var detectedLanguage = translation.TryGetProperty("detectedLanguageCode", out var code)
            ? code.GetString() : null;
        return new TranslationResult(translation.GetProperty("translatedText").GetString() ?? string.Empty, detectedLanguage);
    }
}

internal sealed record TranslationResult(string Text, string? DetectedLanguageCode);

internal sealed class TranslationException(string message, HttpStatusCode statusCode) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}
