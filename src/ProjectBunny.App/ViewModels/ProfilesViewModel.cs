using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.ViewModels;

public sealed class ProfileListItemVm
{
    public ProfileListItemVm(CharacterProfileEntry entry)
    {
        Entry = entry;
        Profile = entry.Profile;
        var reg = ZzzCharacterRegistry.Resolve(Profile.Id) ?? ZzzCharacterRegistry.Resolve(Profile.DisplayName);
        var zh = reg?.NameZh ?? Profile.DisplayName;
        var en = !string.IsNullOrWhiteSpace(Profile.DisplayNameEn)
            ? Profile.DisplayNameEn!
            : (reg?.NameEn ?? Profile.Id);

        DisplayName = Loc.IsEnglish ? en : zh;
        var counterpart = Loc.IsEnglish ? zh : en;
        var skinCountText = Loc.Pick($"{Profile.Skins.Count} 套皮肤", $"{Profile.Skins.Count} skin(s)");
        SkinSummary = string.Equals(DisplayName, counterpart, StringComparison.OrdinalIgnoreCase)
            ? $"[{Profile.Id}] · {skinCountText}"
            : $"{counterpart} · {skinCountText}";

        SourceBadge = entry.Source switch
        {
            "user" => Loc.Pick("本地提取", "Local"),
            "remote" => Loc.Pick("远端", "Remote"),
            "merged" => Loc.Pick("官方+本地", "Official+Local"),
            _ => Loc.Pick("内置", "Bundled")
        };
    }

    public CharacterProfileEntry Entry { get; }
    public CharacterProfile Profile { get; }
    public string Id => Profile.Id;
    public string DisplayName { get; }
    public string SourceBadge { get; }
    public string SkinSummary { get; }
}

public sealed class ProfilePartRowVm
{
    public ProfilePartRowVm(CharacterPartProfile part)
    {
        PartId = part.PartId;
        DisplayName = part.DisplayName;
        Dx12IbHash = part.Dx12IbHash;
        RangesSummary = part.Ranges.Count == 0
            ? Loc.Pick("纯贴图/无范围", "Texture only")
            : string.Join(", ", part.Ranges.Select(r => $"{r.SubpartName}({r.FirstIndex}/{r.IndexCount})"));
        var boneTag = part.PreSkin?.BlendStride switch
        {
            4 => "1-bone",
            16 => "2-bone",
            _ => "4-bone"
        };
        PreSkinSummary = part.PreSkin is null
            ? Loc.Pick("无 (非蒙皮)", "None")
            : $"t0={part.PreSkin.T0PositionHash}  t1={part.PreSkin.T1BlendHash}  ({boneTag})";
        var dx11Tokens = new List<string>();
        if (part.KnownDx11Hashes is { Count: > 0 })
        {
            dx11Tokens.AddRange(part.KnownDx11Hashes);
        }
        if (part.KnownDx11VbHashes is { Count: > 0 })
        {
            foreach (var vbHash in part.KnownDx11VbHashes.Take(2))
            {
                if (!dx11Tokens.Contains(vbHash, StringComparer.OrdinalIgnoreCase))
                {
                    dx11Tokens.Add($"VB:{vbHash}");
                }
            }
        }
        if (part.KnownDx11TextureHashes is { Count: > 0 })
        {
            foreach (var (slot, hashes) in part.KnownDx11TextureHashes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (hashes is { Count: > 0 })
                {
                    dx11Tokens.Add($"{slot}:{hashes[0]}");
                }
            }
        }
        Dx11HashesSummary = dx11Tokens.Count > 0
            ? string.Join(", ", dx11Tokens)
            : "-";
    }

    public string PartId { get; }
    public string DisplayName { get; }
    public string Dx12IbHash { get; }
    public string RangesSummary { get; }
    public string PreSkinSummary { get; }
    public string Dx11HashesSummary { get; }
}

