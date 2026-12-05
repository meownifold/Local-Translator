using System.Text.Json;
using System.Net;
using System.Net.Sockets;

namespace LocalTranslator.Service;

internal sealed record ServiceOptions(int Port, string BindAddress, int RequestTimeoutSeconds, int MaximumConcurrentRequests, string ModelProfile, bool ShowHelp)
{
    public static ServiceOptions Load(string[] args)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "translator.settings.json");
        Settings? settings = File.Exists(path) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null;
        var port = settings?.Port ?? 18765;
        var bind = settings?.BindAddress ?? "127.0.0.1";
        var timeout = settings?.RequestTimeoutSeconds ?? 600;
        var concurrency = settings?.MaximumConcurrentRequests ?? 16;
        var profile = settings?.ModelProfile ?? "standard";
        var help = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--help" or "-h") help = true;
            else if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out var p)) port = p;
            else if (args[i] == "--bind" && i + 1 < args.Length) bind = args[++i];
            else if (args[i] == "--profile" && i + 1 < args.Length) profile = args[++i];
            else throw new ArgumentException($"Unknown or incomplete argument: {args[i]}");
        }
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");
        if (timeout is < 1 or > 86400) throw new ArgumentOutOfRangeException(nameof(timeout), "RequestTimeoutSeconds must be between 1 and 86400.");
        if (concurrency is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(concurrency), "MaximumConcurrentRequests must be between 1 and 256.");
        if (profile is not ("standard" or "lightweight")) throw new ArgumentException("Profile must be 'standard' or 'lightweight'.");
        if (bind != "localhost" && (!IPAddress.TryParse(bind, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork))
            throw new ArgumentException("BindAddress must be localhost or an IPv4 address (for example 127.0.0.1 or a Hyper-V interface address).");
        return new(port, bind, timeout, concurrency, profile, help);
    }

    private sealed class Settings
    {
        public int? Port { get; init; }
        public string? BindAddress { get; init; }
        public int? RequestTimeoutSeconds { get; init; }
        public int? MaximumConcurrentRequests { get; init; }
        public string? ModelProfile { get; init; }
    }
}
