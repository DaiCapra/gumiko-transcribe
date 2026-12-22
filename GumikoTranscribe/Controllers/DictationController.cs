using System.ComponentModel;
using System.Diagnostics;
using GumikoTranscribe.Data;

namespace GumikoTranscribe.Controllers;

/// <summary>
/// Idle → Recording → Transcribing → Idle. Transcribed text is handed to listeners (the history saves it
/// when turned on) and never written to the log: the log only gets durations, timings and model names.
/// </summary>
public sealed class DictationController : IDictationController, IDisposable
{
    /// <summary>Clips shorter than this are usually an accidental tap of the hotkey.</summary>
    public static readonly TimeSpan MinDuration = TimeSpan.FromSeconds(0.3);

    /// <summary>A clip stops recording on its own after this.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A clip whose loudest moment stays under this is treated as silence. Whisper tends to invent
    /// text such as "Thank you." for silence. A quiet room is around 0.01.
    /// </summary>
    public const float SilenceLevel = 0.003f;

    /// <summary>How much of the text before the caret is kept as context for a clip.</summary>
    public const int ContextChars = 1000;

    /// <summary>Off for now: nothing uses the context yet, and reading it costs time on every clip.</summary>
    public static readonly bool ReadsContext = false;

    private readonly IKeyboardHook _hook;
    private readonly IAudioRecorder _recorder;
    private readonly ISpeechDetector _speech;
    private readonly ISettingsStore _settings;
    private readonly IModelsController _models;
    private readonly ITextPaster _paster;
    private readonly IFocusedText _focusedText;
    private readonly ModelRunner _runner;
    private readonly TimeProvider _time;
    private readonly IAppLog _log;
    private readonly object _lock = new();

    // Separate from _lock: the capture thread takes it for every buffer, and stopping the recorder
    // under _lock waits for the capture thread to finish.
    private readonly object _levelLock = new();

    private DictationState _state = new(DictationStatus.Idle);

    // Set exactly while the state is Recording.
    private Recording? _recording;

    // The clip being stopped and transcribed after a release, so Cancel can drop it.
    private Recording? _transcribing;

    // A cancelled clip's microphone still closing; the next clip opens it once this is done.
    private Task _discarding = Task.CompletedTask;
    private float _peakLevel;

    // The clip the recorder's audio goes to. Set before each recorder start, so late audio from a clip
    // being stopped still reaches its own.
    private volatile LiveTranscription? _capturing;

    public DictationController(
        IKeyboardHook hook,
        IAudioRecorder recorder,
        ITranscriber transcriber,
        ISpeechDetector speech,
        ISettingsStore settings,
        IModelCatalog catalog,
        IModelStore store,
        IModelsController models,
        ITextPaster paster,
        IFocusedText focusedText,
        IAppLog log,
        TimeProvider? time = null)
    {
        _hook = hook;
        _recorder = recorder;
        _speech = speech;
        _settings = settings;
        _models = models;
        _paster = paster;
        _focusedText = focusedText;
        _log = log;
        _time = time ?? TimeProvider.System;
        _runner = new ModelRunner(transcriber, settings, catalog, store, log);

        _recorder.Level += OnLevel;
        _recorder.Samples += OnSamples;
    }

    public event Action<DictationState>? StateChanged;

    public event Action<float>? LevelChanged;

    public event Action<Transcript>? Transcribed;

    public event Action<PartialText>? PartialTranscribed;

    public event Action? LoadingChanged
    {
        add => _runner.LoadingChanged += value;
        remove => _runner.LoadingChanged -= value;
    }

    public string? LoadingModelId => _runner.LoadingModelId;

    public bool IsModelLoaded => _runner.IsLoaded;

    public DictationState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    public void Start()
    {
        _hook.Pressed += OnHookPressed;
        _hook.Released += OnHookReleased;
        _hook.EscapePressed += Cancel;
        _hook.SetCombo(_settings.Load().HotKey);

        try
        {
            _hook.Install();
        }
        catch (Win32Exception ex)
        {
            _log.Write($"The hotkey is not available: {ex.Message}");
        }

        _models.Changed += (_, _) => _ = _runner.PreloadAsync();
        _settings.Changed += settings => _ = _runner.PreloadAsync();
        _ = _runner.PreloadAsync();
    }

