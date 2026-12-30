using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

/// <summary>
/// Phase 4 slim pure-IR emission facade.
/// Delegates 100% of V4 package emission to:
/// <c>PreSkinPlanAssemblyPass -> IrVerificationPass -> V4AssetPackager -> V4DrawEmitter (+ V4PreSkinEmitter)</c>.
/// Zero calls to <c>V3ScheduleEmitter.EmitPackage</c> and zero post-emission regex chain/bake/resource surgery.
/// Preserves <see cref="UpgradeInstalledIniWithSkinActiveGuard"/>, <see cref="ApplySkinActiveGuardToPureTex"/>,
/// and <see cref="BuildNormalizedOverlayVfs"/> for <see cref="Dx12ModService"/> and existing unit tests.
/// </summary>
internal static class V4IniCodeGenerator
{
    public static ModSourceVfs BuildNormalizedOverlayVfs(ModExecutionGraph meg)
    {
        var overrides = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            var formatted = IniParser.FormatDocument(doc);
            overrides[doc.SourcePath] = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(formatted);
        }

        return meg.Vfs.CreateOverlay(overrides);
    }

    public static (BuiltPackageInfo? Built, V4ConversionReport? Report) EmitPackage(
        V4CompiledPlan plan,
        string pkgRoot,
        string shadersDir,
        AutoConvertOptions options)
    {
        PreSkinPlanAssemblyPass.Apply(plan);
        if (!IrVerificationPass.Verify(plan))
        {
            return (null, null);
        }
        var assets = V4AssetPackager.MaterializeAssets(plan, pkgRoot, shadersDir, options);
        var iniText = V4DrawEmitter.Emit(plan, assets, options);
        return V4AssetPackager.WritePackageAndReport(plan, assets, pkgRoot, iniText, options);
    }

    /// <summary>
    /// Legacy string-based multi-skin upgrade helper called by <c>Dx12ModService.cs</c> on already-installed DX12 INIs.
    /// Fresh Converter V4 compiles handle <c>$pb_skin_active</c> structurally in <see cref="PresentAndControlFlowPass"/>.
    /// </summary>
    internal static string UpgradeInstalledIniWithSkinActiveGuard(string iniText)
    {
        var guarded = ApplySkinActiveGuardToPureTex(iniText);
        if (ReferenceEquals(guarded, iniText) || string.Equals(guarded, iniText, StringComparison.Ordinal))
        {
            return iniText;
        }
        return EnsurePbActiveAndDeclaredGlobalsLegacy(guarded);
    }

    internal static string ApplySkinActiveGuardToPureTex(string iniText)
    {
        var preSkinCmdRx = new Regex(
            @"^(\[CommandList_PreSkin_[^\]]+\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var pureTexSecRx = new Regex(
            @"^(\[TextureOverride_[^\]]*PureTex\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);

        if (!preSkinCmdRx.IsMatch(iniText) || !pureTexSecRx.IsMatch(iniText))
        {
            return iniText;
        }

        var nl = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var guardedAny = false;
        var headerDirectiveRx = new Regex(
            @"^[ \t]*(?:hash|allow_duplicate_hash|match_[a-z0-9_]+|filter_index)[ \t]*=",
            RegexOptions.IgnoreCase);

        var work = pureTexSecRx.Replace(iniText, m =>
        {
            var header = m.Groups[1].Value;
            var body = m.Groups["body"].Value;
            if (Regex.IsMatch(body, @"^[ \t]*if[ \t]+\$pb_skin_active\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                return m.Value;
            }

            var headerLines = new List<string>();
            var execLines = new List<string>();
            var hasAllowDup = false;
            var pastHeaders = false;

            foreach (var rawLine in body.Split(["\r\n", "\n"], StringSplitOptions.None))
            {
                var trimmed = rawLine.Trim();
                if (!pastHeaders && trimmed.Length == 0) continue;
                if (!pastHeaders && headerDirectiveRx.IsMatch(rawLine))
                {
                    if (trimmed.StartsWith("allow_duplicate_hash", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAllowDup = true;
                    }
                    headerLines.Add(rawLine);
                    continue;
                }
                pastHeaders = true;
                execLines.Add(rawLine);
            }

            while (execLines.Count > 0 && string.IsNullOrWhiteSpace(execLines[^1]))
            {
                execLines.RemoveAt(execLines.Count - 1);
            }
            if (execLines.Count == 0) return m.Value;

            if (!hasAllowDup)
            {
                var hashIdx = headerLines.FindIndex(l => l.TrimStart().StartsWith("hash", StringComparison.OrdinalIgnoreCase));
                headerLines.Insert(hashIdx >= 0 ? hashIdx + 1 : 0, "allow_duplicate_hash = true");
            }

            var sb = new StringBuilder();
            sb.Append(header);
            foreach (var hl in headerLines) sb.Append(hl).Append(nl);
            sb.Append("if $pb_skin_active == 1").Append(nl);
            foreach (var el in execLines)
            {
                sb.Append(string.IsNullOrWhiteSpace(el) ? nl : "    " + el + nl);
            }
            sb.Append("endif").Append(nl).Append(nl);
            guardedAny = true;
            return sb.ToString();
        });

        if (!guardedAny) return iniText;

        work = preSkinCmdRx.Replace(work, m =>
        {
            var body = m.Groups["body"].Value;
            if (Regex.IsMatch(body, @"^[ \t]*\$pb_skin_active[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                return m.Value;
            }
            return m.Groups[1].Value + "$pb_skin_seen = 1" + nl + "$pb_skin_active = 1" + nl + body;
        });

        var drawSecRx = new Regex(
            @"^(\[TextureOverride_[^\]]*Draw\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        work = drawSecRx.Replace(work, m =>
        {
            var body = m.Groups["body"].Value;
            if (Regex.IsMatch(body, @"^[ \t]*\$pb_skin_active[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                return m.Value;
            }
            var lines = body.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();
            var insertAt = 0;
            while (insertAt < lines.Count && (string.IsNullOrWhiteSpace(lines[insertAt]) || headerDirectiveRx.IsMatch(lines[insertAt])))
            {
                insertAt++;
            }
            lines.Insert(insertAt, "$pb_skin_seen = 1");
            lines.Insert(insertAt + 1, "$pb_skin_active = 1");
            return m.Groups[1].Value + string.Join(nl, lines);
        });

        var presentRx = new Regex(@"^(\[Present\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (presentRx.IsMatch(work))
        {
            work = presentRx.Replace(work, m =>
            {
                var body = m.Groups["body"].Value;
                if (Regex.IsMatch(body, @"^[ \t]*post[ \t]+\$pb_skin_seen[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    return m.Value;
                }
                body = Regex.Replace(body, @"^[ \t]*post[ \t]+\$pb_skin_active[ \t]*=[^\r\n]*\r?\n?", string.Empty, RegexOptions.Multiline | RegexOptions.IgnoreCase);
                return m.Groups[1].Value + "$pb_skin_active = $pb_skin_seen" + nl + "post $pb_skin_seen = 0" + nl + body;
            }, 1);
        }
        else
        {
            var constRx = new Regex(@"^(\[Constants\][ \t]*\r?\n.*?)(?=^\[|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var presentBlock = "[Present]" + nl + "$pb_skin_active = $pb_skin_seen" + nl + "post $pb_skin_seen = 0" + nl + nl;
            work = constRx.IsMatch(work)
                ? constRx.Replace(work, m => m.Value.TrimEnd() + nl + nl + presentBlock, 1)
                : presentBlock + work;
        }

        return work;
    }

    private static string EnsurePbActiveAndDeclaredGlobalsLegacy(string iniText)
    {
        var work = iniText;
        var declaredGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var constRx = new Regex(@"^(\[Constants\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var constMatch = constRx.Match(work);
        if (constMatch.Success)
        {
            foreach (Match gm in Regex.Matches(constMatch.Groups["body"].Value, @"^[ \t]*global(?:\s+persist)?(?:\s+export)?\s+(\$[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                declaredGlobals.Add(gm.Groups[1].Value);
            }
        }

        var missingGlobals = new List<string>();
        foreach (var (sName, sBody) in Dx11IniSyntax.ParseSections(work))
        {
            if (sName.Equals("Constants", StringComparison.OrdinalIgnoreCase)
                || sName.StartsWith("ShaderRegex", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var strippedSb = new StringBuilder(sBody.Length);
            foreach (var rawLine in sBody.Split(['\r', '\n']))
            {
                var semi = rawLine.IndexOf(';');
                strippedSb.AppendLine(semi >= 0 ? rawLine[..semi] : rawLine);
            }
            var stripped = strippedSb.ToString();
            foreach (Match lm in Regex.Matches(stripped, @"^[ \t]*local\s+(\$[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                locals.Add(lm.Groups[1].Value);
            }
            foreach (Match vm in Regex.Matches(stripped, @"(?<![\\A-Za-z0-9_.])\$[A-Za-z_][A-Za-z0-9_]*"))
            {
                var v = vm.Value;
                if (!locals.Contains(v) && declaredGlobals.Add(v))
                {
                    missingGlobals.Add($"global {v} = 0");
                }
            }
        }

        if (missingGlobals.Count > 0)
        {
            work = constMatch.Success
                ? constRx.Replace(work, m => m.Groups[1].Value + m.Groups["body"].Value.TrimEnd() + Environment.NewLine + string.Join(Environment.NewLine, missingGlobals) + Environment.NewLine + Environment.NewLine, 1)
                : "[Constants]" + Environment.NewLine + string.Join(Environment.NewLine, missingGlobals) + Environment.NewLine + Environment.NewLine + work;
        }

        return work;
    }
}
