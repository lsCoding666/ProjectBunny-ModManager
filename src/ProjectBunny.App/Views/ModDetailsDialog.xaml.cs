using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Wpf.Ui.Controls;

namespace ProjectBunny.App.Views;

public sealed partial class WardrobeRowVm : ObservableObject
{
    public WardrobeRowVm(ModWardrobeVariableEntry entry)
    {
        Name = entry.Name;
        DisplayName = entry.DisplayName;
        FormattedKey = entry.FormattedKey ?? string.Empty;
        Options = entry.AllowedValues.Select(D3dxIniParser.FormatIniNumber).Distinct().ToList();
        var currentStr = D3dxIniParser.FormatIniNumber(entry.CurrentValue);
        if (!Options.Contains(currentStr))
        {
            Options.Insert(0, currentStr);
        }
        _selectedOption = currentStr;
    }

    public string Name { get; }
    public string DisplayName { get; }
    public string FormattedKey { get; }
    public Visibility HasKeyVisibility => string.IsNullOrWhiteSpace(FormattedKey) ? Visibility.Collapsed : Visibility.Visible;
    public List<string> Options { get; }

    [ObservableProperty] private string _selectedOption;

    public double NumericValue =>
        double.TryParse(SelectedOption, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : 0d;
}

public sealed record CharacterSelectOption(string Value, string Label);

public partial class ModDetailsDialog : FluentWindow
{
    private readonly Dx12ModItem _mod;
    private readonly IReadOnlyList<ModHotkeyInfo> _hotkeys;
    private readonly string? _gameDirectory;
    private readonly string? _characterCatalogPath;
    private readonly Func<WorkerRequest, Task<ModOperationResult>>? _executeWorker;
    private readonly ObservableCollection<WardrobeRowVm> _wardrobeRows = [];
    private readonly ObservableCollection<ModWardrobePreset> _presets = [];
    private bool _suppressPresetSelection;

    public ModDetailsDialog(
        Dx12ModItem mod,
        BitmapImage? currentPreview,
        string? gameDirectory = null,
        string? characterCatalogPath = null,
        Func<WorkerRequest, Task<ModOperationResult>>? executeWorker = null)
    {
        InitializeComponent();
        _mod = mod;
        _hotkeys = mod.Hotkeys ?? [];
        _gameDirectory = gameDirectory;
        _characterCatalogPath = characterCatalogPath;
        _executeWorker = executeWorker;

        Title = Loc.Pick($"Mod 详情与衣橱 · {mod.Name}", $"Mod Details & Wardrobe · {mod.Name}");
        DialogTitleBar.Title = Loc.Pick($"Mod 详情与衣橱 · {mod.Name}", $"Mod Details & Wardrobe · {mod.Name}");
        WardrobeTab.Header = Loc.Pick("衣橱与预设", "Wardrobe & Presets");
        HotkeysTab.Header = Loc.Pick($"热键速查 ({_hotkeys.Count})", $"Hotkeys ({_hotkeys.Count})");
        SavePresetBtn.Content = Loc.Pick("存为预设", "Save Preset");
        DeletePresetBtn.Content = Loc.Pick("删除预设", "Delete Preset");
        ApplyWardrobeBtn.Content = Loc.Pick("应用并热重载", "Apply & Reload");
        SuppressMenuCheck.Content = Loc.Pick("同步关闭 Mod 内置自绘菜单 ($menu = 0)", "Suppress built-in Mod UI menu ($menu = 0)");
        NoWardrobeVarsText.Text = Loc.Pick("当前 Mod 未检测到可切换的外观变量。", "No toggleable outfit variables found in this mod.");

        NameBox.Text = mod.Name;
        PopulateCharacterOptions(mod.CharacterId ?? mod.Character);
        SourceUrlBox.Text = mod.SourceUrl ?? string.Empty;
        NotesBox.Text = mod.Notes ?? string.Empty;
        PathHintText.Text = Loc.Pick($"入口：{mod.IncludePath}", $"Entry: {mod.IncludePath}");

        PopulateSkinAndCompilerBadge(mod);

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

        WardrobeList.ItemsSource = _wardrobeRows;
        PresetCombo.ItemsSource = _presets;
        LoadWardrobeState();
    }

