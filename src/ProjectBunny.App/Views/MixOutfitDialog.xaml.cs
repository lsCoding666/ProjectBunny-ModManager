using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using ProjectBunny.App.Localization;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Wpf.Ui.Controls;

namespace ProjectBunny.App.Views;

public sealed record MixSourceChoice(string ModId, string Label);

public sealed partial class MixPartRowVm : ObservableObject
{
    public MixPartRowVm(CharacterPartProfile part, List<MixSourceChoice> choices)
    {
        PartId = part.PartId;
        PartDisplayName = part.DisplayName;
        IbHint = $"IB: {part.Dx12IbHash}";
        Choices = choices;
        _selectedChoice = choices.FirstOrDefault(c => c.ModId != "vanilla") ?? choices[0];
    }

    public string PartId { get; }
    public string PartDisplayName { get; }
    public string IbHint { get; }
    public List<MixSourceChoice> Choices { get; }

    [ObservableProperty] private MixSourceChoice _selectedChoice;
}

public partial class MixOutfitDialog : FluentWindow
{
    private readonly CharacterProfile _profile;
    private readonly IReadOnlyList<Dx12ModItem> _characterMods;
    private readonly ObservableCollection<MixPartRowVm> _rows = [];

    public MixOutfitDialog(CharacterProfile profile, IReadOnlyList<Dx12ModItem> characterMods)
    {
        InitializeComponent();
        _profile = profile;
        _characterMods = characterMods;

        Title = Loc.Pick($"同皮肤 Part 级混搭 · {profile.DisplayName}", $"Part-Level Mix · {profile.DisplayName}");
        DialogTitleBar.Title = Title;
        SubtitleText.Text = Loc.Pick(
            "按官方皮肤筛选可用 Mod，为每个部位指定唯一来源。编译产物自动隔离命名空间并校验 v3 单次 PreSkin 合规性。",
            "Pick one source mod per part within the same official skin. Output is namespace-isolated and v3-verified.");
        SkinLabel.Text = Loc.Pick("目标皮肤（仅允许同皮肤混搭）", "Target Skin (Same-Skin Only)");
        NameLabel.Text = Loc.Pick("混搭包名称", "Mix Package Name");
        PartsHeader.Text = Loc.Pick("按部位选择来源 Mod", "Source Mod per Part");
        EnableNowCheck.Content = Loc.Pick("生成后立即启用混搭包（自动停用同皮肤原单体 Mod）", "Enable mix right after creation");
        CancelBtn.Content = Loc.Pick("取消", "Cancel");
        CreateBtn.Content = Loc.Pick("生成混搭包", "Create Mix");

        PartsList.ItemsSource = _rows;
        SkinCombo.ItemsSource = profile.Skins;
        if (profile.Skins.Count > 0)
        {
            SkinCombo.SelectedIndex = 0;
        }
    }

    public string SelectedSkinId => (SkinCombo.SelectedItem as CharacterSkinProfile)?.SkinId ?? "default";
    public string MixName => MixNameBox.Text.Trim();
    public bool EnableAfterCreate => EnableNowCheck.IsChecked == true;

    public Dictionary<string, string> SelectedPartSources =>
        _rows.ToDictionary(r => r.PartId, r => r.SelectedChoice.ModId, StringComparer.OrdinalIgnoreCase);

    private void SkinCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _rows.Clear();
        if (SkinCombo.SelectedItem is not CharacterSkinProfile skin)
        {
            CreateBtn.IsEnabled = false;
            return;
        }

        MixNameBox.Text = Loc.Pick($"{_profile.DisplayName} 混搭 ({skin.DisplayName})", $"{_profile.DisplayName} Mix ({skin.DisplayName})");

        var compatibleMods = _characterMods
            .Where(m => string.IsNullOrWhiteSpace(m.SkinId) || m.SkinId.Equals(skin.SkinId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (compatibleMods.Count == 0)
        {
            EmptyHint.Text = Loc.Pick($"当前没有匹配皮肤「{skin.DisplayName}」的已安装 Mod。", $"No installed mods match skin \"{skin.DisplayName}\".");
            EmptyHint.Visibility = Visibility.Visible;
            CreateBtn.IsEnabled = false;
            return;
        }

        EmptyHint.Visibility = Visibility.Collapsed;
        var baseChoices = new List<MixSourceChoice>
        {
            new("vanilla", Loc.Pick("保留游戏原版 (Vanilla)", "Keep Vanilla"))
        };
        foreach (var m in compatibleMods)
        {
            baseChoices.Add(new MixSourceChoice(m.Id, m.Name));
        }

        foreach (var part in skin.Parts)
        {
            _rows.Add(new MixPartRowVm(part, baseChoices.ToList()));
        }
        CreateBtn.IsEnabled = _rows.Count > 0;
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
