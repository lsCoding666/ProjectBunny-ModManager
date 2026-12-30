using System.Runtime.InteropServices;
using System.Text;
using ProjectBunny.Core.Services.Converter;

namespace ProjectBunny.Core.Services.ConverterV4.Reflection;

public sealed record DxcSm6CompileResult(
    bool Succeeded,
    bool SignedDxil,
    bool UsedBackwardsCompatFlag,
    bool UsedSourceNormalization,
    int BytecodeLength,
    byte[]? DxilBytecode,
    string? Diagnostics);

internal static class DxcCompilerInterop
{
    private const uint DXC_CP_UTF8 = 65001u;
    private const int DXC_OUT_OBJECT = 1;
    private const int DXC_OUT_ERRORS = 2;
    private const int DXC_OUT_DISASSEMBLY = 5;
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_FILENOTFOUND = unchecked((int)0x80070002);

    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid CLSID_DxcUtils = new("6245d6af-66e0-48fd-80b4-4d271796748c");
    private static readonly Guid CLSID_DxcCompiler = new("73e22d93-e6ce-47f3-b5bf-f0664f39c1b0");
    private static readonly Guid IID_IDxcUtils = new("4605c4cb-2019-492a-ada4-65f20bb7d67f");
    private static readonly Guid IID_IDxcCompiler3 = new("228b4687-5a6a-4730-900c-9702b2203f54");
    private static readonly Guid IID_IDxcResult = new("58346cda-dde7-4497-9461-6f87af5e0659");
    private static readonly Guid IID_IDxcBlob = new("8ba5fb08-5195-40e2-ac58-0d989c3a0102");
    private static readonly Guid IID_IDxcBlobUtf8 = new("3da636c9-ba71-4024-a301-30cbf125305b");
    private static readonly Guid IID_IDxcIncludeHandler = new("7f61fc7d-950d-467f-b3e3-3c02fb49187c");

    [StructLayout(LayoutKind.Sequential)]
    private struct DxcBuffer
    {
        public IntPtr Ptr;
        public nuint Size;
        public uint Encoding;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxcCreateInstanceDelegate(
        ref Guid rclsid,
        ref Guid riid,
        out IntPtr ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr self);

    // IDxcUtils slot 6: CreateBlob(LPCVOID pData, UINT32 size, UINT32 codePage, IDxcBlobEncoding** ppBlobEncoding)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UtilsCreateBlobDelegate(
        IntPtr self,
        IntPtr pData,
        uint size,
        uint codePage,
        out IntPtr ppBlobEncoding);

