using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class DllInjectionService
{
    public const ushort ImageFileMachineI386 = 0x014C;
    public const ushort ImageFileMachineAmd64 = 0x8664;
    public const ushort ImageFileMachineArm64 = 0xAA64;
    private const ushort ImageFileDllFlag = 0x2000;

    private const uint ProcessInjectAccess =
        0x0002 | // PROCESS_CREATE_THREAD
        0x0400 | // PROCESS_QUERY_INFORMATION
        0x0008 | // PROCESS_VM_OPERATION
        0x0020 | // PROCESS_VM_WRITE
        0x0010;  // PROCESS_VM_READ

    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const uint WaitObject0 = 0x00000000;
    private const int ErrorAccessDenied = 5;
    private const int WhCbt = 5;
    private const uint WmNull = 0x0000;
    private const uint DontResolveDllReferences = 0x00000001;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, UIntPtr nSize, out UIntPtr lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(
        IntPtr hProcess,
        IntPtr lpThreadAttributes,
        UIntPtr dwStackSize,
        IntPtr lpStartAddress,
        IntPtr lpParameter,
        uint dwCreationFlags,
        out uint lpThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hLibModule);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, IntPtr lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    public static PeValidationResult ValidatePeFile(string? rawPath, string? gameDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new PeValidationResult(false, 0, false, false, false, "DLL 路径为空。");
        }

        string fullPath;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
            fullPath = Path.IsPathRooted(expanded) || string.IsNullOrWhiteSpace(gameDirectory)
                ? Path.GetFullPath(expanded)
                : Path.GetFullPath(Path.Combine(gameDirectory, expanded));
        }
        catch (Exception ex)
        {
            return new PeValidationResult(false, 0, false, false, false, $"无效路径：{ex.Message}");
        }

        if (!File.Exists(fullPath))
        {
            return new PeValidationResult(false, 0, false, false, false, $"文件不存在：{fullPath}");
        }

        var sysD3d12 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "d3d12.dll");
        if (string.Equals(fullPath, sysD3d12, StringComparison.OrdinalIgnoreCase))
        {
            return new PeValidationResult(false, 0, false, false, true, "禁止将系统 System32\\d3d12.dll 加入附加注入列表。");
        }

        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            try
            {
                var gameD3d12 = Path.Combine(Path.GetFullPath(gameDirectory.Trim()), "d3d12.dll");
                if (string.Equals(fullPath, gameD3d12, StringComparison.OrdinalIgnoreCase))
                {
                    return new PeValidationResult(false, 0, false, false, true, "禁止将游戏目录主代理 d3d12.dll 重复加入附加注入列表。");
                }
            }
            catch
            {
                // Ignore malformed gameDirectory check.
            }
        }

        var pbKind = ProjectBunnyRuntimeService.IdentifyDllFile(fullPath);
        if (pbKind is RuntimeDllKind.ProjectBunnyV3 or RuntimeDllKind.ProjectBunnyLegacy)
        {
            return new PeValidationResult(false, ImageFileMachineAmd64, true, true, true, "检测到该文件为 Project Bunny d3d12.dll 运行时本体，请勿作为附加插件重复注入。");
        }

        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 64)
            {
                return new PeValidationResult(false, 0, false, false, false, "文件体积过小，不是有效的 PE 动态链接库。");
            }

            Span<byte> dosHeader = stackalloc byte[64];
            if (fs.Read(dosHeader) < 64 || dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z')
            {
                return new PeValidationResult(false, 0, false, false, false, "缺少 MZ 头，不是有效的 Windows PE 二进制文件。");
            }

            var peOffset = BitConverter.ToInt32(dosHeader.Slice(0x3C, 4));
            if (peOffset < 0 || peOffset + 24 > fs.Length)
            {
                return new PeValidationResult(false, 0, false, false, false, "PE 头偏移无效或文件已损坏。");
            }

            fs.Position = peOffset;
            Span<byte> peHeader = stackalloc byte[24];
            if (fs.Read(peHeader) < 24
                || peHeader[0] != (byte)'P'
                || peHeader[1] != (byte)'E'
                || peHeader[2] != 0
                || peHeader[3] != 0)
            {
                return new PeValidationResult(false, 0, false, false, false, "缺少 PE\\0\\0 签名，文件不是合法 PE 镜像。");
            }

            var machine = BitConverter.ToUInt16(peHeader.Slice(4, 2));
            var characteristics = BitConverter.ToUInt16(peHeader.Slice(22, 2));
            var isDll = (characteristics & ImageFileDllFlag) != 0;
            var is64 = machine is ImageFileMachineAmd64 or ImageFileMachineArm64;

            if (!isDll)
            {
                return new PeValidationResult(false, machine, is64, false, false, "该文件是可执行程序（EXE）而非动态链接库（DLL）。");
            }

            if (machine == ImageFileMachineI386)
            {
                return new PeValidationResult(false, machine, false, true, false, "该 DLL 为 32 位（x86），无法注入 64 位《绝区零》（ZenlessZoneZero.exe），请改用 64 位版本（如 ReShade64.dll / *.addon64）。");
            }

            if (!is64)
            {
                return new PeValidationResult(false, machine, false, true, false, $"不支持的 PE 目标架构（Machine=0x{machine:X4}）。");
            }

            return new PeValidationResult(true, machine, true, true, false, "64 位 DLL 校验通过。");
        }
        catch (Exception ex)
        {
            return new PeValidationResult(false, 0, false, false, false, $"读取 PE 头失败：{ex.Message}");
        }
    }

    public static string ResolveEntryFullPath(string rawPath, string? gameDirectory = null)
    {
        var expanded = Environment.ExpandEnvironmentVariables((rawPath ?? string.Empty).Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(expanded))
        {
            return string.Empty;
        }

        return Path.IsPathRooted(expanded) || string.IsNullOrWhiteSpace(gameDirectory)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(Path.Combine(gameDirectory, expanded));
    }

    public DllInjectionPlanResult BuildInjectionPlan(AppSettings settings, string? gameDirectory = null)
    {
        if (!settings.EnableExtraDllInjection || settings.ExtraDllEntries.Count == 0)
        {
            return new DllInjectionPlanResult(false, [], [], []);
        }

        var chainEntries = new List<ExtraDllEntry>();
        var externalEntries = new List<ExtraDllEntry>();
        var warnings = new List<string>();
        var occupiedMutexGroups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in settings.ExtraDllEntries
                     .Where(e => e.Enabled)
                     .OrderBy(e => e.Order)
                     .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var label = string.IsNullOrWhiteSpace(entry.DisplayName)
                ? Path.GetFileName(entry.DllPath)
                : entry.DisplayName;

            var fullPath = ResolveEntryFullPath(entry.DllPath, gameDirectory);
            if (string.IsNullOrEmpty(fullPath))
            {
                warnings.Add($"已跳过空路径条目：{label}");
                continue;
            }

            if (!seenPaths.Add(fullPath))
            {
                warnings.Add($"已跳过重复路径：{fullPath}");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(entry.MutexGroup))
            {
                var group = entry.MutexGroup.Trim();
                if (occupiedMutexGroups.TryGetValue(group, out var winner))
                {
                    warnings.Add($"互斥组 [{group}] 冲突：已启用「{winner}」，自动跳过「{label}」以防止多消费端同进程崩溃。");
                    continue;
                }
                occupiedMutexGroups[group] = label;
            }

            var validation = ValidatePeFile(fullPath, gameDirectory);
            if (!validation.IsValid)
            {
                warnings.Add($"已跳过「{label}」：{validation.Message}");
                continue;
            }

            var normalized = entry.Clone();
            normalized.DllPath = fullPath;

            if (Dlss5OrchestratorService.IsModeLockedToRuntimeChain(normalized)
                && normalized.Mode != DllInjectionMode.RuntimeChain)
            {
                normalized.Mode = DllInjectionMode.RuntimeChain;
                warnings.Add($"「{label}」为 OptiScaler / AMDNR 托管入口，已自动锁定为 d3d12 内链加载，防止晚注入导致游戏崩溃无响应。");
            }

            if (normalized.Mode == DllInjectionMode.RuntimeChain)
            {
                chainEntries.Add(normalized);
            }
            else
            {
                externalEntries.Add(normalized);
            }
        }

        return new DllInjectionPlanResult(true, chainEntries, externalEntries, warnings);
    }

    public ModOperationResult SyncToD3dxIni(string gameDirectory, AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return new ModOperationResult(false, "游戏目录无效，无法同步 d3dx.ini 附加库配置。");
        }

        var iniPath = Path.Combine(Path.GetFullPath(gameDirectory.Trim()), "d3dx.ini");
        if (!File.Exists(iniPath))
        {
            return new ModOperationResult(true, "d3dx.ini 尚未生成，将在准备运行时后自动同步。");
        }

        var plan = BuildInjectionPlan(settings, gameDirectory);
        var chainPaths = plan.MasterEnabled
            ? plan.RuntimeChainEntries.Select(e => e.DllPath).ToList()
            : [];

        return SyncExtraLibrariesToIniFile(iniPath, chainPaths, plan.Warnings);
    }

    public static ModOperationResult SyncExtraLibrariesToIniFile(
        string iniPath,
        IReadOnlyList<string> chainPaths,
        IReadOnlyList<string>? warnings = null)
    {
        if (!File.Exists(iniPath))
        {
            return new ModOperationResult(false, $"找不到 d3dx.ini：{iniPath}");
        }

        try
        {
            var originalBytes = File.ReadAllBytes(iniPath);
            var originalText = D3dxIniParser.DecodeUtf8(originalBytes);
            var updatedText = D3dxIniParser.SetExtraLibraries(originalText, chainPaths);

            if (!string.Equals(originalText, updatedText, StringComparison.Ordinal))
            {
                File.WriteAllText(iniPath, updatedText, new UTF8Encoding(false));
            }

            var msg = chainPaths.Count > 0
                ? $"已将 {chainPaths.Count} 个附加 DLL 同步至 d3dx.ini [System] extra_libraries。"
                : "已清理 d3dx.ini 中的 extra_libraries 附加库配置。";
            return new ModOperationResult(true, msg, Warnings: warnings);
        }
        catch (Exception ex)
        {
            return new ModOperationResult(false, $"写入 d3dx.ini 失败：{ex.Message}", Warnings: warnings);
        }
    }

    public async Task<ProcessInjectionResult> InjectExternalEntriesAsync(
        int targetPid,
        IReadOnlyList<ExtraDllEntry> entries,
        CancellationToken ct = default)
    {
        if (entries.Count == 0)
        {
            return new ProcessInjectionResult(true, false, 0, 0, [], "没有需要外部进程注入的附加 DLL。");
        }

        if (targetPid <= 0)
        {
            return new ProcessInjectionResult(false, false, 0, entries.Count, [], "未获取到有效的游戏进程 PID，无法执行外部注入。");
        }

        var details = new List<string>();
        var injected = 0;
        var failed = 0;

        foreach (var entry in entries.OrderBy(e => e.Order))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.DelayMs > 0)
            {
                await Task.Delay(Math.Clamp(entry.DelayMs, 0, 30000), ct).ConfigureAwait(false);
            }

            var label = string.IsNullOrWhiteSpace(entry.DisplayName)
                ? Path.GetFileName(entry.DllPath)
                : entry.DisplayName;

            if (entry.Mode == DllInjectionMode.ExternalCbtHook)
            {
                var cbtRes = await TryInjectViaCbtHookAsync(targetPid, entry, ct).ConfigureAwait(false);
                if (cbtRes.Success)
                {
                    injected++;
                    details.Add($"[WH_CBT] 已注入 {label}");
                    continue;
                }

                // Fallback to RemoteThread when target DLL has no CBT hook export (e.g. standard ReShade64.dll).
                if (cbtRes.FallbackToRemoteThread)
                {
                    details.Add($"[WH_CBT->RemoteThread] {label} 未导出 {cbtRes.ExportTried}，自动切换为 LoadLibraryW 注入。");
                }
                else
                {
                    failed++;
                    details.Add($"[WH_CBT 失败] {label}：{cbtRes.Error}");
                    continue;
                }
            }

            var remoteRes = InjectSingleViaRemoteThread(targetPid, entry.DllPath);
            if (remoteRes.AccessDenied)
            {
                return new ProcessInjectionResult(
                    false,
                    AccessDeniedNeedsElevation: true,
                    injected,
                    entries.Count - injected,
                    details,
                    "目标《绝区零》进程处于管理员权限，需要通过管理员提权通道完成外部 DLL 注入。");
            }

            if (remoteRes.Success)
            {
                injected++;
                details.Add($"[LoadLibraryW] 已注入 {label}");
            }
            else
            {
                failed++;
                details.Add($"[LoadLibraryW 失败] {label}：{remoteRes.Error}");
            }
        }

        var ok = failed == 0;
        var summary = ok
            ? $"外部注入完成（成功 {injected}/{entries.Count}）。"
            : $"外部注入部分失败（成功 {injected}，失败 {failed}）。";
        return new ProcessInjectionResult(ok, false, injected, failed, details, summary);
    }

    private static (bool Success, bool AccessDenied, string? Error) InjectSingleViaRemoteThread(int pid, string fullDllPath)
    {
        var hProcess = OpenProcess(ProcessInjectAccess, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            return (false, err == ErrorAccessDenied, $"OpenProcess(PID={pid}) 失败（Win32={err}）");
        }

        try
        {
            var kernel32 = GetModuleHandleW("kernel32.dll");
            if (kernel32 == IntPtr.Zero)
            {
                return (false, false, "无法获取 kernel32.dll 模块句柄。");
            }

            var loadLibW = GetProcAddress(kernel32, "LoadLibraryW");
            if (loadLibW == IntPtr.Zero)
            {
                return (false, false, "无法解析 kernel32!LoadLibraryW 地址。");
            }

            // Set DLL search directory in target process so sibling dependencies in isolated folder resolve cleanly.
            var parentDir = Path.GetDirectoryName(fullDllPath);
            var setDllDirW = GetProcAddress(kernel32, "SetDllDirectoryW");
            if (!string.IsNullOrWhiteSpace(parentDir) && setDllDirW != IntPtr.Zero)
            {
                _ = CallRemoteUnicodeFunction(hProcess, setDllDirW, parentDir, timeoutMs: 3000);
            }

            var res = CallRemoteUnicodeFunction(hProcess, loadLibW, fullDllPath, timeoutMs: 10000);
            if (!string.IsNullOrWhiteSpace(parentDir) && setDllDirW != IntPtr.Zero)
            {
                // Restore default search order (empty string / null resets SetDllDirectoryW).
                _ = CallRemoteUnicodeFunction(hProcess, setDllDirW, string.Empty, timeoutMs: 2000);
            }

            if (!res.Success)
            {
                return (false, false, res.Error);
            }

            return (true, false, null);
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    private static (bool Success, uint ExitCode, string? Error) CallRemoteUnicodeFunction(
        IntPtr hProcess,
        IntPtr fnAddress,
        string argument,
        uint timeoutMs)
    {
        var bytes = Encoding.Unicode.GetBytes(argument + "\0");
        var remoteMem = VirtualAllocEx(hProcess, IntPtr.Zero, (UIntPtr)bytes.Length, MemCommit | MemReserve, PageReadWrite);
        if (remoteMem == IntPtr.Zero)
        {
            return (false, 0, $"VirtualAllocEx 失败（Win32={Marshal.GetLastWin32Error()}）");
        }

        try
        {
            if (!WriteProcessMemory(hProcess, remoteMem, bytes, (UIntPtr)bytes.Length, out _))
            {
                return (false, 0, $"WriteProcessMemory 失败（Win32={Marshal.GetLastWin32Error()}）");
            }

            var hThread = CreateRemoteThread(hProcess, IntPtr.Zero, UIntPtr.Zero, fnAddress, remoteMem, 0, out _);
            if (hThread == IntPtr.Zero)
            {
                return (false, 0, $"CreateRemoteThread 失败（Win32={Marshal.GetLastWin32Error()}）");
            }

            try
            {
                var wait = WaitForSingleObject(hThread, timeoutMs);
                if (wait != WaitObject0)
                {
                    return (false, 0, $"等待远程线程超时（wait=0x{wait:X}）");
                }

                GetExitCodeThread(hThread, out var exitCode);
                return (true, exitCode, null);
            }
            finally
            {
                CloseHandle(hThread);
            }
        }
        finally
        {
            VirtualFreeEx(hProcess, remoteMem, UIntPtr.Zero, MemRelease);
        }
    }

    private static async Task<(bool Success, bool FallbackToRemoteThread, string ExportTried, string? Error)> TryInjectViaCbtHookAsync(
        int pid,
        ExtraDllEntry entry,
        CancellationToken ct)
    {
        var exportName = string.IsNullOrWhiteSpace(entry.HookExportName) ? "CBTProc" : entry.HookExportName.Trim();
        var localMod = LoadLibraryExW(entry.DllPath, IntPtr.Zero, DontResolveDllReferences);
        if (localMod == IntPtr.Zero)
        {
            return (false, true, exportName, $"本地预检加载失败（Win32={Marshal.GetLastWin32Error()}）");
        }

        IntPtr hookProc;
        try
        {
            hookProc = GetProcAddress(localMod, exportName);
            if (hookProc == IntPtr.Zero)
            {
                return (false, true, exportName, $"目标 DLL 未导出 {exportName}");
            }
        }
        finally
        {
            FreeLibrary(localMod);
        }

        // Wait up to 8 seconds for main window thread creation.
        uint targetThreadId = 0;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 8000 && !ct.IsCancellationRequested)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                {
                    return (false, false, exportName, "目标进程已退出。");
                }

                proc.Refresh();
                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    targetThreadId = GetWindowThreadProcessId(proc.MainWindowHandle, out _);
                    if (targetThreadId != 0)
                    {
                        break;
                    }
                }
            }
            catch (ArgumentException)
            {
                return (false, false, exportName, "目标进程不存在。");
            }
            catch
            {
                // Ignore transient query errors during startup.
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        if (targetThreadId == 0)
        {
            return (false, true, exportName, "等待游戏主窗口线程超时");
        }

        var fullMod = LoadLibraryExW(entry.DllPath, IntPtr.Zero, 0);
        if (fullMod == IntPtr.Zero)
        {
            return (false, true, exportName, $"加载钩子模块失败（Win32={Marshal.GetLastWin32Error()}）");
        }

        try
        {
            var liveProc = GetProcAddress(fullMod, exportName);
            if (liveProc == IntPtr.Zero)
            {
                return (false, true, exportName, $"未找到导出函数 {exportName}");
            }

            var hHook = SetWindowsHookExW(WhCbt, liveProc, fullMod, targetThreadId);
            if (hHook == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                return (false, err == ErrorAccessDenied, exportName, $"SetWindowsHookExW 失败（Win32={err}）");
            }

            try
            {
                PostThreadMessageW(targetThreadId, WmNull, IntPtr.Zero, IntPtr.Zero);
                await Task.Delay(350, ct).ConfigureAwait(false);
                return (true, false, exportName, null);
            }
            finally
            {
                UnhookWindowsHookEx(hHook);
            }
        }
        finally
        {
            FreeLibrary(fullMod);
        }
    }
}