public sealed partial class ProfilesViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly CharacterProfileService _profileService = new();
    private IReadOnlyList<CharacterProfileEntry> _allEntries = [];

    public ProfilesViewModel(AppState state)
    {
        _state = state;
        Loc.LanguageChanged += () => Refresh();
    }

    public ObservableCollection<ProfileListItemVm> Profiles { get; } = [];
    public ObservableCollection<CharacterSkinProfile> SelectedSkins { get; } = [];
    public ObservableCollection<ProfilePartRowVm> SelectedParts { get; } = [];
    public ObservableCollection<CharacterShaderFilterProfile> SelectedShaderFilters { get; } = [];

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private ProfileListItemVm? _selectedProfile;
    [ObservableProperty] private CharacterSkinProfile? _selectedSkin;
    [ObservableProperty] private bool _isSyncing;
    public bool CanSync => !IsSyncing;
    partial void OnIsSyncingChanged(bool value) => OnPropertyChanged(nameof(CanSync));
    [ObservableProperty] private string _summaryText = string.Empty;
    [ObservableProperty] private string _userProfilesDir = string.Empty;

    public bool HasSelectedProfile => SelectedProfile is not null;
    public bool HasShaderFilters => SelectedShaderFilters.Count > 0;
    public string SelectedProfileTitle
    {
        get
        {
            if (SelectedProfile is null) return Loc.Pick("请选择左侧角色", "Select a character");
            var p = SelectedProfile.Profile;
            var zh = p.DisplayName;
            var en = string.IsNullOrWhiteSpace(p.DisplayNameEn) ? p.Id : p.DisplayNameEn!;
            if (string.Equals(zh, en, StringComparison.OrdinalIgnoreCase))
            {
                return $"{zh}  [{p.Id}]";
            }
            return Loc.IsEnglish
                ? $"{en} · {zh}  [{p.Id}]"
                : $"{zh} · {en}  [{p.Id}]";
        }
    }
    public string SelectedAliasesText => SelectedProfile is null
        ? string.Empty
        : Loc.Pick($"别名：{string.Join(" / ", SelectedProfile.Profile.Aliases)}", $"Aliases: {string.Join(" / ", SelectedProfile.Profile.Aliases)}");
    public string SelectedSkinMeta => SelectedSkin is null
        ? string.Empty
        : Loc.Pick(
            $"皮肤 ID: {SelectedSkin.SkinId}  ·  适用游戏版本: v{SelectedSkin.GameVersion}  ·  共 {SelectedSkin.Parts.Count} 个部位",
            $"Skin ID: {SelectedSkin.SkinId}  ·  Game v{SelectedSkin.GameVersion}  ·  {SelectedSkin.Parts.Count} part(s)");

    partial void OnSearchTextChanged(string value) => RebuildFilteredList();

    partial void OnSelectedProfileChanged(ProfileListItemVm? value)
    {
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(SelectedProfileTitle));
        OnPropertyChanged(nameof(SelectedAliasesText));
        SelectedSkins.Clear();
        if (value is not null)
        {
            foreach (var skin in value.Profile.Skins)
            {
                SelectedSkins.Add(skin);
            }
            SelectedSkin = SelectedSkins.FirstOrDefault();
        }
        else
        {
            SelectedSkin = null;
        }
    }

    partial void OnSelectedSkinChanged(CharacterSkinProfile? value)
    {
        OnPropertyChanged(nameof(SelectedSkinMeta));
        SelectedParts.Clear();
        SelectedShaderFilters.Clear();
        if (value is not null)
        {
            foreach (var part in value.Parts)
            {
                SelectedParts.Add(new ProfilePartRowVm(part));
            }
            if (value.ShaderFilters is not null)
            {
                foreach (var sf in value.ShaderFilters)
                {
                    SelectedShaderFilters.Add(sf);
                }
            }
        }
        OnPropertyChanged(nameof(HasShaderFilters));
    }

    [RelayCommand]
    public void Refresh()
    {
        var prevId = SelectedProfile?.Id;
        _allEntries = _profileService.LoadAllProfileEntries();
        UserProfilesDir = _profileService.UserProfilesDirectory;
        var totalSkins = _allEntries.Sum(e => e.Profile.Skins.Count);
        SummaryText = Loc.Pick(
            $"已收录 {_allEntries.Count} 个角色 · {totalSkins} 套官方皮肤指纹（命中后可免抓帧、免 AI 一键自动转换）",
            $"{_allEntries.Count} character(s) · {totalSkins} official skin profile(s) loaded for agent-free auto-conversion");
        RebuildFilteredList(prevId);
    }

    private void RebuildFilteredList(string? preferId = null)
    {
        var keepId = preferId ?? SelectedProfile?.Id;
        Profiles.Clear();
        var needle = SearchText?.Trim() ?? string.Empty;
        foreach (var entry in _allEntries.OrderBy(e =>
                     Loc.IsEnglish
                         ? (e.Profile.DisplayNameEn ?? e.Profile.Id)
                         : e.Profile.DisplayName,
                     StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(needle))
            {
                var p = entry.Profile;
                var hit = p.DisplayName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(p.DisplayNameEn) && p.DisplayNameEn.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    || p.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || p.Aliases.Any(a => a.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    || p.Skins.Any(s => s.DisplayName.Contains(needle, StringComparison.OrdinalIgnoreCase));
                if (!hit) continue;
            }
            Profiles.Add(new ProfileListItemVm(entry));
        }

        SelectedProfile = Profiles.FirstOrDefault(p => p.Id.Equals(keepId, StringComparison.OrdinalIgnoreCase))
            ?? Profiles.FirstOrDefault();
    }

    [RelayCommand]
    private void OpenCaptureProfileWizard()
    {
        var dialog = new Views.CaptureProfileDialog(
            _state,
            initialCharId: SelectedProfile?.Id,
            initialCharName: SelectedProfile?.DisplayName,
            initialSkinId: SelectedSkin?.SkinId ?? "default",
            initialSkinName: SelectedSkin?.DisplayName ?? Loc.Pick("默认皮肤", "Default Skin"))
        {
            Owner = Application.Current.MainWindow
        };

        if (dialog.ShowDialog() == true && dialog.SavedProfile is not null)
        {
            Refresh();
            _state.RaiseProfilesChanged();
            SelectedProfile = Profiles.FirstOrDefault(p => p.Id.Equals(dialog.SavedProfile.Id, StringComparison.OrdinalIgnoreCase));
            _state.Notify(
                Loc.Pick("皮肤指纹已增量入库", "Skin Profile Saved"),
                Loc.Pick($"已更新「{dialog.SavedProfile.DisplayName}」指纹（共 {dialog.SavedProfile.Skins.Count} 套皮肤）。", $"Updated {dialog.SavedProfile.DisplayName} profile."));
        }
    }

    [RelayCommand]
    private async Task SyncRemoteProfilesAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        try
        {
            var url = _state.Settings.ResolvedProfileIndexUrl;
            var proxy = _state.Settings.HttpProxy;
            var res = await _profileService.SyncFromRemoteIndexAsync(url, proxy, proxyMode: _state.Settings.ResolvedProxyMode);
            if (res.Success)
            {
                var finalMsg = res.Message;
                var gameDir = _state.Settings.GameDirectory;
                if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
                {
                    try
                    {
                        var customModsDir = _state.Settings.InstalledModsDirectory;
                        var modSvc = new Dx12ModService(
                            characterCatalogPath: _state.Settings.CharacterCatalogPath,
                            profileService: _profileService,
                            installedModsDirectory: customModsDir);
                        if (modSvc.InspectHealth(gameDir).IsValid)
                        {
                            var preview = await Task.Run(() => Dx12ModService.MigrateInstalledModsGlobalShaderHashes(
                                gameDir,
                                GlobalShaderCatalogService.Default,
                                _profileService,
                                customModsDir,
                                dryRun: true));
                            if (preview.CoreIniUpdated || preview.TotalCsHashReplacements > 0)
                            {
                                var mig = await _state.Elevation.ExecuteAsync(new WorkerRequest
                                {
                                    Action = "migrate-shaders",
                                    GameDirectory = gameDir,
                                    TriggerHotReload = true,
                                    CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
                                    InstalledModsDirectory = customModsDir,
                                    UserProfilesDirectory = _profileService.UserProfilesDirectory,
                                    RemoteProfilesDirectory = _profileService.RemoteProfilesDirectory
                                });
                                if (mig.Success && !string.IsNullOrWhiteSpace(mig.Message))
                                {
                                    finalMsg = $"{finalMsg}\n{mig.Message}";
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Non-fatal: profile sync already succeeded.
                    }
                }

                _state.Notify(
                    Loc.Pick("在线指纹库已同步", "Profiles Synced"),
                    finalMsg,
                    isError: false);
                Refresh();
                _state.RaiseProfilesChanged();
            }
            else
            {
                _state.Notify(
                    Loc.Pick("同步失败", "Sync Failed"),
                    res.Message,
                    isError: true);
            }
        }
        catch (Exception ex)
        {
            _state.Notify(
                Loc.Pick("在线同步失败", "Remote Sync Failed"),
                $"{ex.Message}",
                isError: true);
        }
        finally
        {
            IsSyncing = false;
        }
    }

    [RelayCommand]
    private async Task MigrateInstalledModsGlobalShadersAsync()
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            _state.Notify(Loc.Pick("未配置游戏目录", "Game Folder Not Set"), Loc.Pick("请先在设置中配置游戏目录。", "Configure game folder first."), isError: true);
            return;
        }

        try
        {
            var customModsDir = _state.Settings.InstalledModsDirectory;
            var preview = await Task.Run(() => Dx12ModService.MigrateInstalledModsGlobalShaderHashes(
                gameDir,
                GlobalShaderCatalogService.Default,
                _profileService,
                customModsDir,
                dryRun: true));
            if (!preview.Success)
            {
                _state.Notify(Loc.Pick("刷新失败", "Refresh Failed"), preview.Message, isError: true);
                return;
            }

            if (!preview.CoreIniUpdated && preview.TotalCsHashReplacements == 0)
            {
                _state.Notify(Loc.Pick("全局着色器哈希已是最新", "Global Shaders Up to Date"), preview.Message, isError: false);
                return;
            }

            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "migrate-shaders",
                GameDirectory = gameDir,
                TriggerHotReload = true,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
                InstalledModsDirectory = customModsDir,
                UserProfilesDirectory = _profileService.UserProfilesDirectory,
                RemoteProfilesDirectory = _profileService.RemoteProfilesDirectory
            });
            _state.Notify(
                res.Success ? Loc.Pick("全局着色器哈希已刷新", "Global Shaders Refreshed") : Loc.Pick("刷新失败", "Refresh Failed"),
                res.Message,
                isError: !res.Success);
        }
        catch (Exception ex)
        {
            _state.Notify(
                Loc.Pick("刷新全局着色器失败", "Shader Refresh Failed"),
                ex.Message,
                isError: true);
        }
    }

    [RelayCommand]
    private void ExtractFromInstalledMods()
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            _state.Notify(Loc.Pick("未配置游戏目录", "Game Folder Not Set"), Loc.Pick("请先在设置中配置游戏目录。", "Configure game folder first."), isError: true);
            return;
        }

        try
        {
            var modSvc = new Dx12ModService(
                characterCatalogPath: _state.Settings.CharacterCatalogPath,
                profileService: _profileService,
                installedModsDirectory: _state.Settings.InstalledModsDirectory);
            var mods = modSvc.ListMods(gameDir).Where(m => m.IsV3PreSkin).ToList();
            var extractedCount = 0;
            foreach (var mod in mods)
            {
                var iniPath = D3dxIniParser.ResolveIncludePath(gameDir, mod.IncludePath);
                if (!File.Exists(iniPath)) continue;
                var iniText = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(iniPath));
                // Skip mods already matching an existing skin profile so we don't overwrite curated data.
                if (_profileService.IdentifyModSkin(iniText) is not null) continue;

                var charName = string.IsNullOrWhiteSpace(mod.Character) || mod.Character == Dx12ModService.Uncategorized
                    ? mod.Id
                    : mod.Character;
                var charId = CharacterProfileService.NormalizeId(charName);
                var skin = _profileService.ExtractSkinFromIni(iniText, "default", "默认皮肤", "3.4.0");
                if (skin.Parts.Count > 0)
                {
                    _profileService.SaveExtractedSkin(charId, charName, skin);
                    extractedCount++;
                }
            }

            Refresh();
            if (extractedCount > 0) _state.RaiseProfilesChanged();
            var msg = extractedCount > 0
                ? Loc.Pick($"已从已安装 Mod 新提取并入库 {extractedCount} 套角色皮肤指纹。", $"Extracted {extractedCount} new skin profile(s).")
                : Loc.Pick("所有已安装的 v3 Mod 均已命中现有指纹库，无需重复提取。", "All installed v3 mods already match existing profiles.");
            _state.Notify(Loc.Pick("提取完成", "Extraction Complete"), msg);
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("提取失败", "Extraction Failed"), ex.Message, isError: true);
        }
    }

    [RelayCommand]
    private void ImportProfile()
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.Pick("导入角色皮肤指纹 JSON", "Import Character Skin Profile JSON"),
            Filter = "JSON (*.json)|*.json"
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var imported = _profileService.ImportProfileJson(dialog.FileName);
            Refresh();
            _state.RaiseProfilesChanged();
            SelectedProfile = Profiles.FirstOrDefault(p => p.Id.Equals(imported.Id, StringComparison.OrdinalIgnoreCase));
            _state.Notify(Loc.Pick("导入成功", "Profile Imported"), Loc.Pick($"已导入「{imported.DisplayName}」({imported.Skins.Count} 套皮肤)。", $"Imported {imported.DisplayName}."));
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("导入失败", "Import Failed"), ex.Message, isError: true);
        }
    }

    [RelayCommand]
    private void ExportSelectedProfile()
    {
        if (SelectedProfile is null) return;
        var dialog = new SaveFileDialog
        {
            Title = Loc.Pick("导出角色皮肤指纹 JSON", "Export Character Skin Profile JSON"),
            FileName = $"{SelectedProfile.Id}.json",
            Filter = "JSON (*.json)|*.json"
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var path = _profileService.ExportProfileJson(SelectedProfile.Id, dialog.FileName);
            _state.Notify(Loc.Pick("导出成功", "Profile Exported"), path);
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("导出失败", "Export Failed"), ex.Message, isError: true);
        }
    }

    [RelayCommand]
    private void OpenUserProfilesFolder()
    {
        Directory.CreateDirectory(_profileService.UserProfilesDirectory);
        AppState.OpenInExplorer(_profileService.UserProfilesDirectory);
    }
}
