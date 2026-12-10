using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProjectBunny.App.Services;
using ProjectBunny.Core.GameBanana;

namespace ProjectBunny.App.ViewModels;

public sealed record CategoryFilterItem(int? CategoryId, string DisplayName, int ItemCount);

public sealed partial class GbModCardVm : ObservableObject
{
    public GbModCardVm(GbModSummary summary, bool isDownloaded, string nsfwMode)
    {
        Summary = summary;
        _isDownloaded = isDownloaded;
        ApplyNsfwMode(nsfwMode);
    }

    public GbModSummary Summary { get; }
    public long Id => Summary.Id;
    public string Name => Summary.Name;
    public string SubmitterName => Summary.SubmitterName;
    public string DisplayCategory => Summary.DisplayCategory;
    public int LikeCount => Summary.LikeCount;
    public int ViewCount => Summary.ViewCount;
    public string UpdatedText => Summary.DateUpdated.ToString("yyyy-MM-dd");
    public bool IsNsfw => Summary.IsNsfw;

    [ObservableProperty] private BitmapImage? _thumbnail;
    [ObservableProperty] private bool _isDownloaded;
    [ObservableProperty] private bool _isBlurred;

    public void ApplyNsfwMode(string nsfwMode)
    {
        IsBlurred = IsNsfw && string.Equals(nsfwMode, "Blur", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed partial class GbPreviewThumbVm : ObservableObject
{
    public GbPreviewThumbVm(GbPreviewImage image)
    {
        Image = image;
    }

    public GbPreviewImage Image { get; }
    [ObservableProperty] private BitmapImage? _thumbnail;
}

public sealed partial class BrowseModsViewModel : ObservableObject
{
    private readonly AppState _state;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _detailCts;
    private bool _initialized;

    public BrowseModsViewModel(AppState state)
    {
        _state = state;
        _selectedSort = SortOptions.FirstOrDefault(s => s.Key == state.Settings.DefaultSort) ?? SortOptions[0];
        _selectedSearchOrder = SearchOrderOptions[0];
        _nsfwMode = state.Settings.NsfwFilterMode;

        _state.Downloads.DownloadCompleted += (modId, _) => MarkModDownloaded(modId);
        _state.SettingsChanged += OnSettingsChanged;
        _state.PendingModsChanged += RefreshDownloadedBadges;
    }

    public ObservableCollection<CategoryFilterItem> RootCategories { get; } = [new(null, "全部分类", 0)];
    public ObservableCollection<CategoryFilterItem> CharacterCategories { get; } = [new(null, "全部角色", 0)];
    public IReadOnlyList<GbSortOption> SortOptions => GameBananaConstants.SortOptions;
    public IReadOnlyList<GbSortOption> SearchOrderOptions => GameBananaConstants.SearchOrderOptions;
    public ObservableCollection<GbModCardVm> Mods { get; } = [];

    [ObservableProperty] private CategoryFilterItem? _selectedRootCategory;
    [ObservableProperty] private CategoryFilterItem? _selectedCharacterCategory;
    [ObservableProperty] private GbSortOption _selectedSort;
    [ObservableProperty] private GbSortOption _selectedSearchOrder;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _nsfwMode = "Blur";
    [ObservableProperty] private int _currentPage = 1;
    [ObservableProperty] private int _totalPages = 1;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorMessage;

    // Detail drawer state
    [ObservableProperty] private bool _isDetailOpen;
    [ObservableProperty] private bool _isDetailLoading;
    [ObservableProperty] private GbModDetail? _selectedDetail;
    [ObservableProperty] private BitmapImage? _selectedDetailImage;
    [ObservableProperty] private bool _isDetailImageBlurred;
    public ObservableCollection<GbPreviewThumbVm> DetailThumbnails { get; } = [];

    public bool IsSearchMode => !string.IsNullOrWhiteSpace(SearchQuery);
    public string PageSummary => $"第 {CurrentPage} / {TotalPages} 页 · 共 {TotalCount:N0} 个 Mod";
    public bool CanGoPrev => CurrentPage > 1 && !IsLoading;
    public bool CanGoNext => CurrentPage < TotalPages && !IsLoading;
    public string NsfwToggleLabel => NsfwMode switch
    {
        "Hide" => "NSFW：已隐藏",
        "Show" => "NSFW：直接显示",
        _ => "NSFW：模糊遮罩"
    };

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;
        SelectedRootCategory = RootCategories[0];
        SelectedCharacterCategory = CharacterCategories[0];
        await LoadCategoriesAsync();
        await LoadModsAsync(resetPage: true);
    }

    private async Task LoadCategoriesAsync()
    {
        try
        {
            var roots = await _state.ApiClient.GetRootCategoriesAsync();
            RootCategories.Clear();
            RootCategories.Add(new CategoryFilterItem(null, "全部分类", 0));
            foreach (var r in roots)
            {
                RootCategories.Add(new CategoryFilterItem(r.Id, $"{r.Name} ({r.ItemCount})", r.ItemCount));
            }
            SelectedRootCategory = RootCategories[0];

            var chars = await _state.ApiClient.GetSubCategoriesAsync(GameBananaConstants.CharacterSkinsCategoryId);
            CharacterCategories.Clear();
            CharacterCategories.Add(new CategoryFilterItem(null, "全部角色 (67)", 0));
            foreach (var c in chars)
            {
                CharacterCategories.Add(new CategoryFilterItem(c.Id, $"{c.Name} ({c.ItemCount})", c.ItemCount));
            }
            SelectedCharacterCategory = CharacterCategories[0];
        }
        catch (Exception ex)
        {
            ErrorMessage = $"加载分类失败：{ex.Message}";
        }
    }

    partial void OnSelectedRootCategoryChanged(CategoryFilterItem? value)
    {
        if (!_initialized || value is null) return;
        if (value.CategoryId is not null && SelectedCharacterCategory?.CategoryId is not null)
        {
            SelectedCharacterCategory = CharacterCategories[0];
        }
        _ = LoadModsAsync(resetPage: true);
    }

    partial void OnSelectedCharacterCategoryChanged(CategoryFilterItem? value)
    {
        if (!_initialized || value is null) return;
        if (value.CategoryId is not null && SelectedRootCategory?.CategoryId is not null)
        {
            SelectedRootCategory = RootCategories[0];
        }
        _ = LoadModsAsync(resetPage: true);
    }

    partial void OnSelectedSortChanged(GbSortOption value)
    {
        if (!_initialized) return;
        _ = LoadModsAsync(resetPage: true);
    }

    partial void OnSelectedSearchOrderChanged(GbSortOption value)
    {
        if (!_initialized || !IsSearchMode) return;
        _ = LoadModsAsync(resetPage: true);
    }

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(IsSearchMode));
    }

