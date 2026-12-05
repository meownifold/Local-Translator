using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text;
using LocalTranslator.PortableAssets;

namespace LocalTranslator.Service;

/// <summary>Owns the local inference process, crash cleanup job, launcher settings, and model protocol.</summary>
internal sealed class LlamaBackend(ServiceOptions options, PortableAssetLayout assets, string? profileOverride = null) : IAsyncDisposable
{
    public string ModelProfile { get; } = profileOverride ?? options.ModelProfile;
    public string ModelAlias => ModelProfile == "lightweight" ? "hy-mt3-1.8b" : "hy-mt3-7b";
    private string ModelPath => ModelProfile == "lightweight" ? assets.LightweightModelPath : assets.ModelPath;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private Process? _process;
    private volatile bool _stopping;
    private SafeJobHandle? _job;
    public int? ProcessId { get { try { return _process is { HasExited: false } ? _process.Id : null; } catch (InvalidOperationException) { return null; } } }
    public int Port { get; private set; }
    public bool IsStopping => _stopping;

    public async Task<string?> StartAsync(CancellationToken token)
    {
        var binary = Path.Combine(assets.RuntimePath, "llama-server.exe");
        if (!File.Exists(binary)) return $"Missing model runtime: {binary}";
        if (!File.Exists(ModelPath)) return $"The {ModelProfile} model file is missing: {ModelPath}";
        try
        {
            var port = ReservePort();
            _job = SafeJobHandle.CreateKillOnClose();
            var start = new ProcessStartInfo(binary) { WorkingDirectory = assets.RuntimePath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var arg in new[] { "--model", ModelPath, "--alias", ModelAlias, "--host", "127.0.0.1", "--port", port.ToString(), "--device", "CUDA0", "--cors-origins", "localhost", "--gpu-layers", "all", "--ctx-size", (options.MaximumConcurrentRequests * 2048).ToString(), "--parallel", options.MaximumConcurrentRequests.ToString(), "--cont-batching", "--flash-attn", "on", "--jinja" }) start.ArgumentList.Add(arg);
            _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start llama-server.exe.");
            if (!_job.AssignProcess(_process.Handle)) throw new InvalidOperationException("Could not assign llama-server to the crash-cleanup job.");
            _ = DrainOutputAsync(_process);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            while (!deadline.IsCancellationRequested)
            {
                if (_process.HasExited) return $"llama-server exited with code {_process.ExitCode}.";
                try
                {
                    using var response = await _http.GetAsync($"http://127.0.0.1:{port}/health", deadline.Token);
                    if (response.IsSuccessStatusCode) { Port = port; return null; }
                }
                catch (HttpRequestException) { }
                await Task.Delay(500, deadline.Token);
            }
            return "llama-server did not become healthy within five minutes.";
        }
        catch (Exception ex)
        {
            await StopAsync();
            return $"Could not start llama-server: {ex.Message}";
        }
    }

    public async Task<TranslationResult> TranslateAsync(string text, string? source, string target, CancellationToken token)
    {
        string? detected = null;
        var longText = Encoding.UTF8.GetByteCount(text) > 2500;
        var hasLineBreaks = text.IndexOfAny(new[] { '\r', '\n' }) >= 0;
        if (!hasLineBreaks && MarkdownFence.TryOpen(text, out _))
            return new TranslationResult(text, source is null ? "und" : null);
        if (source is null && !longText && !hasLineBreaks)
        {
            detected = await DetectLanguageAsync(text, token);
            if (detected == "und") return new TranslationResult(text, detected);
            source = detected;
        }
        if (longText || hasLineBreaks)
        {
            var (translatedLong, longDetected) = await TranslateLongAsync(text, source, target, token);
            return new TranslationResult(translatedLong, source is null ? longDetected : null);
        }
        return new TranslationResult(await TranslatePieceAsync(text, source!, target, token, 0), detected);
    }

