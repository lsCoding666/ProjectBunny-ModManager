using System.Globalization;

namespace ProjectBunny.Core.Services;

public static class LocalizationHelper
{
    public const string SystemLanguage = "System";
    public const string ChineseLanguage = "zh-CN";
    public const string EnglishLanguage = "en-US";

    public static string NormalizeSetting(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return SystemLanguage;
        }

        var v = configured.Trim();
        if (v.Equals("zh", StringComparison.OrdinalIgnoreCase)
            || v.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
            || v.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)
            || v.Equals("chinese", StringComparison.OrdinalIgnoreCase))
        {
            return ChineseLanguage;
        }

        if (v.Equals("en", StringComparison.OrdinalIgnoreCase)
            || v.Equals("en-US", StringComparison.OrdinalIgnoreCase)
            || v.Equals("english", StringComparison.OrdinalIgnoreCase))
        {
            return EnglishLanguage;
        }

        return SystemLanguage;
    }

    public static string ResolveLanguage(string? configured, CultureInfo? systemCulture = null)
    {
        var normalized = NormalizeSetting(configured);
        if (normalized != SystemLanguage)
        {
            return normalized;
        }

        var ui = systemCulture ?? CultureInfo.CurrentUICulture;
        return ui.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? ChineseLanguage
            : EnglishLanguage;
    }

    public static bool IsEnglish(string? configured, CultureInfo? systemCulture = null)
    {
        return ResolveLanguage(configured, systemCulture) == EnglishLanguage;
    }
}
