using System.Diagnostics;
using GumikoTranscribe.Data;

namespace GumikoTranscribe.Controllers;

/// <summary>
/// Loads the active model ahead of time, so the first clip after starting or switching models isn't slow,
/// tracks which model is loading, and remembers the models that loaded on the GPU.
/// </summary>
internal sealed class ModelPreloader(ITranscriber transcriber, ISettingsStore settings, IAppLog log)
{
    private readonly object _lock = new();
    private (string? Path, Accelerator Accelerator) _wanted;
    private string? _loadingModelId;
    private int _generation;

    // Set by UnloadAsync, until a model is loaded again.
    private bool _unloaded;

    /// <summary><see cref="LoadingModelId"/> changed, or the model was unloaded. May be raised on any thread.</summary>
    public event Action? LoadingChanged;

    public string? LoadingModelId
    {
        get
        {
            lock (_lock)
            {
                return _loadingModelId;
            }
        }
    }

    /// <summary>Loads the model at <paramref name="path"/>, or unloads when <paramref name="model"/> is null.</summary>
    public async Task LoadAsync(ModelInfo? model, string? path, Accelerator accelerator)
    {
        // Models raise Changed many times a second while downloading, and settings change for unrelated
        // reasons; only act when the model or the accelerator changes.
        int generation;
        lock (_lock)
        {
            if (_wanted == (path, accelerator))
            {
                return;
            }

            _wanted = (path, accelerator);
            _unloaded = false;
            generation = ++_generation;
        }

        SetLoading(generation, model?.Id);

        try
        {
            if (model is null)
            {
                await transcriber.UnloadAsync();
                return;
            }

            var started = Stopwatch.GetTimestamp();
            await transcriber.LoadAsync(path!, accelerator);
            log.Write($"Loaded {model.Name} on {transcriber.Device} in {Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s");

            if (transcriber.UsesGpu && !settings.Load().GpuModelIds.Contains(model.Id))
            {
                settings.Update(current => current.GpuModelIds.Contains(model.Id)
                    ? current
                    : current with { GpuModelIds = [.. current.GpuModelIds, model.Id] });
            }
        }
        catch (Exception ex)
        {
            log.Write($"Could not load {model?.Name}: {ex.Message}");

            lock (_lock)
            {
                _wanted = default;
            }
        }
        finally
        {
            // A newer load may have started meanwhile; it clears its own.
            SetLoading(generation, null);
        }
    }

    /// <summary>
    /// Frees the loaded model's memory. It stays the wanted one, so <see cref="LoadAsync"/> leaves it unloaded
    /// until the model or the accelerator changes, or <see cref="ReloadAsync"/> is called.
    /// </summary>
    public async Task UnloadAsync(Accelerator accelerator)
    {
        lock (_lock)
        {
            _wanted = (transcriber.LoadedModelPath, accelerator);
            _unloaded = true;
        }

        await transcriber.UnloadAsync();
        log.Write("Unloaded the model to free memory");
        LoadingChanged?.Invoke();
    }

    /// <summary>Loads the model again after <see cref="UnloadAsync"/>. Does nothing when it wasn't unloaded.</summary>
    public Task ReloadAsync(ModelInfo model, string path, Accelerator accelerator)
    {
        lock (_lock)
        {
            if (!_unloaded)
            {
                return Task.CompletedTask;
            }

            _wanted = default;
        }

        return LoadAsync(model, path, accelerator);
    }

    /// <summary>
    /// Loads the model a clip needs, if it isn't loaded yet, such as when the load ahead of time failed,
    /// showing it as loading meanwhile.
    /// </summary>
    public async Task EnsureLoadedAsync(ModelInfo model, string path, Accelerator accelerator, CancellationToken cancellationToken)
    {
        if (transcriber.LoadedModelPath == path)
        {
            await transcriber.LoadAsync(path, accelerator, cancellationToken);
            return;
        }

        int generation;
        lock (_lock)
        {
            generation = ++_generation;
        }

        SetLoading(generation, model.Id);

        try
        {
            await transcriber.LoadAsync(path, accelerator, cancellationToken);
        }
        finally
        {
            SetLoading(generation, null);
        }
    }

    // Only the latest load sets the loading model, so an older one finishing late does not clear it.
    private void SetLoading(int generation, string? modelId)
    {
        lock (_lock)
        {
            if (generation != _generation || _loadingModelId == modelId)
            {
                return;
            }

            _loadingModelId = modelId;
        }

        LoadingChanged?.Invoke();
    }
}
