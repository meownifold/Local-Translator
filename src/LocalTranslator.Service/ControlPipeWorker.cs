using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LocalTranslator.Service;

internal sealed class ControlPipeWorker(ServiceLifecycle service, IHostApplicationLifetime lifetime) : BackgroundService
{
    private const string PipeName = "LocalTranslator.Control.v1";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var stopRequested = false;
            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                readDeadline.CancelAfter(TimeSpan.FromSeconds(3));
                var line = await reader.ReadLineAsync(readDeadline.Token);
                var command = line is null ? "status" : JsonDocument.Parse(line).RootElement.TryGetProperty("command", out var value) ? value.GetString() : null;
                stopRequested = command is "stop" or "forceStop";
                if (command == "stop") service.RequestStop(force: false);
                else if (command == "forceStop") service.RequestStop(force: true);
                else if (command == "switchModel")
                {
                    var root = JsonDocument.Parse(line!);
                    var profile = root.RootElement.TryGetProperty("modelProfile", out var model) ? model.GetString() : null;
                    service.SwitchModel(profile ?? "");
                    await writer.WriteLineAsync(JsonSerializer.Serialize(service.Snapshot(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                    continue;
                }
                else if (command is not ("status" or null)) { await writer.WriteLineAsync(JsonSerializer.Serialize(new { error = "Unknown command" })); continue; }
                await writer.WriteLineAsync(JsonSerializer.Serialize(service.Snapshot(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { Console.Error.WriteLine($"Control pipe: {ex.Message}"); }
            finally { if (stopRequested) _ = StopAfterShutdownAsync(service, lifetime, stoppingToken); }
        }
    }

    private static async Task StopAfterShutdownAsync(ServiceLifecycle service, IHostApplicationLifetime lifetime, CancellationToken token)
    {
        try { await service.Completion.WaitAsync(token); }
        catch (OperationCanceledException) { return; }
        lifetime.StopApplication();
    }
}
