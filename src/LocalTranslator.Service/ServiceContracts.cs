namespace LocalTranslator.Service;

/// <summary>Internal failure contract shared by service logic and the HTTP error formatter.</summary>
internal sealed class ServiceFailureException(int code, string status, string reason, string message) : Exception(message)
{
    public int Code { get; } = code;
    public string Status { get; } = status;
    public string Reason { get; } = reason;
}

/// <summary>One translated content item, optionally including detected source language.</summary>
internal sealed record TranslationResult(string TranslatedText, string? DetectedLanguageCode = null);