    private async Task<(string Text, string Detected)> TranslateLongAsync(string text, string? source, string target, CancellationToken token)
    {
        var output = new StringBuilder();
        var recognized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fence = MarkdownFence.None;
        foreach (var paragraph in TextSegments.Paragraphs(text))
        {
            // Markdown fenced blocks are data: keep every line and separator byte-for-character.
            if (fence.IsOpen)
            {
                output.Append(paragraph.Content).Append(paragraph.Separator);
                if (fence.Closes(paragraph.Content)) fence = MarkdownFence.None;
                continue;
            }
            if (MarkdownFence.TryOpen(paragraph.Content, out var openingFence))
            {
                output.Append(paragraph.Content).Append(paragraph.Separator);
                fence = openingFence;
                continue;
            }
            if (string.IsNullOrWhiteSpace(paragraph.Content)) { output.Append(paragraph.Content).Append(paragraph.Separator); continue; }
            var content = paragraph.Content;
            var marker = "";
            if (TryGetMarkdownPrefix(content, out var markdownMarker, out var markdownContent))
            {
                marker = markdownMarker;
                content = markdownContent;
                if (string.IsNullOrWhiteSpace(content))
                {
                    output.Append(paragraph.Content).Append(paragraph.Separator);
                    continue;
                }
            }
            output.Append(marker);
            var segments = TextSegments.Split(content, 2500);
            var sources = new string?[segments.Count];
            for (var i = 0; i < segments.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(segments[i].Text)) continue;
                sources[i] = source ?? await DetectLanguageAsync(segments[i].Text, token);
                if (source is null && sources[i] != "und") recognized.Add(LanguageCode(sources[i]!));
            }
            for (var i = 0; i < segments.Count; i++)
            {
                var part = segments[i].Text;
                if (string.IsNullOrWhiteSpace(part)) { output.Append(part); output.Append(segments[i].Separator); continue; }
                var pieceSource = sources[i];
                var translated = pieceSource is null or "und" ? part : await TranslatePieceAsync(part, pieceSource, target, token, 0);
                output.Append(translated);
                if (segments[i].Separator.Length > 0)
                    output.Append(segments[i].Separator);
                else if (i + 1 < segments.Count && sources[i] is not null and not "und" && sources[i + 1] is not null and not "und" && !NeedsNoSpaceJoin(target) && !EndsWithWhitespace(part) && !StartsWithWhitespace(segments[i + 1].Text))
                    output.Append(' ');
            }
            output.Append(paragraph.Separator);
        }
        return (output.ToString(), recognized.Count == 1 ? recognized.Single() : "und");
    }

    private async Task<string> TranslatePieceAsync(string text, string source, string target, CancellationToken token, int depth)
    {
        var prompt = $"Translate the following {LanguageName(source)} text into {LanguageName(target)}. Only output the translated text, without extra explanation.\n\n{text}";
        try
        {
            var (translated, finish) = await ChatAsync(prompt, 1024, token);
            if (finish != "length" && string.IsNullOrWhiteSpace(translated) && HasMeaningfulText(text))
                (translated, finish) = await ChatAsync(prompt, 1024, token);
            if (finish == "length")
            {
                if (depth >= 8 || text.Length < 2) throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "Translation exceeded the model output limit.");
                return await TranslateSplitAsync(text, source, target, token, depth);
            }
            if (string.IsNullOrWhiteSpace(translated))
            {
                // Retain the original piece if the model is still empty so a document is not lost.
                return text;
            }
            return translated;
        }
        catch (ContextSizeException)
        {
            if (depth >= 8 || text.Length < 2) throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "The text is too large for the model context.");
            return await TranslateSplitAsync(text, source, target, token, depth);
        }
    }

    private async Task<string> TranslateSplitAsync(string text, string source, string target, CancellationToken token, int depth)
    {
        var halves = TextSegments.Split(text, Math.Max(1, Encoding.UTF8.GetByteCount(text) / 2));
        if (halves.Count < 2) throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "The text is too large for the model context.");
        var result = new StringBuilder();
        for (var i = 0; i < halves.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(halves[i].Text)) result.Append(halves[i].Text);
            else result.Append(await TranslatePieceAsync(halves[i].Text, source, target, token, depth + 1));
            if (halves[i].Separator.Length > 0) result.Append(halves[i].Separator);
            else if (i + 1 < halves.Count && !NeedsNoSpaceJoin(target) && !EndsWithWhitespace(halves[i].Text) && !StartsWithWhitespace(halves[i + 1].Text)) result.Append(' ');
        }
        return result.ToString();
    }

    private static bool EndsWithWhitespace(string s) => s.Length > 0 && char.IsWhiteSpace(s[^1]);
    private static bool StartsWithWhitespace(string s) => s.Length > 0 && char.IsWhiteSpace(s[0]);
    private static bool HasMeaningfulText(string s) => s.EnumerateRunes().Any(Rune.IsLetterOrDigit);
    private static bool NeedsNoSpaceJoin(string target) => target.StartsWith("zh", StringComparison.OrdinalIgnoreCase) || target is "ja" or "ko";

    private static bool TryGetMarkdownPrefix(string line, out string prefix, out string content)
    {
        var markerEnd = 0;
        while (markerEnd < line.Length && markerEnd < 3 && line[markerEnd] == ' ') markerEnd++;
        var markerStart = markerEnd;
        if (markerEnd < line.Length && line[markerEnd] == '#')
        {
            while (markerEnd < line.Length && line[markerEnd] == '#') markerEnd++;
            if (markerEnd - markerStart is < 1 or > 6 || markerEnd >= line.Length || !char.IsWhiteSpace(line[markerEnd]))
                return NoPrefix(line, out prefix, out content);
        }
        else if (markerEnd < line.Length && line[markerEnd] is '-' or '+' or '*')
        {
            markerEnd++;
            if (markerEnd >= line.Length || !char.IsWhiteSpace(line[markerEnd]))
                return NoPrefix(line, out prefix, out content);
        }
        else if (markerEnd < line.Length && char.IsAsciiDigit(line[markerEnd]))
        {
            while (markerEnd < line.Length && char.IsAsciiDigit(line[markerEnd])) markerEnd++;
            if (markerEnd >= line.Length || line[markerEnd] is not ('.' or ')'))
                return NoPrefix(line, out prefix, out content);
            markerEnd++;
            if (markerEnd >= line.Length || !char.IsWhiteSpace(line[markerEnd]))
                return NoPrefix(line, out prefix, out content);
        }
        else return NoPrefix(line, out prefix, out content);

        while (markerEnd < line.Length && char.IsWhiteSpace(line[markerEnd])) markerEnd++;
        prefix = line[..markerEnd];
        content = line[markerEnd..];
        return true;
    }

    private static bool NoPrefix(string line, out string prefix, out string content)
    {
        prefix = "";
        content = line;
        return false;
    }

    private async Task<string> DetectLanguageAsync(string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var shortTextLanguage = ShortLanguageDetector.TryDetect(text);
        token.ThrowIfCancellationRequested();
        if (shortTextLanguage is not null)
            return LanguageCode(shortTextLanguage);

        var prompt = $"Identify the language of the following text. Reply with only its ISO 639-1 language code, or und if it cannot be identified.\n\n{text}";
        string? content;
        string? finish;
        try { (content, finish) = await ChatAsync(prompt, 8, token); }
        catch (ContextSizeException) { return "und"; }
        var detected = ParseLanguageReply(content, finish);
        if (detected != "und" || text.Length > 120 || text.Count(char.IsLetter) < 5)
            return detected;

        // The translation model also recognizes short headings when queried in Chinese.
        var retryPrompt = $"判断下列短语是用哪种语言写的。只输出语言名称（例如英语、法语、德语），如果该短语没有可识别的语言信息，输出未知。\n\n{text}";
        string? retry;
        string? retryFinish;
        try { (retry, retryFinish) = await ChatAsync(retryPrompt, 16, token, temperature: 0); }
        catch (ContextSizeException) { return "und"; }
        return ParseLanguageReply(retry, retryFinish);
    }

    private static string ParseLanguageReply(string? content, string? finishReason) =>
        finishReason == "length" || string.IsNullOrWhiteSpace(content)
            ? "und"
            : LanguageCode(content.Trim('`', '.', '。', ' ', '\n', '\r'));

    private async Task<(string? Content, string? FinishReason)> ChatAsync(string prompt, int maxTokens, CancellationToken token, double temperature = 0.7)
    {
        var payload = new { model = ModelAlias, messages = new[] { new { role = "user", content = prompt } }, temperature, top_p = 0.6, top_k = 20, repeat_penalty = 1.05, max_tokens = maxTokens, stream = false };
        HttpResponseMessage response;
        try { response = await _http.PostAsJsonAsync($"http://127.0.0.1:{Port}/v1/chat/completions", payload, token); }
        catch (HttpRequestException) { throw new ServiceFailureException(503, "UNAVAILABLE", "MODEL_UNAVAILABLE", "The local model process is unavailable."); }
        using (response)
        {
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode == 503) throw new ServiceFailureException(503, "UNAVAILABLE", "MODEL_UNAVAILABLE", "The local model is not ready to translate requests.");
            if ((int)response.StatusCode is 400 or 413)
            {
                var body = await response.Content.ReadAsStringAsync(token);
                if ((int)response.StatusCode == 413 || body.Contains("exceed_context_size_error", StringComparison.OrdinalIgnoreCase) || body.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase) || body.Contains("prompt too long", StringComparison.OrdinalIgnoreCase) || body.Contains("too many tokens", StringComparison.OrdinalIgnoreCase) || body.Contains("input exceeds", StringComparison.OrdinalIgnoreCase)) throw new ContextSizeException();
                throw new ServiceFailureException(400, "INVALID_ARGUMENT", "INVALID_TRANSLATION_REQUEST", "The model rejected this input.");
            }
            throw new ServiceFailureException(500, "INTERNAL", "MODEL_REQUEST_FAILED", "The local model could not complete the translation.");
        }
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        var choice = json.RootElement.GetProperty("choices")[0];
        return (choice.GetProperty("message").GetProperty("content").GetString()?.Trim(), choice.GetProperty("finish_reason").GetString());
        }
    }

    private static string LanguageCode(string value) => value.ToLowerInvariant() switch
    {
        "英语" or "英文" => "en", "法语" or "法文" => "fr", "德语" or "德文" => "de", "西班牙语" => "es",
        "中文" or "汉语" or "简体中文" => "zh-CN", "繁体中文" => "zh-TW", "日语" or "日文" => "ja", "韩语" or "朝鲜语" => "ko",
        "越南语" => "vi", "俄语" => "ru", "葡萄牙语" => "pt", "意大利语" => "it", "泰语" => "th", "印度尼西亚语" or "印尼语" => "id", "阿拉伯语" => "ar",
        "en" or "english" => "en", "vi" or "vietnamese" => "vi", "zh" or "zh-cn" or "chinese" or "simplified chinese" => "zh-CN",
        "ja" or "japanese" => "ja", "ko" or "korean" => "ko", "fr" or "french" => "fr", "de" or "german" => "de", "es" or "spanish" => "es",
        "ru" or "russian" => "ru", "pt" or "portuguese" => "pt", "it" or "italian" => "it", "th" or "thai" => "th", "id" or "indonesian" => "id", "ar" or "arabic" => "ar", "und" or "unknown" => "und",
        _ => System.Text.RegularExpressions.Regex.IsMatch(value, @"^[a-z]{2,3}(?:-[a-z0-9]{2,8})*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant) ? value : "und"
    };

    public async Task WatchAsync(CancellationToken token)
    {
        if (_process is null) return;
        try { await _process.WaitForExitAsync(token); }
        catch (OperationCanceledException) { return; }
        catch (InvalidOperationException) { return; }
    }

    public async Task StopAsync()
    {
        _stopping = true;
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"Backend shutdown: {ex.Message}"); }
        _job?.Dispose(); _job = null;
    }

    private static int ReservePort() { using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start(); return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; }
    private static async Task DrainOutputAsync(Process process) { try { while (await process.StandardError.ReadLineAsync() is not null) { } } catch { } try { while (await process.StandardOutput.ReadLineAsync() is not null) { } } catch { } }
    private static string LanguageName(string code) => code.ToLowerInvariant() switch
    {
        "zh-cn" or "zh" => "Simplified Chinese", "zh-tw" => "Traditional Chinese", "en" => "English", "vi" => "Vietnamese",
        "ja" => "Japanese", "ko" => "Korean", "fr" => "French", "de" => "German", "es" => "Spanish", "ru" => "Russian",
        "pt" => "Portuguese", "it" => "Italian", "th" => "Thai", "id" => "Indonesian", "ar" => "Arabic",
        "tl" => "Filipino", "yue" => "Cantonese", _ => EnglishLanguageName(code)
    };

    private static string EnglishLanguageName(string code)
    {
        try { return System.Globalization.CultureInfo.GetCultureInfo(code).EnglishName; }
        catch (System.Globalization.CultureNotFoundException) { return code; }
    }

    public async ValueTask DisposeAsync() { await StopAsync(); _process?.Dispose(); _http.Dispose(); }
}