    public async Task PressAsync()
    {
        Recording recording;

        lock (_lock)
        {
            if (_state.Status != DictationStatus.Idle)
            {
                if (_state.Status == DictationStatus.Transcribing)
                {
                    _log.Write("Press ignored: the last clip is still being transcribed");
                }

                return;
            }

            var model = _runner.Active();

            if (model is null)
            {
                SetState(Idle(Strings.Dictation_NoModel));
                return;
            }

            lock (_levelLock)
            {
                _peakLevel = 0;
            }

            var settings = _settings.Load();
            var discarding = _discarding;

            recording = new Recording(
                model,
                LanguageFor(model, settings.Language),
                _time.GetUtcNow(),
                _time.CreateTimer(_ => _ = ReleaseAsync(), null, MaxDuration, Timeout.InfiniteTimeSpan),
                _paster.CaptureTarget());

            if (settings.Language is not null && recording.Language != settings.Language)
            {
                _log.Write($"{model.Name} doesn't transcribe '{settings.Language}', using {recording.Language ?? "automatic"} instead");
            }

            // Opening the device can take a moment, so it runs off the UI thread. Release waits for it.
            recording.Start = Task.Run(async () =>
            {
                await discarding;
                recording.Live = StartLive(recording, settings);
                _capturing = recording.Live;
                _recorder.KeepOpen = TimeSpan.FromSeconds(settings.KeepMicrophoneOpenSeconds);
                _recorder.Start(settings.MicrophoneId);
            });
            if (ReadsContext)
            {
                recording.Context = ReadContextAsync(recording.Target);
            }
            _recording = recording;
            SetState(new DictationState(DictationStatus.Recording));
        }

        // An unloaded model loads while the user speaks, so less of the wait is left after release.
        _ = _runner.ReloadAsync(recording.Model);

        try
        {
            await recording.Start;
            _log.Write("Recording started");
        }
        catch (AudioDeviceException ex)
        {
            _log.Write($"Could not start recording: {ex.Message}");

            lock (_lock)
            {
                // Release may already have handled it.
                if (_recording == recording)
                {
                    EndRecording();
                    SetState(Idle(ex.Message));
                }
            }
        }
    }

    public async Task ReleaseAsync()
    {
        Recording recording;

        lock (_lock)
        {
            if (_state.Status != DictationStatus.Recording)
            {
                return;
            }

            recording = EndRecording();
            _transcribing = recording;

            // Busy from here, so a new press waits until this clip is done.
            SetState(new DictationState(DictationStatus.Transcribing));
        }

        var samples = await StopRecorderAsync(recording);

        if (samples is null)
        {
            return;
        }

        var duration = TimeSpan.FromSeconds((double)samples.Length / AudioSamples.WhisperSampleRate);
        var peak = PeakLevel();
        _log.Write($"Recording stopped after {duration.TotalSeconds:F1} s, loudest {Decibels(peak)}");

        var skipReason = SkipReason(duration, peak);

        if (skipReason is not null)
        {
            _log.Write($"Clip skipped: {skipReason}");
            Finish(recording, skipReason);
            return;
        }

        await TranscribeAsync(samples, recording, duration);
    }

    /// <summary>
    /// The language to ask the model for: the chosen one when the model lists it, otherwise automatic.
    /// Automatic is null for a model that detects the language, and English for one that can't.
    /// </summary>
    public static string? LanguageFor(ModelInfo model, string? chosen)
    {
        if (chosen is not null && model.Languages.Contains(chosen))
        {
            return chosen;
        }

        return model.DetectsLanguage ? null : model.Languages.Contains("en") ? "en" : model.Languages[0];
    }

    public void Cancel()
    {
        lock (_lock)
        {
            switch (_state.Status)
            {
                case DictationStatus.Recording:
                    var recording = EndRecording();
                    recording.Cancel();
                    _discarding = DiscardAsync(recording);
                    break;

                case DictationStatus.Transcribing when _transcribing is not null:
                    _transcribing.Cancel();
                    _discarding = _transcribing.Stopped;
                    _transcribing = null;
                    break;

                default:
                    return;
            }

            _log.Write("Clip cancelled");
            SetState(new DictationState(DictationStatus.Idle, Strings.Dictation_Cancelled));
        }
    }

