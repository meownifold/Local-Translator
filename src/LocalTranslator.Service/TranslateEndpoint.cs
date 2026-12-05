using System.Text;
using System.Text.Json;

namespace LocalTranslator.Service;

internal static class TranslateEndpoint
{
    // Escaped supplementary characters can use 12 JSON bytes per scalar, so
    // 30,000 code points fit comfortably with the request envelope in 512 KiB.
    private const int MaxBodyBytes = 512 * 1024;
    private const int MaxContentCodePoints = 30_000;

    public static async Task<IResult> HandleAsync(HttpContext context, ServiceLifecycle service)
    {
        var endpointPath = context.Request.RouteValues["path"]?.ToString() ?? string.Empty;
        if (!System.Text.RegularExpressions.Regex.IsMatch(endpointPath, @"^projects/[^/:]+(?::translateText|/locations/global:translateText)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            return Results.NotFound(new { error = new { code = 404, message = "Unknown endpoint.", status = "NOT_FOUND" } });
        service.EnsureAccepting();
        if (!context.Request.HasJsonContentType())
            throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "Content-Type must be application/json.");
        if (context.Request.ContentLength is > MaxBodyBytes)
            throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "Request body exceeds the 512 KiB JSON envelope limit.");
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
        {
            if (body.Length > MaxBodyBytes - read)
                throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "Request body exceeds the 512 KiB JSON envelope limit.");
            await body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
        }
        if (body.Length == 0)
            throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "Request must contain a JSON body.");
        TranslateRequest request;
        try { request = JsonSerializer.Deserialize<TranslateRequest>(body.ToArray(), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new JsonException(); }
        catch (JsonException) { throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "Request body must be valid UTF-8 JSON."); }
        if (request.Contents is null || request.Contents.Length == 0 || request.Contents.Any(string.IsNullOrWhiteSpace))
            throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "contents must be a non-empty array of non-empty strings.");
        if (ExceedsCodePointLimit(request.Contents))
            throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "The total number of Unicode code points across contents must not exceed 30,000.");
        if (string.IsNullOrWhiteSpace(request.TargetLanguageCode))
            throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "targetLanguageCode is required.");
        if (!ValidLanguageCode(request.TargetLanguageCode) || (request.SourceLanguageCode is not null && !ValidLanguageCode(request.SourceLanguageCode)))
            throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "Language codes must use valid ISO or BCP-47 syntax.");
        if (request.MimeType is not (null or "text/plain"))
            throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "Only mimeType text/plain is supported.");

        var translations = await service.TranslateAsync(request.Contents, request.SourceLanguageCode, request.TargetLanguageCode, context.RequestAborted);
        var response = translations.Select(item =>
        {
            var fields = new Dictionary<string, object?> { ["translatedText"] = item.TranslatedText };
            if (request.SourceLanguageCode is null && item.DetectedLanguageCode is not null) fields["detectedLanguageCode"] = item.DetectedLanguageCode;
            return fields;
        });
        return Results.Json(new { translations = response });
    }

    private static bool ValidLanguageCode(string code) => System.Text.RegularExpressions.Regex.IsMatch(code, @"^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool ExceedsCodePointLimit(IEnumerable<string> contents)
    {
        var count = 0;
        foreach (var content in contents)
        foreach (var _ in content.EnumerateRunes())
        {
            if (count == MaxContentCodePoints) return true;
            count++;
        }
        return false;
    }

    private sealed record TranslateRequest(string[]? Contents, string? MimeType, string? SourceLanguageCode, string? TargetLanguageCode);
}

internal sealed class ApiErrorMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try { await next(context); }
        catch (ServiceFailureException ex) when (!context.Response.HasStarted) { await WriteError(context, ex.Code, ex.Status, ex.Reason, ex.Message); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            Console.Error.WriteLine(ex);
            await WriteError(context, 500, "INTERNAL", "MODEL_REQUEST_FAILED", "The translation could not be completed.");
        }
    }

    private static async Task WriteError(HttpContext context, int code, string status, string reason, string message)
    {
        context.Response.StatusCode = code;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new { error = new { code, message, status, details = new[] { new ErrorInfo("type.googleapis.com/google.rpc.ErrorInfo", reason, "local-translator") } } });
    }

    private sealed record ErrorInfo([property: System.Text.Json.Serialization.JsonPropertyName("@type")] string Type, string Reason, string Domain);
}
