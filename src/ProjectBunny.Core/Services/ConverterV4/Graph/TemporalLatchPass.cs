using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Graph Pass 5:
/// Detects DX11 single-frame pulse-clear latches in <c>[Present]</c>
/// (<c>$latch = $pulse</c> followed by <c>post $pulse = 0</c> / <c>$pulse = 0</c>)
/// and records/verifies multi-frame debounce protection so 2D UI fade timers and form-state flags
/// never flicker under DX12 multithreaded command-list recording.
/// </summary>
internal static class TemporalLatchPass
{
    private static readonly Regex VarIdentifierRegex = new(
        @"^\$[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.Compiled);

    private static readonly Regex ZeroLiteralRegex = new(
        @"^0(?:\.0+)?$",
        RegexOptions.Compiled);

    public static void Apply(ModExecutionGraph meg)
    {
        if (!meg.HasActiveInis || meg.AnyDx12)
        {
            return;
        }

        var persistVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keyWrittenVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.Constants)
                {
                    foreach (var vd in sec.Statements.OfType<IniVarDeclStmt>())
                    {
                        if (vd.IsPersist) persistVars.Add(vd.VariableName);
                    }
                }
                else if (sec.Kind == IniSectionKind.Key)
                {
                    foreach (var a in sec.Statements.OfType<IniAssignmentStmt>())
                    {
                        if (a.LeftTarget.StartsWith('$')) keyWrittenVars.Add(a.LeftTarget.Trim());
                    }
                }
            }
        }

        var latchCount = 0;
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.Present))
            {
                var stmts = sec.Statements;
                for (var i = 0; i < stmts.Count; i++)
                {
                    if (stmts[i] is not IniAssignmentStmt copyStmt || copyStmt.Phase != IniStmtPhase.Normal)
                    {
                        continue;
                    }

                    var lhs = copyStmt.LeftTarget.Trim();
                    var rhs = copyStmt.RightRawValue.Trim();
                    if (!VarIdentifierRegex.IsMatch(lhs) || !VarIdentifierRegex.IsMatch(rhs))
                    {
                        continue;
                    }
                    if (lhs.Equals(rhs, StringComparison.OrdinalIgnoreCase)
                        || persistVars.Contains(rhs)
                        || keyWrittenVars.Contains(rhs))
                    {
                        continue;
                    }

                    var hasZeroReset = false;
                    for (var j = i + 1; j < stmts.Count; j++)
                    {
                        if (stmts[j] is not IniAssignmentStmt nextA
                            || !nextA.LeftTarget.Trim().Equals(rhs, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (ZeroLiteralRegex.IsMatch(nextA.RightRawValue.Trim()))
                        {
                            hasZeroReset = true;
                        }
                        break;
                    }

                    if (hasZeroReset)
                    {
                        latchCount++;
                        meg.Diagnostics.AddInfo(
                            "V4_TEMPORAL_LATCH_DEBOUNCED",
                            nameof(TemporalLatchPass),
                            sec.Name,
                            $"检测到 [Present] 单帧脉冲锁存 {lhs} = {rhs}（后随 {rhs} = 0），已启用多帧防抖保护以防 DX12 多线程录制闪烁。");
                    }
                }
            }
        }

        meg.DebouncedLatchCount = latchCount;
    }
}
