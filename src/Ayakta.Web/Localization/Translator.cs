using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Ayakta.Web.Localization;

/// <summary>
/// Texts live in Localization/{language}.json. To add a language, copy en.json, translate it and add the code here;
/// a test fails if any key or placeholder is missing.
/// </summary>
public static class Languages
{
    public const string Default = "en";
    /// <summary>Language code and the name its own speakers use.</summary>
    public static readonly (string Code, string Name)[] All =
        [("en", "English"), ("tr", "Türkçe"), ("de", "Deutsch"), ("es", "Español")];

    public static bool IsSupported(string? code) => All.Any(l => l.Code == code);
    public static string OrDefault(string? code) => IsSupported(code) ? code! : Default;

    private static readonly FrozenDictionary<string, FrozenDictionary<string, string>> Texts =
        All.ToFrozenDictionary(l => l.Code, l => Load(l.Code));

    internal static FrozenDictionary<string, string> Load(string code)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"lang.{code}.json")
            ?? throw new InvalidOperationException($"Localization/{code}.json is missing.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!.ToFrozenDictionary();
    }

    public static string Text(string language, string key, params object?[] args)
    {
        if (!Texts[OrDefault(language)].TryGetValue(key, out var text) && !Texts[Default].TryGetValue(key, out text)) return key;
        return args.Length == 0 ? text : string.Format(CultureInfo.GetCultureInfo(OrDefault(language)), text, args);
    }
}

/// <summary>Texts in the language of the current request. Injected into every view as "L".</summary>
public sealed class Translator
{
    public string Language { get; } = Languages.OrDefault(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
    public string this[string key] => Languages.Text(Language, key);
    public string this[string key, params object?[] args] => Languages.Text(Language, key, args);

    public string Duration(TimeSpan t) => DurationText(Language, t);

    /// <summary>The two largest units, for example "2 h 5 min".</summary>
    public static string DurationText(string language, TimeSpan t)
    {
        string U(string unit, int n) => Languages.Text(language, "unit." + unit, n);
        if (t.TotalDays >= 1) return t.Hours > 0 ? $"{U("d", (int)t.TotalDays)} {U("h", t.Hours)}" : U("d", (int)t.TotalDays);
        if (t.TotalHours >= 1) return t.Minutes > 0 ? $"{U("h", t.Hours)} {U("min", t.Minutes)}" : U("h", t.Hours);
        if (t.TotalMinutes >= 1) return t.Seconds > 0 ? $"{U("min", t.Minutes)} {U("s", t.Seconds)}" : U("min", t.Minutes);
        return U("s", Math.Max(0, (int)t.TotalSeconds));
    }

    public string Percent(double? value, int decimals = 2)
    {
        if (value is not { } v) return "–";
        // Never round an outage away: 99.996 must not be shown as 100.
        var factor = Math.Pow(10, decimals);
        var shown = v < 100 ? Math.Floor(v * factor) / factor : 100;
        return this["percent", shown.ToString(v >= 100 ? "0" : "0." + new string('0', decimals), CultureInfo.CurrentCulture)];
    }

    public string Error(string? code, int? status = null) =>
        code is null ? "" : code == Monitoring.CheckErrors.Status ? this["error.status", status] : this["error." + code];
}
