using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using LocalTranslator.PortableAssets;

namespace LocalTranslator.App;

public sealed partial class MainWindow : Window
{
    private readonly TranslationClient _translation = new();
    private readonly ServiceCoordinator _services;
    private readonly UserSettings _settings = UserSettings.Load();
    private Localization _text = Localization.Load("en");
    private PortableAssetLayout _assets = null!;
    private string? _detectedLanguageCode;
    private int _translationRevision;
    private bool _loadingSettings;
    private string? _requestedProfile;
    private bool _switchSubmissionInProgress;
    public bool ExitRequested => _services.ExitRequested;
    private ServiceStatus? CurrentStatus => _services.Current;
    public int DesiredPort => int.TryParse(PortBox.Text, out var port) && port is >= 1 and <= 65535 ? port : (_services.Current?.Port ?? 18765);
    public string SelectedProfile => _settings.ModelProfile;
    internal Localization Text => _text;
    internal event Action? LocalizationChanged;

    internal MainWindow(PortableAssetLayout assets, ServiceCoordinator services)
    {
        _services = services;
        InitializeComponent();
        _assets = assets;
        _text = Localization.Load(_settings.Locale);
        _settings.Locale = _text.Locale;
        if (_settings.ModelProfile is not ("standard" or "lightweight")) _settings.ModelProfile = "standard";
        RootPathText.Text = assets.RootPath;
        ModelPathText.Text = GetModelDiagnostic(_services.Current?.ModelProfile ?? _settings.ModelProfile);
        RuntimePathText.Text = (_assets.RuntimeAvailable ? _text["runtimeFound"] : _text["runtimeMissing"]) + _assets.RuntimePath;
        SourceLanguageBox.Configure(_text["sourceLanguage"], "sourceLanguage", "en", allowAuto: true);
        TargetLanguageBox.Configure(_text["targetLanguage"], "targetLanguage", "zh-CN");
        PopulateSettings();
        ApplyLocalization();
        SourceLanguageBox.SelectionChanged += () =>
        {
            SwapButton.IsEnabled = SourceLanguageBox.Selected.Code is not null;
            ResetDetectedLanguage();
        };
        TargetLanguageBox.SelectionChanged += ResetDetectedLanguage;
        UpdateApiAddress(18765);
        _services.Changed += RenderServiceStatus;
        RenderServiceStatus(_services.Current);
    }

    public void ShowMessage(string message) => MessageText.Text = LocalizeError(message);

    public async Task ToggleServiceAsync(bool force = false)
    {
        MessageText.Text = string.Empty;
        try { await _services.ToggleAsync(DesiredPort, force, _settings.ModelProfile); }
        catch (Exception ex) { MessageText.Text = FriendlyError(ex); }
    }

