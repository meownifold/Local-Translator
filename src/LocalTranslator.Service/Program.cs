using LocalTranslator.Service;
using LocalTranslator.PortableAssets;

var options = ServiceOptions.Load(args);
if (options.ShowHelp)
{
    Console.WriteLine("Translator.Service.exe [--port <1-65535>] [--bind 127.0.0.1] [--profile standard|lightweight]");
    return;
}

using var instance = SingleInstanceLock.TryAcquire();
if (instance is null)
{
    Console.Error.WriteLine("Another Local Translator service is already running.");
    Environment.ExitCode = 2;
    return;
}

var assets = PortableAssetLayout.Discover(AppContext.BaseDirectory);
var lifecycle = new ServiceLifecycle(options, assets);
var builder = WebApplication.CreateBuilder(args: []);
var bindUrls = options.BindAddress is "127.0.0.1" or "localhost" or "0.0.0.0"
    ? new[] { $"http://{options.BindAddress}:{options.Port}" }
    : new[] { $"http://127.0.0.1:{options.Port}", $"http://{options.BindAddress}:{options.Port}" };
builder.WebHost.UseUrls(bindUrls);
builder.Services.AddSingleton(lifecycle);
builder.Services.AddHostedService<ControlPipeWorker>();
var app = builder.Build();
app.UseMiddleware<ApiErrorMiddleware>();
app.MapGet("/health", (ServiceLifecycle state) => state.Health());
app.MapPost("/v3/{**path}", TranslateEndpoint.HandleAsync);

try
{
    await app.StartAsync();
    await lifecycle.StartAsync(CancellationToken.None);
    if (lifecycle.State == ServiceState.Running)
    {
        await lifecycle.WatchBackendsAsync(app.Lifetime.ApplicationStopping);
    }
    await app.WaitForShutdownAsync();
}
catch (Exception ex)
{
    lifecycle.Fail(ex.Message);
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
}
finally
{
    await lifecycle.DisposeAsync();
}
