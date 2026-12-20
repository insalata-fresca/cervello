using System.Text.RegularExpressions;

namespace CervelloLint.Rules;

/// <summary>
/// R7 (LINT.md): no binaries: no audio (m4a/wav/ogg), no files &gt;1 MiB, no
/// base64 blobs &gt;10 KiB. Block.
/// </summary>
public sealed partial class R7NoBinaries : IRule
{
    public string Id => "R7";

    private static readonly string[] AudioExtensions = { ".m4a", ".wav", ".ogg" };

    // A run of base64 alphabet chars (allow embedded newlines via the caller
    // joining lines); threshold compares decoded-equivalent byte length.
    [GeneratedRegex(@"[A-Za-z0-9+/]{200,}={0,2}")]
    private static partial Regex Base64Run();

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        var ext = Path.GetExtension(file.RepoRelativePath).ToLowerInvariant();
        if (AudioExtensions.Contains(ext))
        {
            yield return new Finding(Id, Severity.Block, file.RepoRelativePath, null,
                $"audio file ({ext}) is not allowed in git \u2014 recordings corpus lives CT-side (DESIGN §3)");
        }

        if (file.RawBytes.LongLength > ctx.Config.MaxFileSizeBytes)
        {
            yield return new Finding(Id, Severity.Block, file.RepoRelativePath, null,
                $"file is {file.RawBytes.LongLength} bytes, exceeding the {ctx.Config.MaxFileSizeBytes}-byte (1 MiB) limit");
        }

        if (file.IsBinaryOrUnreadableAsText)
        {
            yield return new Finding(Id, Severity.Block, file.RepoRelativePath, null,
                "file content is binary");
        }

        if (file.TextContent is null)
        {
            yield break;
        }

        var lines = file.TextContent.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (Match m in Base64Run().Matches(lines[i]))
            {
                // Approximate decoded size from the base64 run length (each 4
                // encoded chars -> 3 decoded bytes).
                var decodedBytes = (long)(m.Length * 3.0 / 4.0);
                if (decodedBytes > ctx.Config.MaxBase64BlobBytes)
                {
                    yield return new Finding(Id, Severity.Block, file.RepoRelativePath, i + 1,
                        $"base64 blob (~{decodedBytes} decoded bytes) exceeds the {ctx.Config.MaxBase64BlobBytes}-byte (10 KiB) limit");
                }
            }
        }
    }
}
