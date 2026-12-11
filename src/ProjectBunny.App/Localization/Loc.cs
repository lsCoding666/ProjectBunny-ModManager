using System.Windows;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.Localization;

public static class Loc
{
    private const string DictMarker = "Localization/Strings.";

    public static string CurrentLanguage { get; private set; } = LocalizationHelper.ChineseLanguage;
    public static bool IsEnglish => CurrentLanguage == LocalizationHelper.EnglishLanguage;

    public static event Action? LanguageChanged;

    public static void Apply(string? languageSetting)
    {
        var resolved = LocalizationHelper.ResolveLanguage(languageSetting);
        CurrentLanguage = resolved;

        var app = Application.Current;
        if (app is not null)
        {
            var dictUri = new Uri($"pack://application:,,,/Localization/Strings.{resolved}.xaml", UriKind.Absolute);
            var newDict = new ResourceDictionary { Source = dictUri };
            var merged = app.Resources.MergedDictionaries;

            var existingIndex = -1;
            for (var i = 0; i < merged.Count; i++)
            {
                if (merged[i].Source?.OriginalString.Contains(DictMarker, StringComparison.OrdinalIgnoreCase) == true)
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                merged[existingIndex] = newDict;
            }
            else
            {
                merged.Add(newDict);
            }
        }

        LanguageChanged?.Invoke();
    }

    public static string Pick(string zh, string en) => IsEnglish ? en : zh;

    public static IReadOnlyList<GbSortOption> GetSortOptions() =>
    [
        new("Generic_Newest", Pick("最新发布", "Newest")),
        new("Generic_LatestUpdated", Pick("最近更新", "Recently Updated")),
        new("Generic_MostLiked", Pick("最多点赞", "Most Liked")),
        new("Generic_MostDownloaded", Pick("最多下载", "Most Downloaded")),
        new("Generic_MostViewed", Pick("最多浏览", "Most Viewed"))
    ];

    public static IReadOnlyList<GbSortOption> GetSearchOrderOptions() =>
    [
        new("best_match", Pick("相关度优先", "Best Match")),
        new("popularity", Pick("按热度", "Popularity")),
        new("date", Pick("按时间", "Newest")),
        new("views", Pick("按浏览量", "Most Viewed"))
    ];

    public static string T(string key, string fallback = "")
    {
        if (Application.Current?.TryFindResource(key) is string s)
        {
            return s;
        }
        return fallback;
    }
}
