namespace OpenVulScan;

internal sealed class AnalyzeOptions
{
    public required string Path { get; init; }

    /// <summary><c>sarif</c>, <c>json</c>, <c>text</c>, or <c>pretty</c> (set by <c>--pretty</c>).</summary>
    public required string Format { get; init; }

    /// <summary>ANSI colour in the <c>pretty</c> report.</summary>
    public bool Color { get; init; }

    public required string? Output { get; init; }

    public required IReadOnlyList<string>? Include { get; init; }

    public required IReadOnlyList<string>? Exclude { get; init; }

    public required string? Suppress { get; init; }

    public IReadOnlyList<string> Rules { get; init; } = [];

    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary><c>--dependency-audit</c>: whether to list vulnerable dependencies and what an incomplete check means.</summary>
    public DependencyAuditMode DependencyAudit { get; init; } = DependencyAuditMode.Report;
}
