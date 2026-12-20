using Xunit;

namespace Cervello.Enrichment.Host.Tests;

/// <summary>The request-log guard of /v2/ also covers the /v3/ knowledge layer paths (same guard, same spellings).</summary>
public sealed class V3LogGuardTests
{
    [Theory]
    [InlineData("/v3")]
    [InlineData("/v3?zzmk=1")]
    [InlineData("/v3/export?upto=3")]
    [InlineData("/V3/Resolve")]
    [InlineData("/%76%33/recall")]
    [InlineData("%2Fv3%2Fremember")]
    [InlineData("/%252Fv3%252Fhead")]
    [InlineData("GET http://localhost/v3/head - -")]
    [InlineData("matched endpoint '/v3/import-history'")]
    public void The_guard_recognises_the_v3_prefix_in_every_spelling(string text) => Assert.True(V2GuardLogger.MentionsV2(text), text);

    [Theory]
    [InlineData("/v30/x")]
    [InlineData("/v3x")]
    [InlineData("/healthz")]
    [InlineData("/open-points")]
    public void Other_paths_are_not_swallowed(string text) => Assert.False(V2GuardLogger.MentionsV2(text), text);

    [Fact]
    public void A_structured_state_naming_a_v3_path_is_dropped_by_the_logger()
    {
        var state = new List<KeyValuePair<string, object?>> { new("Path", "/v3/recall") };
        Assert.True(V2GuardLogger.MentionsV2((object)state));
    }
}