    public string EditedName => NameBox.Text.Trim();
    public string EditedCharacter => (CharacterCombo.SelectedItem as CharacterSelectOption)?.Value ?? string.Empty;
    public string EditedSourceUrl => SourceUrlBox.Text.Trim();
    public string EditedNotes => NotesBox.Text.Trim();
    public string? SelectedPreviewPath { get; private set; }

    private void PopulateSkinAndCompilerBadge(Dx12ModItem mod)
    {
        var hasV4Report = false;
        var matchedMeshes = 0;
        var sm6Count = 0;
        var compilerVer = "4.0";
        var sourcePkg = string.Empty;
        var tipDiagnostics = new List<string>();

        if (!string.IsNullOrWhiteSpace(mod.InstalledDirectory))
        {
            var reportPath = Path.Combine(mod.InstalledDirectory, ".conversion-report.json");
            if (File.Exists(reportPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(reportPath));
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        hasV4Report = true;
                        if (root.TryGetProperty("compilerVersion", out var cv) && cv.ValueKind == JsonValueKind.String)
                            compilerVer = cv.GetString() ?? compilerVer;
                        if (root.TryGetProperty("sourcePackage", out var sp) && sp.ValueKind == JsonValueKind.String)
                            sourcePkg = sp.GetString() ?? string.Empty;
                        if (root.TryGetProperty("matchedMeshCount", out var mc) && mc.TryGetInt32(out var mcVal))
                            matchedMeshes = mcVal;
                        if (root.TryGetProperty("precompiledSm6ShaderCount", out var sc) && sc.TryGetInt32(out var scVal))
                            sm6Count = scVal;
                        if (root.TryGetProperty("diagnostics", out var diags) && diags.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var d in diags.EnumerateArray().Take(6))
                            {
                                var code = d.TryGetProperty("code", out var ce) && ce.ValueKind == JsonValueKind.String ? ce.GetString() : null;
                                var msg = d.TryGetProperty("message", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(msg))
                                {
                                    tipDiagnostics.Add(!string.IsNullOrWhiteSpace(code) ? $"[{code}] {msg}" : msg);
                                }
                            }
                        }
                    }
                }
                catch (IOException)
                {
                    // Optional diagnostic badge remains safe if .conversion-report.json is locked during inspection.
                }
                catch (JsonException)
                {
                    // Optional diagnostic badge remains safe if a hand-edited .conversion-report.json is malformed.
                }
            }
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(mod.SkinName))
        {
            parts.Add(Loc.Pick($"识别皮肤：{mod.SkinName}", $"Matched Skin: {mod.SkinName}"));
        }

        if (hasV4Report)
        {
            var sm6Note = sm6Count > 0
                ? Loc.Pick($" / {sm6Count} SM6", $" / {sm6Count} SM6")
                : string.Empty;
            parts.Add(Loc.Pick(
                $"V4 图编译（{matchedMeshes} 网格{sm6Note}）",
                $"V4 Graph ({matchedMeshes} meshes{sm6Note})"));

            var tipHeader = string.IsNullOrWhiteSpace(sourcePkg)
                ? $"Converter V4 ({compilerVer})"
                : $"Converter V4 ({compilerVer}) · {sourcePkg}";
            var tipLines = new List<string> { tipHeader };
            tipLines.AddRange(tipDiagnostics);
            SkinBadge.ToolTip = string.Join("\n", tipLines);
        }

        if (parts.Count > 0)
        {
            SkinBadge.Visibility = Visibility.Visible;
            SkinBadgeText.Text = string.Join(" · ", parts);
        }
    }

    private void PopulateCharacterOptions(string? currentCharacter)
    {
        var items = new List<CharacterSelectOption>
        {
            new(string.Empty, Loc.Pick("未分类 (Uncategorized)", "Uncategorized"))
        };

        var isEn = Loc.IsEnglish;
        foreach (var entry in ZzzCharacterRegistry.GetAllCharacters()
                     .OrderBy(c => c.GetDisplayName(isEn), StringComparer.OrdinalIgnoreCase))
        {
            items.Add(new CharacterSelectOption(entry.NameZh, entry.GetSelectorLabel(isEn)));
        }

        var resolved = ZzzCharacterRegistry.Resolve(currentCharacter);
        if (resolved is null
            && !string.IsNullOrWhiteSpace(currentCharacter)
            && !currentCharacter.Equals(Dx12ModService.Uncategorized, StringComparison.OrdinalIgnoreCase))
        {
            items.Insert(1, new CharacterSelectOption(currentCharacter.Trim(), currentCharacter.Trim()));
        }

        CharacterCombo.ItemsSource = items;
        if (resolved is not null)
        {
            CharacterCombo.SelectedItem = items.FirstOrDefault(i => i.Value == resolved.NameZh) ?? items[0];
        }
        else if (!string.IsNullOrWhiteSpace(currentCharacter) && !currentCharacter.Equals(Dx12ModService.Uncategorized, StringComparison.OrdinalIgnoreCase))
        {
            CharacterCombo.SelectedItem = items.FirstOrDefault(i => i.Value.Equals(currentCharacter.Trim(), StringComparison.OrdinalIgnoreCase)) ?? items[0];
        }
        else
        {
            CharacterCombo.SelectedIndex = 0;
        }
    }

    private void LoadWardrobeState()
    {
        _wardrobeRows.Clear();
        _presets.Clear();

        if (string.IsNullOrWhiteSpace(_gameDirectory))
        {
            NoWardrobeVarsText.Visibility = Visibility.Visible;
            ApplyWardrobeBtn.IsEnabled = false;
            SavePresetBtn.IsEnabled = false;
            DeletePresetBtn.IsEnabled = false;
            return;
        }

        try
        {
            var svc = new ModWardrobeService(new Dx12ModService(characterCatalogPath: _characterCatalogPath));
            var snap = svc.LoadWardrobe(_gameDirectory, _mod.Id);

            foreach (var v in snap.Variables.Where(x => !x.IsUiInternal))
            {
                _wardrobeRows.Add(new WardrobeRowVm(v));
            }

            _suppressPresetSelection = true;
            foreach (var p in snap.Presets)
            {
                _presets.Add(p);
            }
            if (!string.IsNullOrWhiteSpace(snap.ActivePreset))
            {
                PresetCombo.SelectedItem = _presets.FirstOrDefault(p => p.Name.Equals(snap.ActivePreset, StringComparison.OrdinalIgnoreCase));
            }
            _suppressPresetSelection = false;

            SuppressMenuCheck.IsChecked = snap.SuppressInGameMenu;
            SuppressMenuCheck.Visibility = snap.Variables.Any(v => v.Name.Equals("$menu", StringComparison.OrdinalIgnoreCase))
                ? Visibility.Visible
                : Visibility.Collapsed;

            var hasVars = _wardrobeRows.Count > 0;
            NoWardrobeVarsText.Visibility = hasVars ? Visibility.Collapsed : Visibility.Visible;
            ApplyWardrobeBtn.IsEnabled = hasVars && _executeWorker is not null;
            SavePresetBtn.IsEnabled = hasVars && _executeWorker is not null;
            DeletePresetBtn.IsEnabled = _presets.Count > 0 && _executeWorker is not null;
            WardrobeTab.Header = Loc.Pick($"衣橱与预设 ({_wardrobeRows.Count})", $"Wardrobe ({_wardrobeRows.Count})");
            if (!hasVars && _hotkeys.Count > 0)
            {
                DetailsTabControl.SelectedItem = HotkeysTab;
            }
        }
        catch (Exception ex)
        {
            WardrobeStatusText.Text = ex.Message;
            NoWardrobeVarsText.Visibility = Visibility.Visible;
        }
    }

    private Dictionary<string, double> CollectCurrentVariables()
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _wardrobeRows)
        {
            map[row.Name] = row.NumericValue;
        }
        return map;
    }

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPresetSelection || PresetCombo.SelectedItem is not ModWardrobePreset preset)
        {
            return;
        }

        foreach (var row in _wardrobeRows)
        {
            if (preset.Variables.TryGetValue(row.Name, out var val))
            {
                var str = D3dxIniParser.FormatIniNumber(val);
                if (!row.Options.Contains(str))
                {
                    row.Options.Add(str);
                }
                row.SelectedOption = str;
            }
        }

        WardrobeStatusText.Text = Loc.Pick($"已载入预设「{preset.Name}」，点击“应用并热重载”生效", $"Loaded \"{preset.Name}\". Click Apply & Reload.");
    }

    private async void ApplyWardrobe_Click(object sender, RoutedEventArgs e)
    {
        if (_executeWorker is null || string.IsNullOrWhiteSpace(_gameDirectory)) return;

        ApplyWardrobeBtn.IsEnabled = false;
        try
        {
            var presetName = (PresetCombo.SelectedItem as ModWardrobePreset)?.Name;
            var res = await _executeWorker(new WorkerRequest
            {
                Action = "apply-wardrobe",
                GameDirectory = _gameDirectory,
                Target = _mod.Id,
                CharacterCatalogPath = _characterCatalogPath,
                WardrobeVariables = CollectCurrentVariables(),
                PresetName = presetName,
                SuppressInGameMenu = SuppressMenuCheck.IsChecked == true,
                TriggerHotReload = true
            });
            WardrobeStatusText.Text = res.Message;
        }
        finally
        {
            ApplyWardrobeBtn.IsEnabled = true;
        }
    }

    private async void SavePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_executeWorker is null || string.IsNullOrWhiteSpace(_gameDirectory)) return;

        var prompt = new InputPromptDialog(
            Loc.Pick("保存外观预设", "Save Wardrobe Preset"),
            Loc.Pick("输入预设名称（例如：清爽日常 / 全翼形态）：", "Enter preset name:"),
            (PresetCombo.SelectedItem as ModWardrobePreset)?.Name ?? string.Empty)
        {
            Owner = this
        };

        if (prompt.ShowDialog() != true || string.IsNullOrWhiteSpace(prompt.ResponseText))
        {
            return;
        }

        var res = await _executeWorker(new WorkerRequest
        {
            Action = "save-preset",
            GameDirectory = _gameDirectory,
            Target = _mod.Id,
            CharacterCatalogPath = _characterCatalogPath,
            PresetName = prompt.ResponseText.Trim(),
            WardrobeVariables = CollectCurrentVariables()
        });

        WardrobeStatusText.Text = res.Message;
        if (res.Success)
        {
            LoadWardrobeState();
        }
    }

    private async void DeletePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_executeWorker is null || string.IsNullOrWhiteSpace(_gameDirectory)) return;
        if (PresetCombo.SelectedItem is not ModWardrobePreset preset) return;

        var res = await _executeWorker(new WorkerRequest
        {
            Action = "delete-preset",
            GameDirectory = _gameDirectory,
            Target = _mod.Id,
            CharacterCatalogPath = _characterCatalogPath,
            PresetName = preset.Name
        });

        WardrobeStatusText.Text = res.Message;
        if (res.Success)
        {
            LoadWardrobeState();
        }
    }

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
        _ = AppState.TryCopyToClipboard(sb.ToString().TrimEnd(), out _);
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
