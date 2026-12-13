namespace ProjectBunny.Core.GameBanana;

public static class GameBananaConstants
{
    public const int ZzzGameId = 19567;
    public const int CharacterSkinsCategoryId = 30305;
    public const string ApiBaseUrl = "https://gamebanana.com/apiv11";

    public static readonly IReadOnlyList<GbSortOption> SortOptions =
    [
        new("Generic_Newest", "最新发布"),
        new("Generic_LatestUpdated", "最近更新"),
        new("Generic_MostLiked", "最多点赞"),
        new("Generic_MostDownloaded", "最多下载"),
        new("Generic_MostViewed", "最多浏览")
    ];

    public static readonly IReadOnlyList<GbSortOption> SearchOrderOptions =
    [
        new("best_match", "相关度优先"),
        new("popularity", "按热度"),
        new("date", "按时间"),
        new("views", "按浏览量")
    ];
}

public sealed record GbSortOption(string Key, string Label);

public sealed record GbCategory(
    int Id,
    string Name,
    int ItemCount,
    int SubCategoryCount,
    string? IconUrl,
    string? ProfileUrl);

public sealed record GbPreviewImage(
    string BaseUrl,
    string File,
    string? File220,
    string? File530,
    string? File800,
    string? Caption)
{
    public string ThumbnailUrl => string.IsNullOrEmpty(BaseUrl)
        ? string.Empty
        : $"{BaseUrl.TrimEnd('/')}/{File530 ?? File220 ?? File}";

    public string SmallThumbnailUrl => string.IsNullOrEmpty(BaseUrl)
        ? string.Empty
        : $"{BaseUrl.TrimEnd('/')}/{File220 ?? File530 ?? File}";

    public string FullImageUrl => string.IsNullOrEmpty(BaseUrl)
        ? string.Empty
        : $"{BaseUrl.TrimEnd('/')}/{File}";
}

public sealed record GbModSummary(
    long Id,
    string Name,
    string ProfileUrl,
    string SubmitterName,
    string? SubmitterAvatarUrl,
    string RootCategoryName,
    string? SubCategoryName,
    string? CategoryIconUrl,
    string Version,
    long DateAddedUnix,
    long DateUpdatedUnix,
    int LikeCount,
    int ViewCount,
    int PostCount,
    bool HasFiles,
    bool IsObsolete,
    bool HasContentRatings,
    string InitialVisibility,
    IReadOnlyList<GbPreviewImage> Images)
{
    public bool IsNsfw => HasContentRatings
        || string.Equals(InitialVisibility, "warn", StringComparison.OrdinalIgnoreCase)
        || string.Equals(InitialVisibility, "hide", StringComparison.OrdinalIgnoreCase);

    public string DisplayCategory => !string.IsNullOrWhiteSpace(SubCategoryName)
        ? SubCategoryName
        : (!string.IsNullOrWhiteSpace(RootCategoryName) ? RootCategoryName : "General");

    public string? CoverThumbnailUrl => Images.FirstOrDefault()?.ThumbnailUrl;

    public DateTimeOffset DateAdded => DateTimeOffset.FromUnixTimeSeconds(DateAddedUnix).ToLocalTime();
    public DateTimeOffset DateUpdated => DateTimeOffset.FromUnixTimeSeconds(DateUpdatedUnix > 0 ? DateUpdatedUnix : DateAddedUnix).ToLocalTime();
}

public sealed record GbModFile(
    long Id,
    string FileName,
    long FileSize,
    string DownloadUrl,
    string? Md5Checksum,
    string? Description,
    long DateAddedUnix,
    int DownloadCount,
    string? AnalysisResult,
    string? AvResult,
    bool IsArchived)
{
    public string FormattedSize => FormatBytes(FileSize);
    public DateTimeOffset DateAdded => DateTimeOffset.FromUnixTimeSeconds(DateAddedUnix).ToLocalTime();
    public string FormattedDateAdded => DateAddedUnix > 0 ? $" · {DateAdded:yyyy-MM-dd HH:mm}" : string.Empty;

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F2} MB";
        return $"{mb / 1024.0:F2} GB";
    }
}

public sealed record GbModDetail(
    long Id,
    string Name,
    string ProfileUrl,
    string Description,
    string PlainTextBody,
    string SubmitterName,
    string? SubmitterAvatarUrl,
    string RootCategoryName,
    string? SubCategoryName,
    string Version,
    long DateAddedUnix,
    long DateUpdatedUnix,
    int LikeCount,
    int ViewCount,
    int DownloadCount,
    bool IsObsolete,
    bool HasContentRatings,
    string InitialVisibility,
    IReadOnlyList<GbPreviewImage> Images,
    IReadOnlyList<GbModFile> Files)
{
    public bool IsNsfw => HasContentRatings
        || string.Equals(InitialVisibility, "warn", StringComparison.OrdinalIgnoreCase)
        || string.Equals(InitialVisibility, "hide", StringComparison.OrdinalIgnoreCase);

    public string DisplayCategory => !string.IsNullOrWhiteSpace(SubCategoryName)
        ? SubCategoryName
        : (!string.IsNullOrWhiteSpace(RootCategoryName) ? RootCategoryName : "General");
}

public sealed record GbPagedResult<T>(
    IReadOnlyList<T> Records,
    int TotalCount,
    int Page,
    int PerPage,
    bool IsComplete)
{
    public int TotalPages => PerPage <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling((double)TotalCount / PerPage));
}

public sealed record GbQueryOptions(
    int GameId = GameBananaConstants.ZzzGameId,
    int? CategoryId = null,
    string? SearchQuery = null,
    string Sort = "Generic_Newest",
    string SearchOrder = "best_match",
    int Page = 1,
    int PerPage = 18);

public sealed record DownloadProgressInfo(
    long BytesReceived,
    long? TotalBytes,
    double BytesPerSecond,
    string StageMessage)
{
    public double Percentage => TotalBytes is > 0 ? Math.Clamp(BytesReceived * 100.0 / TotalBytes.Value, 0, 100) : 0;
}

public sealed record DownloadedPendingMod(
    string FolderPath,
    string ArchivePath,
    string MetaPath,
    string? PreviewImagePath,
    bool Md5Verified,
    long FileSize);
