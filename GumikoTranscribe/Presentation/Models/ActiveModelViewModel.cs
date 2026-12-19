using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GumikoTranscribe.Controllers;

namespace GumikoTranscribe.Presentation.Models;

/// <summary>
/// The model in use, shown at the bottom of the sidebar, whether it is still loading, and the downloads that are
/// running or stopped part-way, with buttons to pause, resume and delete them.
/// </summary>
public sealed partial class ActiveModelViewModel : LoadableViewModel
{
    private readonly IModelsController _models;
    private readonly IDictationController _dictation;
    private string? _activeId;

    public ActiveModelViewModel(IModelsController models, IDictationController dictation)
    {
        _models = models;
        _dictation = dictation;

        _models.Changed += (_, _) => OnUiThread(() => _ = RefreshAsync());
        _dictation.LoadingChanged += () => OnUiThread(ShowLoading);
        Translator.Instance.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(Text));
            foreach (var download in Downloads)
            {
                download.Refresh();
            }
        };
    }

    /// <summary>The active model's name, or null when there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModel), nameof(Text))]
    public partial string? Name { get; private set; }

    [ObservableProperty]
    public partial bool IsSwitching { get; private set; }

    /// <summary>True while the model is in memory. After unloading, the next recording loads it again.</summary>
    [ObservableProperty]
    public partial bool IsInMemory { get; private set; }

    [ObservableProperty]
    public partial bool HasDownloads { get; private set; }

    /// <summary>Running downloads and ones stopped part-way, in catalog order. Updated in place, so buttons keep their state.</summary>
    public ObservableCollection<DownloadItemViewModel> Downloads { get; } = [];

    public bool HasModel => Name is not null;

    public string Text => Name ?? Strings.ActiveModel_None;

    protected override Task LoadContentAsync() => RefreshAsync();

    [RelayCommand]
    private Task Unload() => _dictation.UnloadModelAsync();

    [RelayCommand]
    private void Pause(DownloadItemViewModel download) => _models.CancelDownload(download.Id);

    // Concurrent so a running download does not disable the other buttons.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Resume(DownloadItemViewModel download) => _models.DownloadAsync(download.Id);

    /// <summary>Stops the download if it runs and removes what is downloaded.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Delete(DownloadItemViewModel download) => _models.DeleteAsync(download.Id);

    private async Task RefreshAsync()
    {
        var models = await _models.GetModelsAsync();
        var active = models.FirstOrDefault(model => model.Status == ModelStatus.Active);

        _activeId = active?.Id;
        Name = active?.Name;
        ShowDownloads(models);
        ShowLoading();
    }

    private void ShowDownloads(IReadOnlyList<ModelState> models)
    {
        var shown = models
            .Where(model => model.Status == ModelStatus.Downloading
                || (model.Status == ModelStatus.NotDownloaded && model.DownloadedBytes > 0))
            .ToList();

        for (var i = Downloads.Count - 1; i >= 0; i--)
        {
            if (!shown.Any(model => model.Id == Downloads[i].Id))
            {
                Downloads.RemoveAt(i);
            }
        }

        for (var i = 0; i < shown.Count; i++)
        {
            var existing = Downloads.FirstOrDefault(download => download.Id == shown[i].Id);
            if (existing is null)
            {
                existing = new DownloadItemViewModel(shown[i].Id);
                Downloads.Insert(i, existing);
            }
            else if (Downloads.IndexOf(existing) != i)
            {
                Downloads.Move(Downloads.IndexOf(existing), i);
            }

            existing.Update(shown[i]);
        }

        HasDownloads = Downloads.Count > 0;
    }

    private void ShowLoading()
    {
        var loading = _dictation.LoadingModelId;
        IsSwitching = loading is not null && loading == _activeId;
        IsInMemory = _dictation.IsModelLoaded;
    }
}
