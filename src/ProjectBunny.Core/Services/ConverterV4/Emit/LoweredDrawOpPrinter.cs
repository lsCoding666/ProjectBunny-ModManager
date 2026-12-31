using System.Text;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

/// <summary>
/// Deterministic 4-space indented printer for <see cref="LoweredDrawOp"/> trees.
/// Prints <see cref="IniExprPrinter.Print"/> whenever a branch carries <c>ConditionAst</c>,
/// omits <c>$\PB\rfx_base</c> when <c>BaseVertex == 0</c>, and emits the dynamic fallback guard
/// for undetermined <see cref="TtlDrawOp"/> counts.
/// </summary>
internal static class LoweredDrawOpPrinter
{
    public static string PrintOps(IReadOnlyList<LoweredDrawOp> ops)
    {
        if (ops.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var op in ops)
        {
            PrintOp(op, sb, indent: 0);
        }

        return sb.ToString().TrimEnd();
    }

    public static void PrintOp(LoweredDrawOp op, StringBuilder sb, int indent)
    {
        var pad = indent > 0 ? new string(' ', indent * 4) : string.Empty;
        switch (op)
        {
            case AssignOp a:
                sb.Append(pad)
                    .Append(FormatPhase(a.Phase))
                    .Append(a.Target)
                    .Append(" = ")
                    .Append(a.ValueExpr)
                    .Append('\n');
                break;

            case PbTextureSlotOp pb:
                sb.Append(pad)
                    .Append(pb.PbSlotResource)
                    .Append(pb.TargetResourceRef is null ? " = null\n" : $" = ref {pb.TargetResourceRef}\n");
                break;

            case LegacyTextureSlotOp leg:
                PrintLegacyTextureSlot(leg, sb, pad);
                break;

            case SetTexturesFlushOp flush:
                if (flush.CensorHint is { } censorHint)
                {
                    sb.Append(pad)
                        .Append(FormatPhase(flush.Phase))
                        .Append(Dx12ModService.SharedCensorHintVarName)
                        .Append(" = ")
                        .Append(censorHint)
                        .Append('\n');
                }
                sb.Append(pad)
                    .Append(FormatPhase(flush.Phase))
                    .Append("run = ")
                    .Append(Dx12ModService.SharedSetTexturesCommandListName)
                    .Append('\n');
                break;

            case ResourceBindOp bind:
                if (bind.PrependedOps is { Count: > 0 })
                {
                    foreach (var prep in bind.PrependedOps)
                    {
                        PrintOp(prep, sb, indent);
                    }
                }
                sb.Append(pad)
                    .Append(bind.TargetSlot)
                    .Append(" = ")
                    .Append(bind.ResourceRef)
                    .Append('\n');
                break;

            case DrawIndexedOp di:
                if (di.Count is null)
                {
                    sb.Append(pad).Append("drawindexed = auto\n");
                }
                else
                {
                    sb.Append(pad)
                        .Append("drawindexed = ")
                        .Append(di.Count.Value)
                        .Append(", ")
                        .Append(di.Start)
                        .Append(", ")
                        .Append(di.BaseVertex)
                        .Append('\n');
                }
                break;

            case TtlParamOp tp:
                sb.Append(pad)
                    .Append(tp.PbVarOrResource)
                    .Append(" = ")
                    .Append(tp.ValueExpr)
                    .Append('\n');
                break;

            case TtlDrawOp td:
                PrintTtlDraw(td, sb, pad);
                break;

            case RfxParamOp rp:
                sb.Append(pad)
                    .Append(rp.PbVarOrResource)
                    .Append(" = ")
                    .Append(rp.ValueExpr)
                    .Append('\n');
                break;

            case RfxRunOp:
                sb.Append(pad)
                    .Append("run = ")
                    .Append(Dx12ModService.SharedRfxRunCommandListName)
                    .Append('\n');
                break;

            case RfxDrawOp rd:
                if (rd.Count is null)
                {
                    sb.Append(pad).Append(Dx12ModService.SharedRfxAutoVarName).Append(" = 1\n");
                    sb.Append(pad).Append("run = ").Append(Dx12ModService.SharedRfxDrawCommandListName).Append('\n');
                }
                else
                {
                    sb.Append(pad).Append(Dx12ModService.SharedRfxCountVarName).Append(" = ").Append(rd.Count.Value).Append('\n');
                    sb.Append(pad).Append(Dx12ModService.SharedRfxStartVarName).Append(" = ").Append(rd.Start).Append('\n');
                    if (rd.BaseVertex != 0)
                    {
                        sb.Append(pad).Append(Dx12ModService.SharedRfxBaseVarName).Append(" = ").Append(rd.BaseVertex).Append('\n');
                    }
                    sb.Append(pad).Append("run = ").Append(Dx12ModService.SharedRfxDrawCommandListName).Append('\n');
                }
                break;

            case RfxResetOp:
                sb.Append(pad)
                    .Append("run = ")
                    .Append(Dx12ModService.SharedRfxResetCommandListName)
                    .Append('\n');
                break;

            case KmcParamOp kp:
                sb.Append(pad)
                    .Append(kp.PbVarOrResource)
                    .Append(" = ")
                    .Append(kp.ValueExpr)
                    .Append('\n');
                break;

            case KmcClearOp:
                sb.Append(pad)
                    .Append("run = ")
                    .Append(Dx12ModService.SharedKmcClearCommandListName)
                    .Append('\n');
                break;

            case KmcSetParamsOp:
                sb.Append(pad)
                    .Append("run = ")
                    .Append(Dx12ModService.SharedKmcSetParamsCommandListName)
                    .Append('\n');
                break;

            case KmcDrawOp kd:
                if (kd.Count is null)
                {
                    sb.Append(pad).Append(Dx12ModService.SharedKmcAutoVarName).Append(" = 1\n");
                    sb.Append(pad).Append("run = ").Append(Dx12ModService.SharedKmcDrawCommandListName).Append('\n');
                }
                else
                {
                    sb.Append(pad).Append(Dx12ModService.SharedKmcCountVarName).Append(" = ").Append(kd.Count.Value).Append('\n');
                    sb.Append(pad).Append(Dx12ModService.SharedKmcStartVarName).Append(" = ").Append(kd.Start).Append('\n');
                    if (kd.BaseVertex != 0)
                    {
                        sb.Append(pad).Append(Dx12ModService.SharedKmcBaseVarName).Append(" = ").Append(kd.BaseVertex).Append('\n');
                    }
                    sb.Append(pad).Append("run = ").Append(Dx12ModService.SharedKmcDrawCommandListName).Append('\n');
                }
                break;

            case KmcResetOp:
                sb.Append(pad)
                    .Append("run = ")
                    .Append(Dx12ModService.SharedKmcResetCommandListName)
                    .Append('\n');
                break;

            case RunOp run:
                sb.Append(pad)
                    .Append(FormatPhase(run.Phase))
                    .Append("run = ")
                    .Append(run.TargetSection)
                    .Append('\n');
                break;

            case IfChainOp ic:
                PrintIfChain(ic, sb, indent, pad);
                break;

            case VarDeclOp vd:
                sb.Append(pad);
                if (vd.IsLocal)
                {
                    sb.Append("local ");
                }
                sb.Append(vd.VariableName);
                if (!string.IsNullOrEmpty(vd.InitialValueExpr))
                {
                    sb.Append(" = ").Append(vd.InitialValueExpr);
                }
                sb.Append('\n');
                break;

            case RawPassthroughOp raw:
                if (!string.IsNullOrEmpty(raw.Text))
                {
                    sb.Append(pad).Append(raw.Text.TrimEnd()).Append('\n');
                }
                break;

            case BorrowedSo0ScopeOp bs:
                foreach (var child in bs.Body)
                {
                    PrintOp(child, sb, indent);
                }
                break;
        }
    }

