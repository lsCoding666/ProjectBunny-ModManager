using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ProjectBunny.Core.Services;

public sealed record InstalledSkillInfo(
    string Name,
    string Description,
    string InstallPath,
    int FileCount,
    DateTimeOffset LastModified,
    bool IsBundled,
    bool MatchesBundled,
    bool IsSymlinkOrJunction);

public sealed record BundledSkillInfo(
    string Name,
    string Description,
    string SourcePath,
    int FileCount,
    bool IsInstalled,
    bool IsUpToDate,
    string TargetInstallPath);

public sealed record SkillOperationResult(
    bool Success,
    string Message,
    string? SkillName = null,
    string? TargetPath = null);

public sealed class SkillInstallerService
{
    public const string DefaultBundledSkillName = "port-dx12-mods";

    private static readonly Regex SafeSkillNameRegex = new(@"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$", RegexOptions.Compiled);

    private readonly string _skillsRoot;
    private readonly string _bundledSkillsRoot;

    public SkillInstallerService(string? customSkillsRoot = null, string? customBundledSkillsRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(customSkillsRoot))
        {
            _skillsRoot = Path.GetFullPath(customSkillsRoot);
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _skillsRoot = Path.Combine(home, ".agents", "skills");
        }

        _bundledSkillsRoot = !string.IsNullOrWhiteSpace(customBundledSkillsRoot)
            ? Path.GetFullPath(customBundledSkillsRoot)
            : Path.Combine(AppContext.BaseDirectory, "bundled-skills");
    }

    public string SkillsRoot => _skillsRoot;
    public string BundledSkillsRoot => _bundledSkillsRoot;

    public IReadOnlyList<BundledSkillInfo> ListBundledSkills()
    {
        if (!Directory.Exists(_bundledSkillsRoot))
        {
            return [];
        }

        var result = new List<BundledSkillInfo>();
        foreach (var dir in Directory.GetDirectories(_bundledSkillsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var skillMd = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(skillMd)) continue;

            var (name, desc) = ParseSkillFrontmatter(File.ReadAllText(skillMd), Path.GetFileName(dir));
            var targetDir = Path.Combine(_skillsRoot, name);
            var isInstalled = Directory.Exists(targetDir) && File.Exists(Path.Combine(targetDir, "SKILL.md"));
            var isUpToDate = isInstalled && ComputeSkillFingerprint(dir) == ComputeSkillFingerprint(targetDir);
            var fileCount = EnumerateCleanFiles(dir).Count();

            result.Add(new BundledSkillInfo(name, desc, dir, fileCount, isInstalled, isUpToDate, targetDir));
        }

        return result;
    }

    public IReadOnlyList<InstalledSkillInfo> ListInstalledSkills()
    {
        if (!Directory.Exists(_skillsRoot))
        {
            return [];
        }

        var bundledFingerprints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(_bundledSkillsRoot))
        {
            foreach (var bdir in Directory.GetDirectories(_bundledSkillsRoot))
            {
                var bmd = Path.Combine(bdir, "SKILL.md");
                if (!File.Exists(bmd)) continue;
                var (bName, _) = ParseSkillFrontmatter(File.ReadAllText(bmd), Path.GetFileName(bdir));
                bundledFingerprints[bName] = ComputeSkillFingerprint(bdir);
            }
        }

        var list = new List<InstalledSkillInfo>();
        foreach (var dir in Directory.GetDirectories(_skillsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var skillMd = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(skillMd)) continue;

            var di = new DirectoryInfo(dir);
            var isLink = di.Attributes.HasFlag(FileAttributes.ReparsePoint);
            var (name, desc) = ParseSkillFrontmatter(File.ReadAllText(skillMd), di.Name);
            var files = EnumerateCleanFiles(dir).ToList();
            var lastMod = files.Count > 0
                ? files.Max(f => new DateTimeOffset(File.GetLastWriteTimeUtc(f)).ToLocalTime())
                : new DateTimeOffset(di.LastWriteTimeUtc).ToLocalTime();

            var isBundled = bundledFingerprints.TryGetValue(name, out var bundledFp);
            var matchesBundled = isBundled && ComputeSkillFingerprint(dir) == bundledFp;

            list.Add(new InstalledSkillInfo(
                name,
                desc,
                dir,
                files.Count,
                lastMod,
                isBundled,
                matchesBundled,
                isLink));
        }

        return list;
    }

    public SkillOperationResult InstallBundledSkill(string skillName = DefaultBundledSkillName, bool overwrite = true)
    {
        var bundled = ListBundledSkills()
            .FirstOrDefault(b => b.Name.Equals(skillName, StringComparison.OrdinalIgnoreCase));

        if (bundled is null)
        {
            return new SkillOperationResult(false, $"找不到内置 Skill「{skillName}」（查找目录：{_bundledSkillsRoot}）。");
        }

        return InstallSkillFromDirectory(bundled.SourcePath, overwrite, refreshLauncherCmd: true);
    }

    public SkillOperationResult InstallSkillFromSource(string sourcePath, bool overwrite = true)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return new SkillOperationResult(false, "请指定要安装的 Skill 目录或 .zip 文件。");
        }

        var full = Path.GetFullPath(sourcePath.Trim());
        if (Directory.Exists(full))
        {
            return InstallSkillFromDirectory(full, overwrite, refreshLauncherCmd: false);
        }

        if (File.Exists(full) && Path.GetExtension(full).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return InstallSkillFromZip(full, overwrite);
        }

        return new SkillOperationResult(false, $"找不到有效的 Skill 目录或 .zip 包：{full}");
    }

    public SkillOperationResult InstallSkillFromDirectory(string sourceDirectory, bool overwrite = true, bool refreshLauncherCmd = false)
    {
        var fullSource = Path.GetFullPath(sourceDirectory);
        var skillMdPath = Path.Combine(fullSource, "SKILL.md");
        if (!File.Exists(skillMdPath))
        {
            // Support single wrapper folder containing SKILL.md.
            var subDirs = Directory.GetDirectories(fullSource);
            if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "SKILL.md")))
            {
                fullSource = subDirs[0];
                skillMdPath = Path.Combine(fullSource, "SKILL.md");
            }
            else
            {
                return new SkillOperationResult(false, $"目录内找不到 SKILL.md：{fullSource}");
            }
        }

        var (skillName, _) = ParseSkillFrontmatter(File.ReadAllText(skillMdPath), Path.GetFileName(fullSource));
        if (!SafeSkillNameRegex.IsMatch(skillName))
        {
            return new SkillOperationResult(false, $"Skill 名称不合法：{skillName}（仅支持字母、数字、点、下划线和连字符）。");
        }

        Directory.CreateDirectory(_skillsRoot);
        var targetDir = Path.Combine(_skillsRoot, skillName);

        if (string.Equals(fullSource.TrimEnd('\\'), targetDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return new SkillOperationResult(true, $"Skill「{skillName}」已位于目标目录：{targetDir}", skillName, targetDir);
        }

        if (Directory.Exists(targetDir) && !overwrite)
        {
            return new SkillOperationResult(false, $"Skill「{skillName}」已存在于 {targetDir}，如需覆盖请允许更新。");
        }

        var stageDir = Path.Combine(_skillsRoot, $".install-{skillName}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);
        try
        {
            foreach (var file in EnumerateCleanFiles(fullSource))
            {
                var rel = Path.GetRelativePath(fullSource, file);
                var dest = Path.Combine(stageDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
            }

            if (refreshLauncherCmd)
            {
                TryRefreshInstalledLauncherCmd(stageDir);
            }

            SwapDirectoryAtomically(stageDir, targetDir);
            return new SkillOperationResult(true, $"已将 Skill「{skillName}」安装到：{targetDir}", skillName, targetDir);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SkillOperationResult(false, $"写入 Skill 目录被拒绝访问：{ex.Message} 请确认以管理员身份运行管理器，或关闭占用该目录的程序后重试。");
        }
        catch (IOException ex)
        {
            return new SkillOperationResult(false, $"写入 Skill 目录失败（可能有文件被占用）：{ex.Message}");
        }
        finally
        {
            if (Directory.Exists(stageDir))
            {
                try
                {
                    ClearReadOnlyAttributes(stageDir);
                    Directory.Delete(stageDir, recursive: true);
                }
                catch
                {
                    // Ignore best-effort staging cleanup errors.
                }
            }
        }
    }

    public SkillOperationResult InstallSkillFromZip(string zipPath, bool overwrite = true)
    {
        var tempExtract = Path.Combine(Path.GetTempPath(), $"pbmm-skill-zip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempExtract);
        try
        {
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                    if (unixMode == 0xA000)
                    {
                        return new SkillOperationResult(false, "Skill 压缩包不能包含符号链接。");
                    }

                    if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                    {
                        continue;
                    }

                    var safeRel = D3dxIniParser.ValidateMemberPath(entry.FullName);
                    if (IsIgnoredRelativePath(safeRel)) continue;

                    var dest = Path.Combine(tempExtract, safeRel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                }
            }

            return InstallSkillFromDirectory(tempExtract, overwrite, refreshLauncherCmd: false);
        }
        catch (Exception ex)
        {
            return new SkillOperationResult(false, $"解析 Skill 压缩包失败：{ex.Message}");
        }
        finally
        {
            if (Directory.Exists(tempExtract))
            {
                Directory.Delete(tempExtract, recursive: true);
            }
        }
    }

    public SkillOperationResult ExportSkillToZip(string skillName, string outputZipPath)
    {
        if (!SafeSkillNameRegex.IsMatch(skillName))
        {
            return new SkillOperationResult(false, $"无效的 Skill 名称：{skillName}");
        }

        var sourceDir = Path.GetFullPath(Path.Combine(_skillsRoot, skillName));
        if (!IsInsideRoot(_skillsRoot, sourceDir) || !Directory.Exists(sourceDir))
        {
            return new SkillOperationResult(false, $"未找到已安装的 Skill：{skillName}");
        }

        var outFull = Path.GetFullPath(outputZipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outFull)!);
        if (File.Exists(outFull)) File.Delete(outFull);

        using (var archive = ZipFile.Open(outFull, ZipArchiveMode.Create))
        {
            foreach (var file in EnumerateCleanFiles(sourceDir))
            {
                var rel = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
                archive.CreateEntryFromFile(file, $"{skillName}/{rel}", CompressionLevel.Optimal);
            }
        }

        return new SkillOperationResult(true, $"已导出 Skill「{skillName}」至：{outFull}", skillName, outFull);
    }

    public SkillOperationResult UninstallSkill(string skillName)
    {
        if (!SafeSkillNameRegex.IsMatch(skillName))
        {
            return new SkillOperationResult(false, $"无效的 Skill 名称：{skillName}");
        }

        var targetDir = Path.GetFullPath(Path.Combine(_skillsRoot, skillName));
        if (!IsInsideRoot(_skillsRoot, targetDir) || !Directory.Exists(targetDir))
        {
            return new SkillOperationResult(false, $"未找到已安装的 Skill：{skillName}");
        }

        var di = new DirectoryInfo(targetDir);
        if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            Directory.Delete(targetDir, recursive: false);
        }
        else
        {
            Directory.Delete(targetDir, recursive: true);
        }

        return new SkillOperationResult(true, $"已从 ~/.agents/skills 卸载 Skill「{skillName}」。", skillName, targetDir);
    }

    public static (string Name, string Description) ParseSkillFrontmatter(string markdown, string fallbackName)
    {
        var name = fallbackName;
        var description = string.Empty;

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return (name, description);
        }

        var descBuilder = new StringBuilder();
        var readingDesc = false;

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim() == "---") break;

            if (readingDesc && (line.StartsWith(' ') || line.StartsWith('\t')))
            {
                if (descBuilder.Length > 0) descBuilder.Append(' ');
                descBuilder.Append(line.Trim());
                continue;
            }

            readingDesc = false;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;

            var key = line[..colon].Trim().ToLowerInvariant();
            var val = line[(colon + 1)..].Trim().Trim('"', '\'');

            if (key == "name" && !string.IsNullOrWhiteSpace(val))
            {
                name = val;
            }
            else if (key == "description")
            {
                if (val is ">" or "|" or ">-" or "|-")
                {
                    readingDesc = true;
                }
                else
                {
                    descBuilder.Clear();
                    descBuilder.Append(val);
                    readingDesc = true;
                }
            }
        }

        description = descBuilder.ToString().Trim();
        return (name, description);
    }

    private static void TryRefreshInstalledLauncherCmd(string skillDir)
    {
        var cmdPath = Path.Combine(skillDir, "scripts", "mod_manager", "启动管理器.cmd");
        var appExe = Path.Combine(AppContext.BaseDirectory, "ProjectBunnyModManager.exe");
        if (!File.Exists(cmdPath) || !File.Exists(appExe))
        {
            return;
        }

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);
        var content = string.Join("\r\n",
        [
            "@echo off",
            "setlocal",
            $"set \"APP_EXE={appExe}\"",
            "",
            "if not exist \"%APP_EXE%\" (",
            "    echo [错误] 找不到新版 Project Bunny DX12 Mod 管理器：",
            "    echo        %APP_EXE%",
            "    echo 请检查发布目录是否存在，或重新编译发布。",
            "    pause",
            "    exit /b 1",
            ")",
            "",
            "start \"\" \"%APP_EXE%\" %*",
            "if errorlevel 1 (",
            "    echo [错误] 启动 Project Bunny DX12 Mod 管理器失败（错误码 %errorlevel%）。",
            "    pause",
            "    exit /b %errorlevel%",
            ")",
            "exit /b 0",
            ""
        ]);
        File.WriteAllText(cmdPath, content, gbk);
    }

    private static void SwapDirectoryAtomically(string stageDir, string targetDir)
    {
        string? backupDir = null;
        if (Directory.Exists(targetDir))
        {
            var di = new DirectoryInfo(targetDir);
            if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Directory.Delete(targetDir, recursive: false);
            }
            else
            {
                backupDir = targetDir + ".bak-" + Guid.NewGuid().ToString("N");
                try
                {
                    MoveDirectoryWithRetry(targetDir, backupDir);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // On Windows, Directory.Move fails with Access Denied / Sharing Violation when Explorer,
                    // an IDE file watcher, AV scanner, or a terminal holds an open handle inside targetDir.
                    // Fall back to in-place file synchronization so installation still succeeds cleanly.
                    SyncDirectoryInPlace(stageDir, targetDir);
                    return;
                }
            }
        }

        try
        {
            MoveDirectoryWithRetry(stageDir, targetDir);
            TryDeleteDirectoryBestEffort(backupDir);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Restore the previous target directory before falling back to in-place copy.
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
            {
                try
                {
                    MoveDirectoryWithRetry(backupDir, targetDir);
                }
                catch
                {
                    // If restore fails, SyncDirectoryInPlace below will recreate targetDir from stageDir.
                }
            }

            // On Windows, AV real-time scanners / indexers / IDE watchers often hold a temporary handle
            // inside stageDir right after files are copied, causing Directory.Move(stageDir, targetDir)
            // to throw IOException ("Access to the path is denied"). In-place copy only needs read access
            // on stageDir and succeeds cleanly in that case.
            SyncDirectoryInPlace(stageDir, targetDir);
            TryDeleteDirectoryBestEffort(backupDir);
        }
    }

    private static void MoveDirectoryWithRetry(string sourceDir, string destinationDir, int maxAttempts = 5)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(sourceDir, destinationDir);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is UnauthorizedAccessException or IOException)
            {
                Thread.Sleep(attempt * 60);
            }
        }
    }

    private static void TryDeleteDirectoryBestEffort(string? dir)
    {
        if (dir is null || !Directory.Exists(dir))
        {
            return;
        }

        try
        {
            ClearReadOnlyAttributes(dir);
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup; do not fail a completed install due to a late scanner lock.
        }
    }

    private static void SyncDirectoryInPlace(string stageDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        var stagedRelFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var srcFile in Directory.EnumerateFiles(stageDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(stageDir, srcFile);
            stagedRelFiles.Add(rel);
            var destFile = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
            if (File.Exists(destFile))
            {
                var attrs = File.GetAttributes(destFile);
                if (attrs.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(destFile, attrs & ~FileAttributes.ReadOnly);
                }
            }
            File.Copy(srcFile, destFile, overwrite: true);
        }

        // Remove stale files that no longer exist in the staged skill (skipping __pycache__).
        foreach (var existingFile in EnumerateCleanFiles(targetDir).ToList())
        {
            var rel = Path.GetRelativePath(targetDir, existingFile);
            if (!stagedRelFiles.Contains(rel))
            {
                try
                {
                    var attrs = File.GetAttributes(existingFile);
                    if (attrs.HasFlag(FileAttributes.ReadOnly))
                    {
                        File.SetAttributes(existingFile, attrs & ~FileAttributes.ReadOnly);
                    }
                    File.Delete(existingFile);
                }
                catch
                {
                    // Best-effort cleanup of stale file.
                }
            }
        }
    }

    private static void ClearReadOnlyAttributes(string rootDir)
    {
        foreach (var file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                var attrs = File.GetAttributes(file);
                if (attrs.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
            }
            catch
            {
            }
        }
    }

    private static string ComputeSkillFingerprint(string dir)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in EnumerateCleanFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var rel = Path.GetRelativePath(dir, file).Replace('\\', '/').ToLowerInvariant();
            if (rel.EndsWith("启动管理器.cmd", StringComparison.OrdinalIgnoreCase)) continue;

            sha.AppendData(Encoding.UTF8.GetBytes(rel + "\n"));
            sha.AppendData(SHA256.HashData(File.ReadAllBytes(file)));
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static IEnumerable<string> EnumerateCleanFiles(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!IsIgnoredRelativePath(rel))
            {
                yield return file;
            }
        }
    }

    private static bool IsIgnoredRelativePath(string relPosix)
    {
        var parts = relPosix.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(p => p.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)
            || p.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsInsideRoot(string root, string candidate)
    {
        var normRoot = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        var normCandidate = Path.GetFullPath(candidate);
        return normCandidate.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase);
    }
}
