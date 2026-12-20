namespace CervelloLint;

public enum Severity
{
    Warn,
    Block,
}

/// <summary>
/// One lint finding: which rule fired, on what file/line, at what severity.
/// </summary>
public sealed record Finding(string RuleId, Severity Severity, string FilePath, int? Line, string Message)
{
    public override string ToString()
    {
        var loc = Line is int l ? $"{FilePath}:{l}" : FilePath;
        var tag = Severity == Severity.Block ? "BLOCK" : "WARN";
        return $"[{tag}] {RuleId} {loc} \u2014 {Message}";
    }
}
