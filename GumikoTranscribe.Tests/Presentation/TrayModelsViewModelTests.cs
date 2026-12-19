using NSubstitute;
using GumikoTranscribe.Controllers;
using GumikoTranscribe.Presentation.Models;

namespace GumikoTranscribe.Tests.Presentation;

public class TrayModelsViewModelTests
{
    private readonly IModelsController _models = Substitute.For<IModelsController>();
    private readonly IDictationController _dictation = Substitute.For<IDictationController>();

    [Fact]
    public async Task Lists_Downloaded_Models()
    {
        var viewModel = await LoadAsync(
            State("tiny", ModelStatus.NotDownloaded),
            State("base", ModelStatus.Active),
            State("small", ModelStatus.Downloading),
            State("large", ModelStatus.Downloaded));

        Assert.Equal(["base", "large"], viewModel.Models.Select(model => model.Id));
        Assert.Equal("base", viewModel.ActiveName);
    }

    [Fact]
    public async Task Puts_Favorites_First()
    {
        var viewModel = await LoadAsync(
            State("tiny", ModelStatus.Downloaded),
            State("base", ModelStatus.Downloaded, favorite: true));

        Assert.Equal(["base", "tiny"], viewModel.Models.Select(model => model.Id));
    }

    [Fact]
    public async Task Shortens_Long_List()
    {
        var states = Enumerable.Range(1, 7).Select(i => State($"{i}", ModelStatus.Downloaded))
            .Append(State("active", ModelStatus.Active))
            .Append(State("favorite", ModelStatus.Downloaded, favorite: true));

        var viewModel = await LoadAsync([.. states]);

        Assert.Equal(["favorite", "active"], viewModel.Models.Select(model => model.Id));
    }

    [Fact]
    public async Task Keeps_Long_List()
    {
        var states = Enumerable.Range(1, 9).Select(i => State($"{i}", ModelStatus.Downloaded));

        var viewModel = await LoadAsync([.. states]);

        Assert.Equal(9, viewModel.Models.Count);
    }

    [Fact]
    public async Task Switches_Model()
    {
        var viewModel = await LoadAsync(State("base", ModelStatus.Downloaded));

        await viewModel.SelectAsync(viewModel.Models[0]);

        await _models.Received(1).SetActiveAsync("base");
    }

    [Fact]
    public async Task Ignores_Unchanged_List()
    {
        var viewModel = await LoadAsync(State("base", ModelStatus.Active));
        var changes = 0;
        viewModel.ModelsChanged += () => changes++;

        _models.Changed += Raise.Event();

        Assert.Equal(0, changes);
    }

    [Theory]
    [InlineData(true, DictationStatus.Idle, true)]
    [InlineData(true, DictationStatus.Recording, false)]
    [InlineData(false, DictationStatus.Idle, false)]
    public void Unloads_Idle_Model(bool loaded, DictationStatus status, bool expected)
    {
        _dictation.IsModelLoaded.Returns(loaded);
        _dictation.State.Returns(new DictationState(status));

        Assert.Equal(expected, new TrayModelsViewModel(_models, _dictation).CanUnload);
    }

    private async Task<TrayModelsViewModel> LoadAsync(params ModelState[] states)
    {
        _models.GetModelsAsync().Returns(states);
        var viewModel = new TrayModelsViewModel(_models, _dictation);
        await viewModel.LoadAsync();

        return viewModel;
    }

    private static ModelState State(string id, ModelStatus status, bool favorite = false) =>
        new(id, id, "", 1, status, 0, null, IsFavorite: favorite);
}
