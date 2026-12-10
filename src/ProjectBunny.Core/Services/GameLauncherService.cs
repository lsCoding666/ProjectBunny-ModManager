using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class GameLauncherService
{
    public const string GameExeName = "ZenlessZoneZero.exe";
    public const string GameProcessName = "ZenlessZoneZero";
    public const string DefaultDx12Argument = "-use-d3d12";

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    public IReadOnlyList<int> GetRunningGamePids()
    {
        var pids = new List<int>();
        foreach (var proc in Process.GetProcessesByName(GameProcessName))
        {
            try
            {
                if (!proc.HasExited)
                {
                    pids.Add(proc.Id);
                }
            }
            catch
            {
                // Access denied on elevated process still means process is alive.
                pids.Add(proc.Id);
            }
            finally
            {
                proc.Dispose();
            }
        }
        return pids;
    }

    public static string BuildLaunchArguments(string? extraArguments, bool forceD3d12 = true)
    {
        var cleaned = (extraArguments ?? string.Empty).Trim();
        // Fix common typo "--use-d3d12" -> "-use-d3d12"
        if (!string.IsNullOrEmpty(cleaned))
        {
            cleaned = System.Text.RegularExpressions.Regex.Replace(
                cleaned,
                @"(?i)(?<=^|\s)--use-d3d12(?=\s|$)",
                DefaultDx12Argument);
        }

        if (!forceD3d12)
        {
            return cleaned;
        }

        var hasD3d12Flag = System.Text.RegularExpressions.Regex.IsMatch(
            cleaned,
            @"(?i)(?:^|\s)-(?:use|force)-d3d12(?=\s|$)");

        if (hasD3d12Flag)
        {
            return cleaned;
        }

        return string.IsNullOrEmpty(cleaned)
            ? DefaultDx12Argument
            : $"{DefaultDx12Argument} {cleaned}";
    }

    public GameLaunchResult LaunchGame(string gameDirectory, string? arguments = null, bool asAdmin = false, bool forceD3d12 = true)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return new GameLaunchResult(false, false, null, "请先在设置或主界面配置游戏目录。");
        }

        var fullDir = Path.GetFullPath(gameDirectory.Trim());
        var exePath = Path.Combine(fullDir, GameExeName);
        if (!File.Exists(exePath))
        {
            return new GameLaunchResult(false, false, null, $"所选目录中找不到 {GameExeName}：{exePath}");
        }

        var running = Process.GetProcessesByName(GameProcessName);
        if (running.Length > 0)
        {
            try
            {
                var existing = running[0];
                var pid = existing.Id;
                try
                {
                    var hwnd = existing.MainWindowHandle;
                    if (hwnd != IntPtr.Zero)
                    {
                        if (IsIconic(hwnd))
                        {
                            ShowWindow(hwnd, SwRestore);
                        }
                        SetForegroundWindow(hwnd);
                    }
                }
                catch
                {
                    // Bringing elevated window to foreground may be restricted by UIPI.
                }

                return new GameLaunchResult(true, true, pid, $"《绝区零》已在运行中（PID: {pid}），已尝试切换至游戏窗口。");
            }
            finally
            {
                foreach (var p in running)
                {
                    p.Dispose();
                }
            }
        }

        try
        {
            var finalArgs = BuildLaunchArguments(arguments, forceD3d12);
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = fullDir,
                Arguments = finalArgs,
                UseShellExecute = true
            };

            if (asAdmin)
            {
                psi.Verb = "runas";
            }

            var process = Process.Start(psi);
            var argHint = string.IsNullOrEmpty(finalArgs) ? "默认参数" : finalArgs;
            return new GameLaunchResult(
                true,
                false,
                process?.Id,
                process is not null
                    ? $"已启动《绝区零》（PID: {process.Id}，参数：{argHint}）。"
                    : $"已请求启动《绝区零》（参数：{argHint}）。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new GameLaunchResult(false, false, null, "已取消启动游戏的管理员授权。");
        }
        catch (Exception ex)
        {
            return new GameLaunchResult(false, false, null, $"启动游戏失败：{ex.Message}");
        }
    }
}
