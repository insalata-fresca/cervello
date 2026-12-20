using Cervello.Enrichment.Ports;

namespace Cervello.Enrichment.Adapters;

/// <summary>
/// An <see cref="IBearerProvider"/> that ROUTES by logical audience: the llm-api
/// <c>/v1/enrich/*</c> routes get a STATIC LLM bearer; forgejo egress gets a STATIC forgejo access
/// token; everything else (speaches) gets the minted agent-scoped JWT.
///
/// <para><b>Why llm-api is static.</b> llm-api's enrich routes
/// (<c>/v1/enrich/diarize-embed|correct|derive-facts</c>) validate the presented bearer by plain
/// string-equality against a static <c>LLM_BEARER_TOKEN</c> (<c>VerifyBearer</c>) - they do NOT run
/// Zitadel JWT validation, which is wired only to <c>/v1/sessions</c> (and whose agent-map excludes
/// <c>agent-cervello-enrichment</c>). So the minted JWT is rejected there; the engine must present the
/// SAME static token llm-api holds.</para>
///
/// <para><b>Why forgejo is static too.</b> Forgejo's REST API (<c>/api/v1/repos/.../contents/...</c>,
/// used by both the searchable-transcript git push and the map-PR writer) accepts a native forgejo
/// ACCESS TOKEN, NOT a Zitadel OIDC JWT - presenting the minted <c>agent-cervello-enrichment</c> JWT
/// there is REJECTED with 401 (the failure that kept transcripts out of <c>owner/cervello-map</c> and left
/// recall empty). So the forgejo audience rides a static forgejo access token
/// (<see cref="EnrichmentConfig.ForgejoRepoToken"/> == the secret store <c>cervello/FORGE_REPO_TOKEN</c>).</para>
///
/// <para><b>speaches keeps the minted JWT.</b> speaches egress rides the scoped enrichment identity
/// through the agentgateway and still needs the minted JWT (its own <c>speaches</c> audience
/// falls through to <c>_minted</c>). This provider keeps all three live without any adapter code change
/// - the clients already tag their egress with <see cref="LlmApiAudience"/> / <see cref="ForgejoAudience"/>
/// / their own audience.</para>
///
/// <para>Secrets are agent-free: the static LLM bearer is <see cref="EnrichmentConfig.BrainBearerToken"/>
/// (the secret store (<c>LLM_BEARER_TOKEN</c>)), the static forgejo token is
/// <see cref="EnrichmentConfig.ForgejoRepoToken"/> (the secret store <c>cervello/FORGE_REPO_TOKEN</c>),
/// the minted JWT comes from the on-CT JWK - NONE enters source or agent context. Scoped-JWT acceptance
/// (per-route audience acceptance on llm-api / forgejo) is a noted FUTURE hardening; the static
/// bearers are the smallest by-the-books fix.</para>
/// </summary>
public sealed class AudienceRoutingBearerProvider : IBearerProvider
{
    /// <summary>The logical audience the three llm-api enrich clients tag their egress with.</summary>
    public const string LlmApiAudience = "llm-api";

    /// <summary>The logical audience the forgejo egress (git push + map-PR writer) tags its egress with.</summary>
    public const string ForgejoAudience = "forgejo";

    private readonly IBearerProvider _llmApi;
    private readonly IBearerProvider _forgejo;
    private readonly IBearerProvider _minted;

    /// <param name="llmApi">Supplies the static llm-api bearer for the <see cref="LlmApiAudience"/>.</param>
    /// <param name="forgejo">Supplies the static forgejo access token for the <see cref="ForgejoAudience"/>.</param>
    /// <param name="minted">Supplies the minted agent JWT for every OTHER audience (speaches).</param>
    public AudienceRoutingBearerProvider(IBearerProvider llmApi, IBearerProvider forgejo, IBearerProvider minted)
    {
        _llmApi = llmApi ?? throw new ArgumentNullException(nameof(llmApi));
        _forgejo = forgejo ?? throw new ArgumentNullException(nameof(forgejo));
        _minted = minted ?? throw new ArgumentNullException(nameof(minted));
    }

    public Task<string> GetBearerAsync(string audience, CancellationToken ct = default)
    {
        if (string.Equals(audience, LlmApiAudience, StringComparison.Ordinal))
            return _llmApi.GetBearerAsync(audience, ct);
        if (string.Equals(audience, ForgejoAudience, StringComparison.Ordinal))
            return _forgejo.GetBearerAsync(audience, ct);
        return _minted.GetBearerAsync(audience, ct);
    }
}
