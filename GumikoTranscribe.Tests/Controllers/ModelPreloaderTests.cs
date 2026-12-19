using NSubstitute;
using NSubstitute.ExceptionExtensions;
using GumikoTranscribe.Controllers;
using GumikoTranscribe.Data;

namespace GumikoTranscribe.Tests.Controllers;

public class ModelPreloaderTests
{
    private static readonly ModelInfo _tiny = TestModels.Create("tiny");

    private readonly ITranscriber _transcriber = Substitute.For<ITranscriber>();
    private readonly FakeSettings _settings = new();
    private readonly ModelPreloader _preloader;

    public ModelPreloaderTests()
    {
        _preloader = new ModelPreloader(_transcriber, _settings.Store, Substitute.For<IAppLog>());
    }

    [Fact]
    public async Task Loads_Once()
    {
        await _preloader.LoadAsync(_tiny, "tiny.bin", Accelerator.Gpu);
        await _preloader.LoadAsync(_tiny, "tiny.bin", Accelerator.Gpu);

        await _transcriber.Received(1).LoadAsync("tiny.bin", Accelerator.Gpu, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Retries_After_Failure()
    {
        _transcriber.LoadAsync(Arg.Any<string>(), Arg.Any<Accelerator>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("boom"));

        await _preloader.LoadAsync(_tiny, "tiny.bin", Accelerator.Gpu);
        await _preloader.LoadAsync(_tiny, "tiny.bin", Accelerator.Gpu);

        await _transcriber.Received(2).LoadAsync("tiny.bin", Accelerator.Gpu, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unloads_Without_Model()
    {
        await _preloader.LoadAsync(_tiny, "tiny.bin", Accelerator.Gpu);
        await _preloader.LoadAsync(null, null, Accelerator.Gpu);

        await _transcriber.Received(1).UnloadAsync();
    }

    [Fact]
    public async Task Stays_Unloaded()
    {
        _transcriber.LoadedModelPath.Returns("tiny.bin");
        await _preloader.UnloadAsync(Accelerator.Gpu);

        await _preloader.LoadAsync(_tiny, "tiny.bin", Accelerator.Gpu);

        await _transcriber.Received(1).UnloadAsync();
        await _transcriber.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<Accelerator>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reloads_Once()
    {
        await _preloader.UnloadAsync(Accelerator.Gpu);

        await _preloader.ReloadAsync(_tiny, "tiny.bin", Accelerator.Gpu);
        await _preloader.ReloadAsync(_tiny, "tiny.bin", Accelerator.Gpu);

        await _transcriber.Received(1).LoadAsync("tiny.bin", Accelerator.Gpu, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Remembers_Gpu_Model()
    {
        _transcriber.UsesGpu.Returns(true);

        await _preloader.LoadAsync(_tiny, "tiny.bin", Accelerator.Gpu);

        Assert.Equal(["tiny"], _settings.Saved.GpuModelIds);
    }

    [Fact]
    public async Task Skips_Cpu_Model()
    {
        await _preloader.LoadAsync(_tiny, "tiny.bin", Accelerator.Cpu);

        Assert.Empty(_settings.Saved.GpuModelIds);
    }

    [Fact]
    public async Task Clip_Load_Shows_Loading()
    {
        var seen = new List<string?>();
        _preloader.LoadingChanged += () => seen.Add(_preloader.LoadingModelId);

        await _preloader.EnsureLoadedAsync(_tiny, "tiny.bin", Accelerator.Gpu, default);

        Assert.Equal(["tiny", null], seen);
    }

    [Fact]
    public async Task Loaded_Model_Shows_Nothing()
    {
        _transcriber.LoadedModelPath.Returns("tiny.bin");
        var changes = 0;
        _preloader.LoadingChanged += () => changes++;

        await _preloader.EnsureLoadedAsync(_tiny, "tiny.bin", Accelerator.Gpu, default);

        Assert.Equal(0, changes);
    }
}
