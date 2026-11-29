using Somning.Core.Settings;
using Xunit;

namespace Somning.Core.Tests.Settings;

public sealed class SettingsWindowSizingTests
{
    [Fact]
    public void Large_screen_without_saved_size_uses_auto_height_and_default_width()
    {
        var decision = SettingsWindowSizing.ComputeInitialSize(null, null, 1920, 1040);

        Assert.False(decision.UseManualSize);
        Assert.Equal(SettingsWindowSizing.DefaultWidth, decision.Width);
        Assert.Null(decision.Height);
    }

    [Theory]
    [InlineData(1366, 728)]
    [InlineData(1280, 680)]
    public void Compact_screen_without_saved_size_uses_manual_reduced_height(double workWidth, double workHeight)
    {
        var decision = SettingsWindowSizing.ComputeInitialSize(null, null, workWidth, workHeight);

        Assert.True(decision.UseManualSize);
        Assert.Equal(SettingsWindowSizing.DefaultWidth, decision.Width);
        Assert.NotNull(decision.Height);
        Assert.InRange(decision.Height.Value, SettingsWindowSizing.MinHeight, SettingsWindowSizing.CompactMaxHeight);
        Assert.Equal(Math.Round(workHeight * SettingsWindowSizing.CompactHeightRatio), decision.Height.Value);
    }

    [Fact]
    public void Saved_size_within_work_area_is_restored_exactly()
    {
        var decision = SettingsWindowSizing.ComputeInitialSize(520, 610, 1920, 1040);

        Assert.True(decision.UseManualSize);
        Assert.Equal(520, decision.Width);
        Assert.Equal(610, decision.Height);
    }

    [Fact]
    public void Saved_size_from_4k_monitor_is_clamped_safely_on_768p_notebook()
    {
        var decision = SettingsWindowSizing.ComputeInitialSize(1800, 1200, 1366, 728);

        Assert.True(decision.UseManualSize);
        Assert.Equal(1366 - SettingsWindowSizing.WorkAreaMargin, decision.Width);
        Assert.Equal(728 - SettingsWindowSizing.WorkAreaMargin, decision.Height);
    }

    [Fact]
    public void Saved_size_below_minimum_is_clamped_to_minimum_dimensions()
    {
        var decision = SettingsWindowSizing.ComputeInitialSize(120, 90, 1920, 1040);

        Assert.True(decision.UseManualSize);
        Assert.Equal(SettingsWindowSizing.MinWidth, decision.Width);
        Assert.Equal(SettingsWindowSizing.MinHeight, decision.Height);
    }

    [Theory]
    [InlineData(double.NaN, 1040)]
    [InlineData(1920, double.PositiveInfinity)]
    [InlineData(0, -100)]
    public void Non_finite_or_non_positive_work_area_falls_back_safely(double workWidth, double workHeight)
    {
        var decision = SettingsWindowSizing.ComputeInitialSize(null, null, workWidth, workHeight);

        Assert.False(decision.UseManualSize);
        Assert.Equal(SettingsWindowSizing.DefaultWidth, decision.Width);
        Assert.Null(decision.Height);
    }

    [Fact]
    public async Task JsonSettingsStore_round_trips_new_lightweight_and_window_size_settings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"somning-settings-test-{Guid.NewGuid():N}");
        var path = Path.Combine(tempDir, "settings.json");

        try
        {
            var store = new JsonSettingsStore(path);
            var original = new UserSettings
            {
                LightweightMode = true,
                LocalModelProfile = "fast",
                SettingsWindowWidth = 512,
                SettingsWindowHeight = 588
            };

            await store.SaveAsync(original, TestContext.Current.CancellationToken);
            var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

            Assert.True(loaded.LightweightMode);
            Assert.Equal("fast", loaded.LocalModelProfile);
            Assert.Equal(512, loaded.SettingsWindowWidth);
            Assert.Equal(588, loaded.SettingsWindowHeight);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task JsonSettingsStore_loads_legacy_json_without_new_fields_using_safe_defaults()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"somning-settings-legacy-{Guid.NewGuid():N}");
        var path = Path.Combine(tempDir, "settings.json");

        try
        {
            Directory.CreateDirectory(tempDir);
            const string legacyJson = """
                {
                  "autoPaste": false,
                  "language": "en-US"
                }
                """;
            await File.WriteAllTextAsync(path, legacyJson, TestContext.Current.CancellationToken);

            var store = new JsonSettingsStore(path);
            var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

            Assert.False(loaded.AutoPaste);
            Assert.Equal("en-US", loaded.Language);
            Assert.False(loaded.LightweightMode);
            Assert.Equal("standard", loaded.LocalModelProfile);
            Assert.Null(loaded.SettingsWindowWidth);
            Assert.Null(loaded.SettingsWindowHeight);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettingsViewModel_initializes_and_builds_lightweight_and_model_profile()
    {
        var initial = new UserSettings
        {
            LightweightMode = true,
            LocalModelProfile = "compact"
        };

        var vm = new SettingsViewModel(initial);
        Assert.True(vm.LightweightMode);
        Assert.Equal("compact", vm.LocalModelProfile);

        vm.LightweightMode = false;
        vm.LocalModelProfile = "standard";
        var updated = vm.BuildUpdatedSettings();

        Assert.False(updated.LightweightMode);
        Assert.Equal("standard", updated.LocalModelProfile);
    }
}
