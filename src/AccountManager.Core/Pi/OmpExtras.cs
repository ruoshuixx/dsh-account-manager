using System.Globalization;
using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;

namespace AccountManager.Core.Pi;

public sealed record OmpExtras(bool ImageGeneration, bool ExtendedContext, int CompactionThresholdTokens);

public sealed record OmpContextPreset(string Name, bool ExtendedContext, int CompactionThresholdTokens)
{
    public static IReadOnlyList<OmpContextPreset> All { get; } = Array.AsReadOnly<OmpContextPreset>([
        new("标准（Sol 500K / Astra 272K）", false, -1),
        new("500K", true, 500_000),
        new("800K", true, 800_000),
        // OMP 19.4.4 uses an exact trigger below 922K; at the window it falls back to window minus reserve.
        new("最大（约 1M）", true, 921_999),
    ]);

    public static OmpContextPreset? Match(OmpExtras extras)
    {
        foreach (var preset in All)
            if (preset.ExtendedContext == extras.ExtendedContext && preset.CompactionThresholdTokens == extras.CompactionThresholdTokens)
                return preset;
        return null;
    }
}

public sealed partial class OmpStore
{
    private const string ImageGenerationKey = "generate_image.enabled";
    private const string ExtendedContextKey = "extendedContext";
    private const string CompactionThresholdKey = "compaction.thresholdTokens";

    public OmpExtras ReadExtras()
    {
        if (BoolValue(GetConfig(ImageGenerationKey)) is not { } image
            || BoolValue(GetConfig(ExtendedContextKey)) is not { } extended
            || IntValue(GetConfig(CompactionThresholdKey)) is not { } threshold)
            throw new DshException("无法读取 OMP 设置");
        return new(image, extended, threshold);
    }

    public void WriteExtras(OmpExtras extras)
    {
        ValidateThreshold(extras.CompactionThresholdTokens);
        WriteExtras(ReadExtras(), extras);
    }

    // Merge single-control edits with OMP's current values, not the account pool snapshot.
    public OmpExtras WriteExtras(bool imageGeneration)
    {
        var current = ReadExtras();
        return WriteExtras(current, current with { ImageGeneration = imageGeneration });
    }

    public OmpExtras WriteExtras(OmpContextPreset preset)
    {
        ValidateThreshold(preset.CompactionThresholdTokens);
        var current = ReadExtras();
        return WriteExtras(current, current with {
            ExtendedContext = preset.ExtendedContext, CompactionThresholdTokens = preset.CompactionThresholdTokens,
        });
    }

    private OmpExtras WriteExtras(OmpExtras current, OmpExtras desired)
    {
        if (current == desired) return current;
        BackupConfig();
        if (current.ImageGeneration != desired.ImageGeneration)
            Run(["config", "set", ImageGenerationKey, desired.ImageGeneration ? "true" : "false"]);
        if (current.ExtendedContext != desired.ExtendedContext)
            Run(["config", "set", ExtendedContextKey, desired.ExtendedContext ? "true" : "false"]);
        if (current.CompactionThresholdTokens != desired.CompactionThresholdTokens)
            Run(["config", "set", CompactionThresholdKey, "--", desired.CompactionThresholdTokens.ToString(CultureInfo.InvariantCulture)]);
        var saved = ReadExtras();
        if (saved != desired) throw new DshException("OMP 设置回读不一致");
        return saved;
    }

    private static bool? BoolValue(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var value) ? value : null;

    private static void ValidateThreshold(int threshold)
    {
        if (threshold != -1 && threshold is < 1000 or > 2_000_000)
            throw new DshException("OMP 压缩阈值须为 -1 或 1000–2000000");
    }
}
