namespace Somning.Core.Engine;

public static class LocalModelProfiles
{
    public const string Standard = "standard";
    public const string Light = "light";
    public const string UltraLight = "ultralight";

    public static readonly (string Id, string DisplayName)[] All =
    [
        (Standard, "Padrão · Large Turbo"),
        (Light, "Leve · Small"),
        (UltraLight, "Ultraleve · Base"),
    ];

    public static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Light => Light,
        UltraLight => UltraLight,
        _ => Standard,
    };
}

public sealed record LocalModelSpec(string Profile, string FileName, Uri DownloadUri, long SizeBytes, string Sha256);

public static class LocalModelCatalog
{
    private const string BaseUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/";

    public static LocalModelSpec LargeTurboQ5 { get; } = new(
        LocalModelProfiles.Standard,
        "ggml-large-v3-turbo-q5_0.bin",
        new Uri(BaseUrl + "ggml-large-v3-turbo-q5_0.bin"),
        574_041_195L,
        "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2");

    public static LocalModelSpec LargeTurboQ8 { get; } = new(
        LocalModelProfiles.Standard,
        "ggml-large-v3-turbo-q8_0.bin",
        new Uri(BaseUrl + "ggml-large-v3-turbo-q8_0.bin"),
        874_188_075L,
        "317eb69c11673c9de1e1f0d459b253999804ec71ac4c23c17ecf5fbe24e259a1");

    public static LocalModelSpec SmallQ5 { get; } = new(
        LocalModelProfiles.Light,
        "ggml-small-q5_1.bin",
        new Uri(BaseUrl + "ggml-small-q5_1.bin"),
        190_085_487L,
        "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb");

    public static LocalModelSpec BaseQ5 { get; } = new(
        LocalModelProfiles.UltraLight,
        "ggml-base-q5_1.bin",
        new Uri(BaseUrl + "ggml-base-q5_1.bin"),
        59_707_625L,
        "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898");

    public static readonly LocalModelSpec[] All = [LargeTurboQ5, LargeTurboQ8, SmallQ5, BaseQ5];

    public static LocalModelSpec Resolve(string? profile, string backend) => LocalModelProfiles.Normalize(profile) switch
    {
        LocalModelProfiles.Light => SmallQ5,
        LocalModelProfiles.UltraLight => BaseQ5,
        _ => string.Equals(backend?.Trim(), "cpu", StringComparison.OrdinalIgnoreCase) ? LargeTurboQ8 : LargeTurboQ5,
    };

    public static string ResolveBackend(bool lightweightMode, string defaultBackend) =>
        lightweightMode ? "cpu" : defaultBackend;

    public static string EffectiveProfile(bool lightweightMode, string? configuredProfile)
    {
        var normalized = LocalModelProfiles.Normalize(configuredProfile);
        return lightweightMode && normalized == LocalModelProfiles.Standard
            ? LocalModelProfiles.Light
            : normalized;
    }
}
