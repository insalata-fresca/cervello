namespace CervelloLint;

public static class LintFileLoader
{
    public static LintFile Load(string repoRoot, string repoRelativePath)
    {
        var abs = Path.Combine(repoRoot, repoRelativePath);
        var bytes = File.ReadAllBytes(abs);
        var isMarkdown = repoRelativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

        var looksBinary = LooksBinary(bytes);
        string? text = null;
        ParsedMarkdown? markdown = null;
        FrontmatterFields? frontmatter = null;

        if (!looksBinary)
        {
            text = System.Text.Encoding.UTF8.GetString(bytes);
            if (isMarkdown)
            {
                markdown = ParsedMarkdown.Parse(text);
                if (markdown.HasFrontmatter && markdown.RawFrontmatter is not null)
                {
                    frontmatter = FrontmatterFields.TryParse(markdown.RawFrontmatter);
                }
            }
        }

        return new LintFile
        {
            RepoRelativePath = repoRelativePath,
            AbsolutePath = abs,
            RawBytes = bytes,
            IsBinaryOrUnreadableAsText = looksBinary,
            TextContent = text,
            Markdown = markdown,
            Frontmatter = frontmatter,
        };
    }

    /// <summary>Cheap binary sniff: a NUL byte in the first 8000 bytes, matching
    /// the git/most-linters heuristic.</summary>
    private static bool LooksBinary(byte[] bytes)
    {
        var scanLen = Math.Min(bytes.Length, 8000);
        for (var i = 0; i < scanLen; i++)
        {
            if (bytes[i] == 0)
            {
                return true;
            }
        }

        return false;
    }
}
