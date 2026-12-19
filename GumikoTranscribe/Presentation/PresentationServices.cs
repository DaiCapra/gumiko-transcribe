using Microsoft.Extensions.DependencyInjection;
using GumikoTranscribe.Presentation.History;
using GumikoTranscribe.Presentation.HotKey;
using GumikoTranscribe.Presentation.Log;
using GumikoTranscribe.Presentation.Models;
using GumikoTranscribe.Presentation.Overlay;
using GumikoTranscribe.Presentation.Settings;
using GumikoTranscribe.Presentation.Update;
using GumikoTranscribe.Presentation.Words;

namespace GumikoTranscribe.Presentation;

public static class PresentationServices
{
    /// <summary>Windows, views and themes.</summary>
    public static IServiceCollection AddPresentation(this IServiceCollection services)
    {
        services.AddSingleton<MainWindow>();
        services.AddSingleton<IDialogs, Dialogs>();
        services.AddSingleton<StartupPrompt>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<ModelsViewModel>();
        services.AddSingleton<ActiveModelViewModel>();
        services.AddSingleton<TrayModelsViewModel>();
        services.AddSingleton<HotKeyViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<SoundsViewModel>();
        services.AddSingleton<LogViewModel>();
        services.AddSingleton<RecordingOverlay>();
        services.AddSingleton<RecordingOverlayViewModel>();
        services.AddSingleton<UpdateViewModel>();
        services.AddSingleton<WordsViewModel>();

        return services;
    }
}
