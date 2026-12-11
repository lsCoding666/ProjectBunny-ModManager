using System.Globalization;
using System.Xml.Linq;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class LocalizationHelperTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    [InlineData("zh-HK")]
    [InlineData("zh-Hans")]
    public void SystemLanguage_ResolvesChineseForChineseCultures(string cultureName)
    {
        var resolved = LocalizationHelper.ResolveLanguage("System", new CultureInfo(cultureName));
        Assert.Equal(LocalizationHelper.ChineseLanguage, resolved);
        Assert.False(LocalizationHelper.IsEnglish("System", new CultureInfo(cultureName)));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("en-GB")]
    [InlineData("ja-JP")]
    [InlineData("ko-KR")]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    public void SystemLanguage_ResolvesEnglishForNonChineseCultures(string cultureName)
    {
        var resolved = LocalizationHelper.ResolveLanguage("System", new CultureInfo(cultureName));
        Assert.Equal(LocalizationHelper.EnglishLanguage, resolved);
        Assert.True(LocalizationHelper.IsEnglish("System", new CultureInfo(cultureName)));
    }

    [Theory]
    [InlineData("en", "zh-CN", "en-US")]
    [InlineData("en-US", "zh-CN", "en-US")]
    [InlineData("english", "zh-CN", "en-US")]
    [InlineData("zh", "en-US", "zh-CN")]
    [InlineData("zh-CN", "en-US", "zh-CN")]
    [InlineData("chinese", "ja-JP", "zh-CN")]
    public void ExplicitLanguage_OverridesSystemCulture(string configured, string systemCulture, string expected)
    {
        var resolved = LocalizationHelper.ResolveLanguage(configured, new CultureInfo(systemCulture));
        Assert.Equal(expected, resolved);
    }

    [Theory]
    [InlineData(null, "System")]
    [InlineData("", "System")]
    [InlineData("auto", "System")]
    [InlineData("unknown", "System")]
    [InlineData("ZH-CN", "zh-CN")]
    [InlineData("EN-US", "en-US")]
    public void NormalizeSetting_ReturnsCanonicalValue(string? input, string expected)
    {
        Assert.Equal(expected, LocalizationHelper.NormalizeSetting(input));
    }

    [Fact]
    public void XamlStringDictionaries_HaveIdenticalKeys()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ProjectBunnyModManager.sln")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);

        var zhPath = Path.Combine(dir!.FullName, "src", "ProjectBunny.App", "Localization", "Strings.zh-CN.xaml");
        var enPath = Path.Combine(dir.FullName, "src", "ProjectBunny.App", "Localization", "Strings.en-US.xaml");
        Assert.True(File.Exists(zhPath));
        Assert.True(File.Exists(enPath));

        static HashSet<string> ReadKeys(string path)
        {
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var doc = XDocument.Load(path);
            return doc.Root!.Elements()
                .Select(e => e.Attribute(x + "Key")?.Value)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k!)
                .ToHashSet(StringComparer.Ordinal);
        }

        var zhKeys = ReadKeys(zhPath);
        var enKeys = ReadKeys(enPath);

        var missingInEn = zhKeys.Except(enKeys).OrderBy(k => k).ToList();
        var missingInZh = enKeys.Except(zhKeys).OrderBy(k => k).ToList();

        Assert.Empty(missingInEn);
        Assert.Empty(missingInZh);
        Assert.NotEmpty(zhKeys);
    }
}
