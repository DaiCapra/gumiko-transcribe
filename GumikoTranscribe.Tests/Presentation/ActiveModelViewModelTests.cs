using NSubstitute;
using GumikoTranscribe.Controllers;
using GumikoTranscribe.Presentation.Models;

namespace GumikoTranscribe.Tests.Presentation;

public class ActiveModelViewModelTests
{
    private readonly IModelsController _models = Substitute.For<IModelsController>();
    private readonly IDictationController _dictation = Substitute.For<IDictationController>();

    [Fact]
    public async Task Shows_Active_Model()
    {
        var viewModel = await LoadAsync(State("tiny", ModelStatus.Downloaded), State("base", ModelStatus.Active));

        Assert.Equal("base", viewModel.Text);
    }

    [Fact]
    public async Task Shows_No_Model()
    {
        var viewModel = await LoadAsync(State("tiny", ModelStatus.Downloaded));

        Assert.Equal("No model", viewModel.Text);
        Assert.False(viewModel.HasModel);
    }

    [Fact]
    public async Task Shows_Switching()
    {
        var viewModel = await LoadAsync(State("base", ModelStatus.Active));

        _dictation.LoadingModelId.Returns("base");
        _dictation.LoadingChanged += Raise.Event<Action>();

        Assert.True(viewModel.IsSwitching);
    }

    [Fact]
    public async Task Shows_Download_Progress()
    {
        var viewModel = await LoadAsync(Partial("base", ModelStatus.Downloading));

        var download = Assert.Single(viewModel.Downloads);
        Assert.Equal(25, download.Percent);
        Assert.True(download.IsRunning);
    }

    [Fact]
    public async Task Shows_Stopped_Download()
    {
        var viewModel = await LoadAsync(Partial("base", ModelStatus.NotDownloaded));

        Assert.True(Assert.Single(viewModel.Downloads).IsStopped);
    }

    [Fact]
    public async Task Hides_Idle_Download()
    {
        var viewModel = await LoadAsync(State("base", ModelStatus.Active));

        Assert.Empty(viewModel.Downloads);
        Assert.False(viewModel.HasDownloads);
    }

    [Fact]
    public async Task Pauses_Download()
    {
        var viewModel = await LoadAsync(Partial("base", ModelStatus.Downloading));

        viewModel.PauseCommand.Execute(viewModel.Downloads[0]);

        _models.Received(1).CancelDownload("base");
    }

    [Fact]
    public async Task Resumes_Download()
    {
        var viewModel = await LoadAsync(Partial("base", ModelStatus.NotDownloaded));

        await viewModel.ResumeCommand.ExecuteAsync(viewModel.Downloads[0]);

        await _models.Received(1).DownloadAsync("base");
    }

    [Fact]
    public async Task Deletes_Download()
    {
        var viewModel = await LoadAsync(Partial("base", ModelStatus.Downloading));

        await viewModel.DeleteCommand.ExecuteAsync(viewModel.Downloads[0]);

        await _models.Received(1).DeleteAsync("base");
    }

    [Fact]
    public async Task Shows_Unloaded_Model()
    {
        _dictation.IsModelLoaded.Returns(true);
        var viewModel = await LoadAsync(State("base", ModelStatus.Active));
        Assert.True(viewModel.IsInMemory);

        _dictation.IsModelLoaded.Returns(false);
        _dictation.LoadingChanged += Raise.Event<Action>();

        Assert.False(viewModel.IsInMemory);
        Assert.Equal("base", viewModel.Name);
    }

    private async Task<ActiveModelViewModel> LoadAsync(params ModelState[] states)
    {
        _models.GetModelsAsync().Returns(states);
        var viewModel = new ActiveModelViewModel(_models, _dictation);
        await viewModel.LoadAsync();

        return viewModel;
    }

    private static ModelState State(string id, ModelStatus status) => new(id, id, "", 1, status, 0, null);

    private static ModelState Partial(string id, ModelStatus status) => new(id, id, "", 200, status, 50, null);
}
