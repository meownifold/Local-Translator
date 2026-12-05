using System.Text.Json;

namespace LocalTranslator.App;

internal sealed class Localization
{
    private readonly Dictionary<string, string> _selected;
    public string Locale { get; }
    public IReadOnlyList<string> AvailableLocales { get; }
    private readonly Dictionary<string, string> _english;
    private Localization(string locale, Dictionary<string, string> english, Dictionary<string, string> selected, IReadOnlyList<string> available)
        => (Locale, _english, _selected, AvailableLocales) = (locale, english, selected, available);

    public string this[string key]
    {
        get
        {
            var value = _selected.GetValueOrDefault(key);
            if (!string.IsNullOrWhiteSpace(value)) return value;
            value = _english.GetValueOrDefault(key);
            return string.IsNullOrWhiteSpace(value) ? key : value;
        }
    }
    public static Localization Load(string? locale)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Languages");
        var english = new Dictionary<string, string>();
        try
        {
            using var stream = typeof(Localization).Assembly.GetManifestResourceStream("LocalTranslator.App.Languages.en.json");
            if (stream is not null) english = JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
        }
        catch { }
        foreach (var pair in Read(Path.Combine(folder, "en.json")))
            if (!string.IsNullOrWhiteSpace(pair.Value)) english[pair.Key] = pair.Value;
        if (english.Count == 0) english["appTitle"] = "Local Translator";
        var available = new List<string> { "en" };
        try
        {
            foreach (var path in Directory.GetFiles(folder, "*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (name == "en") continue;
                var candidate = Read(path);
                if (candidate.Count > 0 && candidate.ContainsKey("appTitle") && !available.Contains(name)) available.Add(name);
            }
        }
        catch { }
        available.Sort(StringComparer.OrdinalIgnoreCase);
        if (available.Remove("en")) available.Insert(0, "en");
        var selectedLocale = !string.IsNullOrWhiteSpace(locale) && available.Contains(locale) ? locale : "en";
        var selected = selectedLocale == "en" ? english : Read(Path.Combine(folder, selectedLocale + ".json"));
        return new Localization(selectedLocale, english, selected, available);
    }
    private static Dictionary<string, string> Read(string path)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))?.Where(pair => !string.IsNullOrWhiteSpace(pair.Value)).ToDictionary(pair => pair.Key, pair => pair.Value) ?? []; }
        catch { return []; }
    }
}

internal sealed class UserSettings
{
    public string Locale { get; set; } = "en";
    public string ModelProfile { get; set; } = "standard";
    private static string PathName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalTranslator", "settings.json");
    public static UserSettings Load()
    {
        try { return JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(PathName)) ?? new(); }
        catch { return new(); }
    }
    public void Save()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(PathName)!); File.WriteAllText(PathName, JsonSerializer.Serialize(this)); }
        catch { }
    }
}
