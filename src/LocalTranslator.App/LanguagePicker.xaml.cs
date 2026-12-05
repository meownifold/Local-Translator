using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LocalTranslator.App;

public sealed partial class LanguagePicker : UserControl
{
    private bool _allowAuto;
    private string _accessibleName = "Language";
    private string _accessibleNameKey = "sourceLanguage";
    private Localization _text = Localization.Load("en");
    internal LanguageOption Selected { get; private set; } = LanguageCatalog.Common[0];
    internal event Action? SelectionChanged;

    public LanguagePicker() => InitializeComponent();

    internal void Configure(string accessibleName, string accessibleNameKey, string code, bool allowAuto = false)
    {
        _accessibleName = accessibleName;
        _accessibleNameKey = accessibleNameKey;
        _allowAuto = allowAuto;
        Select(LanguageCatalog.Common.Concat(LanguageCatalog.Other).First(option => option.Code == code));
    }

    internal void Select(LanguageOption option)
    {
        if (option.Code is null && !_allowAuto)
            return;

        Selected = option;
        SelectionLabel.Text = LocalizedName(option);
        AutomationProperties.SetName(PickerButton, $"{_accessibleName}: {LocalizedName(option)}");
        SelectionChanged?.Invoke();
    }

    internal void ApplyLocalization(Localization text)
    {
        _text = text;
        _accessibleName = _text[_accessibleNameKey];
        SearchBox.PlaceholderText = _text["searchLanguage"];
        AutomationProperties.SetName(SearchBox, _text["searchLanguage"]);
        SelectionLabel.Text = LocalizedName(Selected);
        AutomationProperties.SetName(PickerButton, $"{_accessibleName}: {LocalizedName(Selected)}");
        RebuildResults();
    }

    private string LocalizedName(LanguageOption option)
    {
        if (option.Code is null) return _text["auto"];
        var key = "language_" + option.Code.Replace('-', '_');
        var name = _text[key];
        return name == key ? option.EnglishName : name;
    }

    private void OnOpening(object sender, object args)
    {
        SearchBox.Text = string.Empty;
        RebuildResults();
    }

    private void OnOpened(object sender, object args) => SearchBox.Focus(FocusState.Programmatic);

    private void OnSearchChanged(object sender, TextChangedEventArgs args) => RebuildResults();

    private void RebuildResults()
    {
        ResultsPanel.Children.Clear();
        var query = SearchBox.Text.Trim();
        if (_allowAuto)
            AddGroup(null, [LanguageCatalog.Auto], query);
        AddGroup(_text["commonLanguages"], LanguageCatalog.Common, query);
        AddGroup(_text["otherLanguages"], LanguageCatalog.Other, query);

        if (ResultsPanel.Children.Count == 0)
            ResultsPanel.Children.Add(new TextBlock { Text = _text["noLanguageMatches"], Margin = new Thickness(10, 8, 0, 8) });
        ResultsScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void AddGroup(string? name, IEnumerable<LanguageOption> options, string query)
    {
        var matches = options.Where(option =>
            LocalizedName(option).Contains(query, StringComparison.OrdinalIgnoreCase) ||
            option.EnglishName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            option.Code?.Contains(query, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        if (matches.Length == 0)
            return;

        if (name is not null)
        {
            var topSpacing = ResultsPanel.Children.Count == 0 ? 4 : 14;
            ResultsPanel.Children.Add(new TextBlock
            {
                Text = name,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Margin = new Thickness(10, topSpacing, 0, 4)
            });
        }
        foreach (var option in matches)
        {
            var button = new Button
            {
                Content = LocalizedName(option),
                Style = (Style)Resources["LanguageOptionStyle"]
            };
            button.Click += (_, _) =>
            {
                Select(option);
                OptionsFlyout.Hide();
            };
            ResultsPanel.Children.Add(button);
        }
    }
}
