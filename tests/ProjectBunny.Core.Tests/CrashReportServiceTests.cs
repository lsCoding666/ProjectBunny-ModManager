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
        Assert.Equal("2.5.0.0", hit!.GameAppVersion);
        Assert.Equal("d3d12.dll", hit.FaultModule);
        Assert.Equal("1.7.0.0", hit.FaultModuleVersion);
        Assert.Equal("0x67550001", hit.FaultModuleTimestamp);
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

    [Fact]
    public void FoldDuplicateLines_CollapsesProjectBunnyTimePrefixedRepeats()
    {
        var lines = new List<string>
        {
            "time=1001,func=DX12WaitableObject,kind=system_wait,waitResult=0x0,lastError=0",
            "time=1002,func=DX12WaitableObject,kind=system_wait,waitResult=0x0,lastError=0",
            "time=1003,func=DX12WaitableObject,kind=system_wait,waitResult=0x0,lastError=0",
            "time=1004,func=DX12Wrapper,kind=compatibility_device,stage=create"
        };

        var folded = CrashReportService.FoldDuplicateLines(lines, maxOutputLines: 10);

        Assert.Equal(2, folded.Count);
        Assert.Equal("time=1001,func=DX12WaitableObject,kind=system_wait,waitResult=0x0,lastError=0  (x3)", folded[0]);
        Assert.Equal("time=1004,func=DX12Wrapper,kind=compatibility_device,stage=create", folded[1]);
    }

    [Fact]
    public void ExtractD3d12Highlights_FiltersBenignLastErrorZeroAndNonFaultingThreads()
    {
        var lines = new List<string>
        {
            "time=100,func=DX12WaitableObject,kind=system_wait,waitResult=0x0,lastError=0",
            "time=101,func=DX12WaitableObject,kind=system_wait,waitResult=0x0,lastError=0x0",
            "time=102,func=DX12CustomCall,status=ok,lastError=0",
            "time=103,func=DX12CrashThread,threadId=99,rip=0x7ff00001,where=ntdll.dll+0x10,faulting=false",
            "time=104,func=DX12WaitableObject,kind=system_wait,waitResult=0xffffffff,lastError=5",
            "time=105,func=DX12Wrapper,status=failed,hr=0x887a0005"
        };

        var highlights = CrashReportService.ExtractD3d12Highlights(lines, maxHighlights: 40);

        Assert.Equal(2, highlights.Count);
        Assert.Contains(highlights, l => l.Contains("lastError=5", StringComparison.Ordinal));
        Assert.Contains(highlights, l => l.Contains("0x887a0005", StringComparison.Ordinal));
        Assert.All(highlights, l => Assert.DoesNotContain("lastError=0", l, StringComparison.OrdinalIgnoreCase));
        Assert.All(highlights, l => Assert.DoesNotContain("faulting=false", l, StringComparison.OrdinalIgnoreCase));
        Assert.False(CrashReportService.HasFatalD3d12Marker(lines[0]));
        Assert.False(CrashReportService.HasFatalD3d12Marker(lines[3]));
    }

    [Fact]
    public void ExtractD3d12Highlights_PinsCrashRecordContextStackAndBreadcrumbAboveNoise()
    {
        var lines = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            lines.Add($"time={100 + i},func=DX12Warn,slot={i},warn=rebind");
        }
        lines.Add("time=500,func=DX12Crash,event=detected,threadId=1111,mode=log");
        lines.Add("time=501,func=DX12CrashRecord,record=0,code=0xc0000005,flags=0x0,address=0x7ff812340c33,where=D3D12Core.dll+0x40c33,access=read,accessAddress=0x1");
        lines.Add("time=502,func=DX12CrashContext,threadId=1111,rip=0x7ff812340c33,rcx=0x1");
        lines.Add("time=503,func=DX12CrashCode,event=requested,address=0x7ff812340c33,bytes=64,where=D3D12Core.dll+0x40c33");
        for (var f = 0; f < 6; f++)
        {
            lines.Add($"time={510 + f},func=DX12CrashStack,threadId=1111,frame={f},address=0x7ff80000{f:X4},where=d3d12.dll+0x{1000 + f:X}");
        }
        lines.Add("time=520,func=DX12CrashThread,threadId=1111,rip=0x7ff812340c33,where=D3D12Core.dll+0x40c33,faulting=true");
        for (var t = 0; t < 80; t++)
        {
            lines.Add($"time={600 + t},func=DX12CrashThread,threadId={2000 + t},rip=0x7ff90000,where=ntdll.dll+0x9999,faulting=false");
        }
        lines.Add("time=700,func=DX12CrashBreadcrumb,idx=0,tag=CreateCommandList");
        lines.Add("time=701,func=DX12CrashDump,status=ok,bytes=1024,path=<GAME_DIR>\\crash.dmp");
        lines.Add("time=702,func=DX12Crash,event=report_done,file=<GAME_DIR>\\d3d12_log.txt,mode=log");

        var highlights = CrashReportService.ExtractD3d12Highlights(lines, maxHighlights: 40);

        Assert.Equal(40, highlights.Count);
        Assert.Contains("func=DX12Crash,event=detected", highlights[0]);
        Assert.Contains("func=DX12CrashRecord", highlights[1]);
        Assert.Contains("func=DX12CrashContext", highlights[2]);
        Assert.Contains("func=DX12CrashCode", highlights[3]);
        Assert.Equal(6, highlights.Count(l => l.Contains("func=DX12CrashStack", StringComparison.Ordinal)));
        Assert.Contains(highlights, l => l.Contains("func=DX12CrashThread", StringComparison.Ordinal) && l.Contains("faulting=true", StringComparison.Ordinal));
        Assert.Contains(highlights, l => l.Contains("func=DX12CrashBreadcrumb", StringComparison.Ordinal));
        Assert.Contains(highlights, l => l.Contains("func=DX12CrashDump", StringComparison.Ordinal));
        Assert.All(highlights, l => Assert.DoesNotContain("faulting=false", l, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetectCrashAfterExitCore_PreservesStackInTailAndFallsBackToCrashRecordSignature()
    {
        var gameDir = Path.Combine(_tempRoot, "game-crash-stack");
        Directory.CreateDirectory(gameDir);
        var d3d12Log = Path.Combine(gameDir, "d3d12_log.txt");
        var sb = new StringBuilder();
        for (var i = 0; i < 30; i++)
        {
            sb.Append($"time={10 + i},func=DX12WaitableObject,kind=system_wait,waitResult=0x0,lastError=0\n");
        }
        sb.Append("time=100,func=DX12Wrapper,kind=compatibility_device,stage=create\n");
        sb.Append("time=101,func=DX12Crash,event=detected,threadId=4242,mode=log\n");
        sb.Append("time=102,func=DX12CrashRecord,record=0,code=0xc0000005,flags=0x0,address=0x7ff812340c33,where=D3D12Core.dll+0x40c33,access=read,accessAddress=0x1\n");
        sb.Append("time=103,func=DX12CrashContext,threadId=4242,rip=0x7ff812340c33,rcx=0x1\n");
        for (var f = 0; f < 5; f++)
        {
            sb.Append($"time={104 + f},func=DX12CrashStack,threadId=4242,frame={f},address=0x7ff8000{f},where=d3d12.dll+0x{200 + f:x}\n");
        }
        sb.Append("time=110,func=DX12CrashThread,threadId=4242,rip=0x7ff812340c33,where=D3D12Core.dll+0x40c33,faulting=true\n");
        for (var t = 0; t < 90; t++)
        {
            sb.Append($"time={200 + t},func=DX12CrashThread,threadId={5000 + t},rip=0x7ff90000,where=ntdll.dll+0x1234,faulting=false\n");
        }
        sb.Append("time=300,func=DX12CrashBreadcrumb,idx=0,tag=CompatibilityDevice\n");
        sb.Append("time=301,func=DX12CrashDump,status=ok,bytes=4096\n");
        sb.Append("time=302,func=DX12Crash,event=report_done,mode=log\n");
        File.WriteAllText(d3d12Log, sb.ToString(), Encoding.UTF8);

        var sessionStart = DateTimeOffset.UtcNow.AddMinutes(-2);
        var eventTime = DateTimeOffset.UtcNow.AddSeconds(-5).ToString("O");
        var unknownEventXml = $"""
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <EventID>1000</EventID>
                <TimeCreated SystemTime='{eventTime}'/>
              </System>
              <EventData>
                <Data>ZenlessZoneZero.exe</Data>
                <Data>2.5.0.0</Data>
                <Data>0</Data>
                <Data>unknown</Data>
                <Data>0.0.0.0</Data>
                <Data>0</Data>
                <Data>00000000</Data>
                <Data>00000000</Data>
              </EventData>
            </Event>
            """;

        var result = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: sessionStart,
            installedMods: [],
            appVersion: "1.11.0",
            event1000Xml: unknownEventXml,
            unityCrashRootDir: null,
            playerLogPath: null,
            d3d12LogPath: d3d12Log,
            d3d12DllPath: null,
            userProfileDir: null,
            gpuName: "AMD Radeon RX 7900 XTX");

        Assert.NotNull(result);
        var p = result!.Payload;
        Assert.Equal("D3D12Core.dll", p.FaultModule);
        Assert.Equal("0xc0000005", p.ExceptionCode);
        Assert.Equal("0x40c33", p.FaultOffset);
        Assert.Equal("d3d12core.dll:0xc0000005:0x40c33", p.CrashSignature);
        Assert.Contains("D3d12Log", p.DetectionSource);
        Assert.All(p.D3d12ErrorHighlights, l => Assert.DoesNotContain("lastError=0", l, StringComparison.OrdinalIgnoreCase));
        Assert.All(p.D3d12ErrorHighlights, l => Assert.DoesNotContain("faulting=false", l, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(p.D3d12ErrorHighlights, l => l.Contains("func=DX12CrashRecord", StringComparison.Ordinal));
        Assert.Contains(p.D3d12ErrorHighlights, l => l.Contains("func=DX12CrashStack", StringComparison.Ordinal));
        Assert.Contains(p.D3d12ErrorHighlights, l => l.Contains("func=DX12CrashBreadcrumb", StringComparison.Ordinal));
        Assert.All(p.D3d12LogTail, l => Assert.DoesNotContain("faulting=false", l, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(p.D3d12LogTail, l => l.Contains("compatibility_device", StringComparison.Ordinal));
        Assert.Contains(p.D3d12LogTail, l => l.Contains("func=DX12CrashStack", StringComparison.Ordinal));
        Assert.Contains(p.D3d12LogTail, l => l.Contains("func=DX12CrashBreadcrumb", StringComparison.Ordinal));
    }

    [Fact]
    public void ParseDisplayTdrXml_FindsRecent4101EventsAndIgnoresStale()
    {
        var sessionStart = new DateTimeOffset(2026, 12, 22, 4, 0, 0, TimeSpan.Zero);
        var xml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <Provider Name='Display'/>
                <EventID>4101</EventID>
                <TimeCreated SystemTime='2026-12-22T04:10:00.0000000Z'/>
              </System>
              <EventData>
                <Data>amduw23g</Data>
                <Data>GPU stopped responding</Data>
              </EventData>
            </Event>
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <Provider Name='Display'/>
                <EventID>4101</EventID>
                <TimeCreated SystemTime='2026-12-22T03:00:00.0000000Z'/>
              </System>
              <EventData>
                <Data>old</Data>
              </EventData>
            </Event>
            """;

        var events = CrashReportService.ParseDisplayTdrXml(xml, sessionStart);
        Assert.Single(events);
        Assert.Equal(4101, events[0].EventId);
        Assert.Equal("Display", events[0].ProviderName);
        Assert.Contains("amduw23g", events[0].Message);
    }

    [Fact]
    public void ReadD3dxIniLogEnabled_ParsesLoggingSectionOnly()
    {
        var gameDir = Path.Combine(_tempRoot, "ini-test");
        Directory.CreateDirectory(gameDir);
        Assert.Null(CrashReportService.ReadD3dxIniLogEnabled(gameDir));

        File.WriteAllText(
            Path.Combine(gameDir, "d3dx.ini"),
            "[Other]\ncalls = 1\n\n[Logging]\ncalls = 0 ; off\ndebug = 0\n",
            Encoding.UTF8);
        Assert.False(CrashReportService.ReadD3dxIniLogEnabled(gameDir));

        File.WriteAllText(
            Path.Combine(gameDir, "d3dx.ini"),
            "[Logging]\ncalls = 0\ndebug = 1\n",
            Encoding.UTF8);
        Assert.True(CrashReportService.ReadD3dxIniLogEnabled(gameDir));
    }

    [Fact]
    public void DetectCrashAfterExitCore_CapturesSchemaV2MetadataAndPlayerLogLast1000LinesOnDriverCrash()
    {
        var gameDir = Path.Combine(_tempRoot, "amd-driver-crash");
        var dumpDir = Path.Combine(gameDir, "CrashDumps");
        Directory.CreateDirectory(dumpDir);
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[Logging]\ncalls = 0\ndebug = 0\n", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(gameDir, "d3d12.dll"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(dumpDir, "dx12_crash_test.dmp"), new byte[128]);

        // Player.log without any Unity "Crash!!!" marker, with 1200 lines and sensitive path.
        var playerLog = Path.Combine(_tempRoot, "Player.log");
        var sb = new StringBuilder();
        for (var i = 1; i <= 1200; i++)
        {
            sb.Append($"[Info] Loading resource #{i:D4} from C:\\Users\\AliceSecret\\cache\\file_{i:D4}\n");
        }
        File.WriteAllText(playerLog, sb.ToString(), Encoding.UTF8);

        var sessionStart = DateTimeOffset.UtcNow.AddMinutes(-2);
        var eventTime = DateTimeOffset.UtcNow.AddSeconds(-5).ToString("O");
        var amdEventXml = $"""
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <EventID>1000</EventID>
                <TimeCreated SystemTime='{eventTime}'/>
              </System>
              <EventData>
                <Data>ZenlessZoneZero.exe</Data>
                <Data>2.5.0.123</Data>
                <Data>67550000</Data>
                <Data>amdxc64.dll</Data>
                <Data>32.0.13031.3015</Data>
                <Data>67aa1122</Data>
                <Data>c0000005</Data>
                <Data>00000000001c8635</Data>
              </EventData>
            </Event>
            """;
        var tdrXml = $"""
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <Provider Name='Display'/>
                <EventID>4101</EventID>
                <TimeCreated SystemTime='{eventTime}'/>
              </System>
              <EventData>
                <Data>amduw23g</Data>
              </EventData>
            </Event>
            """;

        var gpus = new List<GpuAdapterInfo>
        {
            new("AMD Radeon RX 7800 XT", "32.0.13031.3015", "12-01-2026", "AMD", "pci\\ven_1002")
        };

        var result = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: sessionStart,
            installedMods: [],
            appVersion: "2.0.2",
            event1000Xml: amdEventXml,
            unityCrashRootDir: null,
            playerLogPath: playerLog,
            d3d12LogPath: Path.Combine(gameDir, "d3d12_log.txt"), // intentionally missing
            d3d12DllPath: Path.Combine(gameDir, "d3d12.dll"),
            userProfileDir: @"C:\Users\AliceSecret",
            gpuName: null,
            isManual: false,
            gpus: gpus,
            displayTdrXml: tdrXml,
            osDisplayVersion: "24H2 (26300.1234)");

        Assert.NotNull(result);
        var p = result!.Payload;
        Assert.Equal(2, p.SchemaVersion);
        Assert.Equal("amdxc64.dll", p.FaultModule);
        Assert.Equal("32.0.13031.3015", p.FaultModuleVersion);
        Assert.Equal("0x67aa1122", p.FaultModuleTimestamp);
        Assert.Equal("2.5.0.123", p.GameAppVersion);
        Assert.Equal("24H2 (26300.1234)", p.OsDisplayVersion);
        Assert.Equal("AMD Radeon RX 7800 XT", p.GpuName);
        Assert.NotNull(p.Gpus);
        Assert.Single(p.Gpus!);
        Assert.Equal("32.0.13031.3015", p.Gpus[0].DriverVersion);
        Assert.Equal("missing", p.D3d12LogStatus);
        Assert.False(p.D3dxIniLogEnabled);
        Assert.NotNull(p.RuntimeFiles);
        Assert.Contains(p.RuntimeFiles!, f => f.Name == "d3d12.dll" && f.Exists);
        Assert.Contains(p.RuntimeFiles!, f => f.Name == "dxcompiler.dll" && !f.Exists);
        Assert.NotNull(p.CrashDumps);
        Assert.Contains(p.CrashDumps!, d => d.Name == "dx12_crash_test.dmp" && d.SizeBytes == 128);
        Assert.NotNull(p.DisplayTdrEvents);
        Assert.Single(p.DisplayTdrEvents!);
        Assert.Equal("ok", p.PlayerLogStatus);
        Assert.NotNull(p.PlayerLogTail);
        Assert.Equal(1000, p.PlayerLogTail!.Count);
        Assert.Contains("#0201", p.PlayerLogTail[0]);
        Assert.Contains("#1200", p.PlayerLogTail[^1]);
        Assert.All(p.PlayerLogTail, l => Assert.DoesNotContain("AliceSecret", l, StringComparison.OrdinalIgnoreCase));
        Assert.True(result.EstimatedJsonBytes <= CrashReportService.TargetMaxJsonBytes);
    }

    [Fact]
    public void DetectCrashAfterExitCore_MarksEmptyAndStaleD3d12LogStatuses()
    {
        var gameDir = Path.Combine(_tempRoot, "log-status-test");
        Directory.CreateDirectory(gameDir);
        var d3d12Log = Path.Combine(gameDir, "d3d12_log.txt");

        File.WriteAllText(d3d12Log, string.Empty, Encoding.UTF8);
        var emptyRes = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
            installedMods: [],
            appVersion: "2.0.2",
            event1000Xml: null,
            unityCrashRootDir: null,
            playerLogPath: null,
            d3d12LogPath: d3d12Log,
            d3d12DllPath: null,
            userProfileDir: null,
            gpuName: null,
            isManual: true);
        Assert.Equal("empty", emptyRes!.Payload.D3d12LogStatus);

        File.WriteAllText(d3d12Log, "old log line\n", Encoding.UTF8);
        File.SetLastWriteTimeUtc(d3d12Log, DateTime.UtcNow.AddHours(-2));
        var eventTime = DateTimeOffset.UtcNow.AddSeconds(-5).ToString("O");
        var eventXml = $"""
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <EventID>1000</EventID>
                <TimeCreated SystemTime='{eventTime}'/>
              </System>
              <EventData>
                <Data>ZenlessZoneZero.exe</Data>
                <Data>2.5.0.0</Data>
                <Data>0</Data>
                <Data>amdxc64.dll</Data>
                <Data>32.0.1.1</Data>
                <Data>0</Data>
                <Data>c0000005</Data>
                <Data>0x1234</Data>
              </EventData>
            </Event>
            """;
        var staleRes = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
            installedMods: [],
            appVersion: "2.0.2",
            event1000Xml: eventXml,
            unityCrashRootDir: null,
            playerLogPath: null,
            d3d12LogPath: d3d12Log,
            d3d12DllPath: null,
            userProfileDir: null,
            gpuName: null,
            isManual: false);
        Assert.Equal("stale", staleRes!.Payload.D3d12LogStatus);
        Assert.Equal("no_path", staleRes.Payload.PlayerLogStatus);
    }

    [Fact]
    public void DetectCrashAfterExitCore_TrimsHugePlayerLogTailWithinBudget()
    {
        var gameDir = Path.Combine(_tempRoot, "huge-player-log");
        Directory.CreateDirectory(gameDir);
        var playerLog = Path.Combine(_tempRoot, "HugePlayer.log");
        var sb = new StringBuilder();
        var longChunk = new string('x', 310);
        for (var i = 1; i <= 1000; i++)
        {
            sb.Append($"[{i:D4}] {longChunk}\n");
        }
        File.WriteAllText(playerLog, sb.ToString(), Encoding.UTF8);

        var result = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
            installedMods: [],
            appVersion: "2.0.2",
            event1000Xml: null,
            unityCrashRootDir: null,
            playerLogPath: playerLog,
            d3d12LogPath: null,
            d3d12DllPath: null,
            userProfileDir: null,
            gpuName: null,
            isManual: true);

        Assert.NotNull(result);
        Assert.True(result!.EstimatedJsonBytes <= CrashReportService.TargetMaxJsonBytes);
        Assert.NotNull(result.Payload.PlayerLogTail);
        Assert.True(result.Payload.PlayerLogTail!.Count <= 600);
        Assert.Contains("[1000]", result.Payload.PlayerLogTail[^1]);
    }

    [Fact]
    public void ParseWindowsEvent1002Xml_SupportsNamedAndPositionalFormats()
    {
        var sessionStart = new DateTimeOffset(2026, 12, 22, 14, 12, 0, TimeSpan.Zero);
        var namedXml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <EventID>1002</EventID>
                <TimeCreated SystemTime='2026-12-22T14:12:55.0000000Z'/>
              </System>
              <EventData>
                <Data Name='AppName'>ZenlessZoneZero.exe</Data>
                <Data Name='AppVersion'>2.5.0.123</Data>
                <Data Name='ProcessId'>0x740</Data>
                <Data Name='StartTime'>01dc000000000000</Data>
                <Data Name='HangType'>Top level window is idle</Data>
              </EventData>
            </Event>
            """;

        var hit = CrashReportService.ParseWindowsEvent1002Xml(namedXml, sessionStart);
        Assert.NotNull(hit);
        Assert.Equal("ZenlessZoneZero.exe", hit!.ApplicationName);
        Assert.Equal("2.5.0.123", hit.GameAppVersion);
        Assert.Equal("0x740", hit.ProcessId);
        Assert.Equal("Top level window is idle", hit.HangType);

        Assert.Null(CrashReportService.ParseWindowsEvent1002Xml(namedXml, sessionStart.AddMinutes(5)));
    }

    [Fact]
    public void DetectCrashAfterExitCore_DetectsApplicationHangAndCapturesPlayerLog()
    {
        var gameDir = Path.Combine(_tempRoot, "hang-game");
        Directory.CreateDirectory(gameDir);
        var playerLog = Path.Combine(_tempRoot, "HangPlayer.log");
        File.WriteAllText(playerLog, "Init renderer\nSwapChain created\n", Encoding.UTF8);

        var sessionStart = DateTimeOffset.UtcNow.AddMinutes(-2);
        var eventTime = DateTimeOffset.UtcNow.AddSeconds(-3).ToString("O");
        var hangXml = $"""
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <EventID>1002</EventID>
                <TimeCreated SystemTime='{eventTime}'/>
              </System>
              <EventData>
                <Data Name='AppName'>ZenlessZoneZero.exe</Data>
                <Data Name='AppVersion'>2.5.0.123</Data>
                <Data Name='ProcessId'>0x740</Data>
                <Data Name='StartTime'>0</Data>
                <Data Name='HangType'>Cross-thread</Data>
              </EventData>
            </Event>
            """;

        var result = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: sessionStart,
            installedMods: [],
            appVersion: "2.0.3",
            event1000Xml: null,
            unityCrashRootDir: null,
            playerLogPath: playerLog,
            d3d12LogPath: Path.Combine(gameDir, "d3d12_log.txt"),
            d3d12DllPath: null,
            userProfileDir: null,
            gpuName: "AMD Radeon RX 7800 XT",
            isManual: false,
            event1002Xml: hangXml);

        Assert.NotNull(result);
        var p = result!.Payload;
        Assert.Equal("app-hang", p.CrashSignature);
        Assert.Equal("EventLogHang", p.DetectionSource);
        Assert.True(p.IsApplicationHang);
        Assert.Equal("Cross-thread", p.HangType);
        Assert.Equal("2.5.0.123", p.GameAppVersion);
        Assert.Equal("missing", p.D3d12LogStatus);
        Assert.Equal("ok", p.PlayerLogStatus);
        Assert.NotNull(p.PlayerLogTail);
        Assert.Equal(2, p.PlayerLogTail!.Count);
    }

    [Fact]
    public void CrashReportHistoryService_PersistsPrependsCapsAndClears()
    {
        var historyPath = Path.Combine(_tempRoot, "history.json");
        var svc = new CrashReportHistoryService(historyPath);
        var changeCount = 0;
        svc.HistoryChanged += () => changeCount++;

        Assert.Empty(svc.Load());

        for (var i = 1; i <= CrashReportHistoryService.MaxEntries + 5; i++)
        {
            svc.Append(new CrashReportHistoryRecord(
                UploadedAtUtc: DateTimeOffset.UtcNow.ToString("O"),
                Trigger: i % 2 == 0 ? "manual" : "auto",
                Success: true,
                Deduplicated: false,
                ReportId: $"id{i:D3}",
                StorageKey: $"reports/2026-12-22/app-hang/120000_id{i:D3}.json",
                CrashSignature: "app-hang",
                DetectionSource: "EventLogHang",
                FaultModule: null,
                FaultModuleVersion: null,
                Message: "Uploaded"));
        }

        var loaded = svc.Load();
        Assert.Equal(CrashReportHistoryService.MaxEntries, loaded.Count);
        Assert.Equal($"id{CrashReportHistoryService.MaxEntries + 5:D3}", loaded[0].ReportId);
        Assert.Equal(CrashReportHistoryService.MaxEntries + 5, changeCount);

        svc.Clear();
        Assert.Empty(svc.Load());
    }

    [Fact]
    public void ResolvePlayerLogAndCrashRoot_SupportsChineseAndGlobalProductFoldersAndPrevFallback()
    {
        var fakeProfile = Path.Combine(_tempRoot, "fake-profile");
        var cnDir = Path.Combine(fakeProfile, "AppData", "LocalLow", "miHoYo", "绝区零");
        var globalDir = Path.Combine(fakeProfile, "AppData", "LocalLow", "miHoYo", "ZenlessZoneZero");
        Directory.CreateDirectory(cnDir);
        Directory.CreateDirectory(globalDir);

        // CN has 0-byte Player.log (typical while running or truncated) and populated Player-prev.log.
        var cnPrimary = Path.Combine(cnDir, "Player.log");
        var cnPrev = Path.Combine(cnDir, "Player-prev.log");
        File.WriteAllText(cnPrimary, string.Empty, Encoding.UTF8);
        File.WriteAllText(cnPrev, "Line1\nLine2\n", Encoding.UTF8);

        var resolvedLog = CrashReportService.ResolvePlayerLogPath(fakeProfile);
        Assert.Equal(cnPrimary, resolvedLog);

        var (status, lines) = CrashReportService.TryExtractPlayerLogTail(
            resolvedLog,
            DateTimeOffset.UtcNow.AddMinutes(-5),
            isManual: false,
            gameDirectory: _tempRoot,
            userProfileDir: fakeProfile);
        Assert.Equal("ok_prev", status);
        Assert.Equal(2, lines.Count);
        Assert.Equal("Line2", lines[1]);

        // If Global has a newer non-empty Player.log, it should be preferred over empty CN Player.log.
        var globalPrimary = Path.Combine(globalDir, "Player.log");
        File.WriteAllText(globalPrimary, "GlobalLine1\n", Encoding.UTF8);
        File.SetLastWriteTimeUtc(globalPrimary, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(globalPrimary, CrashReportService.ResolvePlayerLogPath(fakeProfile));

        // Crashes directory resolution across CN & Global.
        var fakeTemp = Path.Combine(_tempRoot, "fake-temp");
        var cnCrashDir = Path.Combine(fakeTemp, "miHoYo", "绝区零", "Crashes", "Crash_2026-12-22_220000");
        Directory.CreateDirectory(cnCrashDir);
        File.WriteAllText(Path.Combine(cnCrashDir, "error.log"), "crash", Encoding.UTF8);
        Assert.Equal(
            Path.Combine(fakeTemp, "miHoYo", "绝区零", "Crashes"),
            CrashReportService.ResolveUnityCrashRootDir(fakeTemp));
    }

    [Fact]
    public void DetectCrashAfterExitCore_ReadsSeparateDx12CrashTxtFromGameAndTempWhenLogMissing()
    {
        var gameDir = Path.Combine(_tempRoot, "separate-crash-txt-game");
        var dumpDir = Path.Combine(gameDir, "CrashDumps");
        var tempRoot = Path.Combine(_tempRoot, "separate-crash-temp");
        var tempDumpDir = Path.Combine(tempRoot, "3Dmigoto-DX12-CrashDumps");
        Directory.CreateDirectory(dumpDir);
        Directory.CreateDirectory(tempDumpDir);

        var crashTxt = Path.Combine(dumpDir, "dx12_crash_20261223-091500.txt");
        File.WriteAllText(
            crashTxt,
            """
            time=100,func=DX12Crash,event=detected,version=1.3.46.4,threadId=777,mode=separate_file
            time=101,func=DX12CrashRecord,record=0,code=0xc0000005,flags=0x0,address=0x7ff800123456,where=d3d12.dll+0x6433a8
            time=102,func=DX12CrashStack,threadId=777,frame=0,address=0x7ff800123456,where=d3d12.dll+0x6433a8
            time=103,func=DX12Crash,event=report_done,mode=separate_file
            """,
            Encoding.UTF8);

        var tempDmp = Path.Combine(tempDumpDir, "dx12_crash_fallback.dmp");
        File.WriteAllBytes(tempDmp, new byte[256]);

        var result = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            installedMods: [],
            appVersion: "2.2.1",
            event1000Xml: null,
            unityCrashRootDir: null,
            playerLogPath: null,
            d3d12LogPath: Path.Combine(gameDir, "d3d12_log.txt"), // missing!
            d3d12DllPath: null,
            userProfileDir: null,
            gpuName: "NVIDIA GeForce RTX 5070",
            isManual: false,
            tempRootDir: tempRoot);

        Assert.NotNull(result);
        var p = result!.Payload;
        Assert.Equal("ok_crash_file", p.D3d12LogStatus);
        Assert.Equal("d3d12.dll", p.FaultModule);
        Assert.Equal("0xc0000005", p.ExceptionCode);
        Assert.Equal("0x6433a8", p.FaultOffset);
        Assert.Contains("D3d12Log", p.DetectionSource);
        Assert.Contains(p.D3d12ErrorHighlights, l => l.Contains("func=DX12CrashStack", StringComparison.Ordinal));
        Assert.NotNull(p.CrashDumps);
        Assert.Contains(p.CrashDumps!, d => d.Name == "dx12_crash_fallback.dmp" && d.SizeBytes == 256);

        // Also verify %TEMP%\3Dmigoto-DX12-CrashDumps\dx12_crash_*.txt fallback when game CrashDumps has none.
        File.Delete(crashTxt);
        var tempCrashTxt = Path.Combine(tempDumpDir, "dx12_crash_20261223-091600.txt");
        File.WriteAllText(
            tempCrashTxt,
            "time=200,func=DX12Crash,event=detected,threadId=888,mode=separate_file\ntime=201,func=DX12CrashRecord,record=0,code=0xc0000005,where=amdxc64.dll+0x1234\n",
            Encoding.UTF8);

        var tempRes = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            installedMods: [],
            appVersion: "2.2.1",
            event1000Xml: null,
            unityCrashRootDir: null,
            playerLogPath: null,
            d3d12LogPath: Path.Combine(gameDir, "d3d12_log.txt"),
            d3d12DllPath: null,
            userProfileDir: null,
            gpuName: "AMD Radeon RX 9070 XT",
            isManual: false,
            tempRootDir: tempRoot);

        Assert.NotNull(tempRes);
        Assert.Equal("ok_crash_file", tempRes!.Payload.D3d12LogStatus);
        Assert.Equal("amdxc64.dll", tempRes.Payload.FaultModule);
    }

    [Fact]
    public void DetectCrashAfterExitCore_MergesSeparateDx12CrashTxtWithFreshD3d12Log()
    {
        var gameDir = Path.Combine(_tempRoot, "merge-crash-txt-game");
        var dumpDir = Path.Combine(gameDir, "CrashDumps");
        Directory.CreateDirectory(dumpDir);

        var d3d12Log = Path.Combine(gameDir, "d3d12_log.txt");
        File.WriteAllText(
            d3d12Log,
            "time=10,func=DX12Lifecycle,event=init,version=1.3.46.4\ntime=20,func=DX12SwapChainCreate,event=result,hr=0x0\n",
            Encoding.UTF8);

        var crashTxt = Path.Combine(dumpDir, "dx12_crash_20261223-092000.txt");
        File.WriteAllText(
            crashTxt,
            "time=30,func=DX12Crash,event=detected,threadId=55,mode=separate_file\ntime=31,func=DX12CrashRecord,record=0,code=0xc0000005,where=D3D12Core.dll+0x5555\n",
            Encoding.UTF8);

        var res = CrashReportService.DetectCrashAfterExitCore(
            gameDirectory: gameDir,
            sessionStartedUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            installedMods: [],
            appVersion: "2.2.1",
            event1000Xml: null,
            unityCrashRootDir: null,
            playerLogPath: null,
            d3d12LogPath: d3d12Log,
            d3d12DllPath: null,
            userProfileDir: null,
            gpuName: null,
            isManual: false);

        Assert.NotNull(res);
        Assert.Equal("ok+crash_file", res!.Payload.D3d12LogStatus);
        Assert.Equal("D3D12Core.dll", res.Payload.FaultModule);
        Assert.Contains(res.Payload.D3d12LogTail, l => l.Contains("func=DX12Lifecycle", StringComparison.Ordinal));
        Assert.Contains(res.Payload.D3d12ErrorHighlights, l => l.Contains("func=DX12CrashRecord", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadD3dxIniLogEnabled_HandlesLogLevelPrecedenceAndDisabled()
    {
        var dir = Path.Combine(_tempRoot, "ini-log-level-test");
        Directory.CreateDirectory(dir);
        var iniPath = Path.Combine(dir, "d3dx.ini");

        File.WriteAllText(iniPath, "[Logging]\nlog_level = disabled\ndebug = 1\n", Encoding.UTF8);
        Assert.False(CrashReportService.ReadD3dxIniLogEnabled(dir));

        File.WriteAllText(iniPath, "[Logging]\nlog_level = warning\n", Encoding.UTF8);
        Assert.True(CrashReportService.ReadD3dxIniLogEnabled(dir));

        File.WriteAllText(iniPath, "[System]\nmcp_enabled = 1\n", Encoding.UTF8);
        Assert.Null(CrashReportService.ReadD3dxIniLogEnabled(dir));
    }

    [Fact]
    public void D3dxIniParser_DefaultWarningLoggingAndVerboseToggle()
    {
        var noLogging = "[System]\nmcp_enabled = 1\n[Include]\n";
        Assert.False(D3dxIniParser.HasExplicitLoggingSetting(noLogging));
        var withDefault = D3dxIniParser.EnsureDefaultWarningLogging(noLogging);
        Assert.True(D3dxIniParser.HasExplicitLoggingSetting(withDefault));
        Assert.Contains("log_level = warning", withDefault);
        Assert.False(D3dxIniParser.IsVerboseDebugLoggingEnabled(withDefault));

        // Explicit disabled must be respected and never overwritten by EnsureDefaultWarningLogging.
        var explicitDisabled = "[Logging]\nlog_level = disabled\n[Include]\n";
        Assert.Equal(explicitDisabled, D3dxIniParser.EnsureDefaultWarningLogging(explicitDisabled));

        // Explicit legacy calls = 0 must also be respected.
        var explicitLegacyOff = "[Logging]\ncalls = 0\n";
        Assert.Equal(explicitLegacyOff, D3dxIniParser.EnsureDefaultWarningLogging(explicitLegacyOff));

        // Toggle verbose debug on and back to warning.
        var debugOn = D3dxIniParser.SetVerboseDebugLogging(withDefault, enableDebug: true);
        Assert.True(D3dxIniParser.IsVerboseDebugLoggingEnabled(debugOn));
        Assert.Contains("log_level = debug", debugOn);

        var backToWarn = D3dxIniParser.SetVerboseDebugLogging(debugOn + "debug = 1\n", enableDebug: false);
        Assert.False(D3dxIniParser.IsVerboseDebugLoggingEnabled(backToWarn));
        Assert.Contains("log_level = warning", backToWarn);
        Assert.Contains("debug = 0", backToWarn);
    }
}
