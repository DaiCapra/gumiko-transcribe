using System.Windows;
using Forms = System.Windows.Forms;
using GumikoTranscribe.Controllers;
using GumikoTranscribe.Presentation.Models;

namespace GumikoTranscribe.Presentation;

/// <summary>The notification-area icon shown while the window is minimized to the tray.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripItem _openItem;
    private readonly Forms.ToolStripItem _unloadItem;
    private readonly Forms.ToolStripItem _exitItem;
    private readonly Forms.ToolStripMenuItem _modelItem = new();
    private readonly TrayModelsViewModel _models;
    private readonly Action _manageModels;

    public TrayIcon(TrayModelsViewModel models, Action open, Action manageModels, Action exit)
    {
        _models = models;
        _manageModels = manageModels;

        var menu = new Forms.ContextMenuStrip();
        _openItem = menu.Items.Add(Strings.Tray_Open, null, (_, _) => open());
        menu.Items.Add(_modelItem);
        // async lambda: a failed unload reaches the app's UI-thread error handler.
        _unloadItem = menu.Items.Add(Strings.UnloadModel, null, async (_, _) => await _models.UnloadAsync());
        menu.Opening += (_, _) => _unloadItem.Enabled = _models.CanUnload;
        _exitItem = menu.Items.Add(Strings.Tray_Exit, null, (_, _) => exit());
        Translator.Instance.LanguageChanged += OnLanguageChanged;

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "Gumiko Transcribe",
            ContextMenuStrip = menu,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                open();
            }
        };

        _models.ModelsChanged += ShowModels;
        ShowModels();
        LoadModels();
    }

    public bool Visible
    {
        get => _icon.Visible;
        set => _icon.Visible = value;
    }

    /// <summary>Shows a short notification from the tray icon, which must be visible.</summary>
    public void ShowMessage(string text) => _icon.ShowBalloonTip(5000, "Gumiko Transcribe", text, Forms.ToolTipIcon.None);

    public void Dispose()
    {
        Translator.Instance.LanguageChanged -= OnLanguageChanged;
        _models.ModelsChanged -= ShowModels;
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Icon?.Dispose();
        _icon.Dispose();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _openItem.Text = Strings.Tray_Open;
        _unloadItem.Text = Strings.UnloadModel;
        _exitItem.Text = Strings.Tray_Exit;
        ShowModels();
    }

    // async void: nothing waits for the first load. A failure reaches the app's UI-thread error handler.
    private async void LoadModels() => await _models.LoadAsync();

    private void ShowModels()
    {
        _modelItem.Text = _models.ActiveName is { } name
            ? string.Format(Strings.Tray_Model, name)
            : Strings.ActiveModel_None;

        var old = _modelItem.DropDownItems.Cast<Forms.ToolStripItem>().ToList();
        _modelItem.DropDownItems.Clear();
        old.ForEach(item => item.Dispose());

        foreach (var model in _models.Models)
        {
            // async lambda: a failed switch reaches the app's UI-thread error handler.
            var item = new Forms.ToolStripMenuItem(model.Name, null, async (_, _) => await _models.SelectAsync(model))
            {
                Checked = model.IsActive,
            };
            _modelItem.DropDownItems.Add(item);
        }

        if (_models.Models.Count > 0)
        {
            _modelItem.DropDownItems.Add(new Forms.ToolStripSeparator());
        }

        _modelItem.DropDownItems.Add(Strings.Tray_ManageModels, null, (_, _) => _manageModels());
    }

    private static System.Drawing.Icon LoadIcon()
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"));

        using var stream = resource!.Stream;

        return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }
}