    // IDxcCompiler3 slot 3: Compile(const DxcBuffer* pSource, LPCWSTR* pArguments, UINT32 argCount, IDxcIncludeHandler* pIncludeHandler, REFIID riid, LPVOID* ppResult)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Compiler3CompileDelegate(
        IntPtr self,
        ref DxcBuffer pSource,
        IntPtr pArguments,
        uint argCount,
        IntPtr pIncludeHandler,
        ref Guid riid,
        out IntPtr ppResult);

    // IDxcCompiler3 slot 4: Disassemble(const DxcBuffer* pObject, REFIID riid, LPVOID* ppResult)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Compiler3DisassembleDelegate(
        IntPtr self,
        ref DxcBuffer pObject,
        ref Guid riid,
        out IntPtr ppResult);

    // IDxcResult: slot 3 = GetStatus, slot 6 = HasOutput, slot 7 = GetOutput
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ResultGetStatusDelegate(IntPtr self, out int pStatus);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool ResultHasOutputDelegate(IntPtr self, int dxcOutKind);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ResultGetOutputDelegate(
        IntPtr self,
        int dxcOutKind,
        ref Guid iid,
        out IntPtr ppvObject,
        IntPtr ppOutputName);

    // IDxcBlob: slot 3 = GetBufferPointer, slot 4 = GetBufferSize
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr BlobGetBufferPointerDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeDelegate(IntPtr self);

    // IDxcBlobUtf8: slot 6 = GetStringPointer, slot 7 = GetStringLength
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr BlobUtf8GetStringPointerDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobUtf8GetStringLengthDelegate(IntPtr self);

    // IDxcIncludeHandler custom COM VTable (slots 0..3)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UnknownQueryInterfaceDelegate(IntPtr self, ref Guid riid, out IntPtr ppvObject);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint UnknownAddRefReleaseDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int IncludeLoadSourceDelegate(
        IntPtr self,
        IntPtr pFilenameWide,
        out IntPtr ppIncludeSource);

    private static readonly object LoadLock = new();
    private static volatile bool _loadAttempted;
    private static DxcCreateInstanceDelegate? _createInstance;
    private static string? _loadedDxcDirectory;

    public static bool IsAvailable => EnsureLoaded();
    public static string? LoadedDxcDirectory
    {
        get
        {
            EnsureLoaded();
            return _loadedDxcDirectory;
        }
    }

    private static bool EnsureLoaded()
    {
        if (_loadAttempted)
        {
            return _createInstance is not null;
        }

        lock (LoadLock)
        {
            if (_loadAttempted)
            {
                return _createInstance is not null;
            }

            foreach (var dir in EnumerateCandidateDirectories())
            {
                var dxcPath = Path.Combine(dir, "dxcompiler.dll");
                if (!File.Exists(dxcPath))
                {
                    continue;
                }

                // Load co-located dxil.dll first so DXC signs output DXIL containers for retail D3D12 PSOs.
                var dxilPath = Path.Combine(dir, "dxil.dll");
                if (File.Exists(dxilPath))
                {
                    NativeLibrary.TryLoad(dxilPath, out _);
                }

                if (NativeLibrary.TryLoad(dxcPath, out var hDxc)
                    && NativeLibrary.TryGetExport(hDxc, "DxcCreateInstance", out var exportPtr)
                    && exportPtr != IntPtr.Zero)
                {
                    _createInstance = Marshal.GetDelegateForFunctionPointer<DxcCreateInstanceDelegate>(exportPtr);
                    _loadedDxcDirectory = dir;
                    _loadAttempted = true;
                    return true;
                }
            }

            _loadAttempted = true;
            return false;
        }
    }

    private static IEnumerable<string> EnumerateCandidateDirectories()
    {
        var envDir = Environment.GetEnvironmentVariable("PBMM_DXC_DIR");
        if (!string.IsNullOrWhiteSpace(envDir) && Directory.Exists(envDir))
        {
            yield return envDir;
        }

        foreach (var seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(seed) || !Directory.Exists(seed))
            {
                continue;
            }

            yield return Path.Combine(seed, "runtime");
            yield return seed;

            var cur = new DirectoryInfo(seed);
            for (var depth = 0; depth < 7 && cur is not null; depth++, cur = cur.Parent)
            {
                yield return Path.Combine(cur.FullName, "publish", "runtime");
                yield return Path.Combine(cur.FullName, "runtime");
            }
        }
    }

    public static DxcSm6CompileResult CompileToSm6(
        byte[] hlslBytes,
        string sourceVfsPath,
        HlslStageKind stage,
        string entryPoint = "main",
        Func<string, byte[]?>? includeResolver = null)
    {
        if (!EnsureLoaded() || _createInstance is null)
        {
            return new DxcSm6CompileResult(
                Succeeded: false,
                SignedDxil: false,
                UsedBackwardsCompatFlag: false,
                UsedSourceNormalization: false,
                BytecodeLength: 0,
                DxilBytecode: null,
                Diagnostics: "dxcompiler.dll not found in candidate runtime directories");
        }

        var cleanUtf8 = StripUtf8Bom(hlslBytes);

        // Pass 1: Strict SM6 compile matching d3d12.dll RunDxcCompiler (-O3 -D<STAGE>_SHADER=1)
        var attempt1 = InvokeDxcOnce(cleanUtf8, sourceVfsPath, stage, entryPoint, includeResolver, backwardsCompat: false, normalizeIncludes: false);
        if (attempt1.Succeeded)
        {
            return attempt1;
        }

        // Pass 2: SM6 with DXC backwards compatibility flag (-Gec) for legacy HLSL constructs
        var attempt2 = InvokeDxcOnce(cleanUtf8, sourceVfsPath, stage, entryPoint, includeResolver, backwardsCompat: true, normalizeIncludes: false);
        if (attempt2.Succeeded)
        {
            return attempt2 with { UsedBackwardsCompatFlag = true };
        }

        // Pass 3: Normalize legacy 3DMigoto FX SamplerState `{ Filter = ...; }` blocks / CS samplers and compile
        var rawText = D3dxIniParser.DecodeUtf8(cleanUtf8);
        var normText = NormalizeSm5SourceForDxc(rawText, stage);
        var normBytes = Encoding.UTF8.GetBytes(normText);
        var attempt3 = InvokeDxcOnce(normBytes, sourceVfsPath, stage, entryPoint, includeResolver, backwardsCompat: true, normalizeIncludes: true);
        if (attempt3.Succeeded)
        {
            return attempt3 with { UsedBackwardsCompatFlag = true, UsedSourceNormalization = true };
        }

        return attempt1 with
        {
            Diagnostics = !string.IsNullOrWhiteSpace(attempt3.Diagnostics)
                ? attempt3.Diagnostics
                : attempt1.Diagnostics
        };
    }

    public static bool TryDisassembleDxil(
        byte[] dxilBytecode,
        out string listing,
        out string? diagnostics)
    {
        listing = string.Empty;
        diagnostics = null;
        if (dxilBytecode is not { Length: > 0 } || !EnsureLoaded() || _createInstance is null)
        {
            diagnostics = "DXIL bytecode empty or dxcompiler.dll unavailable";
            return false;
        }

        var clsidCompiler = CLSID_DxcCompiler;
        var iidCompiler3 = IID_IDxcCompiler3;
        IntPtr compilerPtr = IntPtr.Zero;
        IntPtr resultPtr = IntPtr.Zero;
        IntPtr errBlobPtr = IntPtr.Zero;
        IntPtr disasmBlobPtr = IntPtr.Zero;
        var pinnedObj = GCHandle.Alloc(dxilBytecode, GCHandleType.Pinned);

        try
        {
            var hrC = _createInstance(ref clsidCompiler, ref iidCompiler3, out compilerPtr);
            if (hrC < 0 || compilerPtr == IntPtr.Zero)
            {
                diagnostics = $"DxcCreateInstance(IDxcCompiler3) failed: 0x{hrC:X8}";
                return false;
            }

            var objBuf = new DxcBuffer
            {
                Ptr = pinnedObj.AddrOfPinnedObject(),
                Size = (nuint)dxilBytecode.Length,
                Encoding = 0u
            };

            var compilerVtbl = Marshal.ReadIntPtr(compilerPtr);
            var disasmFn = GetVtblDelegate<Compiler3DisassembleDelegate>(compilerVtbl, 4);
            var iidResult = IID_IDxcResult;
            var hrDisasm = disasmFn(compilerPtr, ref objBuf, ref iidResult, out resultPtr);
            if (hrDisasm < 0 || resultPtr == IntPtr.Zero)
            {
                diagnostics = $"IDxcCompiler3::Disassemble failed: 0x{hrDisasm:X8}";
                return false;
            }

            var resVtbl = Marshal.ReadIntPtr(resultPtr);
            var getStatusFn = GetVtblDelegate<ResultGetStatusDelegate>(resVtbl, 3);
            var hasOutputFn = GetVtblDelegate<ResultHasOutputDelegate>(resVtbl, 6);
            var getOutputFn = GetVtblDelegate<ResultGetOutputDelegate>(resVtbl, 7);

            if (hasOutputFn(resultPtr, DXC_OUT_ERRORS))
            {
                var iidUtf8Err = IID_IDxcBlobUtf8;
                if (getOutputFn(resultPtr, DXC_OUT_ERRORS, ref iidUtf8Err, out errBlobPtr, IntPtr.Zero) >= 0
                    && errBlobPtr != IntPtr.Zero)
                {
                    diagnostics = ReadDxcBlobUtf8(errBlobPtr)?.Trim();
                }
            }

            if (getStatusFn(resultPtr, out var statusHr) < 0 || statusHr < 0)
            {
                diagnostics ??= $"Disassemble status 0x{statusHr:X8}";
                return false;
            }

            if (!hasOutputFn(resultPtr, DXC_OUT_DISASSEMBLY))
            {
                diagnostics ??= "Disassemble produced no DXC_OUT_DISASSEMBLY blob";
                return false;
            }

            var iidUtf8 = IID_IDxcBlobUtf8;
            if (getOutputFn(resultPtr, DXC_OUT_DISASSEMBLY, ref iidUtf8, out disasmBlobPtr, IntPtr.Zero) < 0
                || disasmBlobPtr == IntPtr.Zero)
            {
                diagnostics ??= "GetOutput(DXC_OUT_DISASSEMBLY) failed";
                return false;
            }

            var text = ReadDxcBlobUtf8(disasmBlobPtr);
            if (string.IsNullOrWhiteSpace(text))
            {
                diagnostics ??= "Disassembled DXIL listing is empty";
                return false;
            }

            listing = text;
            return true;
        }
        finally
        {
            pinnedObj.Free();
            ReleaseCom(ref disasmBlobPtr);
            ReleaseCom(ref errBlobPtr);
            ReleaseCom(ref resultPtr);
            ReleaseCom(ref compilerPtr);
        }
    }

    public static string NormalizeSm5SourceForDxc(string hlslText, HlslStageKind stage)
    {
        return HlslDx12Shim.NormalizeHlslForDx12Dxc(hlslText, isComputeShader: stage == HlslStageKind.Compute);
    }

    public static bool IsDxilContainer(ReadOnlySpan<byte> bytes, out bool isSigned)
    {
        isSigned = false;
        if (bytes.Length < 32)
        {
            return false;
        }

        if (bytes[0] != (byte)'D' || bytes[1] != (byte)'X' || bytes[2] != (byte)'B' || bytes[3] != (byte)'C')
        {
            return false;
        }

        for (var i = 4; i < 20; i++)
        {
            if (bytes[i] != 0)
            {
                isSigned = true;
                break;
            }
        }

        var chunkCount = BitConverter.ToUInt32(bytes.Slice(28, 4));
        if (chunkCount > 256 || 32 + chunkCount * 4 > bytes.Length)
        {
            return false;
        }

        for (var i = 0; i < chunkCount; i++)
        {
            var offset = (int)BitConverter.ToUInt32(bytes.Slice(32 + i * 4, 4));
            if (offset >= 0 && offset <= bytes.Length - 8
                && bytes[offset] == (byte)'D'
                && bytes[offset + 1] == (byte)'X'
                && bytes[offset + 2] == (byte)'I'
                && bytes[offset + 3] == (byte)'L')
            {
                return true;
            }
        }

        return false;
    }

    private static DxcSm6CompileResult InvokeDxcOnce(
        byte[] utf8Bytes,
        string sourceVfsPath,
        HlslStageKind stage,
        string entryPoint,
        Func<string, byte[]?>? includeResolver,
        bool backwardsCompat,
        bool normalizeIncludes)
    {
        var profile = stage switch
        {
            HlslStageKind.Vertex => "vs_6_0",
            HlslStageKind.Pixel => "ps_6_0",
            HlslStageKind.Compute => "cs_6_0",
            HlslStageKind.Geometry => "gs_6_0",
            HlslStageKind.Hull => "hs_6_0",
            HlslStageKind.Domain => "ds_6_0",
            _ => "cs_6_0"
        };

        var stageMacro = stage switch
        {
            HlslStageKind.Vertex => "VERTEX_SHADER",
            HlslStageKind.Pixel => "PIXEL_SHADER",
            HlslStageKind.Compute => "COMPUTE_SHADER",
            HlslStageKind.Geometry => "GEOMETRY_SHADER",
            HlslStageKind.Hull => "HULL_SHADER",
            HlslStageKind.Domain => "DOMAIN_SHADER",
            _ => "COMPUTE_SHADER"
        };

        var clsidUtils = CLSID_DxcUtils;
        var iidUtils = IID_IDxcUtils;
        var clsidCompiler = CLSID_DxcCompiler;
        var iidCompiler3 = IID_IDxcCompiler3;

        IntPtr utilsPtr = IntPtr.Zero;
        IntPtr compilerPtr = IntPtr.Zero;
        IntPtr resultPtr = IntPtr.Zero;
        IntPtr errBlobPtr = IntPtr.Zero;
        IntPtr objBlobPtr = IntPtr.Zero;

        IntPtr includeComPtr = IntPtr.Zero;
        IntPtr includeVtblPtr = IntPtr.Zero;
        UnknownQueryInterfaceDelegate? qiDel = null;
        UnknownAddRefReleaseDelegate? addRefDel = null;
        UnknownAddRefReleaseDelegate? relDel = null;
        IncludeLoadSourceDelegate? loadSrcDel = null;

        var argPtrs = new List<IntPtr>();
        IntPtr argArrayPtr = IntPtr.Zero;
        var pinnedSource = GCHandle.Alloc(utf8Bytes, GCHandleType.Pinned);

        try
        {
            var hrU = _createInstance!(ref clsidUtils, ref iidUtils, out utilsPtr);
            var hrC = _createInstance!(ref clsidCompiler, ref iidCompiler3, out compilerPtr);
            if (hrU < 0 || hrC < 0 || utilsPtr == IntPtr.Zero || compilerPtr == IntPtr.Zero)
            {
                return new DxcSm6CompileResult(false, false, backwardsCompat, normalizeIncludes, 0, null,
                    $"DxcCreateInstance failed (utils=0x{hrU:X8}, compiler=0x{hrC:X8})");
            }

            var utilsVtbl = Marshal.ReadIntPtr(utilsPtr);
            var createBlobFn = GetVtblDelegate<UtilsCreateBlobDelegate>(utilsVtbl, 6);

            if (includeResolver is not null)
            {
                qiDel = (IntPtr self, ref Guid riid, out IntPtr ppv) =>
                {
                    if (riid == IID_IUnknown || riid == IID_IDxcIncludeHandler)
                    {
                        ppv = self;
                        return 0;
                    }
                    ppv = IntPtr.Zero;
                    return E_NOINTERFACE;
                };
                addRefDel = _ => 1u;
                relDel = _ => 1u;
                loadSrcDel = (IntPtr _, IntPtr pFilenameWide, out IntPtr ppIncludeSource) =>
                {
                    ppIncludeSource = IntPtr.Zero;
                    var rawInc = (Marshal.PtrToStringUni(pFilenameWide) ?? string.Empty).Replace('\\', '/').Trim();
                    if (rawInc.StartsWith("./", StringComparison.Ordinal))
                    {
                        rawInc = rawInc[2..];
                    }

                    var incBytes = includeResolver(rawInc);
                    if (incBytes is null)
                    {
                        var baseName = Path.GetFileName(rawInc);
                        if (!string.IsNullOrEmpty(baseName) && !baseName.Equals(rawInc, StringComparison.OrdinalIgnoreCase))
                        {
                            incBytes = includeResolver(baseName);
                        }
                    }

                    if (incBytes is null)
                    {
                        return E_FILENOTFOUND;
                    }

                    var cleanInc = StripUtf8Bom(incBytes);
                    if (normalizeIncludes)
                    {
                        var incText = D3dxIniParser.DecodeUtf8(cleanInc);
                        cleanInc = Encoding.UTF8.GetBytes(NormalizeSm5SourceForDxc(incText, stage));
                    }

                    var pinnedInc = GCHandle.Alloc(cleanInc, GCHandleType.Pinned);
                    try
                    {
                        return createBlobFn(utilsPtr, pinnedInc.AddrOfPinnedObject(), (uint)cleanInc.Length, DXC_CP_UTF8, out ppIncludeSource);
                    }
                    finally
                    {
                        pinnedInc.Free();
                    }
                };

                includeVtblPtr = Marshal.AllocHGlobal(IntPtr.Size * 4);
                Marshal.WriteIntPtr(includeVtblPtr, 0, Marshal.GetFunctionPointerForDelegate(qiDel));
                Marshal.WriteIntPtr(includeVtblPtr, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(addRefDel));
                Marshal.WriteIntPtr(includeVtblPtr, IntPtr.Size * 2, Marshal.GetFunctionPointerForDelegate(relDel));
                Marshal.WriteIntPtr(includeVtblPtr, IntPtr.Size * 3, Marshal.GetFunctionPointerForDelegate(loadSrcDel));
                includeComPtr = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(includeComPtr, 0, includeVtblPtr);
            }

            var args = new List<string>
            {
                SanitizeDxcVirtualSourceName(sourceVfsPath),
                "-E", entryPoint,
                "-T", profile,
                "-O3",
                $"-D{stageMacro}=1"
            };
            if (backwardsCompat)
            {
                args.Add("-Gec");
            }

            foreach (var a in args)
            {
                argPtrs.Add(Marshal.StringToHGlobalUni(a));
            }

            argArrayPtr = Marshal.AllocHGlobal(IntPtr.Size * argPtrs.Count);
            for (var i = 0; i < argPtrs.Count; i++)
            {
                Marshal.WriteIntPtr(argArrayPtr, i * IntPtr.Size, argPtrs[i]);
            }

            var srcBuf = new DxcBuffer
            {
                Ptr = pinnedSource.AddrOfPinnedObject(),
                Size = (nuint)utf8Bytes.Length,
                Encoding = DXC_CP_UTF8
            };

            var compilerVtbl = Marshal.ReadIntPtr(compilerPtr);
            var compileFn = GetVtblDelegate<Compiler3CompileDelegate>(compilerVtbl, 3);
            var iidResult = IID_IDxcResult;
            var hrCompile = compileFn(
                compilerPtr,
                ref srcBuf,
                argArrayPtr,
                (uint)argPtrs.Count,
                includeComPtr,
                ref iidResult,
                out resultPtr);

            if (hrCompile < 0 || resultPtr == IntPtr.Zero)
            {
                return new DxcSm6CompileResult(false, false, backwardsCompat, normalizeIncludes, 0, null,
                    $"IDxcCompiler3::Compile failed with HRESULT 0x{hrCompile:X8}");
            }

            var resVtbl = Marshal.ReadIntPtr(resultPtr);
            var getStatusFn = GetVtblDelegate<ResultGetStatusDelegate>(resVtbl, 3);
            var hasOutputFn = GetVtblDelegate<ResultHasOutputDelegate>(resVtbl, 6);
            var getOutputFn = GetVtblDelegate<ResultGetOutputDelegate>(resVtbl, 7);

            string? diagText = null;
            if (hasOutputFn(resultPtr, DXC_OUT_ERRORS))
            {
                var iidUtf8 = IID_IDxcBlobUtf8;
                if (getOutputFn(resultPtr, DXC_OUT_ERRORS, ref iidUtf8, out errBlobPtr, IntPtr.Zero) >= 0 && errBlobPtr != IntPtr.Zero)
                {
                    diagText = ReadDxcBlobUtf8(errBlobPtr);
                }
            }

            if (getStatusFn(resultPtr, out var statusHr) < 0 || statusHr < 0)
            {
                return new DxcSm6CompileResult(
                    Succeeded: false,
                    SignedDxil: false,
                    UsedBackwardsCompatFlag: backwardsCompat,
                    UsedSourceNormalization: normalizeIncludes,
                    BytecodeLength: 0,
                    DxilBytecode: null,
                    Diagnostics: string.IsNullOrWhiteSpace(diagText) ? $"DXC status 0x{statusHr:X8}" : diagText.Trim());
            }

            var iidBlob = IID_IDxcBlob;
            if (getOutputFn(resultPtr, DXC_OUT_OBJECT, ref iidBlob, out objBlobPtr, IntPtr.Zero) < 0 || objBlobPtr == IntPtr.Zero)
            {
                return new DxcSm6CompileResult(false, false, backwardsCompat, normalizeIncludes, 0, null,
                    "DXC succeeded without DXC_OUT_OBJECT output");
            }

            var objVtbl = Marshal.ReadIntPtr(objBlobPtr);
            var getBufPtr = GetVtblDelegate<BlobGetBufferPointerDelegate>(objVtbl, 3);
            var getBufSize = GetVtblDelegate<BlobGetBufferSizeDelegate>(objVtbl, 4);
            var rawPtr = getBufPtr(objBlobPtr);
            var rawLen = (int)getBufSize(objBlobPtr);
            if (rawPtr == IntPtr.Zero || rawLen <= 0)
            {
                return new DxcSm6CompileResult(false, false, backwardsCompat, normalizeIncludes, 0, null,
                    "DXC returned empty object blob");
            }

            var dxilBytes = new byte[rawLen];
            Marshal.Copy(rawPtr, dxilBytes, 0, rawLen);
            var isDxil = IsDxilContainer(dxilBytes, out var isSigned);
            if (!isDxil)
            {
                return new DxcSm6CompileResult(false, false, backwardsCompat, normalizeIncludes, rawLen, null,
                    "Compiled object is not a valid DXIL container");
            }

            return new DxcSm6CompileResult(
                Succeeded: true,
                SignedDxil: isSigned,
                UsedBackwardsCompatFlag: backwardsCompat,
                UsedSourceNormalization: normalizeIncludes,
                BytecodeLength: rawLen,
                DxilBytecode: dxilBytes,
                Diagnostics: string.IsNullOrWhiteSpace(diagText) ? null : diagText.Trim());
        }
        finally
        {
            pinnedSource.Free();
            ReleaseCom(ref objBlobPtr);
            ReleaseCom(ref errBlobPtr);
            ReleaseCom(ref resultPtr);
            ReleaseCom(ref compilerPtr);
            ReleaseCom(ref utilsPtr);

            foreach (var p in argPtrs)
            {
                if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
            }
            if (argArrayPtr != IntPtr.Zero) Marshal.FreeHGlobal(argArrayPtr);
            if (includeComPtr != IntPtr.Zero) Marshal.FreeHGlobal(includeComPtr);
            if (includeVtblPtr != IntPtr.Zero) Marshal.FreeHGlobal(includeVtblPtr);
            GC.KeepAlive(qiDel);
            GC.KeepAlive(addRefDel);
            GC.KeepAlive(relDel);
            GC.KeepAlive(loadSrcDel);
        }
    }

    private static string SanitizeDxcVirtualSourceName(string? sourceVfsPath)
    {
        if (string.IsNullOrWhiteSpace(sourceVfsPath))
        {
            return "shader.hlsl";
        }

        // IDxcCompiler3::Compile converts positional CLI args via system ANSI codepage (e.g. CP936),
        // turning unrepresentable Unicode (such as Korean Hangul on Chinese Windows) into '?' which
        // triggers Clang wildcard expansion failure (`error reading '...'`). Keep virtual names pure ASCII.
        var sb = new StringBuilder(sourceVfsPath.Length);
        foreach (var ch in sourceVfsPath)
        {
            if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-' or '.' or '/')
            {
                sb.Append(ch);
            }
            else if (ch == '\\')
            {
                sb.Append('/');
            }
            else
            {
                sb.Append('_');
            }
        }
        var res = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(res) ? "shader.hlsl" : res;
    }

    private static byte[] StripUtf8Bom(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            var trimmed = new byte[bytes.Length - 3];
            Buffer.BlockCopy(bytes, 3, trimmed, 0, trimmed.Length);
            return trimmed;
        }
        return bytes;
    }

    private static string? ReadDxcBlobUtf8(IntPtr blobUtf8Ptr)
    {
        var vtbl = Marshal.ReadIntPtr(blobUtf8Ptr);
        var getPtr = GetVtblDelegate<BlobUtf8GetStringPointerDelegate>(vtbl, 6);
        var getLen = GetVtblDelegate<BlobUtf8GetStringLengthDelegate>(vtbl, 7);
        var p = getPtr(blobUtf8Ptr);
        var len = (int)getLen(blobUtf8Ptr);
        if (p == IntPtr.Zero || len <= 0) return null;
        var buf = new byte[len];
        Marshal.Copy(p, buf, 0, len);
        return Encoding.UTF8.GetString(buf).TrimEnd('\0');
    }

    private static T GetVtblDelegate<T>(IntPtr vtbl, int slot) where T : Delegate
    {
        var fnPtr = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    private static void ReleaseCom(ref IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        var vtbl = Marshal.ReadIntPtr(ptr);
        var rel = GetVtblDelegate<ReleaseDelegate>(vtbl, 2);
        rel(ptr);
        ptr = IntPtr.Zero;
    }
}
