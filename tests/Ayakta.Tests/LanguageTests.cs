using System.Text.RegularExpressions;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Localization;
using Ayakta.Web.Monitoring;

namespace Ayakta.Tests;

public partial class LanguageTests
{
    public static TheoryData<string> Codes => new(Languages.All.Select(l => l.Code));

    [Theory, MemberData(nameof(Codes))]
    public void Every_language_has_the_same_keys_and_placeholders(string code)
    {
        var (english, other) = (Languages.Load("en"), Languages.Load(code));
        Assert.Equal(english.Keys.Order(), other.Keys.Order());
        foreach (var (key, text) in english)
        {
            Assert.False(string.IsNullOrWhiteSpace(other[key]), key);
            Assert.True(Placeholders(text).SetEquals(Placeholders(other[key])), $"{code}: {key}");
        }
    }

    [Fact]
    public void Every_key_used_in_the_code_exists()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Ayakta.slnx"))) root = Path.GetDirectoryName(root)!;
        var texts = Languages.Load("en").Keys;
        var used = Directory.EnumerateFiles(Path.Combine(root, "src", "Ayakta.Web"), "*.cs*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs") || f.EndsWith(".cshtml"))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => KeyUse().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)).ToHashSet();
        Assert.True(used.Count > 200);
        Assert.Equal([], used.Where(k => !texts.Contains(k)).ToArray());

        foreach (var error in CheckErrors.All) Assert.Contains("error." + error, texts);
        foreach (var type in Enum.GetNames<MonitorType>()) Assert.Contains($"type.{type.ToLowerInvariant()}.help", texts);
        foreach (var status in Enum.GetNames<MonitorStatus>()) Assert.Contains("status." + status.ToLowerInvariant(), texts);
        foreach (var contact in Enum.GetNames<ContactType>()) Assert.Contains("contact." + contact.ToLowerInvariant(), texts);
        foreach (var repeat in Enum.GetNames<RepeatRule>()) Assert.Contains("repeat." + repeat.ToLowerInvariant(), texts);
    }

    private static HashSet<string> Placeholders(string text) => Placeholder().Matches(text).Select(m => m.Value).ToHashSet();

    [GeneratedRegex(@"\{\d\}")]
    private static partial Regex Placeholder();

    // L["some.key"], T("some.key"), AddError(x, "some.key"), Done(url, "some.key") and plain "area.err.key" codes.
    [GeneratedRegex("""(?:\b[Ll]\[|\bT\(|AddError\([^"\n]*(?:"[^"]*")?, |Done\((?:\$?"[^"]*"), )"([a-z][a-z0-9_]*(?:\.[a-z0-9_]+)*)"|(?<=")((?:err|monitor\.err|page\.err|contact\.err)\.[a-z_]+)(?=")""")]
    private static partial Regex KeyUse();
}
