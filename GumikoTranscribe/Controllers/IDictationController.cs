namespace GumikoTranscribe.Controllers;

public enum DictationStatus
{
    Idle,
    Recording,
    Transcribing,
}

/// <param name="Message">Why the last clip produced no text, such as an error or a clip that was too short. Null otherwise.</param>
/// <param name="Failed">True when the last clip ended with <paramref name="Message"/> as an error, false when it worked or was cancelled.</param>
public sealed record DictationState(DictationStatus Status, string? Message = null, bool Failed = false);

/// <summary>The text so far of a clip under way.</summary>
/// <param name="Finished">Text of the pieces already transcribed, which won't change.</param>
/// <param name="Unfinished">A preview of the piece still being spoken, which may still change. Empty when there is none.</param>
public sealed record PartialText(string Finished, string Unfinished);

/// <param name="Duration">Length of the recorded clip.</param>
/// <param name="ProcessingTime">How long the model took to transcribe it.</param>
/// <param name="UsedGpu">True when it ran on a GPU, false on the CPU.</param>
public sealed record Transcript(
    string Text,
    DateTimeOffset RecordedAt,
    TimeSpan Duration,
    string ModelId,
    string ModelName,
    TimeSpan ProcessingTime,
    bool UsedGpu);

/// <summary>
/// Hold the hotkey (or call <see cref="PressAsync"/>) to record; let go to transcribe.
/// Device and model work runs off the caller's thread, so the UI can call these directly.
/// </summary>
public interface IDictationController
{
    DictationState State { get; }

    /// <summary>May be raised on any thread.</summary>
    event Action<DictationState>? StateChanged;

    /// <summary>Microphone loudness, 0 to 1, while recording. Raised often, on the capture thread.</summary>
    event Action<float>? LevelChanged;

    /// <summary>
    /// The text so far of the clip being recorded or transcribed, raised each time a piece of it is done.
    /// Only clips transcribed while speaking have pieces before the end. May be raised on any thread.
    /// </summary>
    event Action<PartialText>? PartialTranscribed;

    /// <summary>A clip was transcribed into non-empty text. May be raised on any thread.</summary>
    event Action<Transcript>? Transcribed;

    /// <summary>Id of the model being loaded after a switch, or null when none is.</summary>
    string? LoadingModelId { get; }

    /// <summary>True while a model is in memory.</summary>
    bool IsModelLoaded { get; }

    /// <summary><see cref="LoadingModelId"/> or <see cref="IsModelLoaded"/> changed. May be raised on any thread.</summary>
    event Action? LoadingChanged;

    /// <summary>Starts listening for the hotkey and loads the active model. Call once, on the UI thread.</summary>
    void Start();

    /// <summary>Starts recording, unless already busy. The state is Recording at once; completes once the microphone is open.</summary>
    Task PressAsync();

    /// <summary>Stops recording and transcribes the clip. Completes when the clip is done, however it ends.</summary>
    Task ReleaseAsync();

    /// <summary>
    /// Drops the clip being recorded or transcribed and goes back to Idle at once, with no text.
    /// Does nothing when idle.
    /// </summary>
    void Cancel();

    /// <summary>
    /// Frees the active model's memory. It stays the active model, and the next recording loads it again.
    /// Does nothing while a clip is under way or when no model is loaded.
    /// </summary>
    Task UnloadModelAsync();
}