    private void RenderServiceStatus(ServiceStatus? status)
    {
        status ??= _services.Current;
        if (status is null)
        {
            if (CurrentStatus?.Error is { Length: > 0 } previousError)
                ServiceStateText.Text = $"{(CurrentStatus.State == "failed" ? _text["failed"] : _text["unavailable"])}: {LocalizeError(previousError)}";
            else if (CurrentStatus is null) ServiceStateText.Text = _text["unconnected"];
            return;
        }
        var stateLabel = status.State switch
        {
            "starting" => _text["starting"], "running" => _text["running"], "stopping" => _text["stopping"],
            "failed" => _text["failed"], _ => _text["stopped"]
        };
        var dotResource = status.State switch
        {
            "running" => "SystemFillColorSuccessBrush", "starting" or "stopping" => "SystemFillColorCautionBrush",
            "failed" => "SystemFillColorCriticalBrush", _ => "TextFillColorSecondaryBrush"
        };
        if (Application.Current.Resources.TryGetValue(dotResource, out var brush) && brush is Microsoft.UI.Xaml.Media.Brush statusBrush)
            StatusDot.Fill = statusBrush;
        ServiceStateText.Text = status.Error is { Length: > 0 } ? $"{stateLabel}: {LocalizeError(status.Error)}" : stateLabel;
        ServiceButton.Content = status.State switch
        {
            "running" or "starting" => _text["serviceStop"], "stopping" => _text["serviceForceStop"], _ => _text["serviceStart"]
        };
        TranslateButton.IsEnabled = status.State == "running";
        PortBox.IsEnabled = status.State is "stopped" or "failed";
        var switching = status.PendingModelProfile is { Length: > 0 };
        var profilePickerEnabled = status.State is "stopped" or "failed" || status.State == "running" && !switching && !_switchSubmissionInProgress;
        _ = DispatcherQueue.TryEnqueue(() => ProfilePicker.IsEnabled = profilePickerEnabled);
        if (!string.IsNullOrEmpty(status.SwitchError))
        {
            ProfileStateText.Text = $"{_text["profileSwitchFailed"]}: {LocalizeError(status.SwitchError)}";
            if (_requestedProfile is not null) QueueProfileSelection(status.ModelProfile ?? _settings.ModelProfile);
            _requestedProfile = null;
        }
        else if (switching)
        {
            ProfileStateText.Text = string.Format(_text["profileSwitching"], ProfileLabel(status.ModelProfile ?? _settings.ModelProfile), ProfileLabel(status.PendingModelProfile!));
            if (!_switchSubmissionInProgress) QueueProfileSelection(status.PendingModelProfile!);
        }
        else
        {
            var actual = status.ModelProfile ?? (status.State is "stopped" or "failed" ? _settings.ModelProfile : null);
            ProfileStateText.Text = actual is not null ? $"{ProfileStateLabel(status.State)}: {ProfileLabel(actual)}" : _text["profileStoppedOnly"];
            if (status.State is "stopped" or "failed")
            {
                _requestedProfile = null;
                QueueProfileSelection(actual ?? _settings.ModelProfile);
            }
            else if (!_switchSubmissionInProgress && status.State == "running" && status.ModelProfile is { } runningProfile)
                QueueProfileSelection(runningProfile);
            if (_requestedProfile is { } requested && actual == requested && status.State == "running")
            {
                _settings.ModelProfile = requested;
                _settings.Save();
                _requestedProfile = null;
                QueueProfileSelection(requested);
            }
        }
        ModelPathText.Text = GetModelDiagnostic(status.ModelProfile ?? status.PendingModelProfile ?? _settings.ModelProfile);
        if (status.State is "running" or "starting" or "stopping") PortBox.Text = status.Port.ToString();
        UpdateApiAddress(status.State == "stopped" && int.TryParse(PortBox.Text, out var p) && p is >= 1 and <= 65535
            ? p : status.Port > 0 ? status.Port : 18765);
    }

