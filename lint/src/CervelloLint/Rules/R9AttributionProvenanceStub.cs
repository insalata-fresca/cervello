namespace CervelloLint.Rules;

/// <summary>
/// R9 (LINT.md): attribution claims in map content include confidence and
/// confirmation provenance - bare "X said" with only a voice-match basis is
/// rejected. Phase-gated to **P5** (voice). At P0b this is inert per the Card,
/// but mechanically checkable heuristics (a bare "needs_confirmation"/
/// "candidate speaker" attribution string landing in a MERGED dossier body
/// with no confidence figure) are surfaced as a warning, per LINT.md: "Rules
/// not yet activated still lint as warnings where mechanically checkable, so
/// drift is visible before it is blocking."
/// </summary>
public sealed class R9AttributionProvenanceStub : IRule
{
    public string Id => "R9";

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        if (!file.IsMarkdown || file.TextContent is null || !file.IsPersonDossier)
        {
            yield break;
        }

        var parsed = file.Markdown ?? ParsedMarkdown.Parse(file.TextContent);
        if (!parsed.Body.Contains("candidate speaker", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        // Mechanically-checkable residue: a "candidate speaker" claim with no
        // adjacent confidence figure looks like an un-confirmed voice-match
        // attribution leaking into the map ahead of P5. Surface as a warning
        // only - R9 is not activated until P5 (LINT.md Phase table).
        if (!parsed.Body.Contains("confidence", StringComparison.OrdinalIgnoreCase))
        {
            yield return new Finding(Id, Severity.Warn, file.RepoRelativePath, null,
                "\"candidate speaker\" attribution text with no confidence figure \u2014 R9 (attribution provenance) is not yet enforced (P5) but this looks premature");
        }
    }
}