    [RelayCommand]
    private Task SearchAsync() => LoadModsAsync(resetPage: true);

    [RelayCommand]
    private Task ClearSearchAsync()
    {
        SearchQuery = string.Empty;
        return LoadModsAsync(resetPage: true);
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadModsAsync(resetPage: false);

    [RelayCommand]
    private Task PrevPageAsync()
    {
        if (CurrentPage <= 1) return Task.CompletedTask;
        CurrentPage--;
        return LoadModsAsync(resetPage: false);
    }

    [RelayCommand]
    private Task NextPageAsync()
    {
        if (CurrentPage >= TotalPages) return Task.CompletedTask;
        CurrentPage++;
        return LoadModsAsync(resetPage: false);
    }

    [RelayCommand]
    private void CycleNsfwMode()
    {
        NsfwMode = NsfwMode switch
        {
            "Blur" => "Hide",
            "Hide" => "Show",
            _ => "Blur"
        };
        OnPropertyChanged(nameof(NsfwToggleLabel));

        var settings = _state.Settings;
        settings.NsfwFilterMode = NsfwMode;
        _state.SaveSettings(settings);
        _ = LoadModsAsync(resetPage: false);
    }

    public async Task LoadModsAsync(bool resetPage)
    {
        if (resetPage) CurrentPage = 1;

        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        IsLoading = true;
        ErrorMessage = null;
        NotifyPagination();

        try
        {
            var categoryId = SelectedCharacterCategory?.CategoryId ?? SelectedRootCategory?.CategoryId;
            var options = new GbQueryOptions(
                GameId: GameBananaConstants.ZzzGameId,
                CategoryId: categoryId,
                SearchQuery: string.IsNullOrWhiteSpace(SearchQuery) ? null : SearchQuery.Trim(),
                Sort: SelectedSort.Key,
                SearchOrder: SelectedSearchOrder.Key,
                Page: CurrentPage,
                PerPage: _state.Settings.ItemsPerPage);

            var result = await _state.ApiClient.GetModsAsync(options, ct);
            var downloadedIds = await Task.Run(() => _state.Staging.GetDownloadedGameBananaModIds(_state.Settings.ResolvedPendingModsDirectory), ct);

            if (ct.IsCancellationRequested) return;

            TotalCount = result.TotalCount;
            TotalPages = result.TotalPages;
            Mods.Clear();

            var hideNsfw = string.Equals(NsfwMode, "Hide", StringComparison.OrdinalIgnoreCase);
            var cards = new List<GbModCardVm>();
            foreach (var rec in result.Records)
            {
                if (hideNsfw && rec.IsNsfw) continue;
                var card = new GbModCardVm(rec, downloadedIds.Contains(rec.Id), NsfwMode);
                Mods.Add(card);
                cards.Add(card);
            }

            _ = LoadCardThumbnailsAsync(cards, ct);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer query.
        }
        catch (Exception ex)
        {
            ErrorMessage = $"拉取 GameBanana 数据失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
            NotifyPagination();
        }
    }

    private async Task LoadCardThumbnailsAsync(IReadOnlyList<GbModCardVm> cards, CancellationToken ct)
    {
        var tasks = cards.Select(async card =>
        {
            var url = card.Summary.CoverThumbnailUrl;
            if (string.IsNullOrWhiteSpace(url)) return;
            var bmp = await _state.ImageCache.GetRemoteImageAsync(_state.ApiClient, url, 360, ct);
            if (!ct.IsCancellationRequested && bmp is not null)
            {
                await Application.Current.Dispatcher.InvokeAsync(() => card.Thumbnail = bmp);
            }
        });
        await Task.WhenAll(tasks);
    }

    [RelayCommand]
    private async Task OpenDetailAsync(GbModCardVm? card)
    {
        if (card is null) return;

        _detailCts?.Cancel();
        _detailCts = new CancellationTokenSource();
        var ct = _detailCts.Token;

        IsDetailOpen = true;
        IsDetailLoading = true;
        SelectedDetail = null;
        SelectedDetailImage = card.Thumbnail;
        IsDetailImageBlurred = card.IsBlurred;
        DetailThumbnails.Clear();

        try
        {
            var detail = await _state.ApiClient.GetModDetailAsync(card.Id, ct);
            if (ct.IsCancellationRequested) return;

            SelectedDetail = detail;
            IsDetailImageBlurred = detail.IsNsfw && string.Equals(NsfwMode, "Blur", StringComparison.OrdinalIgnoreCase);

            foreach (var img in detail.Images.Take(10))
            {
                DetailThumbnails.Add(new GbPreviewThumbVm(img));
            }

            if (detail.Images.Count > 0)
            {
                var firstFull = await _state.ImageCache.GetRemoteImageAsync(_state.ApiClient, detail.Images[0].FullImageUrl, 900, ct);
                if (!ct.IsCancellationRequested && firstFull is not null)
                {
                    SelectedDetailImage = firstFull;
                }

                _ = Task.WhenAll(DetailThumbnails.Select(async t =>
                {
                    var bmp = await _state.ImageCache.GetRemoteImageAsync(_state.ApiClient, t.Image.SmallThumbnailUrl, 160, ct);
                    if (!ct.IsCancellationRequested && bmp is not null)
                    {
                        await Application.Current.Dispatcher.InvokeAsync(() => t.Thumbnail = bmp);
                    }
                }));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _state.Notify("加载详情失败", ex.Message, isError: true);
        }
        finally
        {
            IsDetailLoading = false;
        }
    }

    [RelayCommand]
    private async Task SelectDetailImageAsync(GbPreviewThumbVm? thumb)
    {
        if (thumb is null) return;
        var bmp = await _state.ImageCache.GetRemoteImageAsync(_state.ApiClient, thumb.Image.FullImageUrl, 900);
        if (bmp is not null)
        {
            SelectedDetailImage = bmp;
        }
    }

    [RelayCommand]
    private void ToggleDetailBlur()
    {
        IsDetailImageBlurred = !IsDetailImageBlurred;
    }

    [RelayCommand]
    private void CloseDetail()
    {
        _detailCts?.Cancel();
        IsDetailOpen = false;
    }

    [RelayCommand]
    private void DownloadFile(GbModFile? file)
    {
        if (SelectedDetail is null || file is null) return;
        _state.Downloads.StartDownload(_state, SelectedDetail, file);
        _state.Notify("已加入下载队列", $"正在下载 {file.FileName} 到 PendingMods…");
    }

    [RelayCommand]
    private void OpenProfileInExternalBrowser()
    {
        if (SelectedDetail is null || string.IsNullOrWhiteSpace(SelectedDetail.ProfileUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(SelectedDetail.ProfileUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private void MarkModDownloaded(long modId)
    {
        foreach (var card in Mods)
        {
            if (card.Id == modId) card.IsDownloaded = true;
        }
    }

    private void RefreshDownloadedBadges()
    {
        var ids = _state.Staging.GetDownloadedGameBananaModIds(_state.Settings.ResolvedPendingModsDirectory);
        foreach (var card in Mods)
        {
            card.IsDownloaded = ids.Contains(card.Id);
        }
    }

    private void OnSettingsChanged()
    {
        if (!string.Equals(NsfwMode, _state.Settings.NsfwFilterMode, StringComparison.OrdinalIgnoreCase))
        {
            NsfwMode = _state.Settings.NsfwFilterMode;
            OnPropertyChanged(nameof(NsfwToggleLabel));
            foreach (var card in Mods)
            {
                card.ApplyNsfwMode(NsfwMode);
            }
        }
    }

    private void NotifyPagination()
    {
        OnPropertyChanged(nameof(PageSummary));
        OnPropertyChanged(nameof(CanGoPrev));
        OnPropertyChanged(nameof(CanGoNext));
    }
}