/// <summary>Recognizes CommonMark-style backtick and tilde fences without rewriting their contents.</summary>
internal readonly record struct MarkdownFence(char Marker, int Length)
{
    public static MarkdownFence None => default;
    public bool IsOpen => Marker is '`' or '~';

    public bool Closes(string line)
    {
        var (marker, count, tail) = ReadRun(line);
        return marker == Marker && count >= Length && tail.All(char.IsWhiteSpace);
    }

    public static bool TryOpen(string line, out MarkdownFence fence)
    {
        var (marker, count, tail) = ReadRun(line);
        fence = None;
        if (count < 3 || marker is not ('`' or '~')) return false;
        // A backtick fence's info string cannot itself contain a backtick.
        if (marker == '`' && tail.Contains('`')) return false;
        fence = new MarkdownFence(marker, count);
        return true;
    }

    private static (char Marker, int Count, string Tail) ReadRun(string line)
    {
        var index = 0;
        while (index < line.Length && index < 3 && line[index] == ' ') index++;
        if (index >= line.Length || line[index] is not ('`' or '~')) return ('\0', 0, "");
        var marker = line[index];
        var start = index++;
        while (index < line.Length && line[index] == marker) index++;
        return (marker, index - start, line[index..]);
    }
}

internal sealed class ContextSizeException : Exception;

