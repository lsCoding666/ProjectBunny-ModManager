using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using ProjectBunny.App.Localization;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Wpf.Ui.Controls;

namespace ProjectBunny.App.Views;

public partial class ImportPendingModDialog : FluentWindow
{
    private static readonly string[] SupportedImageExts = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    private readonly LocalPackageStagingInspection _inspection;
    private readonly string _pendingRoot;
    private readonly List<CharacterSelectOption> _allCharacterOptions = [];
    private string? _selectedPreviewFilePath;
    private byte[]? _previewBytes;
    private string? _previewExtension;
    private bool _suppressFilterSelectionRestore;

    public ImportPendingModDialog(LocalPackageStagingInspection inspection, string pendingRoot)
    {
        InitializeComponent();
        _inspection = inspection;
        _pendingRoot = pendingRoot;

        ApplyLocalization();
        BuildCharacterOptions();

        ArchiveFileRun.Text = inspection.FileName;
        ArchiveSizeRun.Text = Directory.Exists(inspection.SourcePath)
            ? Loc.Pick("本地文件夹（原位引用，不打包复制）", "Local folder (linked in place)")
            : GbModFile.FormatBytes(inspection.FileSize);
        MatchStatusText.Text = BuildInspectionStatusSummary(inspection);

        NameBox.Text = inspection.SuggestedName;
        AuthorBox.Text = inspection.SuggestedAuthor ?? string.Empty;
        SourceUrlBox.Text = inspection.SuggestedSourceUrl ?? string.Empty;
        NotesBox.Text = inspection.SuggestedNotes ?? string.Empty;

        SelectInitialCharacter(inspection.SuggestedCharacterId ?? inspection.SuggestedCharacterNameEn);

        if (inspection.EmbeddedPreviewBytes is { Length: > 0 })
        {
            SetPreviewBytes(inspection.EmbeddedPreviewBytes, inspection.EmbeddedPreviewExtension ?? ".png");
        }

        if (inspection.Preflight.Readiness == AutoConvertReadiness.AlreadyDx12)
        {
            DirectInstallDx12Btn.Visibility = Visibility.Visible;
            DirectInstallDx12Btn.IsDefault = true;
            ConfirmImportBtn.Appearance = ControlAppearance.Secondary;
            ConfirmImportBtn.IsDefault = false;
            ConfirmImportBtn.Content = Loc.Pick("仍加入待转换库", "Stage Anyway");
        }

        UpdateDestinationHint();
    }

    public bool DirectInstallDx12Requested { get; private set; }

    public LocalPendingImportRequest BuildImportRequest()
    {
        var selectedChar = (CharacterCombo.SelectedItem as CharacterSelectOption)?.Value;
        if (string.IsNullOrWhiteSpace(selectedChar))
        {
            selectedChar = "General";
        }

        var finalName = string.IsNullOrWhiteSpace(NameBox.Text)
            ? _inspection.SuggestedName
            : NameBox.Text.Trim();

        return new LocalPendingImportRequest(
            SourceArchivePath: _inspection.SourcePath,
            Name: finalName,
            Character: selectedChar,
            Submitter: AuthorBox.Text.Trim(),
            ProfileUrl: SourceUrlBox.Text.Trim(),
            Notes: NotesBox.Text.Trim(),
            PreviewImagePath: _selectedPreviewFilePath,
            PreviewImageBytes: _selectedPreviewFilePath is null ? _previewBytes : null,
            PreviewImageExtension: _previewExtension,
            LinkFolderInPlace: Directory.Exists(_inspection.SourcePath));
    }