    public async Task UnloadModelAsync()
    {
        Task unloading;

        // Under the lock, so a press right after this queues its load behind the unload.
        lock (_lock)
        {
            if (_state.Status != DictationStatus.Idle || !_runner.IsLoaded)
            {
                return;
            }

            unloading = _runner.UnloadAsync();
        }

        await unloading;
    }

    public void Dispose()
    {
        _recorder.Level -= OnLevel;
        _recorder.Samples -= OnSamples;
        _recording?.Timer.Dispose();
    }

    /// <summary>Sets up the clip's transcription the way the settings ask for.</summary>
    private LiveTranscription StartLive(Recording recording, AppSettings settings)
    {
        // The detector finds both the silence to skip and the pauses to cut at.
        var detect = settings.SkipSilence || settings.TranscribeWhileSpeaking;
        var showText = settings.TranscribeWhileSpeaking && settings.ShowTextWhileSpeaking;
        var live = new LiveTranscription(
            detect ? _speech.Open() : null,
            piece => TranscribePieceAsync(recording, piece),
            split: settings.TranscribeWhileSpeaking,
            trim: settings.SkipSilence,
            recording.Cancelled,
            preview: showText ? (piece, stop) => _runner.PreviewAsync(recording.Model, piece, recording.Language, stop) : null);

        if (showText)
        {
            live.TextChanged += text =>
            {
                if (!recording.Cancelled.IsCancellationRequested)
                {
                    PartialTranscribed?.Invoke(text);
                }
            };
        }

        return live;
    }

    private static string? SkipReason(TimeSpan duration, float peakLevel) =>
        duration < MinDuration ? Strings.Dictation_TooShort
        : peakLevel < SilenceLevel ? Strings.Dictation_NothingHeard
        : null;

    /// <summary>A loudness, 0 to 1, in decibels for the log, such as "-32 dB".</summary>
    private static string Decibels(float level) =>
        level > 0 ? $"{20 * Math.Log10(level):F0} dB" : "silent";

    private void OnHookPressed() => _ = PressAsync();

    private void OnHookReleased() => _ = ReleaseAsync();

    /// <summary>Returns the clip, or null after a device failure, which leaves the state Idle.</summary>
    private async Task<float[]?> StopRecorderAsync(Recording recording)
    {
        try
        {
            return await StopAsync(recording);
        }
        catch (AudioDeviceException ex)
        {
            _log.Write($"Recording failed: {ex.Message}");
            Finish(recording, ex.Message);
            return null;
        }
        finally
        {
            recording.MarkStopped();
        }
    }

    private async Task PasteAsync(string text, PasteTarget target)
    {
        var settings = _settings.Load();

        if (!settings.PasteText)
        {
            return;
        }

        try
        {
            await Task.Run(() => _paster.Paste(text, settings.PasteWhereStarted ? target : null));
        }
        catch (Exception ex)
        {
            _log.Write($"Could not paste the text: {ex.Message}");
        }
    }

    /// <summary>Closes a cancelled clip's microphone and drops what it recorded.</summary>
    private async Task DiscardAsync(Recording recording)
    {
        try
        {
            await StopAsync(recording);
        }
        catch (AudioDeviceException)
        {
            // Nothing to keep, and the press that started it already logged a failure to open.
        }
    }

    /// <summary>Waits for the microphone to open, then closes it and returns the clip.</summary>
    private async Task<float[]> StopAsync(Recording recording)
    {
        await recording.Start;

        // Stopping waits for the audio driver, so it runs off the UI thread.
        return await Task.Run(_recorder.Stop);
    }

