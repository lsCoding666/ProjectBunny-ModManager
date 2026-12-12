using System.Collections.ObjectModel;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Wpf.Ui.Controls;

namespace ProjectBunny.App.Views;

public sealed record CaptureCharacterOption(ZzzCharacterEntry Entry, string Label);
public sealed record CaptureSkinOption(string SkinId, string DisplayName, string Label, bool IsCreateNew = false);

public sealed partial class CapturedPartRowVm : ObservableObject
{
    public static IReadOnlyList<string> StandardPartNames { get; } =
        ["Body", "Hair", "Legs", "Face", "FaceShadow", "EyeBrows", "Wings", "Cloak", "Horns", "Tail", "Weapon", "Accessory"];

    public CapturedPartRowVm(ExtractedCapturePart part)
    {
        Source = part;
        _isSelected = true;
        _partId = part.SuggestedPartId;
    }

    public ExtractedCapturePart Source { get; }
    public IReadOnlyList<string> CommonPartNames => StandardPartNames;
    public string Dx12IbHash => Source.Dx12IbHash;
    public int TotalIndexCount => Source.TotalIndexCount;
    public string? DiffuseDdsPath => Source.DiffuseDdsPath;
    public Visibility HasDdsVisibility => !string.IsNullOrWhiteSpace(Source.DiffuseDdsPath) && File.Exists(Source.DiffuseDdsPath)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string SkinTypeTag => Source.IsAutoClassifiedFace
        ? "Face (自动识别)"
        : (Source.PreSkin is null
            ? "Static"
            : Source.PreSkin.BlendStride switch
            {
                4 => "1-bone",
                16 => "2-bone",
                _ => "4-bone"
            });

    public string DetailLine
    {
        get
        {
            var ps = Source.PreSkin is null
                ? "无PreSkin"
                : $"t0={Source.PreSkin.T0PositionHash} t1={Source.PreSkin.T1BlendHash}";
            var firstDx11 = Source.KnownDx11Hashes?.FirstOrDefault()
                ?? Source.KnownDx11VbHashes?.FirstOrDefault();
            var dx11 = !string.IsNullOrWhiteSpace(firstDx11)
                ? $"  |  DX11={firstDx11}"
                : string.Empty;
            var ranges = string.Join(", ", Source.Ranges.Select(r => $"{r.FirstIndex}/{r.IndexCount}"));
            return $"{ps}{dx11}  |  分段: {ranges}";
        }
    }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _partId;
    [ObservableProperty] private bool _isSkipPreview;

    public string SkipButtonText => IsSkipPreview
        ? Loc.Pick("已隐藏 (点恢复)", "Hidden (Show)")
        : Loc.Pick("隐藏看部位", "Hide (Skip)");

    partial void OnIsSkipPreviewChanged(bool value) => OnPropertyChanged(nameof(SkipButtonText));
}

public partial class CaptureProfileDialog : FluentWindow
{
    private const int HotkeyId = 0x5042; // 'PB'
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint VkF9 = 0x78;
    private const int WmHotkey = 0x0312;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly AppState _state;
    private readonly CharacterProfileService _profileService = new();
    private readonly FrameProfileExtractorService _extractor = new();
    private readonly ObservableCollection<CapturedPartRowVm> _rows = [];
    private FrameCaptureExtractionResult? _lastResult;
    private string? _lastProbeJson;
    private string? _lastProbeLabel;
    private string? _baselineCaptureDir;
    private string? _baselineProbeJson;
    private bool _liveSkinProbeSupported;
    private string? _preferredSkinId;
    private bool _suppressCharacterSelection;
    private bool _isCapturing;
    private bool _isUpdatingSkip;
    private bool _hasActiveProbeSkip;
    private HwndSource? _hwndSource;
    private bool _hotkeyRegistered;