    private static void PrintLegacyTextureSlot(LegacyTextureSlotOp leg, StringBuilder sb, string pad)
    {
        var assignLine = $"{FormatPhase(leg.Phase)}ps-t{leg.PsSlotNumber} = {leg.TargetResourceRef}";
        if (leg.GuardNonOutline && leg.GuardWidthPositive)
        {
            sb.Append(pad).Append($"if ps != 2 && ps-t{leg.PsSlotNumber}->width > 0\n");
            sb.Append(pad).Append("    ").Append(assignLine).Append('\n');
            sb.Append(pad).Append("endif\n");
        }
        else if (leg.GuardNonOutline)
        {
            sb.Append(pad).Append("if ps != 2\n");
            sb.Append(pad).Append("    ").Append(assignLine).Append('\n');
            sb.Append(pad).Append("endif\n");
        }
        else if (leg.GuardWidthPositive)
        {
            sb.Append(pad).Append($"if ps-t{leg.PsSlotNumber}->width > 0\n");
            sb.Append(pad).Append("    ").Append(assignLine).Append('\n');
            sb.Append(pad).Append("endif\n");
        }
        else
        {
            sb.Append(pad).Append(assignLine).Append('\n');
        }
    }

    private static void PrintTtlDraw(TtlDrawOp td, StringBuilder sb, string pad)
    {
        if (td.Count is > 0)
        {
            sb.Append(pad).Append(Dx12ModService.SharedTtlCountVarName).Append(" = ").Append(td.Count.Value).Append('\n');
            sb.Append(pad).Append(Dx12ModService.SharedTtlStartVarName).Append(" = ").Append(td.Start ?? 0).Append('\n');
            sb.Append(pad).Append(Dx12ModService.SharedTtlBaseVarName).Append(" = ").Append(td.BaseVertex ?? 0).Append('\n');
            sb.Append(pad).Append(Dx12ModService.SharedTtlAutoVarName).Append(" = 0\n");
            sb.Append(pad).Append("run = ").Append(Dx12ModService.SharedTtlDrawCommandListName).Append('\n');
        }
        else if (td.IsAuto)
        {
            sb.Append(pad).Append(Dx12ModService.SharedTtlAutoVarName).Append(" = 1\n");
            sb.Append(pad).Append("run = ").Append(Dx12ModService.SharedTtlDrawCommandListName).Append('\n');
        }
        else
        {
            if (td.Start is not null)
            {
                sb.Append(pad).Append(Dx12ModService.SharedTtlStartVarName).Append(" = ").Append(td.Start.Value).Append('\n');
            }
            if (td.BaseVertex is not null)
            {
                sb.Append(pad).Append(Dx12ModService.SharedTtlBaseVarName).Append(" = ").Append(td.BaseVertex.Value).Append('\n');
            }
            sb.Append(pad).Append("if ").Append(Dx12ModService.SharedTtlCountVarName).Append(" <= 0\n");
            sb.Append(pad).Append("    ").Append(Dx12ModService.SharedTtlAutoVarName).Append(" = 1\n");
            sb.Append(pad).Append("endif\n");
            sb.Append(pad).Append("run = ").Append(Dx12ModService.SharedTtlDrawCommandListName).Append('\n');
        }
    }

