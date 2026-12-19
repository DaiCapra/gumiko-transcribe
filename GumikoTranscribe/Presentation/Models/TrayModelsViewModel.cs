using GumikoTranscribe.Controllers;

namespace GumikoTranscribe.Presentation.Models;

/// <summary>A model the tray menu can switch to.</summary>
public sealed record TrayModel(string Id, string Name, bool IsActive);

/// <summary>
/// The downloaded models listed in the tray menu: favorites first, then the rest, both in catalog order, so each
/// stays in its place. A long list is cut to the favorites and the active model.
/// </summary>
public sealed class TrayModelsViewModel : LoadableViewModel
{
    private const int MaxModels = 8;

    private readonly IModelsController _models;
    private readonly IDictationController _dictation;
    private readonly Coalescer _refresh;

    public TrayModelsViewModel(IModelsController models, IDictationController dictation)
    {
        _models = models;
        _dictation = dictation;
        _refresh = new(async () => Show(await _models.GetModelsAsync()));

        // async lambda: a failed refresh reaches the app's UI-thread error handler.
        _models.Changed += (_, _) => OnUiThread(async () => await RefreshAsync());
    }

    /// <summary>Raised on the UI thread when <see cref="Models"/> changes, and only then.</summary>
    public event Action? ModelsChanged;

    public IReadOnlyList<TrayModel> Models { get; private set; } = [];

    public string? ActiveName => Models.FirstOrDefault(model => model.IsActive)?.Name;

    /// <summary>True when a model is in memory and no clip is using it.</summary>
    public bool CanUnload => _dictation.IsModelLoaded && _dictation.State.Status == DictationStatus.Idle;

    /// <summary>Frees the active model's memory until the next recording.</summary>
    public Task UnloadAsync() => _dictation.UnloadModelAsync();

    public async Task SelectAsync(TrayModel model)
    {
        if (model.IsActive)
        {
            return;
        }

        try
        {
            await _models.SetActiveAsync(model.Id);
        }
        catch (InvalidOperationException)
        {
            // The model went away since the menu was built; show what is there now.
            await RefreshAsync();
        }
    }

    protected override Task LoadContentAsync() => RefreshAsync();

    private Task RefreshAsync() => _refresh.RunAsync();

    private void Show(IReadOnlyList<ModelState> states)
    {
        var downloaded = states
            .Where(state => state.Status is ModelStatus.Downloaded or ModelStatus.Active)
            .ToList();

        // With no favorites there is nothing to cut a long list down to, so all of it stays.
        if (downloaded.Count > MaxModels && downloaded.Any(state => state.IsFavorite))
        {
            downloaded = downloaded.Where(state => state.IsFavorite || state.Status == ModelStatus.Active).ToList();
        }

        var models = downloaded
            .OrderByDescending(state => state.IsFavorite)
            .Select(state => new TrayModel(state.Id, state.Name, state.Status == ModelStatus.Active))
            .ToList();

        // Downloads raise changes many times a second, and rebuilding an open menu would make it flicker.
        if (models.SequenceEqual(Models))
        {
            return;
        }

        Models = models;
        ModelsChanged?.Invoke();
    }
}