    private void ApplyLocalization()
    {
        var title = Loc.Pick("导入本地 DX11 Mod 到待转换队列", "Import Local DX11 Mod to Pending Queue");
        Title = title;
        DialogTitleBar.Title = title;

        NoPreviewHintText.Text = Loc.Pick(
            "暂无封面预览图\n支持选择、拖入图片或 Ctrl+V 粘贴截图",
            "No preview image\nPick, drag & drop, or press Ctrl+V to paste");
        PickPreviewBtn.Content = Loc.Pick("选择图片…", "Pick Image…");
        PastePreviewBtn.Content = Loc.Pick("粘贴截图", "Paste");
        ClearPreviewBtn.Content = Loc.Pick("清除封面图", "Clear Cover");
        NameLabel.Text = Loc.Pick("Mod 名称", "Mod Name");
        CharLabel.Text = Loc.Pick("匹配角色（可输入中/英文快速筛选或手动调整）", "Character (filter or adjust manually)");
        CharFilterBox.PlaceholderText = Loc.Pick("搜角色…", "Filter…");
        AuthorLabel.Text = Loc.Pick("作者 / 发布者（可选）", "Author (optional)");
        AuthorBox.PlaceholderText = Loc.Pick("例如：monsoon04", "e.g. monsoon04");
        UrlLabel.Text = Loc.Pick("来源链接（可选）", "Source URL (optional)");
        NotesLabel.Text = Loc.Pick("备注说明（可选）", "Notes (optional)");
        NotesBox.PlaceholderText = Loc.Pick(
            "例如：面板热键 /、版本备注、提取码或特殊移植要求",
            "e.g. toggle hotkeys, version notes, or porting remarks");
        DirectInstallDx12Btn.Content = Loc.Pick("直接导入", "Install Directly");
        ConfirmImportBtn.Content = Loc.Pick("确定导入", "Confirm Import");
    }

    private static string BuildInspectionStatusSummary(LocalPackageStagingInspection inspection)
    {
        var preflight = inspection.Preflight;
        var isEn = Loc.IsEnglish;
        var charDisplay = !string.IsNullOrWhiteSpace(inspection.SuggestedCharacterId)
            ? ZzzCharacterRegistry.FormatCharacterName(inspection.SuggestedCharacterId, isEn)
            : null;

        if (preflight.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings
            && (preflight.MatchedSkin is not null || preflight.IsUiTexturePack))
        {
            var engineTagZh = inspection.SuggestedEngine == ConverterEngineVersion.V4 ? "[V4 图编译] " : "[V3] ";
            var engineTagEn = inspection.SuggestedEngine == ConverterEngineVersion.V4 ? "[V4 Graph] " : "[V3] ";
            var warnTagZh = preflight.Warnings.Count > 0 ? $"，含 {preflight.Warnings.Count} 条兼容提示" : string.Empty;
            var warnTagEn = preflight.Warnings.Count > 0 ? $", {preflight.Warnings.Count} warning(s)" : string.Empty;
            if (preflight.IsUiTexturePack)
            {
                return Loc.Pick(
                    $"✓ {engineTagZh}已识别为 UI / 2D 贴图替换包（共 {preflight.PureTextureOverrideCount} 项贴图{warnTagZh}，导入后支持免 AI 一键转换并自动归入功能工具）",
                    $"✓ {engineTagEn}Detected UI / 2D Texture Pack ({preflight.PureTextureOverrideCount} texture(s){warnTagEn}, ready for 1-click auto-convert)");
            }
            return Loc.Pick(
                $"✓ {engineTagZh}已自动匹配指纹：{preflight.MatchedSkin!.CharacterName} · {preflight.MatchedSkin.SkinName}（命中 {preflight.MatchedMeshCount} 个网格{warnTagZh}，导入后支持免 AI 一键转换）",
                $"✓ {engineTagEn}Auto-matched profile: {preflight.MatchedSkin.CharacterName} · {preflight.MatchedSkin.SkinName} ({preflight.MatchedMeshCount} mesh(es){warnTagEn}, ready for 1-click auto-convert)");
        }

        if (preflight.Readiness == AutoConvertReadiness.AlreadyDx12)
        {
            var dx12Char = charDisplay is not null ? $"（角色：{charDisplay}）" : string.Empty;
            return Loc.Pick(
                $"ℹ 检测到该压缩包已是 DX12 Mod{dx12Char}。可直接点击下方「直接导入」安装到游戏，或仍加入待转换库归档管理。",
                $"ℹ This package is already a DX12 Mod. Click \"Install Directly\" below to install into the game, or stage it anyway.");
        }

        if (!string.IsNullOrWhiteSpace(charDisplay))
        {
            var reason = preflight.BlockingReasons.Count > 0
                ? string.Join("；", preflight.BlockingReasons)
                : (preflight.HasCustomHlslShader
                    ? Loc.Pick("含自定义 HLSL", "Contains custom HLSL")
                    : Loc.Pick("未完全命中内置皮肤指纹", "Partial or uncaptured skin profile"));
            return Loc.Pick(
                $"⚡ 已自动识别角色：{charDisplay}（{reason}；导入队列后可抓帧补全或一键复制 AI 移植指令）",
                $"⚡ Auto-detected character: {charDisplay} ({reason}; import to queue for capture or AI porting)");
        }

        return Loc.Pick(
            "？ 未从 INI 或文件名中自动识别到具体角色，请在下方确认或选择角色分组。",
            "? Could not auto-detect a character from INI or filename. Please confirm or select the character below.");
    }

