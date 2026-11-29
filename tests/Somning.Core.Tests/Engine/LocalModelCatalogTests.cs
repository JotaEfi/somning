using System.Text.RegularExpressions;
using Somning.Core.Engine;
using Xunit;

namespace Somning.Core.Tests.Engine;

public sealed partial class LocalModelCatalogTests
{
    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex LowercaseSha256Regex();

    [Theory]
    [InlineData(null, LocalModelProfiles.Standard)]
    [InlineData("", LocalModelProfiles.Standard)]
    [InlineData("   ", LocalModelProfiles.Standard)]
    [InlineData("standard", LocalModelProfiles.Standard)]
    [InlineData("  STANDARD  ", LocalModelProfiles.Standard)]
    [InlineData("light", LocalModelProfiles.Light)]
    [InlineData("  Light ", LocalModelProfiles.Light)]
    [InlineData("ultralight", LocalModelProfiles.UltraLight)]
    [InlineData("  ULTRALIGHT  ", LocalModelProfiles.UltraLight)]
    [InlineData("unknown-profile", LocalModelProfiles.Standard)]
    public void Normalize_maps_known_profiles_and_defaults_to_standard(string? input, string expected)
    {
        Assert.Equal(expected, LocalModelProfiles.Normalize(input));
    }

    [Theory]
    [InlineData(LocalModelProfiles.Standard, "vulkan", "ggml-large-v3-turbo-q5_0.bin")]
    [InlineData(LocalModelProfiles.Standard, "cpu", "ggml-large-v3-turbo-q8_0.bin")]
    [InlineData(null, "vulkan", "ggml-large-v3-turbo-q5_0.bin")]
    [InlineData(null, "cpu", "ggml-large-v3-turbo-q8_0.bin")]
    [InlineData(LocalModelProfiles.Light, "vulkan", "ggml-small-q5_1.bin")]
    [InlineData(LocalModelProfiles.Light, "cpu", "ggml-small-q5_1.bin")]
    [InlineData(LocalModelProfiles.UltraLight, "vulkan", "ggml-base-q5_1.bin")]
    [InlineData(LocalModelProfiles.UltraLight, "cpu", "ggml-base-q5_1.bin")]
    public void Resolve_selects_the_expected_model_for_each_profile_and_backend(string? profile, string backend, string expectedFileName)
    {
        var spec = LocalModelCatalog.Resolve(profile, backend);

        Assert.Equal(expectedFileName, spec.FileName);
    }

    [Theory]
    [InlineData(true, "vulkan", "cpu")]
    [InlineData(true, "cpu", "cpu")]
    [InlineData(false, "vulkan", "vulkan")]
    [InlineData(false, "cpu", "cpu")]
    public void ResolveBackend_forces_cpu_when_lightweight_mode_is_enabled(bool lightweightMode, string defaultBackend, string expected)
    {
        Assert.Equal(expected, LocalModelCatalog.ResolveBackend(lightweightMode, defaultBackend));
    }

    [Theory]
    [InlineData(true, null, LocalModelProfiles.Light)]
    [InlineData(true, LocalModelProfiles.Standard, LocalModelProfiles.Light)]
    [InlineData(true, "  STANDARD ", LocalModelProfiles.Light)]
    [InlineData(true, LocalModelProfiles.Light, LocalModelProfiles.Light)]
    [InlineData(true, LocalModelProfiles.UltraLight, LocalModelProfiles.UltraLight)]
    [InlineData(false, null, LocalModelProfiles.Standard)]
    [InlineData(false, LocalModelProfiles.Standard, LocalModelProfiles.Standard)]
    [InlineData(false, LocalModelProfiles.Light, LocalModelProfiles.Light)]
    [InlineData(false, LocalModelProfiles.UltraLight, LocalModelProfiles.UltraLight)]
    public void EffectiveProfile_downgrades_standard_to_light_only_in_lightweight_mode(bool lightweightMode, string? configuredProfile, string expected)
    {
        Assert.Equal(expected, LocalModelCatalog.EffectiveProfile(lightweightMode, configuredProfile));
    }

    [Fact]
    public void All_specs_have_https_uris_positive_sizes_and_lowercase_sha256_hashes()
    {
        Assert.Equal(4, LocalModelCatalog.All.Length);

        foreach (var spec in LocalModelCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(spec.FileName));
            Assert.Equal(Uri.UriSchemeHttps, spec.DownloadUri.Scheme);
            Assert.EndsWith("/" + spec.FileName, spec.DownloadUri.AbsoluteUri, StringComparison.Ordinal);
            Assert.True(spec.SizeBytes > 0, $"Expected positive size for {spec.FileName}");
            Assert.Matches(LowercaseSha256Regex(), spec.Sha256);
        }
    }

    [Fact]
    public void Profile_display_list_contains_all_three_profiles()
    {
        Assert.Equal(
            [LocalModelProfiles.Standard, LocalModelProfiles.Light, LocalModelProfiles.UltraLight],
            LocalModelProfiles.All.Select(p => p.Id).ToArray());
        Assert.All(LocalModelProfiles.All, p => Assert.False(string.IsNullOrWhiteSpace(p.DisplayName)));
    }
}
