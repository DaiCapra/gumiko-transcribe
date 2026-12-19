using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using static GumikoTranscribe.Data.TranscribeNative;

namespace GumikoTranscribe.Data;

/// <summary>Runs speech models with transcribe.cpp. All interop stays in this class and <see cref="TranscribeNative"/>.</summary>
/// <param name="threads">CPU threads to use, or 0 to let the library choose.</param>
public sealed class TranscribeCppTranscriber(IAppLog? log = null, int threads = 0) : ITranscriber, IDisposable
{
    private static readonly object _initLock = new();
    private static IAppLog? _nativeLog;
    private static bool _initialized;

    private readonly PriorityGate _gate = new();
    private nint _session;
    private Accelerator _accelerator;

    public string? LoadedModelPath { get; private set; }

    public bool UsesGpu { get; private set; }

    public string? Device { get; private set; }

    public async Task LoadAsync(string modelPath, Accelerator accelerator, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            if (_session != 0 && LoadedModelPath == modelPath && _accelerator == accelerator)
            {
                return;
            }

            UnloadCore();

            // Loading reads hundreds of megabytes and can take seconds, so keep it off the caller's thread.
            await Task.Run(() => Load(modelPath, accelerator), cancellationToken);

            LoadedModelPath = modelPath;
            _accelerator = accelerator;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UnloadAsync()
    {
        await _gate.WaitAsync();

        try
        {
            // Freeing a large model can take a moment, so keep it off the caller's thread.
            await Task.Run(UnloadCore);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<string> TranscribeAsync(
        float[] samples,
        string? language = null,
        IReadOnlyList<string>? vocabulary = null,
        CancellationToken cancellationToken = default) =>
        TranscribeAsync(samples, language, vocabulary, background: false, cancellationToken);

    public Task<string> TranscribeInBackgroundAsync(
        float[] samples,
        string? language = null,
        IReadOnlyList<string>? vocabulary = null,
        CancellationToken cancellationToken = default) =>
        TranscribeAsync(samples, language, vocabulary, background: true, cancellationToken);

    private async Task<string> TranscribeAsync(
        float[] samples,
        string? language,
        IReadOnlyList<string>? vocabulary,
        bool background,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(background, cancellationToken);

        try
        {
            if (_session == 0)
            {
                throw new InvalidOperationException("No speech model is loaded.");
            }

            var padded = AudioSamples.PadForWhisper(samples);

            return await Task.Run(() =>
            {
                var status = Run(padded, language, vocabulary);

                // The library says a backend error is recoverable in the same process: reload on the CPU and retry.
                if (status == Status.Backend && UsesGpu)
                {
                    log?.Write("The GPU failed while transcribing, reloading the model on the CPU");
                    var path = LoadedModelPath!;
                    FreeSession();
                    OpenOrThrow(path, BackendRequest.Cpu);
                    status = Run(padded, language, vocabulary);
                }

                if (status != Status.Ok)
                {
                    throw new InvalidOperationException($"Transcription failed: {StatusString(status)}.");
                }

                return Text();
            }, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Registers the compute backends, once per process; later calls do nothing. The first load calls it, so the
    /// accelerator at startup decides: without the GPU its driver code never runs, so a broken driver can't crash
    /// the app, and turning the GPU on later needs a restart.
    /// </summary>
    public static unsafe void Initialize(bool allowGpu, IAppLog? log = null)
    {
        lock (_initLock)
        {
            if (_initialized)
            {
                return;
            }

            CheckAbi();
            _nativeLog = log;
            LogSet(&OnNativeLog, null);

            var init = new BackendInitParams();
            BackendInitParamsInit(&init);
            init.AllowedBackends = allowGpu ? BackendMaskCpu | BackendMaskVulkan : BackendMaskCpu;
            var status = InitBackendsEx(&init);

            if (status != Status.Ok)
            {
                throw new InvalidOperationException($"transcribe.cpp could not start: {StatusString(status)}.");
            }

            _initialized = true;
        }
    }

    /// <summary>
    /// True when transcribe.cpp finds a GPU it can use. Starts the library with the GPU allowed, so call it before
    /// loading a model; only the benchmark tool does, the app keeps the user's choice.
    /// </summary>
    public static bool GpuAvailable()
    {
        Initialize(allowGpu: true);

        return BackendAvailable(BackendRequest.Vulkan);
    }

    /// <summary>Opens the model on the GPU when asked and able, otherwise on the CPU.</summary>
    private void Load(string modelPath, Accelerator accelerator)
    {
        Initialize(allowGpu: accelerator == Accelerator.Gpu, log);

        if (accelerator == Accelerator.Gpu && (AllowedBackends() & BackendMaskVulkan) == 0)
        {
            log?.Write("The app started with the GPU off, so it uses the CPU until it restarts");
        }
        else if (accelerator == Accelerator.Gpu)
        {
            var status = TryOpen(modelPath, BackendRequest.Auto);

            if (status == Status.Ok)
            {
                return;
            }

            log?.Write($"The GPU could not load the model, using the CPU instead: {StatusString(status)}");
        }

        OpenOrThrow(modelPath, BackendRequest.Cpu);
    }

    private void OpenOrThrow(string modelPath, BackendRequest backend)
    {
        var status = TryOpen(modelPath, backend);

        if (status != Status.Ok)
        {
            throw new InvalidOperationException($"Could not load {Path.GetFileName(modelPath)}: {StatusString(status)}.");
        }
    }

    private unsafe Status TryOpen(string modelPath, BackendRequest backend)
    {
        var load = new ModelLoadParams();
        ModelLoadParamsInit(&load);
        load.Backend = backend;

        var sessionParams = new SessionParams();
        SessionParamsInit(&sessionParams);
        sessionParams.Threads = threads;

        nint session;
        var status = Open(modelPath, &load, &sessionParams, &session);

        if (status != Status.Ok)
        {
            return status;
        }

        _session = session;
        ReadDevice();

        // A GPU that loads the weights can still fail on the first clip, such as when it runs out of memory.
        var warmUp = UsesGpu ? WarmUp() : Status.Ok;

        if (warmUp != Status.Ok)
        {
            FreeSession();
        }

        return warmUp;
    }

    /// <summary>Asks the library where the model landed: AUTO quietly uses the CPU when there is no GPU.</summary>
    private unsafe void ReadDevice()
    {
        var info = new DeviceInfo();
        DeviceInfoInit(&info);
        var device = ModelDevice(GetModel(_session));

        if (device == 0 || DeviceGetInfo(device, &info) != Status.Ok)
        {
            UsesGpu = false;
            Device = "CPU";
            return;
        }

        UsesGpu = info.Type is DeviceType.Gpu or DeviceType.IntegratedGpu;
        Device = UsesGpu ? Utf8(info.Description) ?? Utf8(info.Name) ?? "GPU" : "CPU";
    }

    /// <summary>
    /// The first clip on a GPU compiles its shaders, which took about 5 s on a GTX 1650. A second of silence
    /// pays that while the model loads instead of on the user's first clip. Not done on the CPU, where it would
    /// cost a full clip's work and gain nothing.
    /// </summary>
    private Status WarmUp() => Run(new float[AudioSamples.MinWhisperSamples], null, null);

    private unsafe Status Run(float[] samples, string? language, IReadOnlyList<string>? vocabulary)
    {
        var run = new RunParams();
        RunParamsInit(&run);
        var languageBytes = NullTerminatedUtf8(language);
        var terms = TermsFor(vocabulary);

        // The library copies the strings before Run returns, so they only need pinning for the call.
        var handles = new GCHandle[terms.Length];
        var pointers = new byte*[terms.Length];

        for (var i = 0; i < terms.Length; i++)
        {
            handles[i] = GCHandle.Alloc(terms[i], GCHandleType.Pinned);
            pointers[i] = (byte*)handles[i].AddrOfPinnedObject();
        }

        try
        {
            fixed (byte* languagePointer = languageBytes)
            fixed (byte** termPointers = pointers)
            fixed (float* pcm = samples)
            {
                run.Language = languagePointer;

                if (pointers.Length > 0)
                {
                    run.Vocabulary = termPointers;
                    run.VocabularyCount = pointers.Length;
                }

                return TranscribeNative.Run(_session, pcm, samples.Length, &run);
            }
        }
        finally
        {
            foreach (var handle in handles)
            {
                handle.Free();
            }
        }
    }

    /// <summary>
    /// The terms as C strings, or none when the model takes no word list: the library would log a warning on every
    /// clip otherwise.
    /// </summary>
    private byte[][] TermsFor(IReadOnlyList<string>? vocabulary)
    {
        if (vocabulary is not { Count: > 0 } || !ModelSupports(GetModel(_session), Feature.Vocabulary))
        {
            return [];
        }

        return vocabulary
            .Select(term => term.Trim())
            .Where(term => term.Length > 0)
            .Select(term => NullTerminatedUtf8(term)!)
            .ToArray();
    }

    /// <summary>Joins the segments, leaving out those that are only a marker such as "[BLANK_AUDIO]".</summary>
    private unsafe string Text()
    {
        var count = SegmentCount(_session);

        if (count == 0)
        {
            var full = FullText(_session);

            return SpeechMarkers.IsMarker(full) ? "" : full.Trim();
        }

        var text = new StringBuilder();

        for (var i = 0; i < count; i++)
        {
            var segment = new Segment();
            SegmentInit(&segment);

            if (GetSegment(_session, i, &segment) == Status.Ok
                && Utf8(segment.Text) is { } segmentText
                && !SpeechMarkers.IsMarker(segmentText))
            {
                text.Append(segmentText);
            }
        }

        return text.ToString().Trim();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnNativeLog(LogLevel level, byte* message, void* userData)
    {
        // Only warnings and errors: the info lines arrive for every clip.
        if (level is not (LogLevel.Warn or LogLevel.Error))
        {
            return;
        }

        try
        {
            if (Utf8(message)?.Trim() is { Length: > 0 } text)
            {
                _nativeLog?.Write($"transcribe.cpp: {text}");
            }
        }
        catch
        {
            // An exception must never cross back into native code.
        }
    }

    public void Dispose() => UnloadCore();

    private void UnloadCore()
    {
        FreeSession();
        LoadedModelPath = null;
    }

    private void FreeSession()
    {
        if (_session != 0)
        {
            SessionFree(_session);
            _session = 0;
        }

        UsesGpu = false;
        Device = null;
    }
}