    private static void PrintIfChain(IfChainOp ic, StringBuilder sb, int indent, string pad)
    {
        if (ic.Branches.Count == 0)
        {
            return;
        }

        for (var i = 0; i < ic.Branches.Count; i++)
        {
            var br = ic.Branches[i];
            var condText = br.ConditionAst is not null
                ? IniExprPrinter.Print(br.ConditionAst)
                : br.ConditionRaw;
            if (i > 0
                && br.ConditionAst is IniBinaryExpr { Operator: "||" }
                && br.ConditionRaw is not null
                && br.ConditionRaw.TrimStart().StartsWith('(')
                && br.ConditionRaw.TrimEnd().EndsWith(')')
                && condText is not null
                && !condText.StartsWith('('))
            {
                condText = $"({condText})";
            }

            if (i == 0)
            {
                sb.Append(pad).Append("if ").Append(condText ?? "1").Append('\n');
            }
            else if (condText is not null)
            {
                sb.Append(pad).Append("elif ").Append(condText).Append('\n');
            }
            else
            {
                sb.Append(pad).Append("else\n");
            }

            foreach (var child in br.Body)
            {
                PrintOp(child, sb, indent + 1);
            }
        }

        sb.Append(pad).Append("endif\n");
    }

    private static string FormatPhase(LoweredDrawPhase phase) => phase switch
    {
        LoweredDrawPhase.Pre => "pre ",
        LoweredDrawPhase.Post => "post ",
        _ => string.Empty
    };
}
