using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ProjectBunny.Core.Services;

public sealed record RuntimeRegistrationInfo(
    string InstallDirectory,
    string ManagerExePath,
    string CliExePath,
    DateTimeOffset UpdatedAtUtc);

public sealed record DiscoveredInstallation(
    string InstallDirectory,
    string? ManagerExePath,
    string? CliExePath,
    string? DetectedVersion,
    string Source,
    bool IsOnUserPath);

public static class RuntimeRegistryService
{
    private const uint WmSettingChange = 0x001A;
    private const uint SmtoAbortIfHung = 0x0002;
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd,
        uint msg,
        UIntPtr wParam,
        string lParam,
        uint flags,
        uint timeout,
        out UIntPtr lpdwResult);

    public static string RuntimeFilePath
    {
        get
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, SettingsService.StoreFolderName, "runtime.json");
        }
    }

    public static RuntimeRegistrationInfo? RegisterCurrentInstallation(string? customRuntimeFilePath = null, string? customBaseDir = null)
    {
        try
        {
            var baseDir = Path.GetFullPath((customBaseDir ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var managerExe = Path.Combine(baseDir, "ProjectBunnyModManager.exe");
            var cliExe = Path.Combine(baseDir, "pbmm.exe");

            // Avoid overwriting runtime.json with a test runner host directory unless at least one executable exists.
            if (!File.Exists(managerExe) && !File.Exists(cliExe))
            {
                return null;
            }

            var path = string.IsNullOrWhiteSpace(customRuntimeFilePath) ? RuntimeFilePath : customRuntimeFilePath;
            var existing = ReadRegistration(path);
            if (existing is not null
                && string.Equals(existing.InstallDirectory, baseDir, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.ManagerExePath, managerExe, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.CliExePath, cliExe, StringComparison.OrdinalIgnoreCase))
            {
                return existing;
            }

            var info = new RuntimeRegistrationInfo(baseDir, managerExe, cliExe, DateTimeOffset.UtcNow);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var temp = Path.Combine(dir ?? ".", $"runtime-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(info, JsonOptions), new UTF8Encoding(false));
            try
            {
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }

            return info;
        }
        catch
        {
            return null;
        }
    }

    public static RuntimeRegistrationInfo? ReadRegistration(string? customRuntimeFilePath = null)
    {
        try
        {
            var path = string.IsNullOrWhiteSpace(customRuntimeFilePath) ? RuntimeFilePath : customRuntimeFilePath;
            if (!File.Exists(path))
            {
                return null;
            }
            return JsonSerializer.Deserialize<RuntimeRegistrationInfo>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsDirectoryOnUserPath(string directory)
    {
        var normalizedTarget = NormalizeDir(directory);
        if (string.IsNullOrEmpty(normalizedTarget))
        {
            return false;
        }

        var current = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty;
        return SplitPathEntries(current).Any(p => string.Equals(NormalizeDir(p), normalizedTarget, StringComparison.OrdinalIgnoreCase));
    }

    public static (bool Success, bool AlreadyPresent, string Message) AddDirectoryToUserPath(string directory)
    {
        var normalizedTarget = NormalizeDir(directory);
        if (string.IsNullOrEmpty(normalizedTarget) || !Directory.Exists(normalizedTarget))
        {
            return (false, false, $"目录不存在：{directory}");
        }

        var current = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty;
        var entries = SplitPathEntries(current);
        if (entries.Any(p => string.Equals(NormalizeDir(p), normalizedTarget, StringComparison.OrdinalIgnoreCase)))
        {
            return (true, true, $"目录已在用户 PATH 中：{normalizedTarget}");
        }

        entries.Add(normalizedTarget);
        var updated = string.Join(";", entries);
        Environment.SetEnvironmentVariable("Path", updated, EnvironmentVariableTarget.User);
        BroadcastEnvironmentChange();
        return (true, false, $"已将 {normalizedTarget} 加入当前用户 PATH（新打开的终端/AI 会话可直接运行 pbmm）。");
    }

    public static bool IsDevelopmentBuildDirectory(string directory)
    {
        var norm = NormalizeDir(directory);
        if (string.IsNullOrEmpty(norm)) return false;
        return norm.Contains(@"\bin\Debug", StringComparison.OrdinalIgnoreCase)
               || norm.Contains(@"\bin\Release", StringComparison.OrdinalIgnoreCase)
               || norm.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<DiscoveredInstallation> DiscoverOtherInstallations(
        string currentDirectory,
        string? customRuntimeFilePath = null,
        string? customUserPath = null)
    {
        var currentNorm = NormalizeDir(currentDirectory);
        var userPathRaw = customUserPath ?? (Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty);
        var userPathDirs = SplitPathEntries(userPathRaw)
            .Select(NormalizeDir)
            .Where(d => !string.IsNullOrEmpty(d))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var candidates = new Dictionary<string, (bool FromRuntime, bool FromPath)>(StringComparer.OrdinalIgnoreCase);

        var reg = ReadRegistration(customRuntimeFilePath);
        if (reg is not null && !string.IsNullOrWhiteSpace(reg.InstallDirectory))
        {
            var regDir = NormalizeDir(reg.InstallDirectory);
            if (!string.IsNullOrEmpty(regDir)
                && !string.Equals(regDir, currentNorm, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(regDir))
            {
                candidates[regDir] = (true, userPathDirs.Contains(regDir));
            }
        }

        foreach (var pathDir in userPathDirs)
        {
            if (string.Equals(pathDir, currentNorm, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(pathDir))
            {
                continue;
            }

            if (File.Exists(Path.Combine(pathDir, "ProjectBunnyModManager.exe"))
                || File.Exists(Path.Combine(pathDir, "pbmm.exe")))
            {
                if (candidates.TryGetValue(pathDir, out var existing))
                {
                    candidates[pathDir] = (existing.FromRuntime, true);
                }
                else
                {
                    candidates[pathDir] = (false, true);
                }
            }
        }

        var results = new List<DiscoveredInstallation>();
        foreach (var (dir, flags) in candidates)
        {
            var managerExe = Path.Combine(dir, "ProjectBunnyModManager.exe");
            var cliExe = Path.Combine(dir, "pbmm.exe");
            var hasManager = File.Exists(managerExe);
            var hasCli = File.Exists(cliExe);
            if (!hasManager && !hasCli) continue;

            var version = ReadExecutableVersion(hasManager ? managerExe : cliExe);
            var source = flags.FromRuntime && flags.FromPath
                ? "runtime.json + PATH"
                : (flags.FromRuntime ? "runtime.json" : "PATH");

            results.Add(new DiscoveredInstallation(
                InstallDirectory: dir,
                ManagerExePath: hasManager ? managerExe : null,
                CliExePath: hasCli ? cliExe : null,
                DetectedVersion: version,
                Source: source,
                IsOnUserPath: flags.FromPath || userPathDirs.Contains(dir)));
        }

        return results
            .OrderByDescending(x => x.Source.Contains("runtime.json", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.IsOnUserPath)
            .ToList();
    }

    public static string BuildMigratedPathString(
        string currentPathValue,
        string newDirectory,
        IEnumerable<string>? oldDirectoriesToRemove = null)
    {
        var normalizedNew = NormalizeDir(newDirectory);
        var removeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (oldDirectoriesToRemove is not null)
        {
            foreach (var old in oldDirectoriesToRemove)
            {
                var n = NormalizeDir(old);
                if (!string.IsNullOrEmpty(n) && !string.Equals(n, normalizedNew, StringComparison.OrdinalIgnoreCase))
                {
                    removeSet.Add(n);
                }
            }
        }

        var kept = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var insertedAt = -1;

        foreach (var raw in SplitPathEntries(currentPathValue))
        {
            var norm = NormalizeDir(raw);
            if (string.IsNullOrEmpty(norm)) continue;

            var isStalePbmmDir = removeSet.Contains(norm)
                || (!string.Equals(norm, normalizedNew, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(norm)
                    && (File.Exists(Path.Combine(norm, "ProjectBunnyModManager.exe"))
                        || File.Exists(Path.Combine(norm, "pbmm.exe"))));

            if (isStalePbmmDir)
            {
                if (insertedAt < 0 && !string.IsNullOrEmpty(normalizedNew) && seen.Add(normalizedNew))
                {
                    insertedAt = kept.Count;
                    kept.Add(normalizedNew);
                }
                continue;
            }

            if (seen.Add(norm))
            {
                kept.Add(raw);
            }
        }

        if (!string.IsNullOrEmpty(normalizedNew) && seen.Add(normalizedNew))
        {
            kept.Add(normalizedNew);
        }

        return string.Join(";", kept);
    }

    public static (bool Success, string Message) MigrateUserPath(
        string newDirectory,
        IEnumerable<string>? oldDirectoriesToRemove = null)
    {
        var normalizedNew = NormalizeDir(newDirectory);
        if (string.IsNullOrEmpty(normalizedNew) || !Directory.Exists(normalizedNew))
        {
            return (false, $"目标目录不存在：{newDirectory}");
        }

        try
        {
            var current = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty;
            var updated = BuildMigratedPathString(current, normalizedNew, oldDirectoriesToRemove);
            if (!string.Equals(current, updated, StringComparison.Ordinal))
            {
                Environment.SetEnvironmentVariable("Path", updated, EnvironmentVariableTarget.User);
                BroadcastEnvironmentChange();
            }
            return (true, $"已将用户 PATH 切换至：{normalizedNew}");
        }
        catch (Exception ex)
        {
            return (false, $"更新用户 PATH 失败：{ex.Message}");
        }
    }

    public static string? ReadExecutableVersion(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return null;
            var fvi = FileVersionInfo.GetVersionInfo(exePath);
            var raw = !string.IsNullOrWhiteSpace(fvi.ProductVersion) ? fvi.ProductVersion : fvi.FileVersion;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var plusIdx = raw.IndexOf('+');
            var clean = (plusIdx > 0 ? raw[..plusIdx] : raw).Trim().TrimStart('v', 'V');
            return AppUpdateService.TryParseSemanticVersion(clean, out _) ? clean : null;
        }
        catch
        {
            return null;
        }
    }

    private static List<string> SplitPathEntries(string pathValue)
    {
        return pathValue
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static string NormalizeDir(string dir)
    {
        try
        {
            return string.IsNullOrWhiteSpace(dir)
                ? string.Empty
                : Path.GetFullPath(dir.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return dir.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static void BroadcastEnvironmentChange()
    {
        try
        {
            SendMessageTimeoutW(HwndBroadcast, WmSettingChange, UIntPtr.Zero, "Environment", SmtoAbortIfHung, 2000, out _);
        }
        catch
        {
            // Non-fatal.
        }
    }
}
