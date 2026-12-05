using System.Diagnostics;

namespace LocalTranslator.App;

/// <summary>Owns the resident GUI's service snapshot and all lifecycle commands.</summary>
internal sealed class ServiceCoordinator
{
    private readonly ServiceControlClient _transport = new();
    private Process? _launchedProcess;
    private bool _commandInProgress;
    private bool _exitCommandInProgress;
    private int? _retryPortAfterFailure;
    private string _profile = "standard";

    public ServiceStatus? Current { get; private set; }
    public bool ExitRequested { get; private set; }
    public event Action<ServiceStatus?>? Changed;
    public string? LastError { get; private set; }

    public async Task<ServiceStatus?> RefreshAsync()
    {
        var status = await _transport.TryStatusAsync();
        if (status is not null)
        {
            Set(status);
            return status;
        }

        if (Current is { } previous && !IsAlive(previous.ProcessId))
        {
            if (previous.State == "stopping")
                Set(new ServiceStatus("stopped", previous.Port, null, null));
            else if (previous.State is "starting" or "running")
                Set(new ServiceStatus("failed", previous.Port, "serviceProcessExited", previous.ProcessId));
            else if (previous.State is "stopped" or "failed")
                Changed?.Invoke(Current);
        }
        else if (Current is null && _launchedProcess is { HasExited: true } exited)
        {
            Set(new ServiceStatus("failed", 18765, "serviceStartExited", exited.Id));
        }
        else if (Current is null && FindServiceProcess() is { } discovered)
        {
            using (discovered) Set(new ServiceStatus("starting", 18765, null, discovered.Id));
        }
        else if (Current is null)
        {
            // No control endpoint and no service process means absence is confirmed.
            // Keep a discovered/live process in the branch above so an unavailable
            // control pipe is never mistaken for a stopped service.
            Set(new ServiceStatus("stopped", 18765, null, null));
        }
        if (_retryPortAfterFailure is { } retryPort && Current is { State: "stopped" or "failed" } stopped && !IsAlive(stopped.ProcessId))
            StartService(retryPort);
        return Current;
    }

    public async Task ToggleAsync(int port, bool force = false, string? profile = null)
    {
        if (profile is "standard" or "lightweight") _profile = profile;
        if (_commandInProgress) return;
        _commandInProgress = true;
        try
        {
            var status = await RefreshAsync();
            if (status is null && Current is { } stale && IsAlive(stale.ProcessId))
                throw new IOException("controlBusy");

            if (status is null || status.State == "stopped" || (status.State == "failed" && !IsAlive(status.ProcessId)))
            {
                if (force) return;
                EnsureValidPort(port);
                StartService(port, profile ?? _profile);
                return;
            }
            if (status.State == "stopping")
            {
                await SendAsync("forceStop");
                return;
            }
            if (status.State == "failed")
            {
                _retryPortAfterFailure = port;
                await SendAsync("forceStop");
                return;
            }
            await SendAsync("stop");
        }
        finally { _commandInProgress = false; }
    }

    public async Task SendAsync(string command)
    {
        var response = await _transport.SendAsync(command);
        Set(response);
    }

    public async Task<ServiceStatus> SwitchModelAsync(string profile)
    {
        if (profile is not ("standard" or "lightweight")) throw new ArgumentOutOfRangeException(nameof(profile));
        var response = await _transport.SwitchModelAsync(profile);
        // Older services answer unsupported commands as {"error":"Unknown command"}.
        // Reject that shape before publishing it as the current status.
        if (string.IsNullOrWhiteSpace(response.State) || string.Equals(response.Error, "Unknown command", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("profileSwitchUnsupported");
        Set(response);
        return response;
    }

    /// <returns>true only after no service process remains.</returns>
    public async Task<bool> RequestExitAsync(bool force)
    {
        if (_exitCommandInProgress) return false;
        _exitCommandInProgress = true;
        try
        {
            var status = await RefreshAsync();
            if (status is null && Current is null)
            {
                ExitRequested = true;
                return true;
            }
            else if (status is not null && !IsAlive(status.ProcessId))
            {
                if (status.State == "stopping") Set(new ServiceStatus("stopped", status.Port, null, null));
                if (status.State is "stopped" or "failed") { ExitRequested = true; return true; }
            }

            status ??= Current;
            if (status is null) { ExitRequested = true; return true; }
            if (status.State is "stopped" or "failed")
            {
                if (!IsAlive(status.ProcessId)) { ExitRequested = true; return true; }
            }
            if (!ExitRequested && !force)
            {
                ExitRequested = true;
                LastError = null;
                await SendAsync("stop");
                return false;
            }
            ExitRequested = true;
            await SendAsync("forceStop");
            return false;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
        finally { _exitCommandInProgress = false; }
    }

    public bool CanFinishExit => ExitRequested && (Current is null || Current.State is "stopped" or "failed") && !IsAlive(Current?.ProcessId);

    private void Set(ServiceStatus? status) { Current = status; Changed?.Invoke(status); }
    private void StartService(int port, string? profile = null)
    {
        _profile = profile ?? _profile;
        _launchedProcess = ServiceControlClient.StartService(port, _profile);
        _retryPortAfterFailure = null;
        Set(new ServiceStatus("starting", port, null, _launchedProcess.Id));
    }
    private static void EnsureValidPort(int port) { if (port is < 1 or > 65535) throw new InvalidOperationException("invalidPortRange"); }
    private static bool IsAlive(int? pid)
    {
        if (pid is null) return false;
        try { using var process = Process.GetProcessById(pid.Value); return !process.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static Process? FindServiceProcess()
    {
        foreach (var process in Process.GetProcessesByName("Translator.Service"))
        {
            try { if (!process.HasExited) return process; }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
        return null;
    }
}
