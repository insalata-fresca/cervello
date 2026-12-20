namespace CervelloLint.Rules;

/// <summary>
/// R3 (LINT.md): every ref resolves (existence check) OR the line is explicitly
/// marked (citation-broken) pending triage. Phase-gated to **P2** (resolver +
/// pin store exist) - the Card explicitly says implement as an inert/phase-gated
/// stub at P0b, not enforced. This tool has no resolver to call in bare CI
/// (LINT.md "Implementation notes": existence checks require the CT-local
/// resolver and degrade to scheme/parse-only in bare CI) - so at P0b this rule
/// never fires at all, blocking or warning. It exists as a named, wired no-op
/// so turning it on later is a config flip, not new code.
/// </summary>
public sealed class R3ResolverExistenceStub : IRule
{
    public string Id => "R3";

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        // Inert at P0b: no CT-local resolver is reachable from bare CI, and the
        // Card scopes R3 as phase-gated to P2. Not yet mechanically checkable
        // without that resolver, so - unlike R9/R10 - there is nothing to warn
        // on yet either.
        yield break;
    }
}
