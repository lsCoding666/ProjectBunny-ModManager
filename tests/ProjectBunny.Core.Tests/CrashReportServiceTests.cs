using System.Text;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class CrashReportServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "pbmm-crash-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public CrashReportServiceTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failures.
        }
    }

    [Fact]
    public void SanitizeText_MasksUserAndGamePaths()
    {
        var input = @"Fault in D:\Games\ZenlessZoneZero Game\d3d12.dll while reading C:\Users\Alice\AppData\Local\Temp\crash.dmp";
        var sanitized = CrashReportService.SanitizeText(
            input,
            gameDirectory: @"D:\Games\ZenlessZoneZero Game",
            userProfile: @"C:\Users\Alice");

        Assert.DoesNotContain("Alice", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"D:\Games\ZenlessZoneZero Game", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"<GAME_DIR>\d3d12.dll", sanitized);
        Assert.Contains(@"<USER>\AppData\Local\Temp\crash.dmp", sanitized);
    }

    [Fact]
    public void ReadFileTailUtf8_ReadsOnlyTailAndSkipsPartialFirstLine()
    {
        var logPath = Path.Combine(_tempRoot, "big.log");
        var sb = new StringBuilder();
        for (var i = 0; i < 4000; i++)
        {
            sb.Append($"[12:00:00.{i:D3}] Line {i:D5} padding-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\n");
        }
        File.WriteAllText(logPath, sb.ToString(), Encoding.UTF8);

        var tail = CrashReportService.ReadFileTailUtf8(logPath, maxBytes: 2048);

        Assert.True(Encoding.UTF8.GetByteCount(tail) <= 2048);
        Assert.Contains("Line 03999", tail);
        Assert.DoesNotContain("Line 00001", tail);
        Assert.StartsWith("[12:00:00.", tail);
    }

    [Fact]
    public void FoldDuplicateLines_CollapsesTimestampedRepeatsAndCapsCount()
    {
        var lines = new List<string>
        {
            "[12:00:01.001] Init OK",
            "[12:00:01.002] DX12BufferCaptureSkip: slot 0",
            "[12:00:01.003] DX12BufferCaptureSkip: slot 0",
            "[12:00:01.004] DX12BufferCaptureSkip: slot 0",
            "[12:00:02.000] ERROR: Device removed 0x887A0005"
        };

        var folded = CrashReportService.FoldDuplicateLines(lines, maxOutputLines: 10);

        Assert.Equal(3, folded.Count);
        Assert.Equal("[12:00:01.001] Init OK", folded[0]);
        Assert.Equal("[12:00:01.002] DX12BufferCaptureSkip: slot 0  (x3)", folded[1]);
        Assert.Equal("[12:00:02.000] ERROR: Device removed 0x887A0005", folded[2]);
    }

    [Fact]
    public void ParseWindowsEvent1000Xml_FindsMatchingZzzCrashAndIgnoresStale()
    {
        var sessionStart = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        var xml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <EventID>1000</EventID>
                <TimeCreated SystemTime='2026-12-18T10:05:12.1234567Z'/>
              </System>
              <EventData>
                <Data>OtherApp.exe</Data>
                <Data>1.0.0.0</Data>
                <Data>00000000</Data>
                <Data>other.dll</Data>
                <Data>1.0.0.0</Data>
                <Data>00000000</Data>
                <Data>c0000005</Data>
                <Data>00001234</Data>
              </EventData>
            </Event>
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <EventID>1000</EventID>
                <TimeCreated SystemTime='2026-12-18T10:04:00.0000000Z'/>
              </System>
              <EventData>
                <Data>ZenlessZoneZero.exe</Data>
                <Data>2.5.0.0</Data>
                <Data>67550000</Data>
                <Data>d3d12.dll</Data>
                <Data>1.7.0.0</Data>
                <Data>67550001</Data>
                <Data>c0000005</Data>
                <Data>000abc12</Data>
              </EventData>
            </Event>
            """;

        var hit = CrashReportService.ParseWindowsEvent1000Xml(xml, sessionStart);
        Assert.NotNull(hit);
        Assert.Equal("d3d12.dll", hit!.FaultModule);
        Assert.Equal("0xc0000005", hit.ExceptionCode);
        Assert.Equal("0x000abc12", hit.FaultOffset);

        // Older than sessionStart should return null.
        var staleHit = CrashReportService.ParseWindowsEvent1000Xml(xml, sessionStart.AddMinutes(10));
        Assert.Null(staleHit);
    }

    [Fact]
    public void DetectCrashAfterExitCore_ReturnsNullOnNormalExit()
    {
        var gameDir = Path.Combine(_tempRoot, "game");
        Directory.CreateDirectory(gameDir);
        var d3d12Log = Path.Combine(gameDir, "d3d12_log.txt");
        File.WriteAllText(d3d12Log, "Init OK\nFrame 100\nClean shutdown\n", Encoding.UTF8);

        var result = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: DateTimeOffset.UtcNow.AddMinutes(-5),
            installedMods: [],
            appVersion: "1.7.1",
            event1000Xml: null,
            unityCrashRootDir: Path.Combine(_tempRoot, "no-crashes"),
            playerLogPath: null,
            d3d12LogPath: d3d12Log,
            d3d12DllPath: null,
            userProfileDir: @"C:\Users\Tester",
            gpuName: "NVIDIA GeForce RTX 4090");

        Assert.Null(result);
    }

    [Fact]
    public void DetectCrashAfterExitCore_BuildsSanitizedCompactPayloadFromEventAndD3d12Log()
    {
        var gameDir = Path.Combine(_tempRoot, "game-crash");
        Directory.CreateDirectory(gameDir);
        var d3d12Log = Path.Combine(gameDir, "d3d12_log.txt");
        File.WriteAllText(
            d3d12Log,
            $"[10:01:00] Loaded mod from {gameDir}\\DX12ModManager\\mods\\test\n" +
            "[10:01:02] WARN: Descriptor table full\n" +
            "[10:01:03] ERROR: Device removed 0x887A0005 at C:\\Users\\SecretName\\file.ini\n",
            Encoding.UTF8);

        var sessionStart = DateTimeOffset.UtcNow.AddMinutes(-2);
        var eventTime = DateTimeOffset.UtcNow.AddSeconds(-10).ToString("O");
        var xml = $"""
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <EventID>1000</EventID>
                <TimeCreated SystemTime='{eventTime}'/>
              </System>
              <EventData>
                <Data>ZenlessZoneZero.exe</Data>
                <Data>2.5.0.0</Data>
                <Data>0</Data>
                <Data>d3d12.dll</Data>
                <Data>1.7.0.0</Data>
                <Data>0</Data>
                <Data>c0000005</Data>
                <Data>00012340</Data>
              </EventData>
            </Event>
            """;

        var mods = new List<Dx12ModItem>
        {
            new("mod-1", "Enabled Mod", "mods/mod-1/mod.ini", true, "Yanagi", "6e4f4b", false, false, true, null, null),
            new("mod-2", "Disabled Mod", "mods/mod-2/mod.ini", false, "Miyabi", "aaaaaa", false, false, true, null, null)
        };

        var result = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: sessionStart,
            installedMods: mods,
            appVersion: "1.7.1",
            event1000Xml: xml,
            unityCrashRootDir: null,
            playerLogPath: null,
            d3d12LogPath: d3d12Log,
            d3d12DllPath: null,
            userProfileDir: @"C:\Users\SecretName",
            gpuName: "NVIDIA GeForce RTX 4090");

        Assert.NotNull(result);
        var p = result!.Payload;
        Assert.Equal("d3d12.dll:0xc0000005:0x00012340", p.CrashSignature);
        Assert.Contains("EventLog", p.DetectionSource);
        Assert.Contains("D3d12Log", p.DetectionSource);
        Assert.Equal(1, p.ActiveModCount);
        Assert.Single(p.ActiveMods);
        Assert.Equal("mod-1", p.ActiveMods[0].Id);
        Assert.True(result.EstimatedJsonBytes <= CrashReportService.TargetMaxJsonBytes);
        Assert.All(p.D3d12LogTail, line => Assert.DoesNotContain("SecretName", line, StringComparison.OrdinalIgnoreCase));
        Assert.All(p.D3d12LogTail, line => Assert.DoesNotContain(gameDir, line, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetectCrashAfterExitCore_DetectsUnityCrashFolderWithoutEventLog()
    {
        var crashRoot = Path.Combine(_tempRoot, "unity-crashes");
        var crashDir = Path.Combine(crashRoot, "Crash_2026-12-18_100000");
        Directory.CreateDirectory(crashDir);
        File.WriteAllText(
            Path.Combine(crashDir, "error.log"),
            "Unity Player [version: 2022.3]\nUnityPlayer.dll caused an Access Violation (0xc0000005)\n",
            Encoding.UTF8);

        var result = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: _tempRoot,
            sessionStartedUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
            installedMods: [],
            appVersion: "1.7.1",
            event1000Xml: null,
            unityCrashRootDir: crashRoot,
            playerLogPath: null,
            d3d12LogPath: null,
            d3d12DllPath: null,
            userProfileDir: null,
            gpuName: null);

        Assert.NotNull(result);
        Assert.Equal("UnityCrash", result!.Payload.DetectionSource);
        Assert.Equal("UnityPlayer.dll", result.Payload.FaultModule);
        Assert.Equal("unityplayer.dll", result.Payload.CrashSignature);
        Assert.Contains("Access Violation", result.Payload.UnityCrashSummary);
    }

    [Fact]
    public void DetectCrashAfterExitCore_ManualModeProducesSanitizedPayloadWithoutCrashSignal()
    {
        var gameDir = Path.Combine(_tempRoot, "manual-game");
        Directory.CreateDirectory(gameDir);
        var d3d12Log = Path.Combine(gameDir, "d3d12_log.txt");
        File.WriteAllText(
            d3d12Log,
            $"[10:00:00] Boot OK in {gameDir}\n[10:00:01] User path C:\\Users\\Bob\\test.ini\n",
            Encoding.UTF8);

        var result = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: DateTimeOffset.UtcNow.AddHours(-24),
            installedMods: [],
            appVersion: "1.9.0",
            event1000Xml: null,
            unityCrashRootDir: null,
            playerLogPath: null,
            d3d12LogPath: d3d12Log,
            d3d12DllPath: null,
            userProfileDir: @"C:\Users\Bob",
            gpuName: "NVIDIA GeForce RTX 4090",
            isManual: true);

        Assert.NotNull(result);
        Assert.Equal("Manual", result!.Payload.DetectionSource);
        Assert.Equal("manual-report", result.Payload.CrashSignature);
        Assert.Equal(2, result.Payload.D3d12LogTail.Count);
        Assert.All(result.Payload.D3d12LogTail, l => Assert.DoesNotContain("Bob", l, StringComparison.OrdinalIgnoreCase));
        Assert.True(result.EstimatedJsonBytes <= CrashReportService.TargetMaxJsonBytes);
    }
}
