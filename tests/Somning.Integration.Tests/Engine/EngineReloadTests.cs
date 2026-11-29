using System.ComponentModel;
using Somning.App.Engine;
using Somning.Core.Engine;
using Somning.Core.Ports;
using Xunit;

namespace Somning.Integration.Tests.Engine;

/// <summary>
/// Reload contract without a GPU, a model or even the engine executable: the supervisor points at a path that does
/// not exist, so every worker launch fails deterministically.
/// </summary>
[Collection("EngineIntegration")]
public sealed class EngineReloadTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "somning-reload", Guid.NewGuid().ToString("N"));
    private readonly string? previousDataRoot = Environment.GetEnvironmentVariable("SOMNING_DATA_DIR");

    public EngineReloadTests() => Environment.SetEnvironmentVariable("SOMNING_DATA_DIR", root);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private EngineSupervisor Create() => new(Path.Combine(root, "missing", "Somning.Engine.exe"),
        new SupervisorOptions(ModelsDirOverride: Path.Combine(root, "models"), ZeroBackoff: true));

    private async Task<EngineSupervisor> CreateStartedAsync()
    {
        var supervisor = Create();
        await Assert.ThrowsAsync<Win32Exception>(() => supervisor.StartAsync("cpu", Token));
        return supervisor;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("cuda")]
    [InlineData("CPU")]
    public async Task ReloadAsync_RejectsUnknownBackend(string? backend)
    {
        await using var supervisor = Create();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => supervisor.ReloadAsync(backend!, null, Token));

        Assert.Equal("backend", error.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("..")]
    [InlineData("..\\outside.bin")]
    [InlineData("sub/model.bin")]
    [InlineData("C:\\models\\model.bin")]
    public async Task ReloadAsync_RejectsModelOutsideModelsDirectory(string modelFile)
    {
        await using var supervisor = Create();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => supervisor.ReloadAsync("cpu", modelFile, Token));

        Assert.Equal("modelFile", error.ParamName);
    }

    [Fact]
    public async Task StartAsync_RejectsModelOutsideModelsDirectory()
    {
        await using var supervisor = Create();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => supervisor.StartAsync("cpu", Token, "..\\outside.bin"));

        Assert.Equal("modelFile", error.ParamName);
    }

    [Fact]
    public async Task StartAsync_ThroughTheInterface_StillStartsTheEngine()
    {
        await using var supervisor = Create();
        ITranscriber transcriber = supervisor;

        await Assert.ThrowsAsync<Win32Exception>(() => transcriber.StartAsync("cpu", Token));

        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StartAsync("cpu", Token));
    }

    [Fact]
    public async Task ReloadAsync_BeforeStart_Throws()
    {
        await using var supervisor = Create();

        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ReloadAsync("cpu", null, Token));
    }

    [Fact]
    public async Task ReloadAsync_AfterDispose_Throws()
    {
        var supervisor = await CreateStartedAsync();
        await supervisor.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => supervisor.ReloadAsync("cpu", null, Token));
    }

    [Fact]
    public async Task ReloadAsync_WhenAlreadyCancelled_LeavesTheEngineUntouched()
    {
        await using var supervisor = await CreateStartedAsync();
        var statusBefore = supervisor.Status;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.ReloadAsync("cpu", null, cancelled.Token));

        Assert.Equal(statusBefore, supervisor.Status);
    }

    [Fact]
    public async Task ReloadAsync_WhenWorkerCannotStart_FailsAndReleasesTheGates()
    {
        await using var supervisor = await CreateStartedAsync();

        await Assert.ThrowsAsync<Win32Exception>(() => supervisor.ReloadAsync("cpu", LocalModelCatalog.BaseQ5.FileName, Token));
        Assert.Equal(EngineStatus.Failed, supervisor.Status);

        // A leaked gate would hang here instead of failing the same way again.
        await Assert.ThrowsAsync<Win32Exception>(() => supervisor
            .ReloadAsync("vulkan", LocalModelCatalog.SmallQ5.FileName, Token).WaitAsync(TimeSpan.FromSeconds(10), Token));
        var result = await supervisor.TranscribeAsync(Path.Combine(root, "never.wav"), Token);
        Assert.Equal("engine_failed", result.ErrorCode);
    }

    [Theory]
    [InlineData("cpu", EngineDefaults.CpuFallbackModelFile)]
    [InlineData("vulkan", EngineDefaults.ModelFile)]
    public void ResolveModelFile_WithoutRequestedModel_UsesBackendDefault(string backend, string expected) =>
        Assert.Equal(expected, EngineSupervisor.ResolveModelFile(backend, backend, null));

    [Theory]
    [InlineData("cpu", "cpu", "ggml-base-q5_1.bin", "ggml-base-q5_1.bin")]
    [InlineData("vulkan", "vulkan", "ggml-small-q5_1.bin", "ggml-small-q5_1.bin")]
    [InlineData("cpu", "vulkan", "ggml-small-q5_1.bin", "ggml-small-q5_1.bin")]
    [InlineData("vulkan", "vulkan", EngineDefaults.ModelFile, EngineDefaults.ModelFile)]
    [InlineData("cpu", "vulkan", EngineDefaults.ModelFile, EngineDefaults.CpuFallbackModelFile)]
    public void ResolveModelFile_KeepsRequestedModel_ExceptStandardOnCpuFallback(
        string backend, string requestedBackend, string requestedModel, string expected) =>
        Assert.Equal(expected, EngineSupervisor.ResolveModelFile(backend, requestedBackend, requestedModel));

    [Theory]
    [InlineData(false, "standard", "vulkan", "vulkan", "ggml-large-v3-turbo-q5_0.bin")]
    [InlineData(false, "standard", "cpu", "cpu", "ggml-large-v3-turbo-q8_0.bin")]
    [InlineData(false, "light", "vulkan", "vulkan", "ggml-small-q5_1.bin")]
    [InlineData(true, "standard", "vulkan", "cpu", "ggml-small-q5_1.bin")]
    [InlineData(true, "ultralight", "vulkan", "cpu", "ggml-base-q5_1.bin")]
    public void Settings_ResolveToTheBackendAndModelTheEngineReceives(
        bool lightweightMode, string configuredProfile, string defaultBackend, string expectedBackend, string expectedModel)
    {
        var profile = LocalModelCatalog.EffectiveProfile(lightweightMode, configuredProfile);
        var backend = LocalModelCatalog.ResolveBackend(lightweightMode, defaultBackend);
        var spec = LocalModelCatalog.Resolve(profile, backend);

        Assert.Equal(expectedBackend, backend);
        Assert.Equal(expectedModel, EngineSupervisor.ResolveModelFile(backend, backend, spec.FileName));
    }

    [Fact]
    public async Task PrepareForSystemShutdown_StopsRestartAttempts()
    {
        await using var supervisor = Create();
        supervisor.PrepareForSystemShutdown();

        await supervisor.StartAsync("cpu", Token);

        Assert.Equal(0, supervisor.RestartCount);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SOMNING_DATA_DIR", previousDataRoot);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
