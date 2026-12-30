using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class ProjectBunnyRuntimeService
{
    public const string RuntimeFolderName = "runtime";
    public const string RuntimeStashFolderName = "runtime-stash";
    public const string DllFileName = "d3d12.dll";
    public const string RuntimeMetaFileName = "runtime-meta.json";

    private const string DefaultV3D3dxIniTemplate = """
        [Loader]
        target = ZenlessZoneZero.exe
        [Logging]
        log_level = warning
        [System]
        mcp_enabled = 1
        timing_background = 0
        reserve_direct_draw_slots = 1
        check_foreground_window = 1
        [DX12Gates]
        descriptor_native_palette_views = 1
        [Rendering]
        mod_runtime_optimizations = 1
        expression_short_circuit = 1
        [Include]
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly byte[] MarkerPipeUtf16 = Encoding.Unicode.GetBytes("ProjectBunny-DX12-");
    private static readonly byte[] MarkerNativePaletteAscii = Encoding.ASCII.GetBytes("descriptor_native_palette_views");
    private static readonly byte[] MarkerNativePaletteUtf16 = Encoding.Unicode.GetBytes("descriptor_native_palette_views");
    private static readonly byte[] MarkerPreSkinUtf16 = Encoding.Unicode.GetBytes("cs_preskin_command_list");
    private static readonly byte[] MarkerExtraLibsUtf16 = Encoding.Unicode.GetBytes("allow_extra_swapchain_hooks");
    private static readonly byte[] MarkerExtraLibsAscii = Encoding.ASCII.GetBytes("allow_extra_swapchain_hooks");

    public static bool SupportsExtraLibrariesCoexistence(byte[] bytes)
    {
        if (IdentifyDllBytes(bytes) != RuntimeDllKind.ProjectBunnyV3)
        {
            return false;
        }

        var span = bytes.AsSpan();
        return span.IndexOf(MarkerExtraLibsUtf16) >= 0 || span.IndexOf(MarkerExtraLibsAscii) >= 0;
    }

    public static bool SupportsExtraLibrariesCoexistenceFile(string dllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
        {
            return false;
        }

        try
        {
            return SupportsExtraLibrariesCoexistence(File.ReadAllBytes(dllPath));
        }
        catch
        {
            return false;
        }
    }

    public static RuntimeDllKind IdentifyDllBytes(byte[] bytes)
    {
        if (bytes.Length < 65536 || bytes[0] != (byte)'M' || bytes[1] != (byte)'Z')
        {
            return RuntimeDllKind.ThirdPartyOrUnknown;
        }

        var span = bytes.AsSpan();
        var isProjectBunny = span.IndexOf(MarkerPipeUtf16) >= 0;
        if (!isProjectBunny)
        {
            return RuntimeDllKind.ThirdPartyOrUnknown;
        }

        var hasNativePalette = span.IndexOf(MarkerNativePaletteAscii) >= 0
            || span.IndexOf(MarkerNativePaletteUtf16) >= 0;
        var hasPreSkin = span.IndexOf(MarkerPreSkinUtf16) >= 0;

        return hasNativePalette && hasPreSkin
            ? RuntimeDllKind.ProjectBunnyV3
            : RuntimeDllKind.ProjectBunnyLegacy;
    }

    public static RuntimeDllKind IdentifyDllFile(string dllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
        {
            return RuntimeDllKind.Missing;
        }

        try
        {
            var bytes = File.ReadAllBytes(dllPath);
            return IdentifyDllBytes(bytes);
        }
        catch
        {
            return RuntimeDllKind.ThirdPartyOrUnknown;
        }
    }

    private readonly GameLauncherService _launcher;
    private readonly string _bundledRuntimeDirectory;
    private readonly Func<bool> _isGameRunning;

    public ProjectBunnyRuntimeService(
        GameLauncherService? launcher = null,
        string? customBundledRuntimeDirectory = null,
        Func<bool>? isGameRunning = null)
    {
        _launcher = launcher ?? new GameLauncherService();
        _bundledRuntimeDirectory = !string.IsNullOrWhiteSpace(customBundledRuntimeDirectory)
            ? Path.GetFullPath(customBundledRuntimeDirectory)
            : Path.Combine(AppContext.BaseDirectory, RuntimeFolderName);
        _isGameRunning = isGameRunning ?? (() => _launcher.GetRunningGamePids().Count > 0);
    }

    public string BundledRuntimeDirectory => _bundledRuntimeDirectory;

    public string? FindBundledRuntimeSource()
    {
        if (!Directory.Exists(_bundledRuntimeDirectory))
        {
            return null;
        }

        var directDll = Path.Combine(_bundledRuntimeDirectory, DllFileName);
        if (File.Exists(directDll))
        {
            return directDll;
        }

        var zip = Directory.GetFiles(_bundledRuntimeDirectory, "*.zip")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        return zip;
    }

    public RuntimeStatusInfo InspectStatus(string gameDirectory, string? downloadUrl = null)
    {
        var effectiveUrl = string.IsNullOrWhiteSpace(downloadUrl)
            ? AppSettings.DefaultRuntimeDownloadUrl
            : downloadUrl.Trim();

        var bundledPath = FindBundledRuntimeSource();
        var hasBundled = !string.IsNullOrWhiteSpace(bundledPath) && File.Exists(bundledPath);
        string? bundledSha = null;
        string? bundledVersion = null;
        if (hasBundled)
        {
            try
            {
                var bundledBytes = ExtractDllBytes(bundledPath!);
                bundledSha = ComputeSha256Hex(bundledBytes);
            }
            catch
            {
                hasBundled = false;
                bundledPath = null;
            }

            bundledVersion = ReadBundledMetaVersion();
        }

        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return new RuntimeStatusInfo(
                gameDirectory ?? string.Empty,
                HasGameExe: false,
                IsInstalled: false,
                HasD3dxIni: false,
                InstalledDllPath: null,
                InstalledDllSize: 0,
                InstalledDllSha256: null,
                InstalledLastWriteTime: null,
                HasBundledRuntime: hasBundled,
                BundledRuntimePath: bundledPath,
                BundledRuntimeSha256: bundledSha,
                BundledRuntimeVersion: bundledVersion,
                MatchesBundled: false,
                DownloadUrl: effectiveUrl);
        }

        var full = Path.GetFullPath(gameDirectory.Trim());
        var hasExe = File.Exists(Path.Combine(full, GameLauncherService.GameExeName));
        var dllPath = Path.Combine(full, DllFileName);
        var hasDll = File.Exists(dllPath);
        var hasIni = File.Exists(Path.Combine(full, "d3dx.ini"));

        long dllSize = 0;
        string? dllSha = null;
        DateTimeOffset? dllMtime = null;
        var dllKind = RuntimeDllKind.Missing;
        if (hasDll)
        {
            try
            {
                var fi = new FileInfo(dllPath);
                dllSize = fi.Length;
                dllMtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToLocalTime();
                var dllBytes = File.ReadAllBytes(dllPath);
                dllSha = ComputeSha256Hex(dllBytes);
                dllKind = IdentifyDllBytes(dllBytes);
            }
            catch
            {
                dllKind = RuntimeDllKind.ThirdPartyOrUnknown;
            }
        }

        var matchesBundled = hasDll && hasBundled
            && !string.IsNullOrEmpty(dllSha)
            && string.Equals(dllSha, bundledSha, StringComparison.OrdinalIgnoreCase);

        var hasStashed = HasStashedRuntime(full);
        var needsInstallOrReplace = hasExe
            && (!hasIni
                || (!hasDll && !hasStashed)
                || (hasDll && dllKind != RuntimeDllKind.ProjectBunnyV3)
                || (hasDll && hasBundled && !matchesBundled));

        return new RuntimeStatusInfo(
            full,
            hasExe,
            hasDll,
            hasIni,
            hasDll ? dllPath : null,
            dllSize,
            dllSha,
            dllMtime,
            hasBundled,
            bundledPath,
            bundledSha,
            bundledVersion,
            matchesBundled,
            effectiveUrl,
            InstalledDllKind: dllKind,
            NeedsInstallOrReplace: needsInstallOrReplace,
            HasStashedRuntime: hasStashed);
    }

    public async Task<(string LocalFilePath, string Label)> DownloadRuntimeToTempAsync(
        string sourceUrl,
        string? httpProxy = null,
        CancellationToken ct = default,
        string? proxyMode = null,
        int downloadThreadCount = ParallelHttpDownloader.DefaultThreadCount)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)
            || !Uri.TryCreate(sourceUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("请提供有效的 http:// 或 https:// 运行时下载地址。");
        }

        try
        {
            return await DownloadRuntimeSingleAsync(uri, httpProxy, ct, proxyMode, downloadThreadCount).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && string.Equals(sourceUrl.Trim(), AppSettings.DefaultRuntimeDownloadUrl, StringComparison.OrdinalIgnoreCase))
        {
            var fallbackUri = new Uri(AppSettings.FallbackRuntimeDownloadUrl);
            return await DownloadRuntimeSingleAsync(fallbackUri, httpProxy, ct, proxyMode, downloadThreadCount).ConfigureAwait(false);
        }
    }

    private static async Task<(string LocalFilePath, string Label)> DownloadRuntimeSingleAsync(
        Uri uri,
        string? httpProxy,
        CancellationToken ct,
        string? proxyMode,
        int downloadThreadCount)
    {
        using var handler = NetworkProxyHelper.CreateHttpHandler(proxyMode, httpProxy, allowAutoRedirect: true);
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(3)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ProjectBunnyModManager/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/octet-stream");

        var downloadUri = uri;
        var label = uri.AbsolutePath.Split('/').LastOrDefault() ?? "d3d12.dll";

        // If pointing to GitHub Releases API (e.g. https://api.github.com/repos/owner/repo/releases/latest),
        // resolve the best d3d12.dll or .zip asset download URL first.
        if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.Contains("/releases", StringComparison.OrdinalIgnoreCase))
        {
            using var metaResp = await client.GetAsync(uri, ct);
            if (!metaResp.IsSuccessStatusCode)
            {
                var body = await metaResp.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException(
                    $"获取 GitHub Release 信息失败（HTTP {(int)metaResp.StatusCode}）。请确认仓库已发布带 d3d12.dll / ZIP 附件的 Release，或在设置中填写直链。{(string.IsNullOrWhiteSpace(body) ? "" : " " + body[..Math.Min(160, body.Length)])}");
            }

            var json = await metaResp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("该 GitHub Release 中没有任何可下载的附件（assets）。");
            }

            (string Name, string Url, int Score)? best = null;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                var lower = name.ToLowerInvariant();
                var score = 0;
                if (lower.EndsWith(".zip") && (lower.Contains("runtime") || lower.Contains("d3d12"))) score = 110;
                else if (lower == "d3d12.dll") score = 100;
                else if (lower.EndsWith(".dll") && lower.Contains("d3d12")) score = 90;
                else if (lower.EndsWith(".zip") && (lower.Contains("dx12") || lower.Contains("projectbunny"))) score = 80;
                else if (lower.EndsWith(".zip")) score = 50;

                if (score > 0 && (best is null || score > best.Value.Score))
                {
                    best = (name, url, score);
                }
            }

            if (best is null)
            {
                throw new InvalidOperationException("该 GitHub Release 中未找到 d3d12.dll 或 .zip 安装包附件。");
            }

            downloadUri = new Uri(best.Value.Url);
            label = string.IsNullOrWhiteSpace(tag) ? best.Value.Name : $"{tag} ({best.Value.Name})";
        }

        var ext = Path.GetExtension(downloadUri.AbsolutePath).ToLowerInvariant();
        if (ext is not (".dll" or ".zip"))
        {
            ext = ".dll";
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"pbmm-runtime-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, "runtime-download" + ext);

        try
        {
            await ParallelHttpDownloader.DownloadToFileAsync(
                client,
                downloadUri.AbsoluteUri,
                tempFile,
                threadCount: downloadThreadCount,
                ct: ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"下载运行时失败（{ex.Message}）：{downloadUri}", ex);
        }

        // Validate that the downloaded file actually contains a valid PE d3d12.dll before asking for UAC.
        _ = ExtractDllBytes(tempFile);
        return (tempFile, label);
    }

    public ModOperationResult InstallFromLocalSource(
        string gameDirectory,
        string sourcePath,
        string? customModsDirectory = null)
    {
        var game = ValidateGameExecutableDirectory(gameDirectory);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            throw new InvalidOperationException($"找不到要安装的运行时文件：{sourcePath}");
        }

        if (_isGameRunning())
        {
            throw new InvalidOperationException("请先完全退出《绝区零》，再安装或更新 d3d12.dll。");
        }

        var dllBytes = ExtractDllBytes(sourcePath);
        var newSha = ComputeSha256Hex(dllBytes);
        var targetDllPath = Path.Combine(game, DllFileName);
        var backupDir = Path.Combine(game, Dx12ModService.StoreFolder, "backups");
        string? backupNote = null;

        if (File.Exists(targetDllPath))
        {
            var oldSha = ComputeFileSha256Hex(targetDllPath);
            if (!string.Equals(oldSha, newSha, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(backupDir);
                var bakName = $"d3d12.dll.{DateTime.Now:yyyyMMdd-HHmmss}.bak";
                File.Copy(targetDllPath, Path.Combine(backupDir, bakName), overwrite: true);
                backupNote = $"原 d3d12.dll 已备份至 {Dx12ModService.StoreFolder}\\backups\\{bakName}。";
            }
        }

        AtomicWriteBytes(targetDllPath, dllBytes);

        // Also deploy companion DXC compiler DLLs (dxcompiler.dll + dxil.dll) from ZIP or bundled folder so SM6 / 2D UI HLSL overlays work out-of-the-box.
        var deployedCompanions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Path.GetExtension(sourcePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(sourcePath);
            foreach (var compName in new[] { "dxcompiler.dll", "dxil.dll" })
            {
                var entry = zip.Entries.FirstOrDefault(e =>
                    !string.IsNullOrEmpty(e.Name) && e.Name.Equals(compName, StringComparison.OrdinalIgnoreCase));
                if (entry is not null)
                {
                    using var ms = new MemoryStream();
                    using (var s = entry.Open()) s.CopyTo(ms);
                    var bytes = ms.ToArray();
                    if (bytes.Length >= 65536 && bytes[0] == (byte)'M' && bytes[1] == (byte)'Z')
                    {
                        try
                        {
                            AtomicWriteBytes(Path.Combine(game, compName), bytes);
                            deployedCompanions.Add(compName);
                        }
                        catch { }
                    }
                }
            }
        }

        var companionDirs = new[] { Path.GetDirectoryName(Path.GetFullPath(sourcePath)), _bundledRuntimeDirectory };
        foreach (var compName in new[] { "dxcompiler.dll", "dxil.dll" })
        {
            if (deployedCompanions.Contains(compName)) continue;
            var srcComp = companionDirs
                .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
                .Select(d => Path.Combine(d!, compName))
                .FirstOrDefault(File.Exists);
            if (srcComp is not null)
            {
                var dstComp = Path.Combine(game, compName);
                try { File.Copy(srcComp, dstComp, overwrite: true); } catch { }
            }
        }

        var iniPath = Path.Combine(game, "d3dx.ini");
        string iniNote;
        if (!File.Exists(iniPath))
        {
            AtomicWriteBytes(iniPath, new UTF8Encoding(false).GetBytes(DefaultV3D3dxIniTemplate.TrimEnd() + "\r\n"));
            iniNote = "已生成标准 v3 d3dx.ini。";
        }
        else
        {
            var prevBytes = File.ReadAllBytes(iniPath);
            var prevText = D3dxIniParser.DecodeUtf8(prevBytes);
            var fixedText = D3dxIniParser.EnsureDefaultWarningLogging(D3dxIniParser.EnsureV3Gates(prevText));
            var hasBom = prevBytes.Length >= 3 && prevBytes[0] == 0xEF && prevBytes[1] == 0xBB && prevBytes[2] == 0xBF;
            var body = new UTF8Encoding(false).GetBytes(fixedText);
            var outBytes = hasBom ? Encoding.UTF8.GetPreamble().Concat(body).ToArray() : body;
            if (!outBytes.AsSpan().SequenceEqual(prevBytes))
            {
                AtomicWriteBytes(iniPath, outBytes);
                iniNote = "已保留原有 d3dx.ini 并补齐 v3 门控与轻量诊断日志配置。";
            }
            else
            {
                iniNote = "已有 d3dx.ini 配置符合 v3 规范。";
            }
        }

        Dx12ModService.EnsureSharedCoreResources(game, mountInD3dxIni: true, customModsDirectory);

        var shortSha = newSha[..12];
        var parts = new List<string>
        {
            $"已安装 Project Bunny d3d12.dll（SHA-256: {shortSha}…，{dllBytes.Length / 1024.0 / 1024.0:F2} MB）。",
            iniNote
        };
        if (!string.IsNullOrEmpty(backupNote))
        {
            parts.Add(backupNote);
        }

        return new ModOperationResult(true, string.Join(" ", parts));
    }

    public static string GetStashedDllPath(string gameDirectory)
    {
        var full = Path.GetFullPath(gameDirectory.Trim());
        return Path.Combine(full, Dx12ModService.StoreFolder, RuntimeStashFolderName, DllFileName);
    }

    public static bool EnsureDefaultWarningLoggingInFile(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return false;
        }

        try
        {
            var iniPath = Path.Combine(Path.GetFullPath(gameDirectory.Trim()), "d3dx.ini");
            if (!File.Exists(iniPath))
            {
                return false;
            }

            var prevBytes = File.ReadAllBytes(iniPath);
            var prevText = D3dxIniParser.DecodeUtf8(prevBytes);
            var fixedText = D3dxIniParser.EnsureDefaultWarningLogging(prevText);
            if (string.Equals(fixedText, prevText, StringComparison.Ordinal))
            {
                return false;
            }

            var hasBom = prevBytes.Length >= 3 && prevBytes[0] == 0xEF && prevBytes[1] == 0xBB && prevBytes[2] == 0xBF;
            var body = new UTF8Encoding(false).GetBytes(fixedText);
            var outBytes = hasBom ? Encoding.UTF8.GetPreamble().Concat(body).ToArray() : body;
            AtomicWriteBytes(iniPath, outBytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static List<string> CleanupMissingIncludesInFile(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return [];
        }

        try
        {
            var game = Path.GetFullPath(gameDirectory.Trim());
            var iniPath = Path.Combine(game, "d3dx.ini");
            if (!File.Exists(iniPath))
            {
                return [];
            }

            var prevBytes = File.ReadAllBytes(iniPath);
            var prevText = D3dxIniParser.DecodeUtf8(prevBytes);
            var (updatedText, removed) = D3dxIniParser.RemoveMissingIncludes(
                prevText,
                game,
                Dx12ModService.IsSystemManagedInclude);

            if (removed.Count == 0 || string.Equals(updatedText, prevText, StringComparison.Ordinal))
            {
                return [];
            }

            var backupDir = Path.Combine(game, Dx12ModService.StoreFolder, "backups");
            Directory.CreateDirectory(backupDir);
            var bakPath = Path.Combine(backupDir, $"d3dx.ini.{DateTime.Now:yyyyMMdd-HHmmss}.missing-includes.bak");
            File.WriteAllBytes(bakPath, prevBytes);

            var hasBom = prevBytes.Length >= 3 && prevBytes[0] == 0xEF && prevBytes[1] == 0xBB && prevBytes[2] == 0xBF;
            var body = new UTF8Encoding(false).GetBytes(updatedText);
            var outBytes = hasBom ? Encoding.UTF8.GetPreamble().Concat(body).ToArray() : body;
            AtomicWriteBytes(iniPath, outBytes);
            return removed;
        }
        catch
        {
            return [];
        }
    }

    public static bool HasStashedRuntime(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return false;
        }

        try
        {
            var stashPath = GetStashedDllPath(gameDirectory);
            if (!File.Exists(stashPath))
            {
                return false;
            }

            var kind = IdentifyDllFile(stashPath);
            return kind is RuntimeDllKind.ProjectBunnyV3 or RuntimeDllKind.ProjectBunnyLegacy;
        }
        catch
        {
            return false;
        }
    }

    public ModOperationResult PrepareModLaunchRuntime(string gameDirectory, string? customModsDirectory = null)
    {
        var game = ValidateGameExecutableDirectory(gameDirectory);
        var targetDllPath = Path.Combine(game, DllFileName);
        var iniPath = Path.Combine(game, "d3dx.ini");
        var bundledSource = FindBundledRuntimeSource();

        var isUpToDate = File.Exists(targetDllPath)
            && File.Exists(iniPath)
            && IdentifyDllFile(targetDllPath) == RuntimeDllKind.ProjectBunnyV3;

        if (isUpToDate && !string.IsNullOrWhiteSpace(bundledSource) && File.Exists(bundledSource))
        {
            var targetSha = ComputeSha256Hex(File.ReadAllBytes(targetDllPath));
            var bundledSha = ComputeSha256Hex(File.ReadAllBytes(bundledSource));
            isUpToDate = string.Equals(targetSha, bundledSha, StringComparison.OrdinalIgnoreCase);
        }

        if (isUpToDate)
        {
            EnsureDefaultWarningLoggingInFile(game);
            Dx12ModService.EnsureSharedCoreResources(game, mountInD3dxIni: true, customModsDirectory);
            var cleaned = CleanupMissingIncludesInFile(game);
            var msg = cleaned.Count > 0
                ? $"Project Bunny d3d12.dll 已是最新版本，并已自动清理 {cleaned.Count} 条失联 d3dx.ini 引用。"
                : "Project Bunny d3d12.dll 已是最新版本，可直接启动 Mod 版本。";
            return new ModOperationResult(true, msg);
        }

        if (_isGameRunning())
        {
            throw new InvalidOperationException("请先完全退出《绝区零》，再更新并切换至最新版 Mod 运行时。");
        }

        // Always prefer the latest bundled runtime over any older stashed DLL.
        var stashPath = GetStashedDllPath(game);
        string? source = !string.IsNullOrWhiteSpace(bundledSource) && File.Exists(bundledSource)
            ? bundledSource
            : (File.Exists(stashPath) && IdentifyDllFile(stashPath) is RuntimeDllKind.ProjectBunnyV3 or RuntimeDllKind.ProjectBunnyLegacy
                ? stashPath
                : null);

        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
        {
            throw new InvalidOperationException("未找到可用的 Project Bunny d3d12.dll（内置目录与暂存区均为空），请先在「设置」中安装运行时。");
        }

        var installResult = InstallFromLocalSource(game, source, customModsDirectory);
        var removedAfterInstall = CleanupMissingIncludesInFile(game);
        if (removedAfterInstall.Count > 0 && installResult.Success)
        {
            return new ModOperationResult(
                true,
                $"{installResult.Message} 已自动清理 {removedAfterInstall.Count} 条失联 d3dx.ini 引用。");
        }
        return installResult;
    }

    public ModOperationResult RestoreVanillaRuntime(string gameDirectory)
    {
        var game = ValidateGameExecutableDirectory(gameDirectory);
        var targetDllPath = Path.Combine(game, DllFileName);
        if (!File.Exists(targetDllPath))
        {
            return new ModOperationResult(true, "游戏目录已是原版纯净状态（未检测到本地 d3d12.dll，将直接加载系统原生 DirectX 12）。");
        }

        if (_isGameRunning())
        {
            throw new InvalidOperationException("请先完全退出《绝区零》，再还原原版 d3d12.dll。");
        }

        var dllKind = IdentifyDllFile(targetDllPath);
        if (dllKind is RuntimeDllKind.ProjectBunnyV3 or RuntimeDllKind.ProjectBunnyLegacy)
        {
            var stashPath = GetStashedDllPath(game);
            Directory.CreateDirectory(Path.GetDirectoryName(stashPath)!);
            File.Move(targetDllPath, stashPath, overwrite: true);
            return new ModOperationResult(
                true,
                "已将 Project Bunny d3d12.dll 暂存并还原为游戏原版纯净状态（已安装 Mod 与 d3dx.ini 均已保留）。");
        }

        var backupDir = Path.Combine(game, Dx12ModService.StoreFolder, "backups");
        Directory.CreateDirectory(backupDir);
        var bakName = $"d3d12.dll.{DateTime.Now:yyyyMMdd-HHmmss}.vanilla-restore.bak";
        File.Move(targetDllPath, Path.Combine(backupDir, bakName), overwrite: true);
        return new ModOperationResult(
            true,
            $"已移出游戏目录中的第三方 d3d12.dll（已备份至 {Dx12ModService.StoreFolder}\\backups\\{bakName}），还原为原版纯净状态。");
    }

    public ModOperationResult UninstallRuntime(string gameDirectory)
    {
        var game = ValidateGameExecutableDirectory(gameDirectory);
        if (_isGameRunning())
        {
            throw new InvalidOperationException("请先完全退出《绝区零》，再卸载或停用 d3d12.dll。");
        }

        var targetDllPath = Path.Combine(game, DllFileName);
        if (!File.Exists(targetDllPath))
        {
            return new ModOperationResult(true, "游戏目录中未检测到 d3d12.dll，无需卸载。");
        }

        var backupDir = Path.Combine(game, Dx12ModService.StoreFolder, "backups");
        Directory.CreateDirectory(backupDir);
        var bakName = $"d3d12.dll.{DateTime.Now:yyyyMMdd-HHmmss}.uninstalled.bak";
        var bakPath = Path.Combine(backupDir, bakName);
        File.Move(targetDllPath, bakPath, overwrite: true);

        return new ModOperationResult(
            true,
            $"已卸载游戏目录的 d3d12.dll（已备份至 {Dx12ModService.StoreFolder}\\backups\\{bakName}），已安装的 Mod 与 d3dx.ini 均已保留。");
    }

    public static byte[] ExtractDllBytes(string sourcePath)
    {
        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (ext == ".dll")
        {
            var bytes = File.ReadAllBytes(sourcePath);
            ValidatePeDllBytes(bytes, Path.GetFileName(sourcePath));
            return bytes;
        }

        if (ext == ".zip")
        {
            using var archive = ZipFile.OpenRead(sourcePath);
            var dllEntry = archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name)
                    && e.Name.Equals(DllFileName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName.Count(c => c is '/' or '\\'))
                .FirstOrDefault()
                ?? throw new InvalidOperationException($"压缩包 {Path.GetFileName(sourcePath)} 中未找到 d3d12.dll。");

            using var ms = new MemoryStream();
            using (var s = dllEntry.Open())
            {
                s.CopyTo(ms);
            }

            var bytes = ms.ToArray();
            ValidatePeDllBytes(bytes, dllEntry.FullName);
            return bytes;
        }

        throw new InvalidOperationException("仅支持 .dll 文件或包含 d3d12.dll 的 .zip 安装包。");
    }

    private static void ValidatePeDllBytes(byte[] bytes, string label)
    {
        if (bytes.Length < 65536 || bytes[0] != (byte)'M' || bytes[1] != (byte)'Z')
        {
            throw new InvalidOperationException($"文件 {label} 不是有效的 Windows PE DLL（缺少 MZ 文件头或体积异常）。");
        }
    }

    private string ValidateGameExecutableDirectory(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            throw new InvalidOperationException("请先选择包含 ZenlessZoneZero.exe 的游戏目录。");
        }

        var full = Path.GetFullPath(gameDirectory.Trim());
        if (!Directory.Exists(full) || !File.Exists(Path.Combine(full, GameLauncherService.GameExeName)))
        {
            throw new InvalidOperationException($"所选目录里找不到 {GameLauncherService.GameExeName}。");
        }

        return full;
    }

    private string? ReadBundledMetaVersion()
    {
        var metaPath = Path.Combine(_bundledRuntimeDirectory, RuntimeMetaFileName);
        if (!File.Exists(metaPath))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
            var root = doc.RootElement;
            var ver = root.TryGetProperty("version", out var v) ? v.GetString() : null;
            var commit = root.TryGetProperty("commit", out var c) ? c.GetString() : null;
            if (!string.IsNullOrWhiteSpace(ver) && !string.IsNullOrWhiteSpace(commit))
            {
                return $"{ver} ({commit})";
            }
            return ver ?? commit;
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string ComputeFileSha256Hex(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static void AtomicWriteBytes(string targetPath, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(targetPath) ?? ".";
        Directory.CreateDirectory(dir);
        var tempPath = Path.Combine(dir, $".pbmm-rt-{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(tempPath, bytes);
        try
        {
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
