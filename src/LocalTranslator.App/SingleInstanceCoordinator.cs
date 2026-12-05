using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Runtime.InteropServices;

namespace LocalTranslator.App;

/// <summary>Coordinates launches belonging to the same Windows user and session.</summary>
internal sealed class SingleInstanceCoordinator : IDisposable
{
    private const string PipePrefix = "LocalTranslator-";
    private readonly Mutex _instanceMutex;
    private readonly string _pipeName;
    private readonly Action _activate;
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;

    private SingleInstanceCoordinator(Mutex instanceMutex, string pipeName, Action activate)
    {
        _instanceMutex = instanceMutex;
        _pipeName = pipeName;
        _activate = activate;
    }

    public static bool TryStart(Action activate, out SingleInstanceCoordinator? coordinator, out Task<bool> duplicateActivation)
    {
        ArgumentNullException.ThrowIfNull(activate);
        var identity = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Unable to determine the current Windows user.");
        var session = ProcessSessionId();
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
        var mutexName = $"Local\\LocalTranslator-{suffix}-{session}";
        var pipeName = $"{PipePrefix}{suffix}-{session}";
        var mutex = new Mutex(initiallyOwned: false, name: mutexName, createdNew: out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            coordinator = null;
            duplicateActivation = SignalPrimaryAsync(pipeName);
            return false;
        }

        coordinator = new SingleInstanceCoordinator(mutex, pipeName, activate);
        _ = coordinator.ListenAsync();
        duplicateActivation = Task.FromResult(false);
        return true;
    }

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                var processId = BitConverter.GetBytes(Environment.ProcessId);
                await server.WriteAsync(processId, _stop.Token).ConfigureAwait(false);
                await server.FlushAsync(_stop.Token).ConfigureAwait(false);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                var command = await server.ReadByteAsync(requestTimeout.Token).ConfigureAwait(false);
                if (command == 1) _activate();
                await server.WriteAsync(new byte[] { 1 }, _stop.Token).ConfigureAwait(false);
                await server.FlushAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { if (_stop.IsCancellationRequested) break; }
            catch (IOException) { }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { break; }
            finally { server?.Dispose(); }
        }
    }

    private static async Task<bool> SignalPrimaryAsync(string pipeName)
    {
        // The primary owns the mutex before its async pipe listener is necessarily ready.
        // Retry during that startup window; the second process never creates UI or services.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(300).ConfigureAwait(false);
                var primaryId = new byte[sizeof(int)];
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await client.ReadExactlyAsync(primaryId, timeout.Token).ConfigureAwait(false);
                var primaryProcessId = BitConverter.ToInt32(primaryId);
                if (primaryProcessId > 0) AllowSetForegroundWindow((uint)primaryProcessId);
                await client.WriteAsync(new byte[] { 1 }, timeout.Token).ConfigureAwait(false);
                await client.FlushAsync(timeout.Token).ConfigureAwait(false);
                var ack = new byte[1];
                await client.ReadExactlyAsync(ack, timeout.Token).ConfigureAwait(false);
                return ack[0] == 1;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or UnauthorizedAccessException or ObjectDisposedException)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
        return false;
    }

    private static int ProcessSessionId()
    {
        if (!ProcessIdToSessionId((uint)Environment.ProcessId, out var sessionId))
            throw new InvalidOperationException("Unable to determine the current Windows session.");
        return checked((int)sessionId);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _instanceMutex.Dispose();
        _stop.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}

internal static class PipeStreamExtensions
{
    public static async Task<int> ReadByteAsync(this Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        return read == 0 ? -1 : buffer[0];
    }
}
