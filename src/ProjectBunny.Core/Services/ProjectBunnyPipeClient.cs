using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class ProjectBunnyPipeClient
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint PipeReadModeMessage = 0x00000002;
    private const int ErrorPipeBusy = 231;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint serverProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetNamedPipeHandleState(
        IntPtr hNamedPipe,
        ref uint lpMode,
        IntPtr lpMaxCollectionCount,
        IntPtr lpCollectDataTimeout);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        IntPtr hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekNamedPipe(
        IntPtr hNamedPipe,
        IntPtr lpBuffer,
        uint nBufferSize,
        IntPtr lpBytesRead,
        out uint lpTotalBytesAvail,
        IntPtr lpBytesLeftThisMessage);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        IntPtr hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public PipeStatusInfo QueryStatus(int pid, string expectedExecutablePath)
    {
        try
        {
            var pipe = OpenValidatedPipe(pid, TimeSpan.FromMilliseconds(800));
            try
            {
                using var doc = SendRequest(pipe, "STATUS", TimeSpan.FromSeconds(3));
                var root = doc.RootElement;
                var exe = root.TryGetProperty("exe", out var exeProp) ? exeProp.GetString() : null;
                var busy = root.TryGetProperty("reload_busy", out var busyProp) && busyProp.ValueKind == JsonValueKind.True;
                var reloadResult = root.TryGetProperty("reload_result", out var rrProp) ? rrProp.GetString() : null;

                if (string.IsNullOrWhiteSpace(exe) || !PathsEqual(exe, expectedExecutablePath))
                {
                    return new PipeStatusInfo(false, exe, busy, reloadResult, "正在运行的是另一个游戏目录。");
                }

                bool? liveNativePalette = null;
                bool? liveCaptureReady = null;
                try
                {
                    using var gatesDoc = SendRequest(pipe, "STAGE_GATES", TimeSpan.FromMilliseconds(2500));
                    if (gatesDoc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in items.EnumerateArray())
                        {
                            if (!item.TryGetProperty("key", out var keyProp) || !item.TryGetProperty("effective", out var effProp))
                            {
                                continue;
                            }

                            var key = keyProp.GetString();
                            var eff = effProp.ValueKind == JsonValueKind.True;
                            if (string.Equals(key, "descriptor_native_palette_views", StringComparison.OrdinalIgnoreCase))
                            {
                                liveNativePalette = eff;
                            }
                            else if (string.Equals(key, "descriptor_history", StringComparison.OrdinalIgnoreCase))
                            {
                                liveCaptureReady = eff;
                            }
                        }
                    }
                }
                catch
                {
                    // Older d3d12.dll builds may not expose STAGE_GATES; ignore non-fatally.
                }

                return new PipeStatusInfo(true, exe, busy, reloadResult, null, liveNativePalette, liveCaptureReady);
            }
            finally
            {
                CloseHandle(pipe);
            }
        }
        catch (Exception ex)
        {
            return new PipeStatusInfo(false, null, false, null, ex.Message);
        }
    }

    public PipeStatusInfo ReloadGame(int pid, string expectedExecutablePath)
    {
        var pipe = OpenValidatedPipe(pid, TimeSpan.FromSeconds(1));
        try
        {
            using (var previous = SendRequest(pipe, "STATUS", TimeSpan.FromSeconds(3)))
            {
                var root = previous.RootElement;
                var exe = root.TryGetProperty("exe", out var exeProp) ? exeProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(exe) || !PathsEqual(exe, expectedExecutablePath))
                {
                    throw new InvalidOperationException("正在运行的是另一个游戏目录。");
                }
                if (root.TryGetProperty("reload_busy", out var busyProp) && busyProp.ValueKind == JsonValueKind.True)
                {
                    throw new InvalidOperationException("游戏正在处理另一项重载。");
                }
            }

            using var status = SendRequest(pipe, "KEY\treload_config\ttap\t0\t0", TimeSpan.FromSeconds(30));
            var statusRoot = status.RootElement;
            var isBusy = statusRoot.TryGetProperty("reload_busy", out var b) && b.ValueKind == JsonValueKind.True;
            var result = statusRoot.TryGetProperty("reload_result", out var r) ? r.GetString() : null;
            var exePath = statusRoot.TryGetProperty("exe", out var e) ? e.GetString() : expectedExecutablePath;

            if (isBusy || !string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Project Bunny 没有确认此次重载成功。");
            }

            return new PipeStatusInfo(true, exePath, false, result, null);
        }
        finally
        {
            CloseHandle(pipe);
        }
    }

    public FrameCaptureResult CaptureFrame(
        int pid,
        string expectedExecutablePath,
        bool metadataOnly = false,
        int timeoutSeconds = 60)
    {
        var gameDir = Path.GetDirectoryName(expectedExecutablePath) ?? string.Empty;
        var existingCaptureDirs = SnapshotFrameAnalysisDirs(gameDir);
        var pipe = OpenValidatedPipe(pid, TimeSpan.FromSeconds(5));
        try
        {
            using (var initStatus = SendRequest(pipe, "STATUS", TimeSpan.FromSeconds(5)))
            {
                var root = initStatus.RootElement;
                var exe = root.TryGetProperty("exe", out var exeProp) ? exeProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(exe) || !PathsEqual(exe, expectedExecutablePath))
                {
                    return new FrameCaptureResult(false, "error", null, null, metadataOnly, pid, "正在运行的是另一个游戏目录。");
                }
            }

            try
            {
                using var gatesDoc = SendRequest(pipe, "STAGE_GATES", TimeSpan.FromSeconds(3));
                if (gatesDoc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        if (item.TryGetProperty("key", out var k)
                            && string.Equals(k.GetString(), "descriptor_history", StringComparison.OrdinalIgnoreCase)
                            && item.TryGetProperty("effective", out var eff)
                            && eff.ValueKind != JsonValueKind.True)
                        {
                            return new FrameCaptureResult(
                                false,
                                "gate_blocked",
                                null,
                                null,
                                metadataOnly,
                                pid,
                                "当前游戏进程未启用描述符追踪（descriptor_native_palette_views = 1 在冷启动时生效，无法热重载关闭）。请先执行 `pbmm capture-mode on --json` 并请用户重启游戏后再抓帧。");
                        }
                    }
                }
            }
            catch
            {
                // Older DLL without STAGE_GATES: proceed and let the capture command decide.
            }

            using (var huntDoc = SendRequest(pipe, "HUNTING", TimeSpan.FromSeconds(5)))
            {
                var huntEnabled = huntDoc.RootElement.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
                if (!huntEnabled)
                {
                    using var toggleDoc = SendRequest(pipe, "KEY\ttoggle_hunting\ttap\t0\t0", TimeSpan.FromSeconds(20));
                    if (toggleDoc.RootElement.TryGetProperty("error", out var toggleErr))
                    {
                        return new FrameCaptureResult(false, "error", null, null, metadataOnly, pid,
                            $"自动开启 Hunting 失败：{toggleErr.GetString()}");
                    }
                    Thread.Sleep(350);
                }
            }

            var sw = Stopwatch.StartNew();
            var deadline = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 300));
            var command = metadataOnly ? "FRAME_METADATA" : "KEY\tanalyse_frame\ttap\t0\t0";
            string? triggeredPath = null;
            var triggerTimeout = TimeSpan.FromSeconds(Math.Min(45, deadline.TotalSeconds));
            try
            {
                using var capDoc = SendRequest(pipe, command, triggerTimeout);
                var root = capDoc.RootElement;
                if (root.TryGetProperty("error", out var errProp))
                {
                    return new FrameCaptureResult(false, "error", null, null, metadataOnly, pid,
                        errProp.GetString() ?? "触发抓帧失败。");
                }
                if (root.TryGetProperty("frame_analysis_path", out var pProp))
                {
                    triggeredPath = pProp.GetString();
                }
            }
            catch (TimeoutException)
            {
                // Heavy scenes/4K dumps can stall the render thread past triggerTimeout; keep polling disk & pipe until deadline.
                CloseHandle(pipe);
                pipe = IntPtr.Zero;
            }
            catch (IOException)
            {
                CloseHandle(pipe);
                pipe = IntPtr.Zero;
            }

            while (sw.Elapsed < deadline)
            {
                Thread.Sleep(350);

                var candidatePath = triggeredPath;
                var active = false;

                try
                {
                    if (pipe == IntPtr.Zero)
                    {
                        pipe = OpenValidatedPipe(pid, TimeSpan.FromMilliseconds(500));
                    }

                    using var poll = SendRequest(pipe, "STATUS", TimeSpan.FromSeconds(4));
                    var root = poll.RootElement;
                    active = root.TryGetProperty("frame_analysis_active", out var act) && act.ValueKind == JsonValueKind.True;
                    var path = root.TryGetProperty("frame_analysis_path", out var p) ? p.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        triggeredPath = path;
                        candidatePath = path;
                    }
                }
                catch (TimeoutException)
                {
                    // Game is still busy writing dump files; reset pipe handle and fall back to disk probe.
                    if (pipe != IntPtr.Zero)
                    {
                        CloseHandle(pipe);
                        pipe = IntPtr.Zero;
                    }
                }
                catch (IOException)
                {
                    if (pipe != IntPtr.Zero)
                    {
                        CloseHandle(pipe);
                        pipe = IntPtr.Zero;
                    }
                }

                // Also probe disk directly for a newly created FrameAnalysis-* directory so pipe stalls never hide completion.
                if (string.IsNullOrWhiteSpace(candidatePath))
                {
                    candidatePath = FindNewestFrameAnalysisDir(gameDir, existingCaptureDirs);
                    if (!string.IsNullOrWhiteSpace(candidatePath))
                    {
                        triggeredPath = candidatePath;
                    }
                }

                if (active || string.IsNullOrWhiteSpace(candidatePath))
                {
                    continue;
                }

                var manifestPath = Path.Combine(candidatePath, "log.jsonl");
                if (!File.Exists(manifestPath))
                {
                    continue;
                }

                var captureId = Path.GetFileName(candidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var (done, cancelled) = CheckFrameAnalysisManifest(manifestPath);
                if (cancelled)
                {
                    return new FrameCaptureResult(false, "cancelled", captureId, candidatePath, metadataOnly, pid, "抓帧已取消。");
                }
                if (done)
                {
                    return new FrameCaptureResult(true, "ready", captureId, candidatePath, metadataOnly, pid, $"抓帧完成：{candidatePath}");
                }
            }

            return new FrameCaptureResult(false, "timeout", null, triggeredPath, metadataOnly, pid,
                $"等待抓帧完成超时（{timeoutSeconds}s），若游戏仍在写入 FrameAnalysis 目录，请稍候片刻后直接点击「导入已有 FrameAnalysis 目录」。");
        }
        finally
        {
            if (pipe != IntPtr.Zero)
            {
                CloseHandle(pipe);
            }
        }
    }

    private static HashSet<string> SnapshotFrameAnalysisDirs(string gameDir)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return set;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(gameDir, "FrameAnalysis-*"))
            {
                set.Add(Path.GetFullPath(dir));
            }
        }
        catch { }
        return set;
    }

    private static string? FindNewestFrameAnalysisDir(string gameDir, HashSet<string> baselineDirs)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return null;
        try
        {
            return Directory.EnumerateDirectories(gameDir, "FrameAnalysis-*")
                .Select(Path.GetFullPath)
                .Where(d => !baselineDirs.Contains(d))
                .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static (bool Complete, bool Cancelled) CheckFrameAnalysisManifest(string manifestPath)
    {
        try
        {
            using var fs = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (line.Contains("\"FrameAnalysisComplete\"", StringComparison.Ordinal))
                {
                    return (true, false);
                }
                if (line.Contains("\"McpCaptureCancelled\"", StringComparison.Ordinal))
                {
                    return (false, true);
                }
            }
        }
        catch
        {
            // File may still be flushing; retry on next poll.
        }
        return (false, false);
    }

    private static IntPtr OpenValidatedPipe(int pid, TimeSpan waitTimeout)
    {
        var pipeName = $@"\\.\pipe\ProjectBunny-DX12-{pid}";
        var sw = Stopwatch.StartNew();
        IntPtr handle;
        while (true)
        {
            handle = CreateFileW(pipeName, GenericRead | GenericWrite, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle != new IntPtr(-1))
            {
                break;
            }

            var err = Marshal.GetLastWin32Error();
            if (err != ErrorPipeBusy || sw.Elapsed >= waitTimeout)
            {
                throw new IOException("当前游戏的 Project Bunny 热重载接口不可用。");
            }

            Thread.Sleep(25);
        }

        try
        {
            if (!GetNamedPipeServerProcessId(handle, out var serverPid) || serverPid != (uint)pid)
            {
                throw new IOException("无法验证热重载接口对应的游戏进程。");
            }

            var mode = PipeReadModeMessage;
            if (!SetNamedPipeHandleState(handle, ref mode, IntPtr.Zero, IntPtr.Zero))
            {
                throw new IOException("无法连接 Project Bunny 热重载接口。");
            }

            return handle;
        }
        catch
        {
            CloseHandle(handle);
            throw;
        }
    }

    private static JsonDocument SendRequest(IntPtr pipe, string payload, TimeSpan timeout)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        if (!WriteFile(pipe, bytes, (uint)bytes.Length, out var written, IntPtr.Zero) || written != bytes.Length)
        {
            throw new IOException("向 Project Bunny 发送请求失败。");
        }

        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (!PeekNamedPipe(pipe, IntPtr.Zero, 0, IntPtr.Zero, out var available, IntPtr.Zero))
            {
                throw new IOException("游戏在返回热重载状态前断开了连接。");
            }

            if (available > 0)
            {
                break;
            }

            if (sw.Elapsed >= timeout)
            {
                throw new TimeoutException("游戏未在规定时间内返回热重载状态。");
            }

            Thread.Sleep(20);
        }

        var buffer = new byte[65536];
        if (!ReadFile(pipe, buffer, (uint)buffer.Length, out var read, IntPtr.Zero))
        {
            throw new IOException("读取 Project Bunny 重载状态失败。");
        }

        var doc = JsonDocument.Parse(buffer.AsMemory(0, (int)read));
        if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.TryGetProperty("error", out _))
        {
            doc.Dispose();
            throw new IOException("Project Bunny 拒绝了热重载请求。");
        }

        return doc;
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd('\\'),
                Path.GetFullPath(b).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}