    private void BuildCharacterOptions()
    {
        _allCharacterOptions.Clear();
        _allCharacterOptions.Add(new CharacterSelectOption(
            "General",
            Loc.Pick("未分类 / 通用 (General)", "Uncategorized / General")));

        var isEn = Loc.IsEnglish;
        foreach (var entry in ZzzCharacterRegistry.GetAllCharacters()
                     .OrderBy(c => c.GetDisplayName(isEn), StringComparer.OrdinalIgnoreCase))
        {
            _allCharacterOptions.Add(new CharacterSelectOption(entry.NameEn, entry.GetSelectorLabel(isEn)));
        }

        CharacterCombo.ItemsSource = _allCharacterOptions.ToList();
        CharacterCombo.SelectedIndex = 0;
    }

    private void SelectInitialCharacter(string? rawChar)
    {
        var resolved = ZzzCharacterRegistry.Resolve(rawChar);
        if (resolved is not null)
        {
            var match = _allCharacterOptions.FirstOrDefault(o =>
                o.Value.Equals(resolved.NameEn, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                CharacterCombo.SelectedItem = match;
                return;
            }
        }

        CharacterCombo.SelectedIndex = 0;
    }

    private void CharFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var filter = CharFilterBox.Text.Trim();
        var currentVal = (CharacterCombo.SelectedItem as CharacterSelectOption)?.Value;

        List<CharacterSelectOption> filtered;
        if (string.IsNullOrWhiteSpace(filter))
        {
            filtered = _allCharacterOptions.ToList();
        }
        else
        {
            filtered = _allCharacterOptions
                .Where(o =>
                    o.Value == "General"
                    || o.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || o.Value.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        _suppressFilterSelectionRestore = true;
        CharacterCombo.ItemsSource = filtered;
        var preserved = !string.IsNullOrEmpty(currentVal)
            ? filtered.FirstOrDefault(o => o.Value.Equals(currentVal, StringComparison.OrdinalIgnoreCase))
            : null;
        CharacterCombo.SelectedItem = preserved ?? filtered.FirstOrDefault(o => o.Value != "General") ?? filtered.FirstOrDefault();
        _suppressFilterSelectionRestore = false;
        UpdateDestinationHint();
    }

    private void CharacterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterSelectionRestore) return;
        UpdateDestinationHint();
    }

    private void FormField_Changed(object sender, TextChangedEventArgs e) => UpdateDestinationHint();

    private void UpdateDestinationHint()
    {
        if (TargetPathHintText is null || NameBox is null || CharacterCombo is null) return;
        var charVal = (CharacterCombo.SelectedItem as CharacterSelectOption)?.Value ?? "General";
        var modName = string.IsNullOrWhiteSpace(NameBox.Text) ? _inspection.SuggestedName : NameBox.Text.Trim();
        TargetPathHintText.Text = Loc.Pick(
            $"目标位置：{Path.Combine(_pendingRoot, charVal, modName)}",
            $"Destination: {Path.Combine(_pendingRoot, charVal, modName)}");
    }

