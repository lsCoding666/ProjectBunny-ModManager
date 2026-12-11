using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using ProjectBunny.App.Localization;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Wpf.Ui.Controls;

namespace ProjectBunny.App.Views;

public partial class ModDetailsDialog : FluentWindow
{
    private readonly Dx12ModItem _mod;
    private readonly IReadOnlyList<ModHotkeyInfo> _hotkeys;

    public ModDetailsDialog(Dx12ModItem mod, BitmapImage? currentPreview)
    {
        InitializeComponent();
        _mod = mod;
        _hotkeys = mod.Hotkeys ?? [];

        Title = Loc.Pick($"Mod 详情 · {mod.Name}", $"Mod Details · {mod.Name}");
        DialogTitleBar.Title = Loc.Pick($"Mod 详情与热键 · {mod.Name}", $"Mod Details & Hotkeys · {mod.Name}");
        NameBox.Text = mod.Name;
        CharacterBox.Text = mod.Character == Dx12ModService.Uncategorized ? string.Empty : mod.Character;
        SourceUrlBox.Text = mod.SourceUrl ?? string.Empty;
        NotesBox.Text = mod.Notes ?? string.Empty;
        PathHintText.Text = Loc.Pick($"入口：{mod.IncludePath}", $"Entry: {mod.IncludePath}");

        var isManaged = !mod.IsManual && !mod.IsLegacy;
        NameBox.IsEnabled = isManaged;
        SourceUrlBox.IsEnabled = isManaged;
        NotesBox.IsEnabled = isManaged;
        PickPreviewBtn.IsEnabled = isManaged;

        if (currentPreview is not null)
        {
            PreviewImg.Source = currentPreview;
            NoPreviewPlaceholder.Visibility = Visibility.Collapsed;
        }

        HotkeyHeaderText.Text = Loc.Pick($"热键速查表（共 {_hotkeys.Count} 项）", $"Hotkey Cheat Sheet ({_hotkeys.Count})");
        HotkeysList.ItemsSource = _hotkeys;
        NoHotkeysText.Visibility = _hotkeys.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public string EditedName => NameBox.Text.Trim();
    public string EditedCharacter => CharacterBox.Text.Trim();
    public string EditedSourceUrl => SourceUrlBox.Text.Trim();
    public string EditedNotes => NotesBox.Text.Trim();
    public string? SelectedPreviewPath { get; private set; }

    private void PickPreview_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.Pick("选择 Mod 封面预览图", "Select Mod Cover Image"),
            Filter = Loc.Pick("图片文件 (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png", "Image Files (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png")
        };

        if (dialog.ShowDialog() != true) return;
        SelectedPreviewPath = dialog.FileName;
        try
        {
            var bytes = File.ReadAllBytes(dialog.FileName);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 480;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            PreviewImg.Source = bmp;
            NoPreviewPlaceholder.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // Ignore preview display failure; copy still proceeds on save.
        }
    }

    private void OpenSourceUrl_Click(object sender, RoutedEventArgs e)
    {
        var url = SourceUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private void CopyHotkeys_Click(object sender, RoutedEventArgs e)
    {
        if (_hotkeys.Count == 0) return;
        var sb = new StringBuilder();
        sb.AppendLine(Loc.Pick($"【{_mod.Character} - {_mod.Name}】热键速查：", $"[{_mod.Character} - {_mod.Name}] Hotkeys:"));
        foreach (var hk in _hotkeys)
        {
            sb.AppendLine($"- [{hk.FormattedKey}] {hk.Label} ({hk.StateSummary})");
        }
        Clipboard.SetText(sb.ToString().TrimEnd());
    }

    private void Save_Click(object sender, RoutedEventArgs e)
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
