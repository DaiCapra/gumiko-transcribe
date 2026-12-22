using NSubstitute;
using NSubstitute.ExceptionExtensions;
using GumikoTranscribe.Controllers;
using GumikoTranscribe.Data;

namespace GumikoTranscribe.Tests.Controllers;

public class DictationControllerTests
{
    private const int OneSecond = AudioSamples.WhisperSampleRate;

    private static readonly ModelInfo _tiny = TestModels.Create("tiny");

    private readonly IKeyboardHook _hook = Substitute.For<IKeyboardHook>();
    private readonly IAudioRecorder _recorder = Substitute.For<IAudioRecorder>();
    private readonly ITranscriber _transcriber = Substitute.For<ITranscriber>();
    private readonly ISpeechDetector _speech = Substitute.For<ISpeechDetector>();
    private readonly IModelStore _store = Substitute.For<IModelStore>();
    private readonly IAppLog _log = Substitute.For<IAppLog>();
    private readonly ITextPaster _paster = Substitute.For<ITextPaster>();
    private readonly FakeSettings _settings = new(new AppSettings { ActiveModelId = "tiny", MicrophoneId = "mic-1" });
    private readonly DictationController _controller;
    private readonly List<Transcript> _transcripts = [];

    public DictationControllerTests()
    {
        _store.IsDownloaded(_tiny).Returns(true);
        _store.GetPath(_tiny).Returns("C:\\models\\ggml-tiny.bin");
        _recorder.Stop().Returns(new float[OneSecond]);
        _speech.Open().Returns((ISpeechStream?)null);
        _transcriber.TranscribeAsync(Arg.Any<float[]>(), Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>()).Returns("hello world");

        _controller = new DictationController(
            _hook, _recorder, _transcriber, _speech, _settings.Store, TestModels.Catalog(_tiny), _store,
            Substitute.For<IModelsController>(), _paster, Substitute.For<IFocusedText>(), _log);
        _controller.Transcribed += _transcripts.Add;
    }

    [Fact]
    public async Task Records_On_Press()
    {
        await _controller.PressAsync();

        Assert.Equal(DictationStatus.Recording, _controller.State.Status);
    }

    [Fact]
    public async Task Uses_Saved_Microphone()
    {
        await _controller.PressAsync();

        _recorder.Received(1).Start("mic-1");
    }

    [Fact]
    public async Task Keeps_Microphone_Open()
    {
        _settings.Saved = _settings.Saved with { KeepMicrophoneOpenSeconds = 30 };

        await _controller.PressAsync();

        Assert.Equal(TimeSpan.FromSeconds(30), _recorder.KeepOpen);
    }

    [Fact]
    public async Task Transcribes_On_Release()
    {
        await RecordAsync();

        Assert.Equal("hello world", Assert.Single(_transcripts).Text);
        Assert.Equal(DictationStatus.Idle, _controller.State.Status);
    }

    [Fact]
    public async Task Reports_Partial_Text()
    {
        var partials = new List<PartialText>();
        _controller.PartialTranscribed += partials.Add;

        await RecordAsync();

        Assert.Equal(new PartialText("hello world", ""), Assert.Single(partials));
    }

    [Fact]
    public async Task Pastes_Text()
    {
        await RecordAsync();

        _paster.Received(1).Paste("hello world", Arg.Any<PasteTarget?>());
    }

    [Fact]
    public async Task Pastes_Where_Started()
    {
        _paster.CaptureTarget().Returns(new PasteTarget(42));

        await RecordAsync();

        _paster.Received(1).Paste("hello world", new PasteTarget(42));
    }

    [Fact]
    public async Task Pastes_Into_Focused_App()
    {
        _settings.Saved = _settings.Saved with { PasteWhereStarted = false };
        _paster.CaptureTarget().Returns(new PasteTarget(42));

        await RecordAsync();

        _paster.Received(1).Paste("hello world", null);
    }

    [Fact]
    public async Task Detects_Speech_When_On()
    {
        await RecordAsync();

        _speech.Received(1).Open();
    }

    [Fact]
    public async Task Skips_Detector_When_Off()
    {
        _settings.Saved = _settings.Saved with { SkipSilence = false, TranscribeWhileSpeaking = false };

        await RecordAsync();

        _speech.DidNotReceive().Open();
    }

    [Fact]
    public async Task Skips_Paste_When_Off()
    {
        _settings.Saved = _settings.Saved with { PasteText = false };

        await RecordAsync();

        _paster.DidNotReceive().Paste(Arg.Any<string>(), Arg.Any<PasteTarget?>());
    }

