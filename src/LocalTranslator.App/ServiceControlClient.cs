using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LocalTranslator.App;

public sealed record ServiceStatus(string State, int Port, string? Error, int? ProcessId, string? ModelProfile = null,
    string? PendingModelProfile = null, string? SwitchError = null);

internal sealed class ServiceControlClient
{
    private const string PipeName = "LocalTranslator.Control.v1";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public async Task<ServiceStatus> SendAsync(string command, CancellationToken cancellationToken = default)
        => await SendCoreAsync(new { command }, cancellationToken);

    public async Task<ServiceStatus> SwitchModelAsync(string profile, CancellationToken cancellationToken = default)
        => await SendCoreAsync(new { command = "switchModel", modelProfile = profile }, cancellationToken);

    private async Task<ServiceStatus> SendCoreAsync(object request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(800, deadline.Token);
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions).AsMemory(), deadline.Token);
        var line = await reader.ReadLineAsync(deadline.Token);
        if (string.IsNullOrWhiteSpace(line)) throw new IOException(Localization.Load("en")["servicePipeEmpty"]);
        return JsonSerializer.Deserialize<ServiceStatus>(line, JsonOptions)
            ?? throw new IOException(Localization.Load("en")["servicePipeInvalid"]);
    }

    public async Task<ServiceStatus?> TryStatusAsync()
    {
        try { return await SendAsync("status"); }
        catch (TimeoutException) { return null; }
        catch (IOException) { return null; }
        catch (System.UnauthorizedAccessException) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    public static Process StartService(int port, string profile)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "Translator.Service.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException(Localization.Load("en")["serviceExeMissing"], executable);
        return Process.Start(new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "--port", port.ToString(), "--profile", profile } })
            ?? throw new InvalidOperationException(Localization.Load("en")["serviceLaunchFailed"]);
    }
}
