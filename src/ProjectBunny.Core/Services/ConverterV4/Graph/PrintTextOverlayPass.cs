using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Translates DX11 ZZMIv1/XXMI PrintText overlay invocations:
///   Resource\ZZMIv1\Text = ref ResourceHelpText
///   Resource\ZZMIv1\TextParams = ref ResourceHelpTextParams
///   run = CommandList\ZZMIv1\PrintText
/// into a pre-rendered RGBA DDS texture drawn via DX12 generic_draw_2d_dx12.hlsl
/// in Present/CommandList, preserving the author's original $help / $active gating.
/// </summary>
internal static class PrintTextOverlayPass
{
    public const string DrawShaderSectionPrefix = "CustomShader_V4_PrintText_";

    private static readonly Regex PrintTextAssignTextRegex = new(
        @"^Resource\\(?:ZZMIv1|ZZMI|XXMI)\\Text$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PrintTextAssignParamsRegex = new(
        @"^Resource\\(?:ZZMIv1|ZZMI|XXMI)\\TextParams$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExternalDeltaTimeRegex = new(
        @"\$\\Time\\DeltaTime\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PrintTextRunRegex = new(
        @"^(?:CommandList|CustomShader)\\(?:ZZMIv1|ZZMI|XXMI)\\PrintText$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal readonly record struct PrintTextLayout(
        float NdcLeft,
        float NdcTop,
        float NdcRight,
        float NdcBottom,
        byte FgR,
        byte FgG,
        byte FgB,
        byte BgR,
        byte BgG,
        byte BgB,
        byte BgA,
        float PadX,
        float PadY);

    public static void Apply(ModExecutionGraph meg)
    {
        var emittedCount = 0;
        var cacheByKey = new Dictionary<string, (string ResName, string ShaderName, PrintTextLayout Layout)>(StringComparer.OrdinalIgnoreCase);

        for (var docIdx = 0; docIdx < meg.Documents.Count; docIdx++)
        {
            var doc = meg.Documents[docIdx];
            var newSections = new List<IniSectionNode>(doc.Sections.Count);
            var docChanged = false;

            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is not (IniSectionKind.CommandList or IniSectionKind.Present))
                {
                    newSections.Add(sec);
                    continue;
                }

                var rewritten = RewriteBlock(sec.Statements, meg, cacheByKey, ref emittedCount, out var secChanged);
                if (secChanged)
                {
                    docChanged = true;
                    newSections.Add(sec with { Statements = rewritten });
                }
                else
                {
                    newSections.Add(sec);
                }
            }

