using System.Globalization;

namespace Cervello.Enrichment.MemoryRewire;

/// <summary>
/// The package B switch (contract 9): <c>CERVELLO_LAYER_WRITES</c>, default <c>false</c>. Off = every V2 service behaves
/// exactly as before and never touches the layer. On = transcripts, notes and the timeline go to the layer wholesale
/// (no dual writes); it requires <c>CERVELLO_MEM_ENABLED=true</c> and otherwise the V2 services refuse to start.
/// </summary>
public sealed record LayerWrites(bool Enabled)
{
    public const string Key = "CERVELLO_LAYER_WRITES";
    public const string MemKey = "CERVELLO_MEM_ENABLED";

    public static LayerWrites Off { get; } = new(false);

    public static LayerWrites FromEnvironment(Func<string, string?> getEnv)
    {
        var on = ReadBool(getEnv(Key), Key);
        if (on && !ReadBool(getEnv(MemKey), MemKey))
            throw new InvalidOperationException($"{Key}=true requires {MemKey}=true (the knowledge layer must be enabled)");
        return new LayerWrites(on);
    }

    private static bool ReadBool(string? raw, string key)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Trim().ToLower(CultureInfo.InvariantCulture) switch
        {
            "true" or "1" or "yes" => true,
            "false" or "0" or "no" => false,
            _ => throw new InvalidOperationException($"{key} must be true or false"),
        };
    }
}