    /// <summary>Finishes the clip's transcription: only what wasn't transcribed while recording is left.</summary>
    private async Task TranscribeAsync(float[] samples, Recording recording, TimeSpan duration)
    {
        var model = recording.Model;

        try
        {
            var released = Stopwatch.GetTimestamp();
            var text = TextReplacer.Apply(await recording.Live!.FinishAsync(samples), _settings.Load().Replacements).Trim();
            var wait = Stopwatch.GetElapsedTime(released);
            var processing = recording.Processing;

            _log.Write(
                $"Transcribed {duration.TotalSeconds:F1} s with {model.Name} on {_runner.Device} in {processing.TotalSeconds:F1} s, " +
                $"done {wait.TotalSeconds:F1} s after release ({recording.Pieces} pieces, {recording.Live.EarlyPieces} while recording, {recording.Live.Previews} previews, {recording.Live.ReusedPreviews} reused)");

            if (text.Length == 0)
            {
                Finish(recording, Strings.Dictation_NoWords);
                return;
            }

            if (!Finish(recording, null))
            {
                return;
            }

            LogContext(await recording.Context);
            Transcribed?.Invoke(new Transcript(
                text, recording.StartedAt, duration, model.Id, model.Name, processing, _runner.UsesGpu));
            await PasteAsync(text, recording.Target);
        }
        catch (OperationCanceledException) when (recording.Cancelled.IsCancellationRequested)
        {
            // Cancel already went back to Idle.
        }
        catch (Exception ex)
        {
            _log.Write($"Transcription failed: {ex.Message}");
            Finish(recording, string.Format(Strings.Dictation_Failed, ex.Message));
        }
    }

    /// <summary>Reads the target's text off the UI thread. Null when it fails: the clip works without it.</summary>
    private Task<TextContext?> ReadContextAsync(PasteTarget target) => Task.Run(() =>
    {
        var started = Stopwatch.GetTimestamp();

        try
        {
            var context = _focusedText.Read(target, ContextChars);
            _log.Write($"Context read in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");

            return context;
        }
        catch (Exception ex)
        {
            _log.Write($"Could not read the context: {ex.Message}");
            return null;
        }
    });

    /// <summary>Logs where the context came from and how much there was, but not the text itself.</summary>
    private void LogContext(TextContext? context)
    {
        if (context is null)
        {
            return;
        }

        _log.Write($"Context: {context.ProcessName}, {context.TextBeforeCaret?.Length ?? 0} characters ({context.Source})");

#if DEBUG
        // Only in Debug builds, to try the reader out in different apps.
        _log.Write($"Context element: {context.Element}");

        if (context.TextBeforeCaret is { Length: > 0 } text)
        {
            _log.Write($"Context text: \"{text.ReplaceLineEndings("⏎")}\"");
        }
#endif
    }

    /// <summary>Transcribes one piece of a clip, while it is recorded or after, and counts it in the clip's processing.</summary>
    private async Task<string> TranscribePieceAsync(Recording recording, float[] piece)
    {
        var started = Stopwatch.GetTimestamp();
        var text = await _runner.TranscribeAsync(recording.Model, piece, recording.Language, recording.Cancelled);
        recording.AddPiece(Stopwatch.GetElapsedTime(started));

        return text;
    }

    // Called under _lock.
    private Recording EndRecording()
    {
        var recording = _recording!;
        _recording = null;
        recording.Timer.Dispose();

        return recording;
    }

    private void OnLevel(float level)
    {
        lock (_levelLock)
        {
            _peakLevel = Math.Max(_peakLevel, level);
        }

        LevelChanged?.Invoke(level);
    }

    private void OnSamples(float[] samples) => _capturing?.Add(samples);

    private float PeakLevel()
    {
        lock (_levelLock)
        {
            return _peakLevel;
        }
    }

    /// <summary>
    /// Ends a released clip and goes back to Idle, unless it was cancelled: then Cancel already did,
    /// and a new clip may be under way. Returns false for a cancelled clip.
    /// </summary>
    private bool Finish(Recording recording, string? message)
    {
        lock (_lock)
        {
            if (recording.Cancelled.IsCancellationRequested)
            {
                return false;
            }

            _transcribing = null;
            SetState(Idle(message));

            return true;
        }
    }

    /// <summary>Idle after a clip that produced no text because of <paramref name="message"/>, or after one that worked.</summary>
    private static DictationState Idle(string? message) =>
        new(DictationStatus.Idle, message, Failed: message is not null);

    // Called under _lock, so state changes are raised in order.
    private void SetState(DictationState state)
    {
        _state = state;

        // Esc cancels a clip, and is left alone for other apps the rest of the time.
        _hook.CatchEscape(state.Status != DictationStatus.Idle);
        StateChanged?.Invoke(state);
    }
}