            if (docChanged)
            {
                meg.Documents[docIdx] = doc with { Sections = newSections };
            }
        }

        LowerExternalDeltaTime(meg);
    }

    /// <summary>
    /// Rewrites DX11 external timing namespace variable <c>$\Time\DeltaTime</c> into a self-contained
    /// DX12 per-frame delta variable <c>$pb_v4_dt</c> computed from built-in <c>time</c> in [Present].
    /// </summary>
    internal static void LowerExternalDeltaTime(ModExecutionGraph meg)
    {
        var replacedAny = false;
        for (var docIdx = 0; docIdx < meg.Documents.Count; docIdx++)
        {
            var doc = meg.Documents[docIdx];
            var docChanged = false;
            var newSections = new List<IniSectionNode>(doc.Sections.Count);
            foreach (var sec in doc.Sections)
            {
                var rewritten = RewriteDeltaTimeBlock(sec.Statements, out var secChanged);
                if (secChanged)
                {
                    docChanged = true;
                    replacedAny = true;
                    newSections.Add(sec with { Statements = rewritten });
                }
                else
                {
                    newSections.Add(sec);
                }
            }
            if (docChanged)
            {
                meg.Documents[docIdx] = doc with { Sections = newSections };
            }
        }

        if (!replacedAny || meg.Documents.Count == 0)
        {
            return;
        }

        const string dtSnippet = """
        [Constants]
        global $pb_v4_prev_time = 0
        global $pb_v4_dt = 0.0167

        [Present]
        if $pb_v4_prev_time > 0
            $pb_v4_dt = time - $pb_v4_prev_time
            if $pb_v4_dt < 0 || $pb_v4_dt > 0.25
                $pb_v4_dt = 0.0167
            endif
        else
            $pb_v4_dt = 0.0167
        endif
        $pb_v4_prev_time = time
        """;
        var parsedSnippet = IniParser.Parse(dtSnippet, "__v4_dt__.ini");
        var dtConstStmts = parsedSnippet.Sections.First(s => s.Kind == IniSectionKind.Constants).Statements;
        var dtPresentStmts = parsedSnippet.Sections.First(s => s.Kind == IniSectionKind.Present).Statements;

        var injectedConst = false;
        var injectedPresent = false;
        for (var docIdx = 0; docIdx < meg.Documents.Count; docIdx++)
        {
            var doc = meg.Documents[docIdx];
            var newSecs = new List<IniSectionNode>(doc.Sections.Count + 2);
            var changed = false;
            foreach (var sec in doc.Sections)
            {
                if (!injectedConst && sec.Kind == IniSectionKind.Constants)
                {
                    var stmts = new List<IniStmtNode>(sec.Statements.Count + dtConstStmts.Count);
                    stmts.AddRange(sec.Statements);
                    stmts.AddRange(dtConstStmts);
                    newSecs.Add(sec with { Statements = stmts });
                    injectedConst = true;
                    changed = true;
                }
                else if (!injectedPresent && sec.Kind == IniSectionKind.Present)
                {
                    var stmts = new List<IniStmtNode>(dtPresentStmts.Count + sec.Statements.Count);
                    stmts.AddRange(dtPresentStmts);
                    stmts.AddRange(sec.Statements);
                    newSecs.Add(sec with { Statements = stmts });
                    injectedPresent = true;
                    changed = true;
                }
                else
                {
                    newSecs.Add(sec);
                }
            }
            if (changed)
            {
                meg.Documents[docIdx] = doc with { Sections = newSecs };
            }
            if (injectedConst && injectedPresent) break;
        }

        if (!injectedConst || !injectedPresent)
        {
            var firstDoc = meg.Documents[0];
            var extraSecs = new List<IniSectionNode>(firstDoc.Sections);
            if (!injectedConst)
            {
                extraSecs.Insert(0, new IniSectionNode("Constants", IniSectionKind.Constants, 0, 0, dtConstStmts));
            }
            if (!injectedPresent)
            {
                extraSecs.Add(new IniSectionNode("Present", IniSectionKind.Present, 0, 0, dtPresentStmts));
            }
            meg.Documents[0] = firstDoc with { Sections = extraSecs };
        }
    }

    private static List<IniStmtNode> RewriteDeltaTimeBlock(IReadOnlyList<IniStmtNode> stmts, out bool changed)
    {
        changed = false;
        var list = new List<IniStmtNode>(stmts.Count);
        foreach (var stmt in stmts)
        {
            switch (stmt)
            {
                case IniAssignmentStmt a when ExternalDeltaTimeRegex.IsMatch(a.RightRawValue):
                {
                    var newRaw = ExternalDeltaTimeRegex.Replace(a.RightRawValue, "$pb_v4_dt");
                    list.Add(a with { RightRawValue = newRaw });
                    changed = true;
                    break;
                }
                case IniIfChainStmt ic:
                {
                    var brChanged = false;
                    var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                    foreach (var br in ic.Branches)
                    {
                        var condRaw = br.ConditionRaw;
                        var condAst = br.ConditionAst;
                        var cChanged = false;
                        if (!string.IsNullOrEmpty(condRaw) && ExternalDeltaTimeRegex.IsMatch(condRaw))
                        {
                            condRaw = ExternalDeltaTimeRegex.Replace(condRaw, "$pb_v4_dt");
                            condAst = IniExprParser.TryParse(condRaw, out _);
                            cChanged = true;
                        }
                        var newBody = RewriteDeltaTimeBlock(br.Body, out var bChanged);
                        if (cChanged || bChanged)
                        {
                            brChanged = true;
                            newBranches.Add(br with { ConditionRaw = condRaw, ConditionAst = condAst, Body = newBody });
                        }
                        else
                        {
                            newBranches.Add(br);
                        }
                    }
                    if (brChanged)
                    {
                        changed = true;
                        list.Add(ic with { Branches = newBranches });
                    }
                    else
                    {
                        list.Add(ic);
                    }
                    break;
                }
                default:
                    list.Add(stmt);
                    break;
            }
        }
        return list;
    }

    private static List<IniStmtNode> RewriteBlock(
        IReadOnlyList<IniStmtNode> stmts,
        ModExecutionGraph meg,
        Dictionary<string, (string ResName, string ShaderName, PrintTextLayout Layout)> cacheByKey,
        ref int emittedCount,
        out bool changed)
    {
        changed = false;
        var result = new List<IniStmtNode>(stmts.Count);
        string? pendingTextRes = null;
        string? pendingParamsRes = null;

        foreach (var stmt in stmts)
        {
            switch (stmt)
            {
                case IniAssignmentStmt a:
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhsClean = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (PrintTextAssignTextRegex.IsMatch(lhs))
                    {
                        pendingTextRes = rhsClean;
                        changed = true;
                        continue;
                    }
                    if (PrintTextAssignParamsRegex.IsMatch(lhs))
                    {
                        pendingParamsRes = rhsClean;
                        changed = true;
                        continue;
                    }
                    result.Add(a);
                    break;
                }

                case IniRunStmt r when PrintTextRunRegex.IsMatch(r.TargetSection.Trim()):
                {
                    changed = true;
                    if (string.IsNullOrWhiteSpace(pendingTextRes))
                    {
                        break;
                    }

                    var key = $"{pendingTextRes}|{pendingParamsRes ?? string.Empty}";
                    if (!cacheByKey.TryGetValue(key, out var entry))
                    {
                        var text = ResolveHelpText(meg, pendingTextRes);
                        var layout = ResolveLayout(meg, pendingParamsRes);
                        var idx = emittedCount++;
                        var resName = $"Resource_V4_PrintText_{idx}";
                        var shaderName = $"{DrawShaderSectionPrefix}{idx}";
                        var fileName = $"V4_PrintText_{idx}.dds";
                        var ddsBytes = RenderTextToDds(text, layout);

                        meg.SynthesizedTextureResources[resName] = (fileName, ddsBytes);
                        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["filename"] = fileName
                        };
                        var synthSec = new IniSectionNode(
                            resName,
                            IniSectionKind.Resource,
                            0,
                            0,
                            [new IniAssignmentStmt(0, IniStmtPhase.Normal, "filename", fileName)]);
                        meg.Resources[resName] = new ResourceGraphNode(
                            resName,
                            string.Empty,
                            string.Empty,
                            fileName,
                            ddsBytes.LongLength,
                            props,
                            synthSec);

                        var shaderStmts = new List<IniStmtNode>
                        {
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "vs", "draw_2d.hlsl"),
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "ps", "draw_2d.hlsl"),
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "ps-t100", resName, CleanTargetExpr: resName),
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "blend", "ADD SRC_ALPHA INV_SRC_ALPHA"),
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "cull", "none"),
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "topology", "triangle_strip"),
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "o0", "set_viewport bb"),
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "draw", "4, 0"),
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "ps-t100", "null", CleanTargetExpr: "null")
                        };
                        meg.EmittedUiOverlayShaderSections.Add(new IniSectionNode(
                            shaderName,
                            IniSectionKind.CustomShader,
                            0,
                            0,
                            shaderStmts));

                        entry = (resName, shaderName, layout);
                        cacheByKey[key] = entry;
                    }

                    var l = entry.Layout;
                    var sizeX = Math.Clamp((l.NdcRight - l.NdcLeft) * 0.5f, 0.05f, 1.0f);
                    var sizeY = Math.Clamp((l.NdcTop - l.NdcBottom) * 0.5f, 0.05f, 1.0f);
                    var offX = Math.Clamp((l.NdcLeft + 1.0f) * 0.5f, 0.0f, 1.0f);
                    var offY = Math.Clamp((1.0f - l.NdcTop) * 0.5f, 0.0f, 1.0f);

                    result.Add(new IniAssignmentStmt(r.LineNumber, IniStmtPhase.Normal, "x87", Fmt(sizeX)));
                    result.Add(new IniAssignmentStmt(r.LineNumber, IniStmtPhase.Normal, "y87", Fmt(sizeY)));
                    result.Add(new IniAssignmentStmt(r.LineNumber, IniStmtPhase.Normal, "z87", Fmt(offX)));
                    result.Add(new IniAssignmentStmt(r.LineNumber, IniStmtPhase.Normal, "w87", Fmt(offY)));
                    result.Add(new IniRunStmt(r.LineNumber, IniStmtPhase.Normal, entry.ShaderName));

                    pendingTextRes = null;
                    pendingParamsRes = null;
                    break;
                }

                case IniIfChainStmt chain:
                {
                    var newBranches = new List<IniIfBranch>(chain.Branches.Count);
                    var branchChanged = false;
                    foreach (var br in chain.Branches)
                    {
                        var newBody = RewriteBlock(br.Body, meg, cacheByKey, ref emittedCount, out var bc);
                        if (bc) branchChanged = true;
                        newBranches.Add(bc ? br with { Body = newBody } : br);
                    }
                    if (branchChanged)
                    {
                        changed = true;
                        result.Add(chain with { Branches = newBranches });
                    }
                    else
                    {
                        result.Add(chain);
                    }
                    break;
                }

                default:
                    result.Add(stmt);
                    break;
            }
        }

        return result;
    }

    private static string Fmt(float v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    private static string ResolveHelpText(ModExecutionGraph meg, string resName)
    {
        if (!meg.Resources.TryGetValue(resName, out var node))
        {
            return resName;
        }

        if (!string.IsNullOrWhiteSpace(node.ResolvedVfsPath) && meg.Vfs.HasBytes(node.ResolvedVfsPath))
        {
            var raw = meg.Vfs.ReadBytes(node.ResolvedVfsPath);
            var text = Encoding.UTF8.GetString(raw).Trim('\0');
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        if (node.Properties.TryGetValue("data", out var dataVal) && !string.IsNullOrWhiteSpace(dataVal))
        {
            return dataVal.Trim().Trim('"');
        }

        return resName;
    }

    private static PrintTextLayout ResolveLayout(ModExecutionGraph meg, string? paramsResName)
    {
        var def = new PrintTextLayout(-0.95f, 0.91f, -0.48f, -0.91f, 230, 230, 230, 28, 28, 32, 215, 0.02f, 0.04f);
        if (string.IsNullOrWhiteSpace(paramsResName) || !meg.Resources.TryGetValue(paramsResName, out var node))
        {
            return def;
        }
        if (!node.Properties.TryGetValue("data", out var dataVal) || string.IsNullOrWhiteSpace(dataVal))
        {
            return def;
        }

        var tokens = dataVal.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        var floats = new List<float>(16);
        foreach (var tok in tokens)
        {
            if (float.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
            {
                floats.Add(f);
            }
        }
        if (floats.Count < 4)
        {
            return def;
        }

        var left = Math.Clamp(floats[0], -1.0f, 0.95f);
        var top = Math.Clamp(floats[1], -0.95f, 1.0f);
        var right = Math.Clamp(floats[2], left + 0.08f, 1.0f);
        var bottom = Math.Clamp(floats[3], -1.0f, top - 0.08f);

        static byte ToByte(float c, byte fallback) =>
            float.IsFinite(c) ? (byte)Math.Clamp((int)MathF.Round(c * 255f), 0, 255) : fallback;

        var fgR = floats.Count > 4 ? ToByte(floats[4], def.FgR) : def.FgR;
        var fgG = floats.Count > 5 ? ToByte(floats[5], def.FgG) : def.FgG;
        var fgB = floats.Count > 6 ? ToByte(floats[6], def.FgB) : def.FgB;
        var bgR = floats.Count > 8 ? ToByte(floats[8], def.BgR) : def.BgR;
        var bgG = floats.Count > 9 ? ToByte(floats[9], def.BgG) : def.BgG;
        var bgB = floats.Count > 10 ? ToByte(floats[10], def.BgB) : def.BgB;
        // Cap background opacity at ~84% so the overlay stays legible without blocking the scene.
        var bgA = floats.Count > 11 ? (byte)Math.Clamp((int)MathF.Round(MathF.Min(floats[11], 0.84f) * 255f), 140, 225) : def.BgA;
        var padX = floats.Count > 12 ? Math.Clamp(floats[12], 0.01f, 0.2f) : def.PadX;
        var padY = floats.Count > 13 ? Math.Clamp(floats[13], 0.01f, 0.2f) : def.PadY;

        return new PrintTextLayout(left, top, right, bottom, fgR, fgG, fgB, bgR, bgG, bgB, bgA, padX, padY);
    }

    internal static byte[] RenderTextToDds(string text, PrintTextLayout layout)
    {
        var sizeX = Math.Clamp((layout.NdcRight - layout.NdcLeft) * 0.5f, 0.05f, 1.0f);
        var sizeY = Math.Clamp((layout.NdcTop - layout.NdcBottom) * 0.5f, 0.05f, 1.0f);

        const int width = 560;
        var aspectH = (sizeY * 1080f) / MathF.Max(sizeX * 1920f, 1f);
        var height = Math.Clamp((int)MathF.Round(width * aspectH), 256, 1120);
        // Keep even dimensions for clean sampling
        height = (height + 3) & ~3;

        var rgba = new byte[width * height * 4];
        FillBackgroundWithBorder(rgba, width, height, layout);

        if (OperatingSystem.IsWindows())
        {
            TryCompositeGdiText(rgba, width, height, text, layout);
        }

        return EncodeRgbaDds(rgba, width, height);
    }

    private static void FillBackgroundWithBorder(byte[] rgba, int width, int height, PrintTextLayout layout)
    {
        var borderR = (byte)Math.Min(255, layout.BgR + 55);
        var borderG = (byte)Math.Min(255, layout.BgG + 55);
        var borderB = (byte)Math.Min(255, layout.BgB + 65);
        var borderA = (byte)Math.Min(255, layout.BgA + 30);

        for (var y = 0; y < height; y++)
        {
            var isBorderY = y < 2 || y >= height - 2;
            for (var x = 0; x < width; x++)
            {
                var off = (y * width + x) * 4;
                if (isBorderY || x < 2 || x >= width - 2)
                {
                    rgba[off] = borderR;
                    rgba[off + 1] = borderG;
                    rgba[off + 2] = borderB;
                    rgba[off + 3] = borderA;
                }
                else
                {
                    rgba[off] = layout.BgR;
                    rgba[off + 1] = layout.BgG;
                    rgba[off + 2] = layout.BgB;
                    rgba[off + 3] = layout.BgA;
                }
            }
        }
    }

    private static void TryCompositeGdiText(byte[] rgba, int width, int height, string text, PrintTextLayout layout)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var nonEmptyCount = Math.Max(1, rawLines.Length);

        var padPxX = Math.Clamp((int)(width * MathF.Max(layout.PadX * 1.4f, 0.045f)), 16, 48);
        var padPxY = Math.Clamp((int)(height * MathF.Max(layout.PadY * 0.7f, 0.025f)), 14, 40);
        var availH = Math.Max(64, height - padPxY * 2);
        var fontPx = Math.Clamp(availH / Math.Max(nonEmptyCount, 12), 14, 24);

        IntPtr hdc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBmp = IntPtr.Zero;
        IntPtr hFont = IntPtr.Zero;
        IntPtr oldFont = IntPtr.Zero;

        try
        {
            hdc = CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };

            hBitmap = CreateDIBSection(hdc, ref bmi, 0, out var bitsPtr, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero) return;

            oldBmp = SelectObject(hdc, hBitmap);
            hFont = CreateFontW(
                -fontPx, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 4 /* ANTIALIASED_QUALITY */, 0, "Segoe UI");
            if (hFont != IntPtr.Zero)
            {
                oldFont = SelectObject(hdc, hFont);
            }

            SetBkMode(hdc, 1 /* TRANSPARENT */);
            SetTextColor(hdc, 0x00FFFFFF); // Pure white mask on pure black DIB

            var winText = normalized.Replace("\n", "\r\n");
            var rect = new RECT { Left = padPxX, Top = padPxY, Right = width - padPxX, Bottom = height - padPxY };
            DrawTextW(hdc, winText, winText.Length, ref rect, 0x00000010 | 0x00000800 /* DT_WORDBREAK | DT_NOPREFIX */);
            GdiFlush();

            var maskBuf = new byte[width * height * 4];
            Marshal.Copy(bitsPtr, maskBuf, 0, maskBuf.Length);

            var bgA = layout.BgA / 255f;
            for (var i = 0; i < rgba.Length; i += 4)
            {
                var cov = maskBuf[i + 2]; // Red channel in BGRA DIB
                if (cov == 0) continue;
                var t = cov / 255f;
                var inv = 1f - t;
                rgba[i] = (byte)Math.Clamp((int)(rgba[i] * inv + layout.FgR * t), 0, 255);
                rgba[i + 1] = (byte)Math.Clamp((int)(rgba[i + 1] * inv + layout.FgG * t), 0, 255);
                rgba[i + 2] = (byte)Math.Clamp((int)(rgba[i + 2] * inv + layout.FgB * t), 0, 255);
                rgba[i + 3] = (byte)Math.Clamp((int)((bgA * inv + t) * 255f), 0, 255);
            }
        }
        finally
        {
            if (oldFont != IntPtr.Zero && hdc != IntPtr.Zero) SelectObject(hdc, oldFont);
            if (hFont != IntPtr.Zero) DeleteObject(hFont);
            if (oldBmp != IntPtr.Zero && hdc != IntPtr.Zero) SelectObject(hdc, oldBmp);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (hdc != IntPtr.Zero) DeleteDC(hdc);
        }
    }

    private static byte[] EncodeRgbaDds(byte[] rgba, int width, int height)
    {
        const int headerSize = 128;
        var dds = new byte[headerSize + rgba.Length];
        using (var ms = new MemoryStream(dds, writable: true))
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(0x20534444u); // "DDS "
            bw.Write(124u);        // dwSize
            bw.Write(0x0002100Fu); // DDSD_CAPS | HEIGHT | WIDTH | PIXELFORMAT | PITCH | MIPMAPCOUNT
            bw.Write((uint)height);
            bw.Write((uint)width);
            bw.Write((uint)(width * 4)); // dwPitchOrLinearSize
            bw.Write(0u);          // dwDepth
            bw.Write(1u);          // dwMipMapCount
            for (var i = 0; i < 11; i++) bw.Write(0u); // dwReserved1[11]

            // DDS_PIXELFORMAT (32 bytes): R8G8B8A8_UNORM
            bw.Write(32u);         // ddspf.dwSize
            bw.Write(0x00000041u); // DDPF_RGB | DDPF_ALPHAPIXELS
            bw.Write(0u);          // dwFourCC
            bw.Write(32u);         // dwRGBBitCount
            bw.Write(0x000000FFu); // dwRBitMask
            bw.Write(0x0000FF00u); // dwGBitMask
            bw.Write(0x00FF0000u); // dwBBitMask
            bw.Write(0xFF000000u); // dwABitMask

            bw.Write(0x00001000u); // DDSCAPS_TEXTURE
            bw.Write(0u);          // dwCaps2
            bw.Write(0u);          // dwCaps3
            bw.Write(0u);          // dwCaps4
            bw.Write(0u);          // dwReserved2
        }

        Buffer.BlockCopy(rgba, 0, dds, headerSize, rgba.Length);
        return dds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight, uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref RECT lprc, uint format);
}
