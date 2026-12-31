using System.Diagnostics;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

/// <summary>
/// Out-of-process wrapper around Microsoft DirectXTex <c>texconv.exe</c> (MIT license)
/// for Tier 2 GPU-accelerated BC7 encoding, downscaling, and Mipmap chain generation.
/// Gracefully falls back to CPU (<c>-nogpu -bc x</c>) if DirectCompute adapter init fails,
/// and reports <see cref="IsAvailable"/> = false when <c>texconv.exe</c> is absent.
/// </summary>
public static class TexconvInterop
{
    private static readonly object InitLock = new();
    private static bool _initialized;
    private static string? _resolvedPath;
    private static int _gpuDirectComputeDisabled; // 0 = try GPU, 1 = skip GPU and use CPU directly

    public static bool IsAvailable => ResolveTexconvPath() is not null;

    public static string? ResolvedExecutablePath => ResolveTexconvPath();

    internal static string? ResolveTexconvPath(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return File.Exists(overridePath) ? Path.GetFullPath(overridePath) : null;
        }

        if (_initialized)
        {
            return _resolvedPath;
        }

        lock (InitLock)
        {
            if (_initialized)
            {
                return _resolvedPath;
            }

            _resolvedPath = ProbeCandidatePaths();
            _initialized = true;
            return _resolvedPath;
        }
    }

    internal static bool TryConvertToBc7Dds(
        byte[] sourceBytes,
        string sourceFileName,
        bool targetIsSrgb,
        bool sourceIsWicImage,
        int? resizeWidth,
        int? resizeHeight,
        out byte[] ddsBytes,
        out string? error,
        int timeoutMs = 30_000,
        string? texconvPathOverride = null)
    {
        ddsBytes = [];
        error = null;

        var exePath = ResolveTexconvPath(texconvPathOverride);
        if (string.IsNullOrWhiteSpace(exePath))
        {
            error = "texconv.exe not found";
            return false;
        }

        var workDir = Path.Combine(Path.GetTempPath(), "pbmm-texconv", Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(workDir, "out");
        Directory.CreateDirectory(outDir);

        try
        {
            var ext = Path.GetExtension(sourceFileName);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".dds";
            var inFile = Path.Combine(workDir, "input" + ext.ToLowerInvariant());
            File.WriteAllBytes(inFile, sourceBytes);

            var tryGpu = Volatile.Read(ref _gpuDirectComputeDisabled) == 0;
            if (RunTexconvOnce(exePath, inFile, outDir, targetIsSrgb, sourceIsWicImage, resizeWidth, resizeHeight, useGpu: tryGpu, timeoutMs, out var outFile, out var stderr))
            {
                ddsBytes = File.ReadAllBytes(outFile);
                return ddsBytes.Length >= 148;
            }

            // If GPU DirectCompute failed (e.g. headless CI / old driver), fall back to fast CPU BC7 once.
            if (tryGpu)
            {
                if (stderr.Contains("DirectCompute", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("GPU", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("adapter", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("0x887A", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Exchange(ref _gpuDirectComputeDisabled, 1);
                }

                if (RunTexconvOnce(exePath, inFile, outDir, targetIsSrgb, sourceIsWicImage, resizeWidth, resizeHeight, useGpu: false, timeoutMs, out outFile, out var cpuErr))
                {
                    ddsBytes = File.ReadAllBytes(outFile);
                    return ddsBytes.Length >= 148;
                }

                error = string.IsNullOrWhiteSpace(cpuErr) ? stderr : cpuErr;
                return false;
            }

            error = stderr;
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private static bool RunTexconvOnce(
        string exePath,
        string inFile,
        string outDir,
        bool targetIsSrgb,
        bool sourceIsWicImage,
        int? resizeWidth,
        int? resizeHeight,
        bool useGpu,
        int timeoutMs,
        out string outFile,
        out string diagnostics)
    {
        outFile = Path.Combine(outDir, "input.dds");
        diagnostics = string.Empty;

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = outDir
        };

        psi.ArgumentList.Add("-nologo");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-dx10");
        psi.ArgumentList.Add("-sepalpha");
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(targetIsSrgb ? "BC7_UNORM_SRGB" : "BC7_UNORM");

        if (targetIsSrgb)
        {
            if (sourceIsWicImage)
            {
                // Treat raw WIC PNG/TGA pixel values as sRGB without double-gamma.
                psi.ArgumentList.Add("-srgbi");
            }
        }
        else
        {
            // Preserve exact linear pixel values (NormalMap / LightMap / MaterialMap / FXMask).
            psi.ArgumentList.Add("--ignore-srgb");
        }

        if (resizeWidth is > 0 && resizeHeight is > 0)
        {
            psi.ArgumentList.Add("-w");
            psi.ArgumentList.Add(resizeWidth.Value.ToString());
            psi.ArgumentList.Add("-h");
            psi.ArgumentList.Add(resizeHeight.Value.ToString());
            psi.ArgumentList.Add("-if");
            psi.ArgumentList.Add("CUBIC");
        }

        if (useGpu)
        {
            psi.ArgumentList.Add("-gpu");
            psi.ArgumentList.Add("0");
        }
        else
        {
            psi.ArgumentList.Add("-nogpu");
            psi.ArgumentList.Add("-bc");
            psi.ArgumentList.Add("x");
        }

        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outDir);
        psi.ArgumentList.Add(inFile);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            diagnostics = "Failed to start texconv.exe";
            return false;
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            diagnostics = $"texconv.exe timed out after {timeoutMs}ms";
            return false;
        }

        var stderr = stderrTask.GetAwaiter().GetResult();
        var stdout = stdoutTask.GetAwaiter().GetResult();
        if (proc.ExitCode != 0 || !File.Exists(outFile))
        {
            diagnostics = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
            return false;
        }

        return true;
    }

    private static string? ProbeCandidatePaths()
    {
        var env = Environment.GetEnvironmentVariable("PBMM_TEXCONV_PATH");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env.Trim()))
        {
            return Path.GetFullPath(env.Trim());
        }

        foreach (var dir in EnumerateCandidateDirectories())
        {
            var candidate = Path.Combine(dir, "texconv.exe");
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static IEnumerable<string> EnumerateCandidateDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seeds = new[]
        {
            AppContext.BaseDirectory,
            Environment.CurrentDirectory
        };

        foreach (var seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed)) continue;
            if (seen.Add(seed)) yield return seed;
            var rt = Path.Combine(seed, "runtime");
            if (seen.Add(rt)) yield return rt;
            var tools = Path.Combine(seed, "tools");
            if (seen.Add(tools)) yield return tools;

            var cur = new DirectoryInfo(seed);
            for (var depth = 0; depth < 7 && cur is not null; depth++, cur = cur.Parent)
            {
                var pubRt = Path.Combine(cur.FullName, "publish", "runtime");
                if (seen.Add(pubRt)) yield return pubRt;
                var localRt = Path.Combine(cur.FullName, "runtime");
                if (seen.Add(localRt)) yield return localRt;
            }
        }
    }
}
