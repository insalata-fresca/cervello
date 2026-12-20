using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace CervelloLint;

/// <summary>
/// Rule on/off + thresholds, loaded from .cervello-lint.yaml (LINT.md: "The lint
/// config lives in this repo so rules version with the canon"). Missing file or
/// missing keys fall back to the P0b defaults (LINT.md Phase table).
/// </summary>
public sealed class LintConfigException : Exception
{
    public LintConfigException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class LintConfig
{
    public Dictionary<string, bool> Rules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registered ref schemes (SCHEMAS.md §1). Configurable so the config,
    /// not the binary, is the source of truth for what's "registered".</summary>
    public List<string> RegisteredSchemes { get; set; } = new()
    {
        "pin", "drive", "gmail", "rec", "bundle", "opencloud", "chat",
    };

    /// <summary>
    /// Exact repo-relative file paths (no globs) whose R1/R2 findings are reported as
    /// warnings instead of blocks: verbatim legacy imports whose historical lines keep
    /// their original informal provenance. Every other rule keeps its severity there.
    /// Missing key = empty list = no grandfathering. A listed path that does not exist
    /// is itself a warning (stale entry).
    /// </summary>
    public List<string> LegacyPaths { get; set; } = new();

    /// <summary>A `legacy_paths` entry is valid only as a plain repo-relative path:
    /// not absolute (POSIX, UNC or drive-letter) and with no `..` segment.</summary>
    public static bool IsValidLegacyEntry(string p)
    {
        var n = NormalizePath(p);
        if (n.Length == 0 || n.StartsWith('/') || (n.Length >= 2 && n[1] == ':' && char.IsLetter(n[0])))
        {
            return false;
        }

        return !n.Split('/').Contains("..");
    }

    public static string NormalizePath(string p)
    {
        var n = p.Trim().Replace('\\', '/');
        while (n.StartsWith("./", StringComparison.Ordinal))
        {
            n = n[2..];
        }

        return n;
    }

    public bool IsLegacyPath(string repoRelativePath)
        => LegacyPaths.Where(IsValidLegacyEntry).Any(p => string.Equals(NormalizePath(p), NormalizePath(repoRelativePath), StringComparison.Ordinal));

    /// <summary>Glob roots scanned when no explicit path/diff-range is given
    /// (Card §2: "default = scan map/, inbox/, catalog/").</summary>
    public List<string> DefaultScanRoots { get; set; } = new() { "map", "inbox", "catalog" };

    public long MaxFileSizeBytes { get; set; } = 1 * 1024 * 1024; // R7: >1 MiB

    public int MaxBase64BlobBytes { get; set; } = 10 * 1024; // R7: base64 blobs >10 KiB

    public int Rfc822QuotedBlockLines { get; set; } = 20; // R6: >20-line verbatim quoted block

    private static readonly IReadOnlyDictionary<string, bool> DefaultRuleActivation = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
    {
        // P0b hard minimum (LINT.md Phase table)
        ["R1"] = true,
        ["R2"] = true,
        ["R4"] = true,
        ["R6"] = true,
        ["R7"] = true,
        ["R8"] = true,
        // Phase-gated: inert/stub at P0b, still lint as warnings where mechanically
        // checkable (LINT.md: "Rules not yet activated still lint as warnings").
        ["R3"] = false,
        ["R9"] = false,
        ["R10"] = false,
        // R11 activates at P2 as warn-only, then block after first graph-add.
        // At P0b it is warn-only per the Card's explicit instruction.
        ["R11"] = true,
    };

    public bool IsBlocking(string ruleId) => Rules.TryGetValue(ruleId, out var enabled) && enabled
        && !NonBlockingRuleIds.Contains(ruleId);

    /// <summary>Rules that, even when "on", never escalate past warn at P0b
    /// (R11 is explicitly warn-only per the Card; R3/R9/R10 are inert stubs).</summary>
    public static readonly HashSet<string> NonBlockingRuleIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "R11", "R3", "R9", "R10",
    };

    public bool IsEnabled(string ruleId) => Rules.TryGetValue(ruleId, out var enabled) && enabled;

