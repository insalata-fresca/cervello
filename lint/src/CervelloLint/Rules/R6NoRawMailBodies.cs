using System.Text.RegularExpressions;

namespace CervelloLint.Rules;

/// <summary>
/// R6 (LINT.md): no raw Gmail bodies committed - heuristic: RFC-822 header
/// blocks (Delivered-To:, Received:, DKIM-Signature:), quoted-printable walls,
/// or &gt;20-line verbatim quoted blocks in non-inbox/ paths. Block.
/// </summary>
public sealed partial class R6NoRawMailBodies : IRule
{
    public string Id => "R6";

    private static readonly string[] Rfc822Headers =
    {
        "Delivered-To:", "Received:", "DKIM-Signature:", "Return-Path:",
        "X-Received:", "Message-ID:", "Message-Id:",
    };

    [GeneratedRegex(@"^=[0-9A-Fa-f]{2}|=$")]
    private static partial Regex QuotedPrintableArtifact();

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        if (!file.IsMarkdown || file.TextContent is null)
        {
            yield break;
        }

        // The rule is explicitly scoped to "outside inbox/" (LINT.md R6).
        if (file.IsUnderInbox)
        {
            yield break;
        }

        var lines = file.TextContent.Replace("\r\n", "\n").Split('\n');

        // RFC-822 header block heuristic: ≥2 distinct header markers present.
        var headerHits = new HashSet<string>();
        var firstHeaderLine = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var header in Rfc822Headers)
            {
                if (lines[i].TrimStart().StartsWith(header, StringComparison.Ordinal))
                {
                    if (firstHeaderLine < 0)
                    {
                        firstHeaderLine = i;
                    }

                    headerHits.Add(header);
                }
            }
        }

        if (headerHits.Count >= 2)
        {
            yield return new Finding(Id, Severity.Block, file.RepoRelativePath, firstHeaderLine + 1,
                $"looks like a raw RFC-822 header block ({string.Join(", ", headerHits)}) outside inbox/");
        }

        // Quoted-printable wall heuristic: several consecutive soft-line-break /
        // hex-escape artifacts.
        var qpRun = 0;
        var qpStart = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (QuotedPrintableArtifact().IsMatch(lines[i].TrimEnd()))
            {
                if (qpRun == 0)
                {
                    qpStart = i;
                }

                qpRun++;
            }
            else
            {
                qpRun = 0;
            }

            if (qpRun >= 5)
            {
                yield return new Finding(Id, Severity.Block, file.RepoRelativePath, qpStart + 1,
                    "looks like a quoted-printable encoded mail body outside inbox/");
                qpRun = 0; // avoid re-flagging every subsequent line of the same wall
            }
        }

        // >20-line verbatim quoted block heuristic (`> ` prefixed lines).
        var quoteRun = 0;
        var quoteStart = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith(">", StringComparison.Ordinal))
            {
                if (quoteRun == 0)
                {
                    quoteStart = i;
                }

                quoteRun++;
            }
            else
            {
                if (quoteRun > ctx.Config.Rfc822QuotedBlockLines)
                {
                    yield return new Finding(Id, Severity.Block, file.RepoRelativePath, quoteStart + 1,
                        $"quoted block of {quoteRun} lines exceeds the {ctx.Config.Rfc822QuotedBlockLines}-line verbatim-quote threshold outside inbox/");
                }

                quoteRun = 0;
            }
        }

        if (quoteRun > ctx.Config.Rfc822QuotedBlockLines)
        {
            yield return new Finding(Id, Severity.Block, file.RepoRelativePath, quoteStart + 1,
                $"quoted block of {quoteRun} lines exceeds the {ctx.Config.Rfc822QuotedBlockLines}-line verbatim-quote threshold outside inbox/");
        }
    }
}