    public CaptureProfileDialog(
        AppState state,
        string? initialCharId = null,
        string? initialCharName = null,
        string? initialSkinId = null,
        string? initialSkinName = null)
    {
        InitializeComponent();
        _state = state;
        _preferredSkinId = string.IsNullOrWhiteSpace(initialSkinId) ? "default" : initialSkinId.Trim();

        ApplyLocalizedLabels();
        VersionCombo.ItemsSource = new[] { "3.4.0", "3.5.0", "3.3.0", "3.2.0", "3.1.0", "3.0.0" };
        VersionCombo.SelectedIndex = 0;

        PopulateCharacterSelector(initialCharId ?? initialCharName);

        PartsList.ItemsSource = _rows;
        SourceInitialized += OnSourceInitialized;
        Closed += OnDialogClosed;
        Loaded += (_, _) => RefreshCaptureReadiness();
    }

    public CharacterProfile? SavedProfile { get; private set; }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        _hwndSource = HwndSource.FromHwnd(helper.Handle);
        _hwndSource?.AddHook(WndProc);
        _hotkeyRegistered = RegisterHotKey(helper.Handle, HotkeyId, ModControl | ModAlt, VkF9);
        HotkeyHintText.Text = _hotkeyRegistered
            ? Loc.Pick("全局热键已注册：在游戏中按 Ctrl + Alt + F9 即可直接抓帧建档", "Global hotkey active: press Ctrl + Alt + F9 in game")
            : Loc.Pick("全局热键注册被占用，可直接点击上方「立即抓帧建档」按钮", "Global hotkey unavailable; click Live Capture button above");
    }

    private void OnDialogClosed(object? sender, EventArgs e)
    {
        if (_hotkeyRegistered)
        {
            var helper = new WindowInteropHelper(this);
            UnregisterHotKey(helper.Handle, HotkeyId);
            _hotkeyRegistered = false;
        }
        _hwndSource?.RemoveHook(WndProc);

        // Always clean up temporary probe-skip.ini on close so the game never stays hidden.
        if (_hasActiveProbeSkip && !string.IsNullOrWhiteSpace(_state.Settings.GameDirectory))
        {
            _hasActiveProbeSkip = false;
            _ = _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "probe-skip",
                GameDirectory = _state.Settings.GameDirectory,
                ProbeSkipHashes = [],
                TriggerHotReload = true,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            _ = TriggerLiveCaptureAsync();
        }
        return IntPtr.Zero;
    }

    private void RefreshCaptureReadiness(bool preserveStatusMessage = false)
    {
        var gameDir = _state.Settings.GameDirectory;
        _liveSkinProbeSupported = false;
        LegacyFrameCaptureBtn.Visibility = Visibility.Collapsed;
        CaptureBaselineProbeBtn.Visibility = Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            if (!preserveStatusMessage)
            {
                StatusText.Text = Loc.Pick("未配置游戏目录，仅支持导入已有探针 JSON 或 FrameAnalysis 目录。", "Game folder not configured; you can still import a skin probe JSON or FrameAnalysis folder.");
            }
            LiveCaptureBtn.IsEnabled = false;
            return;
        }

        LiveCaptureBtn.IsEnabled = true;
        var health = _state.ModService.InspectHealth(gameDir);
        _liveSkinProbeSupported = health.LiveSkinProbeSupported == true;

        if (health.RunningGamePids.Count == 0)
        {
            LiveCaptureBtn.Content = Loc.Pick("立即抓帧建档 (Ctrl+Alt+F9)", "Live Capture (Ctrl+Alt+F9)");
            if (!preserveStatusMessage)
            {
                StatusText.Text = Loc.Pick("未检测到运行中的《绝区零》。正常启动游戏即可直接免重启极速探测建档（无需切抓帧模式），也可导入已有探针 JSON 或 FrameAnalysis 目录。", "Game not running. Launch the game in normal v3 mode for instant zero-restart Skin Probe, or import an existing probe JSON / FrameAnalysis folder.");
            }
            EnableCaptureModeBtn.Visibility = health.IsCaptureModeConfigured ? Visibility.Collapsed : Visibility.Visible;
        }
        else if (_liveSkinProbeSupported)
        {
            LiveCaptureBtn.Content = Loc.Pick("免重启极速探测建档 (Ctrl+Alt+F9)", "Instant Skin Probe (Ctrl+Alt+F9)");
            EnableCaptureModeBtn.Visibility = Visibility.Collapsed;
            CaptureBaselineProbeBtn.Visibility = Visibility.Visible;
            LegacyFrameCaptureBtn.Visibility = health.LiveFrameCaptureReady == true ? Visibility.Visible : Visibility.Collapsed;
            if (!preserveStatusMessage)
            {
                StatusText.Text = Loc.Pick(
                    "免重启运行时探针已就绪（保持全速 NativePaletteViews=1，无需重启）！切到游戏内目标角色的「衣装预览」界面，按 Ctrl + Alt + F9 或点击上方按钮，0.1 秒即可提取全部部位。",
                    "Zero-restart Skin Probe ready (full-speed NativePaletteViews=1)! Open character preview in game and press Ctrl + Alt + F9.");
            }
        }
        else if (health.LiveFrameCaptureReady == false)
        {
            LiveCaptureBtn.Content = Loc.Pick("立即抓帧建档 (Ctrl+Alt+F9)", "Live Capture (Ctrl+Alt+F9)");
            if (!preserveStatusMessage)
            {
                StatusText.Text = Loc.Pick("游戏正在运行，当前 DLL 尚未支持免重启探针且未开启抓帧门控（NativePaletteViews=0）。请升级新版 d3d12.dll，或点击「开启安全抓帧模式」并重启游戏。", "Game is running without Skin Probe support or capture gate. Upgrade d3d12.dll or enable Safe Capture Mode and restart.");
            }
            EnableCaptureModeBtn.Visibility = Visibility.Visible;
        }
        else if (health.LiveFrameCaptureReady is null)
        {
            LiveCaptureBtn.Content = Loc.Pick("立即抓帧建档 (Ctrl+Alt+F9)", "Live Capture (Ctrl+Alt+F9)");
            if (health.IsCaptureModeConfigured)
            {
                if (!preserveStatusMessage)
                {
                    StatusText.Text = Loc.Pick("已开启安全抓帧配置，但游戏通信管道暂忙（可能正在写抓帧或切场景）。稍候片刻即可按 Ctrl + Alt + F9，或直接导入已生成的 FrameAnalysis 目录。", "Capture mode is configured, but the game pipe is temporarily busy. Retry in a moment or import an existing FrameAnalysis folder.");
                }
                EnableCaptureModeBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (!preserveStatusMessage)
                {
                    StatusText.Text = Loc.Pick("游戏正在运行，d3dx.ini 尚未配置安全抓帧模式（且当前管道未响应免重启探针）。请确认已部署新版 d3d12.dll，或点击「开启安全抓帧模式」并重启游戏。", "d3dx.ini is not configured for capture mode and Skin Probe was not detected. Deploy updated d3d12.dll or enable Safe Capture Mode and restart.");
                }
                EnableCaptureModeBtn.Visibility = Visibility.Visible;
            }
        }
        else
        {
            LiveCaptureBtn.Content = Loc.Pick("立即抓帧建档 (Ctrl+Alt+F9)", "Live Capture (Ctrl+Alt+F9)");
            if (!preserveStatusMessage)
            {
                StatusText.Text = Loc.Pick("已就绪！切到游戏内目标角色的「衣装预览」界面，按 Ctrl + Alt + F9 即可自动抓帧并过滤出角色部位。", "Ready! Open character preview in game and press Ctrl + Alt + F9.");
            }
            EnableCaptureModeBtn.Visibility = Visibility.Collapsed;
        }
    }

    private async void LiveCapture_Click(object sender, RoutedEventArgs e) => await TriggerLiveCaptureAsync(forceLegacyFrameAnalysis: false);

    private async void LegacyFrameCapture_Click(object sender, RoutedEventArgs e) => await TriggerLiveCaptureAsync(forceLegacyFrameAnalysis: true);

    private async Task TriggerLiveCaptureAsync(bool forceLegacyFrameAnalysis = false)
    {
        if (_isCapturing) return;
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir)) return;

        _isCapturing = true;
        LiveCaptureBtn.IsEnabled = false;
        LegacyFrameCaptureBtn.IsEnabled = false;
        CaptureBaselineProbeBtn.IsEnabled = false;
        try
        {
            // Clear any active skip probe BEFORE capturing so the captured frame contains all parts!
            if (_hasActiveProbeSkip)
            {
                await ApplyProbeSkipListAsync([]);
            }

            // Re-check capability right before triggering in case the user launched the game after opening the dialog.
            var health = await Task.Run(() => _state.ModService.InspectHealth(gameDir));
            _liveSkinProbeSupported = health.LiveSkinProbeSupported == true;

            if (!forceLegacyFrameAnalysis && _liveSkinProbeSupported)
            {
                StatusText.Text = Loc.Pick("正在执行免重启运行时蒙皮探针（2 帧采样，通常 < 0.2 秒）…", "Running zero-restart runtime Skin Probe (2 frames, ~0.2s)…");
                var probe = await Task.Run(() => _state.ModService.CaptureSkinProbe(gameDir, frames: 2, timeoutSeconds: 20));
                if (!probe.Success || string.IsNullOrWhiteSpace(probe.RawJson))
                {
                    SystemSounds.Hand.Play();
                    StatusText.Text = $"免重启探针失败（{probe.State}）：{probe.Message}";
                    RefreshCaptureReadiness(preserveStatusMessage: true);
                    return;
                }

                SystemSounds.Asterisk.Play();
                await LoadAndFilterSkinProbeJsonAsync(probe.RawJson, $"skin-probe#{probe.ProbeId}");
                return;
            }

            StatusText.Text = Loc.Pick("正在触发 Project Bunny 原生抓帧（复杂角色/高分辨率可能需要 10~30 秒），请保持画面静止耐心等待…", "Capturing DX12 frame via Project Bunny pipe (may take 10–30s on heavy scenes)…");
            var cap = await Task.Run(() => _state.ModService.CaptureFrame(gameDir, metadataOnly: false, timeoutSeconds: 120));
            if (!cap.Success || string.IsNullOrWhiteSpace(cap.Path))
            {
                SystemSounds.Hand.Play();
                StatusText.Text = $"抓帧失败（{cap.State}）：{cap.Message}";
                RefreshCaptureReadiness(preserveStatusMessage: cap.State != "gate_blocked");
                return;
            }

            SystemSounds.Asterisk.Play();
            await LoadAndFilterCaptureAsync(cap.Path);
        }
        catch (Exception ex)
        {
            SystemSounds.Hand.Play();
            StatusText.Text = $"采集异常：{ex.Message}";
        }
        finally
        {
            _isCapturing = false;
            LiveCaptureBtn.IsEnabled = true;
            LegacyFrameCaptureBtn.IsEnabled = true;
            CaptureBaselineProbeBtn.IsEnabled = true;
        }
    }

    private async void CaptureBaselineProbe_Click(object sender, RoutedEventArgs e)
    {
        if (_isCapturing) return;
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir)) return;

        _isCapturing = true;
        CaptureBaselineProbeBtn.IsEnabled = false;
        try
        {
            StatusText.Text = Loc.Pick("正在采集对照探针（用于去除背景/共有模型）…", "Capturing baseline Skin Probe for A/B diff…");
            var probe = await Task.Run(() => _state.ModService.CaptureSkinProbe(gameDir, frames: 2, timeoutSeconds: 20));
            if (!probe.Success || string.IsNullOrWhiteSpace(probe.RawJson))
            {
                StatusText.Text = $"对照探针采集失败：{probe.Message}";
                return;
            }
            _baselineProbeJson = probe.RawJson;
            _baselineCaptureDir = null;
            CaptureBaselineProbeBtn.Content = Loc.Pick($"已拍对照探针 (#{probe.ProbeId})", $"Baseline Probe (#{probe.ProbeId})");
            StatusText.Text = Loc.Pick("对照探针已记录！请切到目标角色再按 Ctrl + Alt + F9，自动剔除共同背景。", "Baseline probe saved! Switch to the target character and press Ctrl + Alt + F9.");
            if (!string.IsNullOrWhiteSpace(_lastProbeJson))
            {
                await LoadAndFilterSkinProbeJsonAsync(_lastProbeJson, _lastProbeLabel ?? "skin-probe");
            }
        }
        finally
        {
            _isCapturing = false;
            CaptureBaselineProbeBtn.IsEnabled = true;
        }
    }

    private async void PickProbeFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.Pick("选择 skin_probe.json 运行时探针文件", "Select skin_probe.json File"),
            Filter = "Skin Probe JSON (*.json)|*.json|All Files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_state.Settings.GameDirectory) ? _state.Settings.GameDirectory : string.Empty
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var json = await File.ReadAllTextAsync(dialog.FileName);
            await LoadAndFilterSkinProbeJsonAsync(json, dialog.FileName);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"读取探针文件失败：{ex.Message}";
        }
    }

    private async void EnableCaptureMode_Click(object sender, RoutedEventArgs e)
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir)) return;

        var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
        {
            Action = "capture-mode-on",
            GameDirectory = gameDir,
            CharacterCatalogPath = _state.Settings.CharacterCatalogPath
        });
        StatusText.Text = res.Message;
        RefreshCaptureReadiness();
    }

    private async void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Pick("选择 FrameAnalysis-* 抓帧目录", "Select FrameAnalysis-* Directory"),
            InitialDirectory = Directory.Exists(_state.Settings.GameDirectory) ? _state.Settings.GameDirectory : string.Empty
        };
        if (dialog.ShowDialog() != true) return;
        await LoadAndFilterCaptureAsync(dialog.FolderName);
    }

    private async void PickBaseline_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Pick("选择对照帧目录（用于双帧差分去除共同背景）", "Select Baseline Capture Directory for A/B Diff"),
            InitialDirectory = Directory.Exists(_state.Settings.GameDirectory) ? _state.Settings.GameDirectory : string.Empty
        };
        if (dialog.ShowDialog() != true) return;
        _baselineCaptureDir = dialog.FolderName;
        _baselineProbeJson = null;
        PickBaselineBtn.Content = Loc.Pick($"对照帧: {Path.GetFileName(_baselineCaptureDir)}", $"Baseline: {Path.GetFileName(_baselineCaptureDir)}");
        if (!string.IsNullOrWhiteSpace(_lastProbeJson))
        {
            await LoadAndFilterSkinProbeJsonAsync(_lastProbeJson, _lastProbeLabel ?? "skin-probe");
        }
        else if (_lastResult is not null)
        {
            await LoadAndFilterCaptureAsync(_lastResult.CaptureDirectory);
        }
    }

    private async Task LoadAndFilterSkinProbeJsonAsync(string probeJson, string label)
    {
        StatusText.Text = Loc.Pick($"正在分析运行时探针血缘与静态 DXIL 着色器布局：{Path.GetFileName(label)}…", $"Analyzing Skin Probe lineage & static DXIL layouts: {Path.GetFileName(label)}…");
        try
        {
            var result = await Task.Run(() => _extractor.ExtractFromSkinProbeJson(probeJson, label, _baselineProbeJson, _baselineCaptureDir));
            _lastProbeJson = probeJson;
            _lastProbeLabel = label;
            _lastResult = result;
            _rows.Clear();
            foreach (var part in result.Parts)
            {
                _rows.Add(new CapturedPartRowVm(part));
            }

            StatusText.Text = string.Join(" ", result.Notes);
            PartsSummaryText.Text = Loc.Pick(
                $"已免重启提取出 {result.Parts.Count} 个纯净角色部位（可勾选、改名或点右侧「隐藏看部位」实时辨认）",
                $"Extracted {result.Parts.Count} character part(s) via zero-restart Skin Probe");
            EmptyPartsHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SaveMergeBtn.IsEnabled = _rows.Count > 0;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"解析运行时探针失败：{ex.Message}";
        }
    }

    private async Task LoadAndFilterCaptureAsync(string captureDir)
    {
        StatusText.Text = Loc.Pick($"正在执行 4 层过滤分析：{Path.GetFileName(captureDir)}…", $"Running 4-layer filter on {Path.GetFileName(captureDir)}…");
        try
        {
            var result = await Task.Run(() => _extractor.ExtractFromCaptureDirectory(captureDir, _baselineCaptureDir));
            _lastProbeJson = null;
            _lastProbeLabel = null;
            _lastResult = result;
            _rows.Clear();
            foreach (var part in result.Parts)
            {
                _rows.Add(new CapturedPartRowVm(part));
            }

            StatusText.Text = string.Join(" ", result.Notes);
            PartsSummaryText.Text = Loc.Pick(
                $"已过滤出 {result.Parts.Count} 个纯净角色部位（可勾选、修改名称或点击查看贴图确认）",
                $"Filtered {result.Parts.Count} character part(s)");
            EmptyPartsHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SaveMergeBtn.IsEnabled = _rows.Count > 0;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"解析抓帧失败：{ex.Message}";
        }
    }

    private async void SkipToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingSkip || sender is not FrameworkElement fe || fe.Tag is not CapturedPartRowVm clickedRow)
        {
            return;
        }

        if (clickedRow.IsSkipPreview && SingleSkipModeCheck.IsChecked == true)
        {
            foreach (var row in _rows)
            {
                if (!ReferenceEquals(row, clickedRow) && row.IsSkipPreview)
                {
                    row.IsSkipPreview = false;
                }
            }
        }

        var hashes = _rows.Where(r => r.IsSkipPreview).Select(r => r.Dx12IbHash).ToList();
        await ApplyProbeSkipListAsync(hashes);
    }

    private async void RestoreAllSkip_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            row.IsSkipPreview = false;
        }
        await ApplyProbeSkipListAsync([]);
    }

    private async Task ApplyProbeSkipListAsync(List<string> hashes)
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            StatusText.Text = Loc.Pick("未配置游戏目录，无法实时隐藏预览。", "Game folder not set.");
            return;
        }

        _isUpdatingSkip = true;
        RestoreAllBtn.IsEnabled = false;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "probe-skip",
                GameDirectory = gameDir,
                ProbeSkipHashes = hashes,
                TriggerHotReload = true,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _hasActiveProbeSkip = hashes.Count > 0 && res.Success;
            RestoreAllBtn.IsEnabled = _hasActiveProbeSkip;
            StatusText.Text = res.Message;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"隐藏预览失败：{ex.Message}";
        }
        finally
        {
            _isUpdatingSkip = false;
        }
    }

    private void OpenDds_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string ddsPath && File.Exists(ddsPath))
        {
            AppState.OpenFileWithDefaultApp(ddsPath);
        }
    }

    private void ApplyLocalizedLabels()
    {
        FilterCharLabel.Text = Loc.Pick("快速筛选角色", "Filter Character");
        SelectCharLabel.Text = Loc.Pick("选择角色（统一角色库）", "Select Character (Unified Roster)");
        SelectSkinLabel.Text = Loc.Pick("选择目标皮肤", "Target Skin");
        SelectVerLabel.Text = Loc.Pick("游戏版本", "Game Version");
        CharFilterBox.PlaceholderText = Loc.Pick("搜中文 / 英文…", "Filter CN / EN…");
        NewSkinLabel.Text = Loc.Pick("新时装名称：", "New Skin Name:");
        NewSkinNameBox.PlaceholderText = Loc.Pick("例如：墨形影踪 / 夏日泳装", "e.g. Summer Outfit");
    }

    private void PopulateCharacterSelector(string? preferCharIdOrName, string? filterNeedle = null)
    {
        _suppressCharacterSelection = true;
        try
        {
            var isEn = Loc.IsEnglish;
            var allChars = ZzzCharacterRegistry.GetAllCharacters();
            var needle = filterNeedle?.Trim() ?? string.Empty;

            var filtered = allChars
                .Where(c => string.IsNullOrEmpty(needle)
                    || c.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || c.NameZh.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || c.NameEn.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || c.Aliases.Any(a => a.Contains(needle, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(c => c.GetDisplayName(isEn), StringComparer.OrdinalIgnoreCase)
                .Select(c => new CaptureCharacterOption(c, c.GetSelectorLabel(isEn)))
                .ToList();

            var prevResolved = ZzzCharacterRegistry.Resolve(preferCharIdOrName)
                ?? (CharacterCombo.SelectedItem as CaptureCharacterOption)?.Entry;

            CharacterCombo.ItemsSource = filtered;
            CharacterCombo.SelectedItem = (prevResolved is not null
                    ? filtered.FirstOrDefault(o => o.Entry.Id.Equals(prevResolved.Id, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? filtered.FirstOrDefault();
        }
        finally
        {
            _suppressCharacterSelection = false;
        }

        RefreshSkinsForSelectedCharacter();
    }

    private void CharFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var keepId = (CharacterCombo.SelectedItem as CaptureCharacterOption)?.Entry.Id;
        PopulateCharacterSelector(keepId, CharFilterBox.Text);
    }

    private void CharacterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCharacterSelection) return;
        _preferredSkinId = "default";
        RefreshSkinsForSelectedCharacter();
    }

    private void RefreshSkinsForSelectedCharacter()
    {
        var selectedChar = (CharacterCombo.SelectedItem as CaptureCharacterOption)?.Entry;
        var skinOptions = new List<CaptureSkinOption>
        {
            new("default", Loc.Pick("默认皮肤", "Default Skin"), Loc.Pick("默认皮肤 · Default  [default]", "Default Skin  [default]"))
        };

        if (selectedChar is not null)
        {
            var profile = _profileService.GetProfile(selectedChar.Id);
            if (profile is not null)
            {
                foreach (var s in profile.Skins)
                {
                    if (s.SkinId.Equals("default", StringComparison.OrdinalIgnoreCase))
                    {
                        skinOptions[0] = new CaptureSkinOption(
                            "default",
                            s.DisplayName,
                            $"{s.DisplayName}  [default]");
                    }
                    else
                    {
                        skinOptions.Add(new CaptureSkinOption(
                            s.SkinId,
                            s.DisplayName,
                            $"{s.DisplayName}  [{s.SkinId}]"));
                    }
                }
            }
        }

        skinOptions.Add(new CaptureSkinOption(
            "__new__",
            string.Empty,
            Loc.Pick("➕ 新增其他时装皮肤…", "➕ Add New Skin…"),
            IsCreateNew: true));

        SkinCombo.ItemsSource = skinOptions;
        SkinCombo.SelectedItem = (!string.IsNullOrWhiteSpace(_preferredSkinId)
                ? skinOptions.FirstOrDefault(o => !o.IsCreateNew && o.SkinId.Equals(_preferredSkinId, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? skinOptions[0];
        UpdateNewSkinPanelVisibility();
    }

    private void SkinCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateNewSkinPanelVisibility();
    }

    private void UpdateNewSkinPanelVisibility()
    {
        if (NewSkinPanel is null) return;
        var skinOpt = SkinCombo.SelectedItem as CaptureSkinOption;
        var charOpt = CharacterCombo.SelectedItem as CaptureCharacterOption;
        NewSkinPanel.Visibility = skinOpt?.IsCreateNew == true ? Visibility.Visible : Visibility.Collapsed;
        if (charOpt is not null)
        {
            SelectedMetaBadge.Text = $"ID: {charOpt.Entry.Id}  |  CN: {charOpt.Entry.NameZh}  |  EN: {charOpt.Entry.NameEn}";
        }
    }

    private async void SyncRoster_Click(object sender, RoutedEventArgs e)
    {
        SyncRosterBtn.IsEnabled = false;
        try
        {
            var keepId = (CharacterCombo.SelectedItem as CaptureCharacterOption)?.Entry.Id;
            var cats = await _state.ApiClient.GetSubCategoriesAsync(GameBananaConstants.CharacterSkinsCategoryId);
            var added = ZzzCharacterRegistry.MergeDynamicCategoryNames(cats.Select(c => c.Name));
            PopulateCharacterSelector(keepId, CharFilterBox.Text);
            StatusText.Text = added > 0
                ? Loc.Pick($"已从 GameBanana 同步新增 {added} 个新版本角色到下拉列表。", $"Synced {added} new character(s) from GameBanana.")
                : Loc.Pick($"角色库已是最新（共收录 {ZzzCharacterRegistry.GetAllCharacters().Count} 名角色）。", $"Character roster is up to date ({ZzzCharacterRegistry.GetAllCharacters().Count} characters).");
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Pick($"同步在线角色列表失败：{ex.Message}", $"Failed to sync character list: {ex.Message}");
        }
        finally
        {
            SyncRosterBtn.IsEnabled = true;
        }
    }

    private void ReplaceMode_Changed(object sender, RoutedEventArgs e)
    {
        if (SaveMergeBtn is null) return;
        SaveMergeBtn.Content = ReplaceExistingCheck.IsChecked == true
            ? Loc.Pick("覆盖并入库", "Overwrite & Save")
            : Loc.Pick("增量合并并入库", "Merge & Save");
    }

    private void SaveMerge_Click(object sender, RoutedEventArgs e)
    {
        if (CharacterCombo.SelectedItem is not CaptureCharacterOption charOpt)
        {
            StatusText.Text = Loc.Pick("请先从下拉列表中选择一个目标角色。", "Please select a target character from the dropdown.");
            return;
        }

        if (SkinCombo.SelectedItem is not CaptureSkinOption skinOpt)
        {
            StatusText.Text = Loc.Pick("请选择一个目标皮肤。", "Please select a target skin.");
            return;
        }

        string skinId;
        string skinName;
        if (skinOpt.IsCreateNew)
        {
            skinName = NewSkinNameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(skinName))
            {
                StatusText.Text = Loc.Pick("请输入新时装皮肤的名称（例如：夏日泳装）。", "Please enter a name for the new skin.");
                NewSkinNameBox.Focus();
                return;
            }
            skinId = CharacterProfileService.NormalizeId(skinName);
        }
        else
        {
            skinId = skinOpt.SkinId;
            skinName = skinOpt.DisplayName;
        }

        var selected = _rows.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0)
        {
            StatusText.Text = Loc.Pick("请至少勾选一个要入库的部位。", "Select at least one part to save.");
            return;
        }

        var parts = selected.Select(r =>
        {
            var pid = string.IsNullOrWhiteSpace(r.PartId) ? r.Source.SuggestedPartId : r.PartId.Trim();
            return r.Source.ToPartProfile(pid);
        }).ToList();

        var gameVer = VersionCombo.SelectedItem as string ?? "3.4.0";

        SavedProfile = _extractor.MergeAndSaveCapturedSkin(
            charOpt.Entry.Id,
            charOpt.Entry.NameZh,
            skinId,
            skinName,
            gameVer,
            parts,
            _lastResult?.DetectedShaderFilters,
            replaceExistingParts: ReplaceExistingCheck.IsChecked == true);

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