    private void UpdateApiAddress(int port)
    {
        if (ApiUrlText is not null) ApiUrlText.Text = $"http://127.0.0.1:{port}/v3/projects/local:translateText";
    }
    private void OnPortChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox portBox && CurrentStatus?.State is not ("running" or "starting" or "stopping") &&
            int.TryParse(portBox.Text, out var port) && port is >= 1 and <= 65535) UpdateApiAddress(port);
    }
    private async void OnServiceButtonClick(object sender, RoutedEventArgs e)
        => await ToggleServiceAsync(ServiceButton.Content?.ToString() == _text["serviceForceStop"]);

    private async void OnTranslateClick(object sender, RoutedEventArgs e)
    {
        MessageText.Text = string.Empty;
        if (string.IsNullOrWhiteSpace(SourceTextBox.Text)) { MessageText.Text = _text["inputRequired"]; return; }
        var port = CurrentStatus is { State: "running" } known ? known.Port : (int.TryParse(PortBox.Text, out var typedPort) ? typedPort : 0);
        if (port is < 1 or > 65535) { MessageText.Text = _text["invalidPort"]; return; }
        var revision = ++_translationRevision;
        DetectedLanguageText.Visibility = Visibility.Collapsed;
        try
        {
            var source = SourceLanguageBox.Selected.Code;
            var target = TargetLanguageBox.Selected.Code ?? "zh-CN";
            var result = await _translation.TranslateAsync(SourceTextBox.Text, source, target, port);
            if (revision != _translationRevision) return;
            ResultTextBox.Text = result.Text;
            if (source is null)
            {
                _detectedLanguageCode = result.DetectedLanguageCode;
                DetectedLanguageText.Text = $"{_text["detected"]} · {LanguageCatalog.GetDetectedLabel(result.DetectedLanguageCode, _text)}";
                DetectedLanguageText.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) { if (revision == _translationRevision) MessageText.Text = FriendlyError(ex); }
    }
    private void OnSourceTextChanged(object sender, TextChangedEventArgs e) => ResetDetectedLanguage();
    private void ResetDetectedLanguage() { _translationRevision++; _detectedLanguageCode = null; DetectedLanguageText.Visibility = Visibility.Collapsed; }
    private void OnSwapLanguagesClick(object sender, RoutedEventArgs e)
    {
        var source = SourceLanguageBox.Selected;
        if (source.Code is null) return;
        SourceLanguageBox.Select(TargetLanguageBox.Selected);
        TargetLanguageBox.Select(source);
    }
    private void OnClearClick(object sender, RoutedEventArgs e)
    { SourceTextBox.Text = string.Empty; ResultTextBox.Text = string.Empty; MessageText.Text = string.Empty; }
    private void OnCopyTranslationClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(ResultTextBox.Text)) return;
        var data = new DataPackage(); data.SetText(ResultTextBox.Text); Clipboard.SetContent(data);
    }
    private void OnCopyApiAddressClick(object sender, RoutedEventArgs e)
    { var data = new DataPackage(); data.SetText(ApiUrlText.Text); Clipboard.SetContent(data); }
    private string FriendlyError(Exception ex) => ex switch
    {
        HttpRequestException => _text["connectionError"], TimeoutException => ex.Message,
        TranslationException translation when translation.StatusCode == System.Net.HttpStatusCode.BadRequest =>
            string.Format(_text["translationFailedWithDetail"], (int)translation.StatusCode, translation.Message),
        TranslationException translation => string.Format(_text["translationFailed"], (int)translation.StatusCode),
        FileNotFoundException => _text["serviceExeMissing"], InvalidOperationException when ex.Message == "invalidPortRange" => _text["invalidPortRange"],
        InvalidOperationException when ex.Message == "profileSwitchUnsupported" => _text["profileSwitchUnsupported"],
        InvalidOperationException => _text["serviceLaunchFailed"], IOException => _text["controlError"], _ => LocalizeError(ex.Message)
    };

    private void PopulateSettings()
    {
        _loadingSettings = true;
        LocalePicker.Items.Clear();
        foreach (var locale in _text.AvailableLocales)
        {
            var localeKey = "locale_" + locale.Replace('-', '_');
            var localeName = _text[localeKey];
            LocalePicker.Items.Add(new ComboBoxItem { Content = locale == "en" ? "English" : localeName == localeKey ? locale : localeName, Tag = locale });
        }
        LocalePicker.SelectedItem = LocalePicker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, _text.Locale));
        ProfilePicker.Items.Clear();
        ProfilePicker.Items.Add(new ComboBoxItem { Content = _text["profileStandard"], Tag = "standard" });
        ProfilePicker.Items.Add(new ComboBoxItem { Content = _text["profileLight"], Tag = "lightweight" });
        ProfilePicker.SelectedItem = ProfilePicker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, _settings.ModelProfile));
        _loadingSettings = false;
    }
    private string ProfileLabel(string profile) => profile == "lightweight" ? _text["profileLight"] : _text["profileStandard"];

    private void ApplyLocalization()
    {
        Title = _text["appTitle"]; AppTitleText.Text = _text["appTitle"];
        ServiceSettingsLabel.Text = _text["serviceSettings"];
        AutomationProperties.SetName(SettingsButton, _text["settings"]); ToolTipService.SetToolTip(SettingsButton, _text["settings"]);
        CopyApiButton.Content = _text["copyApi"]; DiagnosticsExpander.Header = _text["diagnostics"];
        LanguageSettingLabel.Text = _text["languageSettings"]; ProfileSettingLabel.Text = _text["modelSettings"];
        ModelPathText.Text = (_assets.ModelAvailable ? _text["modelFound"] : _text["modelMissing"]) + _assets.ModelPath;
        RuntimePathText.Text = (_assets.RuntimeAvailable ? _text["runtimeFound"] : _text["runtimeMissing"]) + _assets.RuntimePath;
        PortBox.Header = _text["apiPort"]; ApiAddressLabel.Text = _text["apiAddress"];
        SourceLabel.Text = _text["source"]; TargetLabel.Text = _text["target"];
        SourceTextBox.PlaceholderText = _text["sourcePlaceholder"]; ResultTextBox.PlaceholderText = _text["targetPlaceholder"];
        AutomationProperties.SetName(SourceTextBox, _text["source"]); AutomationProperties.SetName(ResultTextBox, _text["target"]);
        AutomationProperties.SetName(SwapButton, _text["swap"]); ToolTipService.SetToolTip(SwapButton, _text["swap"]);
        ClearButton.Content = _text["clear"]; CopyTranslationButton.Content = _text["copyTranslation"];
        TranslateButton.Content = _text["translate"];
        SourceLanguageBox.ApplyLocalization(_text); TargetLanguageBox.ApplyLocalization(_text);
        if (DetectedLanguageText.Visibility == Visibility.Visible)
            DetectedLanguageText.Text = $"{_text["detected"]} · {LanguageCatalog.GetDetectedLabel(_detectedLanguageCode, _text)}";
        if (CurrentStatus is null) ServiceStateText.Text = _text["checking"];
        if (CurrentStatus is not null) RenderServiceStatus(CurrentStatus);
        LocalizationChanged?.Invoke();
    }

    private string ProfileStateLabel(string state) => state switch
    {
        "running" => _text["running"], "starting" => _text["starting"], "stopping" => _text["stopping"],
        _ => _text["stopped"]
    };
    private string LocalizeError(string message)
    {
        var value = _text[message];
        return value == message ? message : value;
    }
    private string GetModelDiagnostic(string profile)
    {
        var path = profile == "lightweight" ? _assets.LightweightModelPath : _assets.ModelPath;
        return (File.Exists(path) ? _text["modelFound"] : _text["modelMissing"]) + path;
    }
    private void OnLocaleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || LocalePicker.SelectedItem is not ComboBoxItem item || item.Tag is not string locale) return;
        _settings.Locale = locale;
        _settings.Save();
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            _text = Localization.Load(locale);
            UpdateProfilePickerLabels();
            ApplyLocalization();
        });
    }

    private void UpdateProfilePickerLabels()
    {
        _loadingSettings = true;
        foreach (var item in ProfilePicker.Items.OfType<ComboBoxItem>())
            if (item.Tag is string profile) item.Content = ProfileLabel(profile);
        _loadingSettings = false;
    }
    private void OnProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || ProfilePicker.SelectedItem is not ComboBoxItem item || item.Tag is not string profile) return;
        if (CurrentStatus is { State: "running" } status)
        {
            if (_switchSubmissionInProgress) return;
            if (status.ModelProfile == profile || status.PendingModelProfile == profile) return;
            _requestedProfile = profile;
            _switchSubmissionInProgress = true;
            _ = DispatcherQueue.TryEnqueue(() => ProfilePicker.IsEnabled = false);
            ProfileStateText.Text = string.Format(_text["profileSwitching"], ProfileLabel(status.ModelProfile ?? _settings.ModelProfile), ProfileLabel(profile));
            _ = SwitchProfileAsync(profile);
            return;
        }
        if (CurrentStatus is { State: not ("stopped" or "failed") })
        {
            ProfileStateText.Text = _text["profileStoppedOnly"];
            QueueProfileSelection(_settings.ModelProfile);
            return;
        }
        _settings.ModelProfile = profile; _settings.Save(); ProfileStateText.Text = ProfileLabel(profile);
        ModelPathText.Text = GetModelDiagnostic(profile);
    }

    private async Task SwitchProfileAsync(string profile)
    {
        try
        {
            var response = await _services.SwitchModelAsync(profile);
            _switchSubmissionInProgress = false;
            RenderServiceStatus(response);
        }
        catch (Exception ex)
        {
            _switchSubmissionInProgress = false;
            _requestedProfile = null;
            QueueProfileSelection(CurrentStatus?.PendingModelProfile ?? CurrentStatus?.ModelProfile ?? _settings.ModelProfile);
            var canChange = CurrentStatus?.State is "running" or "stopped" or "failed";
            _ = DispatcherQueue.TryEnqueue(() => ProfilePicker.IsEnabled = canChange);
            ProfileStateText.Text = $"{_text["profileSwitchFailed"]}: {FriendlyError(ex)}";
        }
    }
    private void QueueProfileSelection(string profile)
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            _loadingSettings = true;
            ProfilePicker.SelectedItem = ProfilePicker.Items.OfType<ComboBoxItem>().FirstOrDefault(option => Equals(option.Tag, profile));
            _loadingSettings = false;
        });
    }
}
