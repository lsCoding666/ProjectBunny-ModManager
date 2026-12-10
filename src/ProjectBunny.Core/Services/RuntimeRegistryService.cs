using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ProjectBunny.Core.Services;

public sealed record RuntimeRegistrationInfo(
    string InstallDirectory,
    string ManagerExePath,
    string CliExePath,
    DateTimeOffset UpdatedAtUtc);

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
