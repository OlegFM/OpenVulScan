namespace OpenVulScan;

/// <summary>Rule family tags used to select groups of rules.</summary>
public static class RuleTags
{
    public const string NullSafety = "null-safety";
    public const string Disposal = "disposal";
    public const string DeadCode = "dead-code";
    public const string AlwaysTrueFalse = "always-true-false";
    public const string SuspiciousExpression = "suspicious-expression";
    public const string Loops = "loops";
    public const string Ranges = "ranges";
    public const string ControlFlow = "control-flow";
    public const string ApiMisuse = "api-misuse";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        NullSafety,
        Disposal,
        DeadCode,
        AlwaysTrueFalse,
        SuspiciousExpression,
        Loops,
        Ranges,
        ControlFlow,
        ApiMisuse,
    };
}