    public static LintConfig Load(string? path)
    {
        var cfg = new LintConfig { Rules = new(DefaultRuleActivation, StringComparer.OrdinalIgnoreCase) };

        if (path is null || !File.Exists(path))
        {
            return cfg;
        }

        RawConfig? raw;
        try
        {
            var yaml = File.ReadAllText(path);
            ValidateStrict(yaml);
            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build();
            raw = deserializer.Deserialize<RawConfig>(yaml);
        }
        catch (Exception ex) when (ex is LintConfigException)
        {
            throw new LintConfigException($"{path}: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Fail closed, uniformly for every key: a config that cannot be read is
            // an unusable gate, never a silent default (and never a crash).
            var inner = ex.InnerException is { } ie ? ie.Message : ex.Message;
            throw new LintConfigException($"{path}: {inner.ReplaceLineEndings(" ")}", ex);
        }

        if (raw is null)
        {
            return cfg;
        }

        if (raw.Rules is not null)
        {
            foreach (var (k, v) in raw.Rules)
            {
                cfg.Rules[k] = v;
            }
        }

        if (raw.RegisteredSchemes is { Count: > 0 })
        {
            cfg.RegisteredSchemes = raw.RegisteredSchemes;
        }

        if (raw.LegacyPaths is { Count: > 0 })
        {
            cfg.LegacyPaths = raw.LegacyPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        }

        if (raw.DefaultScanRoots is { Count: > 0 })
        {
            cfg.DefaultScanRoots = raw.DefaultScanRoots;
        }

        if (raw.MaxFileSizeBytes is long maxSize)
        {
            cfg.MaxFileSizeBytes = maxSize;
        }

        if (raw.MaxBase64BlobBytes is int maxB64)
        {
            cfg.MaxBase64BlobBytes = maxB64;
        }

        if (raw.Rfc822QuotedBlockLines is int rfc)
        {
            cfg.Rfc822QuotedBlockLines = rfc;
        }

        return cfg;
    }

    /// <summary>Strictness the typed deserializer does not give: no duplicate mapping key
    /// at any level, and every item of `legacy_paths` / `registered_schemes` is a non-null
    /// string (a plain `5`, `true`, `null`, `~`, an empty item, a map or a list is not).
    /// An empty or comment-only file has no documents and means defaults.</summary>
    private static void ValidateStrict(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        foreach (var doc in stream.Documents)
        {
            CheckDuplicates(doc.RootNode);
            if (doc.RootNode is not YamlMappingNode root)
            {
                continue;
            }

            foreach (var (k, v) in root.Children)
            {
                if (k is YamlScalarNode { Value: "legacy_paths" or "registered_schemes" } key && v is YamlSequenceNode seq)
                {
                    foreach (var item in seq.Children)
                    {
                        if (!IsStringScalar(item))
                        {
                            throw new LintConfigException($"`{key.Value}` has an item that is null or not a string (line {item.Start.Line})");
                        }
                    }
                }
            }
        }
    }

    private static void CheckDuplicates(YamlNode node)
    {
        switch (node)
        {
            case YamlMappingNode map:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (k, v) in map.Children)
                {
                    if (k is YamlScalarNode { Value: { } name } && !seen.Add(name))
                    {
                        throw new LintConfigException($"duplicate key `{name}` (line {k.Start.Line})");
                    }

                    CheckDuplicates(v);
                }

                break;
            case YamlSequenceNode seq:
                foreach (var c in seq.Children)
                {
                    CheckDuplicates(c);
                }

                break;
        }
    }

    private static bool IsStringScalar(YamlNode n)
    {
        if (n is not YamlScalarNode { Value: { } v } s)
        {
            return false;
        }

        if (s.Style != YamlDotNet.Core.ScalarStyle.Plain)
        {
            return true; // quoted or block scalar: explicitly a string
        }

        return v.Length > 0
            && !(v is "~" or "null" or "Null" or "NULL" or "true" or "True" or "TRUE" or "false" or "False" or "FALSE")
            && !double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
    }

    private sealed class RawConfig
    {
        public Dictionary<string, bool>? Rules { get; set; }
        public List<string>? RegisteredSchemes { get; set; }
        public List<string>? DefaultScanRoots { get; set; }
        public List<string>? LegacyPaths { get; set; }
        public long? MaxFileSizeBytes { get; set; }
        public int? MaxBase64BlobBytes { get; set; }
        public int? Rfc822QuotedBlockLines { get; set; }
    }
}