/// <summary>Splits at Unicode scalar boundaries, preferring sentence punctuation and whitespace.</summary>
internal static class TextSegments
{
    internal sealed record Segment(string Text, string Separator);
    internal sealed record Paragraph(string Content, string Separator);

    public static List<Paragraph> Paragraphs(string text)
    {
        var result = new List<Paragraph>();
        var start = 0;
        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '\r' || text[i] == '\n')
            {
                var end = i;
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i += 2; else i++;
                result.Add(new Paragraph(text[start..end], text[end..i]));
                start = i;
            }
            else i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
        }
        if (start < text.Length || result.Count == 0) result.Add(new Paragraph(text[start..], ""));
        return result;
    }

    public static List<Segment> Split(string text, int maxBytes)
    {
        var result = new List<Segment>();
        var start = 0;
        while (start < text.Length)
        {
            var i = start;
            var lastGood = start;
            var preferred = -1;
            var bytes = 0;
            while (i < text.Length)
            {
                var scalar = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
                var scalarBytes = Encoding.UTF8.GetByteCount(text.AsSpan(i, scalar));
                if (bytes + scalarBytes > maxBytes) break;
                bytes += scalarBytes;
                i += scalar;
                lastGood = i;
                var c = text[i - scalar];
                if (char.IsWhiteSpace(c) || c is '.' or '!' or '?' or '。' or '！' or '？' or ';' or '；') preferred = i;
            }
            var end = i == text.Length ? i : preferred > start ? preferred : lastGood;
            if (end <= start) end = Math.Min(text.Length, start + (char.IsHighSurrogate(text[start]) && start + 1 < text.Length ? 2 : 1));
            var separator = "";
            var separatorStart = end;
            var separatorEnd = end;
            if (separatorStart > start && char.IsWhiteSpace(text[separatorStart - 1]))
            {
                while (separatorStart > start && char.IsWhiteSpace(text[separatorStart - 1])) separatorStart--;
                separatorEnd = end;
                while (separatorEnd < text.Length && char.IsWhiteSpace(text[separatorEnd])) separatorEnd++;
            }
            else
            {
                while (separatorEnd < text.Length && char.IsWhiteSpace(text[separatorEnd])) separatorEnd++;
            }
            if (separatorEnd > separatorStart)
            {
                separator = text[separatorStart..separatorEnd];
                end = separatorStart;
            }
            result.Add(new Segment(text[start..end], separator));
            start = separator.Length > 0 ? separatorEnd : end;
        }
        if (result.Count == 0) result.Add(new Segment(text, ""));
        return result;
    }
}

internal sealed class SafeJobHandle : SafeHandle
{
    private SafeJobHandle() : base(IntPtr.Zero, true) { }
    public override bool IsInvalid => handle == IntPtr.Zero;
    public static SafeJobHandle CreateKillOnClose()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var info = new ExtendedLimitInformation();
        info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
        var infoLength = (uint)Marshal.SizeOf<ExtendedLimitInformation>();
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, infoLength))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return job;
    }

    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;

    public bool AssignProcess(IntPtr process) => AssignProcessToJobObject(this, process);
    protected override bool ReleaseHandle() => CloseHandle(handle);
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeJobHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeJobHandle job, int infoClass, ref ExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
