using GumikoTranscribe.Data;

namespace GumikoTranscribe.Controllers;

/// <summary>
/// The active model for dictation: finds it, loads it ahead of time on the chosen accelerator, and runs
/// pieces of clips on it, loading it first if it isn't loaded yet.
/// </summary>
internal sealed class ModelRunner(
    ITranscriber transcriber,
    ISettingsStore settings,
    IModelCatalog catalog,
    IModelStore store,
    IAppLog log)
{
    private readonly ModelPreloader _preloader = new(transcriber, settings, log);

    /// <inheritdoc cref="ModelPreloader.LoadingChanged"/>
    public event Action? LoadingChanged
    {
        add => _preloader.LoadingChanged += value;
        remove => _preloader.LoadingChanged -= value;
    }

    public string? LoadingModelId => _preloader.LoadingModelId;

    public bool IsLoaded => transcriber.LoadedModelPath is not null;

    /// <summary>What the model runs on, for the log.</summary>
    public string? Device => transcriber.Device;

    public bool UsesGpu => transcriber.UsesGpu;

    /// <summary>The active model when it is downloaded, otherwise null.</summary>
    public ModelInfo? Active() => catalog.FindDownloaded(store, settings.Load().ActiveModelId);

    /// <summary>Loads the active model, or unloads when there is none. Does nothing when it is already loaded.</summary>
    public async Task PreloadAsync()
    {
        var model = await Task.Run(Active);

        await _preloader.LoadAsync(model, model is null ? null : store.GetPath(model), CurrentAccelerator());
    }

    /// <inheritdoc cref="ModelPreloader.UnloadAsync"/>
    public Task UnloadAsync() => _preloader.UnloadAsync(CurrentAccelerator());

    /// <inheritdoc cref="ModelPreloader.ReloadAsync"/>
    public Task ReloadAsync(ModelInfo model) =>
        _preloader.ReloadAsync(model, store.GetPath(model), CurrentAccelerator());

    /// <summary>Transcribes a piece of a clip with its model.</summary>
    public async Task<string> TranscribeAsync(ModelInfo model, float[] piece, string? language, CancellationToken cancellation)
    {
        await EnsureLoadedAsync(model, cancellation);

        return await transcriber.TranscribeAsync(piece, language, Vocabulary(), cancellation);
    }

    /// <summary>Transcribes a piece of a clip for a preview, letting the clip's own pieces use the model first.</summary>
    public async Task<string> PreviewAsync(ModelInfo model, float[] piece, string? language, CancellationToken cancellation)
    {
        await EnsureLoadedAsync(model, cancellation);

        return await transcriber.TranscribeInBackgroundAsync(piece, language, Vocabulary(), cancellation);
    }

    private Task EnsureLoadedAsync(ModelInfo model, CancellationToken cancellation) =>
        _preloader.EnsureLoadedAsync(model, store.GetPath(model), CurrentAccelerator(), cancellation);

    /// <summary>The user's words, read for each piece so a change counts from the next one.</summary>
    private IReadOnlyList<string> Vocabulary() => settings.Load().Vocabulary;

    private Accelerator CurrentAccelerator() => settings.Load().UseGpu ? Accelerator.Gpu : Accelerator.Cpu;
}
