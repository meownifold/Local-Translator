using Microsoft.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;
using WinRT.Interop;
using LocalTranslator.PortableAssets;

namespace LocalTranslator.App;

public partial class App : Application
{
    private MainWindow? _window;
    private TrayIconHost? _tray;
    private bool _exitRequested;
    private SingleInstanceCoordinator? _singleInstance;
    private DispatcherQueue? _dispatcherQueue;
    private bool _activationPending;
    private readonly ServiceCoordinator _services = new();

    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        if (!SingleInstanceCoordinator.TryStart(ActivatePrimaryWindow, out _singleInstance, out var duplicateActivation))
        {
            var signaledPrimary = await duplicateActivation;
            if (signaledPrimary || !SingleInstanceCoordinator.TryStart(ActivatePrimaryWindow, out _singleInstance, out _))
            {
                Exit();
                return;
            }
        }
        _window = new MainWindow(PortableAssetLayout.Discover(AppContext.BaseDirectory), _services);
        var appWindow = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(_window)));
        appWindow.Closing += (_, e) =>
        {
            if (!_exitRequested)
            {
                e.Cancel = true;
                appWindow.Hide();
            }
        };
        _tray = new TrayIconHost(WindowNative.GetWindowHandle(_window), ShowWindow, async () => await ToggleFromTrayAsync(), async () => await BeginExitAsync(false));
        _window.LocalizationChanged += UpdateTrayLocalization;
        UpdateTrayLocalization();
        _services.Changed += OnServiceStatusChanged;
        _window.Activate();
        if (_activationPending) ActivatePrimaryWindow();
        _ = RefreshServiceLoopAsync();
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        ActivatePrimaryWindow();
    }

    private void ActivatePrimaryWindow()
    {
        _ = _dispatcherQueue?.TryEnqueue(() =>
        {
            var window = _window;
            if (window is null) { _activationPending = true; return; }
            var handle = WindowNative.GetWindowHandle(window);
            ShowWindowNative(handle, IsIconic(handle) ? 9 : 5); // Restore minimized windows; otherwise keep their size/state.
            window.Activate();
            SetForegroundWindow(handle);
        });
    }

    private async Task ToggleFromTrayAsync()
    {
        try { await _services.ToggleAsync(_window?.DesiredPort ?? 18765, false, _window?.SelectedProfile ?? "standard"); }
        catch (Exception ex) { _window?.ShowMessage(ex.Message); }
    }

    private async Task RefreshServiceLoopAsync()
    {
        while (!_exitRequested)
        {
            try { await _services.RefreshAsync(); } catch { }
            if (_services.CanFinishExit) { FinishExit(); return; }
            await Task.Delay(1500);
        }
    }

    private void OnServiceStatusChanged(ServiceStatus? status)
    {
        if (status is not null)
        {
            if (_tray is not null) _tray.ToggleText = status.State switch { "running" or "starting" => _window!.Text["serviceStop"], "stopping" => _window!.Text["serviceForceStop"], _ => _window!.Text["serviceStart"] };
        }
        if (_services.CanFinishExit) { FinishExit(); return; }
        if (_tray is not null) _tray.ExitText = _services.ExitRequested ? _window!.Text["trayForceExit"] : _window!.Text["trayExit"];
    }

    private async Task BeginExitAsync(bool force)
    {
        var finished = await _services.RequestExitAsync(force);
        if (finished && _services.CanFinishExit) { FinishExit(); return; }
        if (_services.LastError is { Length: > 0 } error) _window?.ShowMessage(error);
        if (_tray is not null) _tray.ExitText = _services.ExitRequested ? _window!.Text["trayForceExit"] : _window!.Text["trayExit"];
    }

    private void UpdateTrayLocalization()
    {
        if (_tray is null || _window is null) return;
        _tray.OpenText = _window.Text["trayOpen"];
        _tray.Tooltip = _window.Text["trayTip"];
        _tray.ExitText = _services.ExitRequested ? _window.Text["trayForceExit"] : _window.Text["trayExit"];
        if (_services.Current is { } status)
            _tray.ToggleText = status.State switch { "running" or "starting" => _window.Text["serviceStop"], "stopping" => _window.Text["serviceForceStop"], _ => _window.Text["serviceStart"] };
        _tray.RefreshTooltip();
    }

    private void FinishExit()
    {
        if (_exitRequested) return;
        _exitRequested = true;
        _tray?.Dispose(); _tray = null;
        _window?.Close();
        _singleInstance?.Dispose(); _singleInstance = null;
        Exit();
    }

    [DllImport("user32.dll", EntryPoint = "ShowWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowNative(nint window, int command);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);
}