    private void PickPreview_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.Pick("选择 Mod 封面预览图", "Select Mod Cover Image"),
            Filter = Loc.Pick(
                "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp",
                "Image Files (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp")
        };

        if (dialog.ShowDialog() != true) return;
        LoadPreviewFromFile(dialog.FileName);
    }

    private void PastePreview_Click(object sender, RoutedEventArgs e) => TryPastePreviewFromClipboard(notifyWhenEmpty: true);

    private void ClearPreview_Click(object sender, RoutedEventArgs e)
    {
        _selectedPreviewFilePath = null;
        _previewBytes = null;
        _previewExtension = null;
        PreviewImg.Source = null;
        NoPreviewPlaceholder.Visibility = Visibility.Visible;
        ClearPreviewBtn.Visibility = Visibility.Collapsed;
    }

    private void PreviewBorder_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
            if (files is not null && files.Any(f => SupportedImageExts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void PreviewBorder_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
        var img = files?.FirstOrDefault(f => File.Exists(f) && SupportedImageExts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
        if (img is not null)
        {
            LoadPreviewFromFile(img);
            e.Handled = true;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            // Only intercept Ctrl+V when clipboard contains an image/image-file and user isn't pasting text into a TextBox.
            if (Keyboard.FocusedElement is System.Windows.Controls.TextBox && System.Windows.Clipboard.ContainsText() && !System.Windows.Clipboard.ContainsImage())
            {
                return;
            }

            if (TryPastePreviewFromClipboard(notifyWhenEmpty: false))
            {
                e.Handled = true;
            }
        }
    }

    private bool TryPastePreviewFromClipboard(bool notifyWhenEmpty)
    {
        try
        {
            if (System.Windows.Clipboard.ContainsImage())
            {
                var bmpSource = System.Windows.Clipboard.GetImage();
                if (bmpSource is not null)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bmpSource));
                    using var ms = new MemoryStream();
                    encoder.Save(ms);
                    _selectedPreviewFilePath = null;
                    SetPreviewBytes(ms.ToArray(), ".png");
                    return true;
                }
            }

            if (System.Windows.Clipboard.ContainsFileDropList())
            {
                var list = System.Windows.Clipboard.GetFileDropList();
                foreach (var f in list)
                {
                    if (!string.IsNullOrWhiteSpace(f)
                        && File.Exists(f)
                        && SupportedImageExts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    {
                        LoadPreviewFromFile(f);
                        return true;
                    }
                }
            }

            if (notifyWhenEmpty)
            {
                System.Windows.MessageBox.Show(
                    Loc.Pick("剪贴板中没有检测到图片或截图（可先按 Win+Shift+S 截图后再点击粘贴）。", "No image found in clipboard."),
                    Loc.Pick("剪贴板无图片", "No Image in Clipboard"),
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
            }
        }
        catch
        {
            // Ignore transient clipboard lock.
        }

        return false;
    }

    private void LoadPreviewFromFile(string filePath)
    {
        try
        {
            var bytes = File.ReadAllBytes(filePath);
            _selectedPreviewFilePath = filePath;
            SetPreviewBytes(bytes, Path.GetExtension(filePath));
        }
        catch
        {
            // Ignore unreadable image file.
        }
    }

    private void SetPreviewBytes(byte[] bytes, string ext)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 480;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            _previewBytes = bytes;
            _previewExtension = string.IsNullOrWhiteSpace(ext) ? ".png" : ext;
            PreviewImg.Source = bmp;
            NoPreviewPlaceholder.Visibility = Visibility.Collapsed;
            ClearPreviewBtn.Visibility = Visibility.Visible;
        }
        catch
        {
            // Keep existing preview state if decoding fails.
        }
    }

    private void DirectInstallDx12_Click(object sender, RoutedEventArgs e)
    {
        DirectInstallDx12Requested = true;
        DialogResult = true;
        Close();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            NameBox.Focus();
            return;
        }

        DirectInstallDx12Requested = false;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
