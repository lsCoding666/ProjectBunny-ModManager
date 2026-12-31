using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Reflection;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

public enum V4DiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public sealed record V4DiagnosticEntry(
    string Code,
    V4DiagnosticSeverity Severity,
    string Pass,
    string? SectionName,
    string Message);

public sealed record V4ShaderDecisionRecord(
    string SectionName,
    HlslSemanticCategory Category,
    string Disposition,
    bool Sm6SignedDxil,
    string Detail);

public sealed record V4ShaderRegexDecisionRecord(
    string BaseSectionName,
    ShaderRegexIntentKind Intent,
    string Disposition,
    string Detail);

public sealed record V4ConversionReport(
    string CompilerVersion,
    string SourcePackage,
    string? MatchedCharacterId,
    string? MatchedSkinId,
    int MatchedMeshCount,
    int UnmatchedMeshCount,
    int PrecompiledSm6ShaderCount,
    int HoistedOffscreenBakeCount,
    int PreSkinMorphChainCount,
    int DebouncedLatchCount,
    IReadOnlyList<V4ShaderDecisionRecord> Shaders,
    IReadOnlyList<V4ShaderRegexDecisionRecord> ShaderRegexes,
    IReadOnlyList<V4DiagnosticEntry> Diagnostics,
    int PostSkinMorphChainCount = 0,
    TextureOptimizationSummary? TextureOptimization = null);

internal sealed class V4DiagnosticCollector
{
    private readonly List<V4DiagnosticEntry> _entries = [];
    private readonly List<V4ShaderDecisionRecord> _shaderDecisions = [];
    private readonly List<V4ShaderRegexDecisionRecord> _regexDecisions = [];

    public IReadOnlyList<V4DiagnosticEntry> Entries => _entries;
    public IReadOnlyList<V4ShaderDecisionRecord> ShaderDecisions => _shaderDecisions;
    public IReadOnlyList<V4ShaderRegexDecisionRecord> RegexDecisions => _regexDecisions;

    public void AddInfo(string code, string pass, string? sectionName, string message) =>
        _entries.Add(new V4DiagnosticEntry(code, V4DiagnosticSeverity.Info, pass, sectionName, message));

    public void AddWarning(string code, string pass, string? sectionName, string message) =>
        _entries.Add(new V4DiagnosticEntry(code, V4DiagnosticSeverity.Warning, pass, sectionName, message));

    public void AddError(string code, string pass, string? sectionName, string message) =>
        _entries.Add(new V4DiagnosticEntry(code, V4DiagnosticSeverity.Error, pass, sectionName, message));

    public void RecordShaderDecision(
        string sectionName,
        HlslSemanticCategory category,
        string disposition,
        bool sm6SignedDxil,
        string detail) =>
        _shaderDecisions.Add(new V4ShaderDecisionRecord(sectionName, category, disposition, sm6SignedDxil, detail));

    public void RecordRegexDecision(
        string baseSectionName,
        ShaderRegexIntentKind intent,
        string disposition,
        string detail) =>
        _regexDecisions.Add(new V4ShaderRegexDecisionRecord(baseSectionName, intent, disposition, detail));

    public List<string> GetUserFacingWarnings() =>
        _entries
            .Where(e => e.Severity == V4DiagnosticSeverity.Warning)
            .Select(e => e.Message)
            .Distinct(StringComparer.Ordinal)
            .ToList();
}