    [Fact]
    public async Task Loads_Active_Model()
    {
        await RecordAsync();

        await _transcriber.Received().LoadAsync("C:\\models\\ggml-tiny.bin", Accelerator.Gpu, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Uses_Cpu_Setting()
    {
        _settings.Saved = _settings.Saved with { UseGpu = false };

        await RecordAsync();

        await _transcriber.Received().LoadAsync(Arg.Any<string>(), Accelerator.Cpu, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reports_Gpu_Use()
    {
        _transcriber.UsesGpu.Returns(true);

        await RecordAsync();

        Assert.True(Assert.Single(_transcripts).UsedGpu);
    }

    [Fact]
    public async Task Reloads_When_Gpu_Toggled()
    {
        _controller.Start();
        await WaitForLoadAsync(Accelerator.Gpu);

        _settings.Saved = _settings.Saved with { UseGpu = false };
        _settings.RaiseChanged();

        await WaitForLoadAsync(Accelerator.Cpu);
    }

    [Fact]
    public async Task Errors_Without_Model()
    {
        _settings.Saved = _settings.Saved with { ActiveModelId = null };

        await _controller.PressAsync();

        Assert.Equal(DictationStatus.Idle, _controller.State.Status);
        Assert.Equal(Strings.Dictation_NoModel, _controller.State.Message);
        _recorder.DidNotReceive().Start(Arg.Any<string?>());
    }

    [Fact]
    public async Task Skips_Short_Clip()
    {
        _recorder.Stop().Returns(new float[OneSecond / 10]);

        await RecordAsync();

        Assert.Empty(_transcripts);
        Assert.Equal(Strings.Dictation_TooShort, _controller.State.Message);
    }

    [Fact]
    public async Task Skips_Silent_Clip()
    {
        await RecordAsync(level: 0);

        Assert.Empty(_transcripts);
        Assert.Equal(Strings.Dictation_NothingHeard, _controller.State.Message);
    }

    [Fact]
    public async Task Skips_Empty_Text()
    {
        _transcriber.TranscribeAsync(Arg.Any<float[]>(), Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>()).Returns("");

        await RecordAsync();

        Assert.Empty(_transcripts);
        Assert.Equal(Strings.Dictation_NoWords, _controller.State.Message);
    }

    [Fact]
    public async Task Ignores_Press_While_Busy()
    {
        await _controller.PressAsync();
        await _controller.PressAsync();

        _recorder.Received(1).Start(Arg.Any<string?>());
    }

    [Fact]
    public async Task Cancels_Recording()
    {
        await _controller.PressAsync();

        _controller.Cancel();
        await _controller.ReleaseAsync();

        Assert.Equal(DictationStatus.Idle, _controller.State.Status);
        await _transcriber.DidNotReceive().TranscribeAsync(Arg.Any<float[]>(), Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cancels_Transcription()
    {
        var text = new TaskCompletionSource<string>();
        _transcriber.TranscribeAsync(Arg.Any<float[]>(), Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>()).Returns(text.Task);
        await _controller.PressAsync();
        _recorder.Level += Raise.Event<Action<float>>(0.1f);
        var release = _controller.ReleaseAsync();

        _controller.Cancel();
        text.SetResult("hello world");
        await release;

        Assert.Empty(_transcripts);
        Assert.Equal(DictationStatus.Idle, _controller.State.Status);
    }

    [Fact]
    public async Task Ignores_Release_When_Idle()
    {
        await _controller.ReleaseAsync();

        _recorder.DidNotReceive().Stop();
    }

    [Fact]
    public async Task Reports_Missing_Device()
    {
        _recorder.When(r => r.Start(Arg.Any<string?>())).Throw(new AudioDeviceException("The selected microphone is not connected."));

        await _controller.PressAsync();

        Assert.Equal(DictationStatus.Idle, _controller.State.Status);
        Assert.Equal("The selected microphone is not connected.", _controller.State.Message);
    }

    [Fact]
    public async Task Reports_Failed_Transcription()
    {
        _transcriber.TranscribeAsync(Arg.Any<float[]>(), Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("boom"));

        await RecordAsync();

        Assert.Equal(DictationStatus.Idle, _controller.State.Status);
        Assert.Contains("boom", _controller.State.Message);
    }

    [Fact]
    public async Task Marks_Failure()
    {
        _transcriber.TranscribeAsync(Arg.Any<float[]>(), Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("boom"));

        await RecordAsync();

        Assert.True(_controller.State.Failed);
    }

    [Fact]
    public async Task Cancel_Is_Not_Failure()
    {
        await _controller.PressAsync();

        _controller.Cancel();

        Assert.False(_controller.State.Failed);
    }

    [Fact]
    public async Task Passes_Language()
    {
        _settings.Saved = _settings.Saved with { Language = "en" };

        await RecordAsync();

        await _transcriber.Received().TranscribeAsync(Arg.Any<float[]>(), "en", Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Passes_Vocabulary()
    {
        _settings.Saved = _settings.Saved with { Vocabulary = ["GitHub"] };

        await RecordAsync();

        await _transcriber.Received().TranscribeAsync(
            Arg.Any<float[]>(), Arg.Any<string?>(), Arg.Is<IReadOnlyList<string>?>(terms => terms!.Single() == "GitHub"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Applies_Replacements()
    {
        _settings.Saved = _settings.Saved with { Replacements = [new Replacement("hello", "Hi")] };

        await RecordAsync();

        _paster.Received(1).Paste("Hi world", Arg.Any<PasteTarget?>());
    }

    [Fact]
    public void Uses_Chosen_Language()
    {
        Assert.Equal("de", DictationController.LanguageFor(_tiny with { Languages = ["en", "de"] }, "de"));
    }

    [Fact]
    public void Detects_Unlisted_Language()
    {
        var detecting = _tiny with { Languages = ["en", "de"], DetectsLanguage = true };

        Assert.Null(DictationController.LanguageFor(detecting, "fr"));
        Assert.Null(DictationController.LanguageFor(detecting, null));
    }

    [Fact]
    public void Defaults_Unsupported_Language()
    {
        Assert.Equal("en", DictationController.LanguageFor(_tiny with { Languages = ["fr", "en"] }, "sv"));
        Assert.Equal("en", DictationController.LanguageFor(_tiny with { Languages = ["fr", "en"] }, null));
    }

    [Fact]
    public async Task Never_Logs_Text()
    {
        await RecordAsync();

        _log.DidNotReceive().Write(Arg.Is<string>(message => message.Contains("hello")));
    }

    [Fact]
    public async Task Stops_Off_Caller_Thread()
    {
        var callerThread = Environment.CurrentManagedThreadId;
        var stopThread = 0;
        _recorder.Stop().Returns(_ =>
        {
            stopThread = Environment.CurrentManagedThreadId;
            return new float[OneSecond];
        });

        await RecordAsync();

        Assert.NotEqual(callerThread, stopThread);
    }

    [Fact]
    public async Task Logs_Ignored_Press()
    {
        var text = new TaskCompletionSource<string>();
        _transcriber.TranscribeAsync(Arg.Any<float[]>(), Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>()).Returns(text.Task);
        await _controller.PressAsync();
        var release = _controller.ReleaseAsync();

        await _controller.PressAsync();

        _log.Received(1).Write(Arg.Is<string>(message => message.StartsWith("Press ignored")));
        text.SetResult("hello");
        await release;
    }

    [Fact]
    public void Hotkey_Starts_Recording()
    {
        _controller.Start();

        _hook.Pressed += Raise.Event<Action>();

        Assert.Equal(DictationStatus.Recording, _controller.State.Status);
    }

    [Fact]
    public async Task Escape_Cancels_Recording()
    {
        _controller.Start();
        await _controller.PressAsync();

        _hook.EscapePressed += Raise.Event<Action>();

        Assert.Equal(DictationStatus.Idle, _controller.State.Status);
    }

    [Fact]
    public async Task Catches_Escape_While_Busy()
    {
        await _controller.PressAsync();

        _hook.Received(1).CatchEscape(true);
    }

    [Fact]
    public async Task Frees_Escape_When_Idle()
    {
        await RecordAsync();

        _hook.Received().CatchEscape(false);
    }

    [Fact]
    public async Task Reports_Loading_Model()
    {
        var load = new TaskCompletionSource();
        _transcriber.LoadAsync(Arg.Any<string>(), Arg.Any<Accelerator>(), Arg.Any<CancellationToken>()).Returns(load.Task);
        var seen = new List<string?>();
        _controller.LoadingChanged += () => seen.Add(_controller.LoadingModelId);

        _controller.Start();
        await WaitForLoadAsync(Accelerator.Gpu);
        load.SetResult();

        await WaitUntilAsync(() => seen.Count == 2);
        Assert.Equal(["tiny", null], seen);
    }

    [Fact]
    public async Task Unloads_When_Idle()
    {
        _transcriber.LoadedModelPath.Returns("tiny.bin");

        await _controller.UnloadModelAsync();

        await _transcriber.Received(1).UnloadAsync();
    }

    [Fact]
    public async Task Keeps_Model_While_Recording()
    {
        _transcriber.LoadedModelPath.Returns("tiny.bin");
        await _controller.PressAsync();

        await _controller.UnloadModelAsync();

        await _transcriber.DidNotReceive().UnloadAsync();
    }

    [Fact]
    public async Task Reloads_On_Press()
    {
        _transcriber.LoadedModelPath.Returns("tiny.bin");
        await _controller.UnloadModelAsync();

        await _controller.PressAsync();

        await WaitForLoadAsync(Accelerator.Gpu);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }
    }

    private async Task WaitForLoadAsync(Accelerator accelerator)
    {
        // Preloading runs in the background after Start or a settings change.
        for (var i = 0; i < 100; i++)
        {
            if (_transcriber.ReceivedCalls().Any(call =>
                call.GetMethodInfo().Name == nameof(ITranscriber.LoadAsync) && Equals(call.GetArguments()[1], accelerator)))
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"The model was not loaded with {accelerator}.");
    }

    private async Task RecordAsync(float level = 0.1f)
    {
        await _controller.PressAsync();
        _recorder.Level += Raise.Event<Action<float>>(level);
        await _controller.ReleaseAsync();
    }
}
