using System.Runtime.InteropServices;
using System.Text;

namespace ProjectBunny.Core.Services.ConverterV4.Reflection;

internal static class D3dCompilerInterop
{
    private const string DllName = "d3dcompiler_47.dll";
    private const uint D3DCOMPILE_ENABLE_BACKWARDS_COMPATIBILITY = 1u << 12;
    private const uint D3DCOMPILE_OPTIMIZATION_LEVEL1 = 1u << 15;

    private static readonly Guid IID_ID3D11ShaderReflection = new("8d536ca1-0cca-4956-a837-786963755584");

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    private static extern int D3DCompile(
        IntPtr pSrcData,
        nuint SrcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        IntPtr pDefines,
        IntPtr pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint Flags1,
        uint Flags2,
        out IntPtr ppCode,
        out IntPtr ppErrorMsgs);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    private static extern int D3DReflect(
        IntPtr pSrcData,
        nuint SrcDataSize,
        ref Guid pInterface,
        out IntPtr ppReflector);

    // Minimal COM VTable delegates for ID3DBlob
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr BlobGetBufferPointerDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeDelegate(IntPtr self);

    // ID3D11ShaderReflection VTable methods (IUnknown 0..2, then 3..22):
    // 3: GetDesc
    // 4: GetConstantBufferByIndex
    // 5: GetConstantBufferByName
    // 6: GetResourceBindingDesc
    // 7: GetInputParameterDesc
    // 8: GetOutputParameterDesc
    // 9: GetPatchConstantParameterDesc
    // 10: GetVariableByName
    // 11: GetResourceBindingDescByName
    // 12: GetMovInstructionCount
    // 13: GetMovcInstructionCount
    // 14: GetConversionInstructionCount
    // 15: GetBitwiseInstructionCount
    // 16: GetGSInputPrimitive
    // 17: IsSampleFrequencyShader
    // 18: GetNumInterfaceSlots
    // 19: GetMinFeatureLevel
    // 20: GetThreadGroupSize
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReflectionGetDescDelegate(IntPtr self, out D3D11_SHADER_DESC pDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr ReflectionGetConstantBufferByIndexDelegate(IntPtr self, uint BufferIndex);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReflectionGetResourceBindingDescDelegate(IntPtr self, uint ResourceIndex, out D3D11_SHADER_INPUT_BIND_DESC pDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReflectionGetParameterDescDelegate(IntPtr self, uint ParameterIndex, out D3D11_SIGNATURE_PARAMETER_DESC pDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReflectionGetThreadGroupSizeDelegate(IntPtr self, out uint pSizeX, out uint pSizeY, out uint pSizeZ);

    // ID3D11ShaderReflectionConstantBuffer (NOT IUnknown! Pure interface starting at slot 0):
    // 0: GetDesc
    // 1: GetVariableByIndex
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CBufferGetDescDelegate(IntPtr self, out D3D11_SHADER_BUFFER_DESC pDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr CBufferGetVariableByIndexDelegate(IntPtr self, uint Index);

    // ID3D11ShaderReflectionVariable (slot 0: GetDesc)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VariableGetDescDelegate(IntPtr self, out D3D11_SHADER_VARIABLE_DESC pDesc);

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_SHADER_DESC
    {
        public uint Version;
        public IntPtr Creator;
        public uint Flags;
        public uint ConstantBuffers;
        public uint BoundResources;
        public uint InputParameters;
        public uint OutputParameters;
        public uint InstructionCount;
        public uint TempRegisterCount;
        public uint TempArrayCount;
        public uint DefCount;
        public uint DclCount;
        public uint TextureNormalInstructions;
        public uint TextureLoadInstructions;
        public uint TextureCompInstructions;
        public uint TextureBiasInstructions;
        public uint TextureGradientInstructions;
        public uint FloatInstructionCount;
        public uint IntInstructionCount;
        public uint UintInstructionCount;
        public uint StaticFlowControlCount;
        public uint DynamicFlowControlCount;
        public uint MacroInstructionCount;
        public uint ArrayInstructionCount;
        public uint CutInstructionCount;
        public uint EmitInstructionCount;
        public uint GSOutputTopology;
        public uint GSMaxOutputVertexCount;
        public uint InputPrimitive;
        public uint PatchConstantParameters;
        public uint cGSInstanceCount;
        public uint cControlPoints;
        public uint HSOutputPrimitive;
        public uint HSPartitioning;
        public uint TessellatorDomain;
        public uint cBarrierInstructions;
        public uint cInterlockedInstructions;
        public uint cTextureStoreInstructions;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_SHADER_INPUT_BIND_DESC
    {
        public IntPtr Name;
        public uint Type;
        public uint BindPoint;
        public uint BindCount;
        public uint uFlags;
        public uint ReturnType;
        public uint Dimension;
        public uint NumSamples;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_SIGNATURE_PARAMETER_DESC
    {
        public IntPtr SemanticName;
        public uint SemanticIndex;
        public uint Register;
        public uint SystemValueType;
        public uint ComponentType;
        public byte Mask;
        public byte ReadWriteMask;
        public uint Stream;
        public uint MinPrecision;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_SHADER_BUFFER_DESC
    {
        public IntPtr Name;
        public uint Type;
        public uint Variables;
        public uint Size;
        public uint uFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_SHADER_VARIABLE_DESC
    {
        public IntPtr Name;
        public uint StartOffset;
        public uint Size;
        public uint uFlags;
        public IntPtr DefaultValue;
        public uint StartTexture;
        public uint TextureSize;
        public uint StartSampler;
        public uint SamplerSize;
    }

    // Virtual file-system ID3DInclude implementation so `#include "s015.hlsl"` inside archives resolves seamlessly!
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int IncludeOpenDelegate(
        IntPtr self,
        int includeType,
        IntPtr pFileName,
        IntPtr pParentData,
        out IntPtr ppData,
        out uint pBytes);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int IncludeCloseDelegate(
        IntPtr self,
        IntPtr pData);

    public static HlslStageReflection CompileAndReflect(
        byte[] hlslUtf8Bytes,
        string sourceVfsPath,
        HlslStageKind stage,
        string entryPoint = "main",
        Func<string, byte[]?>? includeResolver = null)
    {
        var target = stage switch
        {
            HlslStageKind.Vertex => "vs_5_0",
            HlslStageKind.Pixel => "ps_5_0",
            HlslStageKind.Compute => "cs_5_0",
            HlslStageKind.Geometry => "gs_5_0",
            HlslStageKind.Hull => "hs_5_0",
            HlslStageKind.Domain => "ds_5_0",
            _ => "cs_5_0"
        };

        var stageMacroName = stage switch
        {
            HlslStageKind.Vertex => "VERTEX_SHADER",
            HlslStageKind.Pixel => "PIXEL_SHADER",
            HlslStageKind.Compute => "COMPUTE_SHADER",
            HlslStageKind.Geometry => "GEOMETRY_SHADER",
            HlslStageKind.Hull => "HULL_SHADER",
            HlslStageKind.Domain => "DOMAIN_SHADER",
            _ => "COMPUTE_SHADER"
        };

        var macroNamePtr = Marshal.StringToHGlobalAnsi(stageMacroName);
        var macroValPtr = Marshal.StringToHGlobalAnsi("1");
        var definesPtr = Marshal.AllocHGlobal(IntPtr.Size * 4);
        Marshal.WriteIntPtr(definesPtr, 0, macroNamePtr);
        Marshal.WriteIntPtr(definesPtr, IntPtr.Size, macroValPtr);
        Marshal.WriteIntPtr(definesPtr, IntPtr.Size * 2, IntPtr.Zero);
        Marshal.WriteIntPtr(definesPtr, IntPtr.Size * 3, IntPtr.Zero);

        var allocatedIncludeBuffers = new List<IntPtr>();
        IntPtr includeComPtr = IntPtr.Zero;
        IntPtr includeVtblPtr = IntPtr.Zero;
        IncludeOpenDelegate? openDel = null;
        IncludeCloseDelegate? closeDel = null;

        if (includeResolver is not null)
        {
            openDel = (IntPtr _, int _, IntPtr pFileName, IntPtr _, out IntPtr ppData, out uint pBytes) =>
            {
                ppData = IntPtr.Zero;
                pBytes = 0;
                var incName = Marshal.PtrToStringAnsi(pFileName) ?? string.Empty;
                var rawInc = includeResolver(incName);
                if (rawInc is null)
                {
                    return unchecked((int)0x80070002); // E_FILENOTFOUND
                }
                var data = StripBom(rawInc);
                var buf = Marshal.AllocHGlobal(Math.Max(1, data.Length));
                if (data.Length > 0) Marshal.Copy(data, 0, buf, data.Length);
                allocatedIncludeBuffers.Add(buf);
                ppData = buf;
                pBytes = (uint)data.Length;
                return 0;
            };
            closeDel = (_, _) => 0;

            includeVtblPtr = Marshal.AllocHGlobal(IntPtr.Size * 2);
            Marshal.WriteIntPtr(includeVtblPtr, 0, Marshal.GetFunctionPointerForDelegate(openDel));
            Marshal.WriteIntPtr(includeVtblPtr, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(closeDel));
            includeComPtr = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(includeComPtr, 0, includeVtblPtr);
        }

        var cleanSrc = StripBom(hlslUtf8Bytes);
        var pinnedSrc = GCHandle.Alloc(cleanSrc, GCHandleType.Pinned);
        IntPtr codeBlob = IntPtr.Zero;
        IntPtr errBlob = IntPtr.Zero;
        try
        {
            var hr = D3DCompile(
                pinnedSrc.AddrOfPinnedObject(),
                (nuint)cleanSrc.Length,
                sourceVfsPath,
                definesPtr,
                includeComPtr,
                entryPoint,
                target,
                D3DCOMPILE_OPTIMIZATION_LEVEL1,
                0,
                out codeBlob,
                out errBlob);

            if (hr < 0 || codeBlob == IntPtr.Zero)
            {
                ReleaseCom(ref codeBlob);
                ReleaseCom(ref errBlob);
                // Retry once with backwards compatibility flag for older SM4-style syntax in legacy 3DMigoto shaders
                hr = D3DCompile(
                    pinnedSrc.AddrOfPinnedObject(),
                    (nuint)cleanSrc.Length,
                    sourceVfsPath,
                    definesPtr,
                    includeComPtr,
                    entryPoint,
                    target,
                    D3DCOMPILE_ENABLE_BACKWARDS_COMPATIBILITY,
                    0,
                    out codeBlob,
                    out errBlob);
            }

            if (hr < 0 || codeBlob == IntPtr.Zero)
            {
                var errMsg = ReadBlobAnsi(errBlob) ?? $"D3DCompile failed with HRESULT 0x{hr:X8}";
                return new HlslStageReflection(
                    stage, entryPoint, sourceVfsPath,
                    CompileSucceeded: false,
                    CompileError: errMsg.Trim(),
                    ThreadGroupSize: (0, 0, 0),
                    InputParameterCount: 0,
                    OutputParameterCount: 0,
                    OutputSemantics: [],
                    BoundResources: [],
                    ConstantBuffers: []);
            }

            var bytecodePtr = GetBlobPointer(codeBlob);
            var bytecodeSize = GetBlobSize(codeBlob);
            return ReflectBytecode(bytecodePtr, bytecodeSize, stage, entryPoint, sourceVfsPath);
        }
        finally
        {
            pinnedSrc.Free();
            ReleaseCom(ref codeBlob);
            ReleaseCom(ref errBlob);
            Marshal.FreeHGlobal(macroNamePtr);
            Marshal.FreeHGlobal(macroValPtr);
            Marshal.FreeHGlobal(definesPtr);
            foreach (var b in allocatedIncludeBuffers) Marshal.FreeHGlobal(b);
            if (includeComPtr != IntPtr.Zero) Marshal.FreeHGlobal(includeComPtr);
            if (includeVtblPtr != IntPtr.Zero) Marshal.FreeHGlobal(includeVtblPtr);
            GC.KeepAlive(openDel);
            GC.KeepAlive(closeDel);
        }
    }

    public static HlslStageReflection ReflectPrecompiledDxbc(
        byte[] dxbcBytes,
        string sourceVfsPath,
        HlslStageKind stage)
    {
        var pinned = GCHandle.Alloc(dxbcBytes, GCHandleType.Pinned);
        try
        {
            return ReflectBytecode(pinned.AddrOfPinnedObject(), (nuint)dxbcBytes.Length, stage, "binary", sourceVfsPath);
        }
        finally
        {
            pinned.Free();
        }
    }

    private static HlslStageReflection ReflectBytecode(
        IntPtr ptr,
        nuint size,
        HlslStageKind stage,
        string entryPoint,
        string sourceVfsPath)
    {
        var iid = IID_ID3D11ShaderReflection;
        IntPtr refl = IntPtr.Zero;
        try
        {
            var hr = D3DReflect(ptr, size, ref iid, out refl);
            if (hr < 0 || refl == IntPtr.Zero)
            {
                return new HlslStageReflection(
                    stage, entryPoint, sourceVfsPath,
                    CompileSucceeded: false,
                    CompileError: $"D3DReflect failed with HRESULT 0x{hr:X8}",
                    ThreadGroupSize: (0, 0, 0),
                    InputParameterCount: 0,
                    OutputParameterCount: 0,
                    OutputSemantics: [],
                    BoundResources: [],
                    ConstantBuffers: []);
            }

            var vtbl = Marshal.ReadIntPtr(refl);
            var getDesc = GetVtblDelegate<ReflectionGetDescDelegate>(vtbl, 3);
            var getCbByIdx = GetVtblDelegate<ReflectionGetConstantBufferByIndexDelegate>(vtbl, 4);
            var getBindDesc = GetVtblDelegate<ReflectionGetResourceBindingDescDelegate>(vtbl, 6);
            var getOutParam = GetVtblDelegate<ReflectionGetParameterDescDelegate>(vtbl, 8);
            var getTgSize = GetVtblDelegate<ReflectionGetThreadGroupSizeDelegate>(vtbl, 20);

            getDesc(refl, out var desc);
            uint tgx = 0, tgy = 0, tgz = 0;
            if (stage == HlslStageKind.Compute)
            {
                getTgSize(refl, out tgx, out tgy, out tgz);
            }

            var boundList = new List<HlslBoundResourceDesc>((int)desc.BoundResources);
            for (uint r = 0; r < desc.BoundResources; r++)
            {
                if (getBindDesc(refl, r, out var bd) >= 0)
                {
                    var rName = Marshal.PtrToStringAnsi(bd.Name) ?? string.Empty;
                    var kind = bd.Type <= 11 ? (HlslResourceKind)bd.Type : HlslResourceKind.Other;
                    var dim = bd.Dimension <= 11 ? (HlslSrvDimension)bd.Dimension : HlslSrvDimension.Unknown;
                    boundList.Add(new HlslBoundResourceDesc(
                        rName, kind, bd.BindPoint, bd.BindCount, dim, bd.NumSamples, bd.ReturnType));
                }
            }

            var outSems = new List<string>((int)desc.OutputParameters);
            for (uint p = 0; p < desc.OutputParameters; p++)
            {
                if (getOutParam(refl, p, out var pd) >= 0)
                {
                    var sem = Marshal.PtrToStringAnsi(pd.SemanticName) ?? "OUT";
                    outSems.Add($"{sem}{pd.SemanticIndex}");
                }
            }

            var cbList = new List<HlslCBufferDesc>((int)desc.ConstantBuffers);
            for (uint c = 0; c < desc.ConstantBuffers; c++)
            {
                var cbPtr = getCbByIdx(refl, c);
                if (cbPtr == IntPtr.Zero) continue;
                var cbVtbl = Marshal.ReadIntPtr(cbPtr);
                var cbGetDesc = GetVtblDelegate<CBufferGetDescDelegate>(cbVtbl, 0);
                var cbGetVar = GetVtblDelegate<CBufferGetVariableByIndexDelegate>(cbVtbl, 1);
                if (cbGetDesc(cbPtr, out var cbd) >= 0)
                {
                    var cbName = Marshal.PtrToStringAnsi(cbd.Name) ?? string.Empty;
                    var vars = new List<HlslCBufferVarDesc>((int)cbd.Variables);
                    for (uint v = 0; v < cbd.Variables; v++)
                    {
                        var vPtr = cbGetVar(cbPtr, v);
                        if (vPtr == IntPtr.Zero) continue;
                        var vVtbl = Marshal.ReadIntPtr(vPtr);
                        var varGetDesc = GetVtblDelegate<VariableGetDescDelegate>(vVtbl, 0);
                        if (varGetDesc(vPtr, out var vd) >= 0)
                        {
                            // Only record variables actually referenced in shader bytecode (D3D_SVF_USED = 2)
                            if ((vd.uFlags & 2u) != 0)
                            {
                                var vName = Marshal.PtrToStringAnsi(vd.Name) ?? string.Empty;
                                vars.Add(new HlslCBufferVarDesc(vName, vd.StartOffset, vd.Size));
                            }
                        }
                    }
                    cbList.Add(new HlslCBufferDesc(cbName, cbd.Size, vars));
                }
            }

            return new HlslStageReflection(
                stage,
                entryPoint,
                sourceVfsPath,
                CompileSucceeded: true,
                CompileError: null,
                ThreadGroupSize: (tgx, tgy, tgz),
                InputParameterCount: desc.InputParameters,
                OutputParameterCount: desc.OutputParameters,
                OutputSemantics: outSems,
                BoundResources: boundList,
                ConstantBuffers: cbList);
        }
        finally
        {
            ReleaseCom(ref refl);
        }
    }

    private static T GetVtblDelegate<T>(IntPtr vtbl, int slot) where T : Delegate
    {
        var fnPtr = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    private static IntPtr GetBlobPointer(IntPtr blob)
    {
        var vtbl = Marshal.ReadIntPtr(blob);
        var fn = GetVtblDelegate<BlobGetBufferPointerDelegate>(vtbl, 3);
        return fn(blob);
    }

    private static nuint GetBlobSize(IntPtr blob)
    {
        var vtbl = Marshal.ReadIntPtr(blob);
        var fn = GetVtblDelegate<BlobGetBufferSizeDelegate>(vtbl, 4);
        return fn(blob);
    }

    private static string? ReadBlobAnsi(IntPtr blob)
    {
        if (blob == IntPtr.Zero) return null;
        var ptr = GetBlobPointer(blob);
        var size = (int)GetBlobSize(blob);
        if (ptr == IntPtr.Zero || size <= 0) return null;
        var bytes = new byte[size];
        Marshal.Copy(ptr, bytes, 0, size);
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }

    private static byte[] StripBom(byte[] raw)
    {
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            return raw[3..];
        }
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            return new UTF8Encoding(false).GetBytes(Encoding.Unicode.GetString(raw, 2, raw.Length - 2));
        }
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
        {
            return new UTF8Encoding(false).GetBytes(Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2));
        }
        return raw;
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
