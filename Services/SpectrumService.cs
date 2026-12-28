using System.Diagnostics;
using System.Globalization;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SoundDock.Services;

/// <summary>Read-only spectrum of the default or an active playback endpoint.</summary>
public sealed class SpectrumService : IDisposable
{
    public const int BandCount = SpectrumAnalyzer.BandCount;
    private const double StaleSeconds = .16;
    private const double PollSeconds = .7;
    private const double RetrySeconds = 3;
    private const double SilentRebindSeconds = 6;
    private const double ProbeSeconds = 2.0;

    private readonly OutputService _output;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private CaptureRequest _request = new(0, false, false, null, false, false, 0, null);
    private CaptureView? _view;

    // UI-owned display state. The worker exclusively owns endpoint enumeration,
    // target selection, and the lifetime of the WASAPI sessions.
    private bool _disposed;
    private bool _resetDisplay = true;
    private float _rawBass;
    private CaptureSession? _displaySession;

    private sealed record CaptureRequest(long Generation, bool Enabled, bool Quit,
        string? DefaultId, bool DefaultAvailable, bool DefaultMuted, float DefaultVolume,
        string? ProcessAumid);

    private sealed record CaptureView(long Generation, string? TargetId, CaptureSession? Session,
        IReadOnlyList<SpectrumEndpointReading> Endpoints, int OpenAttempts, int FormatIndex,
        CaptureSignalState SignalState, string? LastError, string? ScanError, string Status);
    private readonly SpectrumEndpointSelector _selector = new();
    private IReadOnlyList<SpectrumEndpointReading> _endpoints = Array.Empty<SpectrumEndpointReading>();
    private CaptureSession? _session;
    private long _lastRetry;
    private long _lastPoll;
    private long _lastSignal;
    private string? _defaultId;
    private string? _targetId;
    private string? _lastError;
    private string? _scanError;
    private int _formatIndex;
    private int _emptyActivePolls;
    private int _openAttempts;
    private CaptureSignalState _signalState = CaptureSignalState.NoPackets;

    // Per-process capture state (AUMID-привязанный источник). Владелец — worker.
    private string? _processAumid;
    private string? _processAumidActive;
    private ProcessLoopbackCapture? _processCapture;
    private SpectrumAnalyzer? _processAnalyzer;
    private readonly object _processSnapshotLock = new();
    private readonly float[] _processLevels = new float[BandCount];
    private float _processRawBass;
    private long _processLastPacketTicks;
    private long _processLastFrameTicks;
    private bool _processHasSignal;
    private CaptureSignalState _processSignalState = CaptureSignalState.NoPackets;
    private string? _processLabel;
    private bool _processBrowser;
    private uint _processPid;
    private long _processLastRetry;
    private long _processLastAliveCheck;
    private readonly SilenceWatchdog _processWatchdog = new();
    private long _processLastSilentRebind;
    private bool _watchdogSilenceLogged;
    private IReadOnlyList<AudioProcessTarget> _processCandidates = Array.Empty<AudioProcessTarget>();
    private readonly ProcessProbe _processProbe = new();
    private int _processOpenAttempts;
    private string? _processError;

    public SpectrumService(OutputService output)
    {
        _output = output;
        _worker = new Thread(RunCapture) { IsBackground = true, Name = "SoundDock spectrum capture" };
        _worker.Start();
    }

    /// <summary>Short UI status; empty when the default endpoint is providing real signal.</summary>
    public string StatusText { get; private set; } = "Визуализатор остановлен.";

    /// <summary>Absolute power of 30–180 Hz playback, mapped -60 to 0 dBFS onto 0–1.</summary>
    public float RawBass => _rawBass;

    public void Rebind()
    {
        if (!_disposed) RequestCapture(true);
    }

    /// <summary>AUMID закреплённой медиасессии; null — режим общего render-эндпойнта.</summary>
    public string? ProcessAumid
    {
        get => _processAumid;
        set
        {
            if (string.Equals(_processAumid, value, StringComparison.Ordinal)) return;
            _processAumid = value;
            if (!_disposed) RequestCapture(Volatile.Read(ref _request).Enabled);
        }
    }

    private CaptureRequest RequestCapture(bool enabled, bool quit = false)
    {
        // OutputService belongs to the dispatcher. Only cached device properties
        // are copied here; no COM object crosses into the capture worker.
        CaptureRequest old = Volatile.Read(ref _request);
        string? id = enabled && !string.IsNullOrEmpty(_output.DeviceId) ? _output.DeviceId : null;
        string? processAumid = _processAumid;
        long generation = old.Generation;
        if (old.Enabled != enabled || !SpectrumEndpointSelector.Same(old.DefaultId, id) ||
            !string.Equals(old.ProcessAumid, processAumid, StringComparison.Ordinal))
            generation++;
        var next = new CaptureRequest(generation, enabled, quit, id,
            enabled && _output.IsAvailable, enabled && _output.IsMuted,
            enabled ? _output.Volume : 0, processAumid);
        if (next != old)
        {
            Volatile.Write(ref _request, next);
            // The quitting worker may have already disposed its wake handle.
            try { _wake.Set(); }
            catch (ObjectDisposedException) when (quit) { }
        }
        return next;
    }

    private void RunCapture()
    {
        long generation = -1;
        try
        {
            while (true)
            {
                CaptureRequest request = Volatile.Read(ref _request);
                if (request.Quit) break;
                if (generation != request.Generation)
                {
                    ResetCapture();
                    generation = request.Generation;
                    if (request.Enabled)
                    {
                        if (request.ProcessAumid != null)
                        {
                            _processAumidActive = request.ProcessAumid;
                            _processLastRetry = 0;
                            OpenProcessTarget(Stopwatch.GetTimestamp());
                        }
                        else
                        {
                            _defaultId = request.DefaultId;
                            SetTarget(_defaultId, Stopwatch.GetTimestamp());
                        }
                    }
                }
                if (!request.Enabled)
                {
                    _wake.WaitOne();
                    continue;
                }

                RefreshCapture(request);
                _wake.WaitOne(33);
            }
        }
        finally
        {
            ReleaseSession();
            ReleaseProcessCapture();
            _wake.Dispose();
        }
    }

    private void RefreshCapture(CaptureRequest request)
    {
        if (request.ProcessAumid != null)
        {
            RefreshProcessCapture(request);
            return;
        }
        long now = Stopwatch.GetTimestamp();
        UpdateSignalState(now);
        double pollInterval = _signalState == CaptureSignalState.Signal && !TargetSilenced(request) &&
            SpectrumEndpointSelector.Same(_targetId, _defaultId) ? 2.5 : PollSeconds;
        if (_lastPoll == 0 || Stopwatch.GetElapsedTime(_lastPoll, now).TotalSeconds >= pollInterval)
            PollEndpoints(now, request);

        // A new default or stop can arrive while a driver is busy. Ignore the old
        // results and let the next iteration release/rebind that session.
        CaptureRequest latest = Volatile.Read(ref _request);
        if (latest.Generation != request.Generation || !latest.Enabled || latest.Quit) return;
        now = Stopwatch.GetTimestamp();
        if (_targetId != null && (_session == null || !_session.IsRunning) && RetryDue(now))
            RetryTarget(now);
        UpdateSignalState(Stopwatch.GetTimestamp());
        if (_signalState == CaptureSignalState.Signal && !TargetSilenced(latest))
            _lastSignal = now;

        if (Volatile.Read(ref _request).Generation == request.Generation)
            Volatile.Write(ref _view, new CaptureView(request.Generation, _targetId, _session,
                _endpoints, _openAttempts, _formatIndex, _signalState, _session?.Error ?? _lastError,
                _scanError, GetStatus(now, latest)));
    }

    private void UpdateSignalState(long now)
    {
        Span<float> fresh = stackalloc float[BandCount];
        _signalState = _session?.TryCopySnapshot(fresh, now, out _) ?? CaptureSignalState.NoPackets;
    }

    private void SetTarget(string? id, long now)
    {
        if (SpectrumEndpointSelector.Same(_targetId, id)) return;
        _targetId = id;
        _formatIndex = 0;
        _lastError = null;
        _emptyActivePolls = 0;
        _lastRetry = 0;
        PerfLog.Event($"capture target -> {id ?? "null"}");
        OpenTarget(now);
    }

    private void OpenTarget(long now)
    {
        _lastRetry = now;
        _lastSignal = 0;
        ReleaseSession();
        _emptyActivePolls = 0;
        _signalState = CaptureSignalState.NoPackets;
        if (string.IsNullOrEmpty(_targetId)) return;
        try
        {
            _openAttempts++;
            _session = CaptureSession.Open(_targetId, _formatIndex);
            PerfLog.Event($"capture open ok: {_session.DeviceName}, mode={CaptureSession.FormatModeName(_formatIndex)}");
        }
        catch (Exception ex)
        {
            _lastError = FormatError(ex);
            PerfLog.Event($"capture open FAIL: {_lastError}");
            Debug.WriteLine($"Spectrum capture unavailable: {_lastError}");
        }
    }

    private bool RetryDue(long now) => _lastRetry == 0 ||
        Stopwatch.GetElapsedTime(_lastRetry, now).TotalSeconds >= RetrySeconds;

    private void RetryTarget(long now)
    {
        if (_session?.Error is { } error) _lastError = error;
        _formatIndex = (_formatIndex + 1) % 3;
        PerfLog.Event($"capture retry: {_session?.Error ?? _lastError ?? "no error"}, mode={_formatIndex}");
        OpenTarget(now);
    }

    // ---- Per-process (AUMID) capture ----

    private void RefreshProcessCapture(CaptureRequest request)
    {
        long now = Stopwatch.GetTimestamp();
        UpdateProcessSignalState(now);

        // Закрытие закреплённого приложения: захватить нельзя, статус «Источник недоступен».
        if (_processCapture != null &&
            (_processLastAliveCheck == 0 ||
             Stopwatch.GetElapsedTime(_processLastAliveCheck, now).TotalSeconds >= PollSeconds))
        {
            _processLastAliveCheck = now;
            try
            {
                using var process = Process.GetProcessById(unchecked((int)_processPid));
                if (process.HasExited) throw new InvalidOperationException();
            }
            catch
            {
                _processLastRetry = 0;
                ReleaseProcessCapture();
            }
        }

        // Ошибка цикла чтения — переподключение с повторным резолвом PID.
        if (_processCapture is { } live && live.LastError is string captureError)
        {
            _processError = captureError;
            _processLastRetry = 0;
            ReleaseProcessCapture();
        }

        // Watchdog «пакеты идут, спектр молчит»: захват мог привязаться не к тому
        // процессу (мультипроцессный плеер или flip-flop SMTC). При устойчивой
        // тишине резолвим PID заново; если он сменился — переподключаем захват.
        if (_processCapture != null &&
            (_processLastSilentRebind == 0 ||
             Stopwatch.GetElapsedTime(_processLastSilentRebind, now).TotalSeconds >= RetrySeconds))
        {
            bool packetsFresh = _processLastPacketTicks != 0 &&
                Stopwatch.GetElapsedTime(_processLastPacketTicks, now).TotalSeconds < 1;
            bool hasSignal;
            lock (_processSnapshotLock) hasSignal = _processHasSignal;
            _processWatchdog.Update(now, packetsFresh, hasSignal);
            if (_processWatchdog.SilenceExceeded(now, SilentRebindSeconds))
            {
                _processLastSilentRebind = now;
                AudioProcessTarget? fresh = AudioProcessResolver.Resolve(_processAumidActive ?? "");
                if (fresh is not null && fresh.Pid != _processPid)
                {
                    PerfLog.Event($"silent watchdog: rebind pid {_processPid} -> {fresh.Pid} ({fresh.Label})");
                    _processLastRetry = 0;
                    ReleaseProcessCapture();
                }
                else if (!_watchdogSilenceLogged)
                {
                    // Тишина при том же PID: захват жив, но процесс молчит —
                    // вероятно, реальная пауза/тихий процесс. Логируем один раз.
                    _watchdogSilenceLogged = true;
                    PerfLog.Event($"silent watchdog: silence >= {SilentRebindSeconds:0}s, pid={_processPid} unchanged ({_processLabel})");
                }
            }
            else if (_watchdogSilenceLogged)
            {
                _watchdogSilenceLogged = false;
            }
        }

        // Опрос кандидатов: при мультипроцессном плеере настоящий рендерер
        // звука подтверждается только сигналом; молчащий кандидат — следующий.
        if (_processCapture != null && _processProbe.CurrentIndex >= 0)
        {
            bool hasSignal;
            lock (_processSnapshotLock) hasSignal = _processHasSignal;
            switch (_processProbe.Update(now, hasSignal, ProbeSeconds))
            {
                case ProbeDecision.Settled:
                    PerfLog.Event($"probe settled: pid={_processPid} ({_processLabel})");
                    _processProbe.Reset();
                    break;
                case ProbeDecision.NextCandidate:
                    AudioProcessTarget next = _processCandidates[_processProbe.CurrentIndex];
                    PerfLog.Event($"probe: pid={_processPid} silent {ProbeSeconds:0.#}s, next candidate pid={next.Pid} ({next.Label})");
                    ReleaseProcessCapture();
                    _processLastPacketTicks = 0;
                    ActivateProcessCandidate(next);
                    break;
                case ProbeDecision.Exhausted:
                    PerfLog.Event($"probe exhausted: all {_processCandidates.Count} candidates silent; reopen with fresh resolve");
                    ReleaseProcessCapture();
                    _processProbe.Reset();
                    break;
            }
        }

        // Недоступный источник повторяем: приложение может запуститься позже,
        // а перезапуск даёт новый PID — резолв всегда свежий.
        if (_processCapture == null && ProcessRetryDue(Stopwatch.GetTimestamp()))
            OpenProcessTarget(Stopwatch.GetTimestamp());

        now = Stopwatch.GetTimestamp();
        UpdateProcessSignalState(now);
        if (Volatile.Read(ref _request).Generation == request.Generation)
            Volatile.Write(ref _view, new CaptureView(request.Generation, _processLabel, null,
                Array.Empty<SpectrumEndpointReading>(), _processOpenAttempts, 0, _processSignalState,
                _processError, null, GetProcessStatus(now)));
    }

    private bool ProcessRetryDue(long now) => _processLastRetry == 0 ||
        Stopwatch.GetElapsedTime(_processLastRetry, now).TotalSeconds >= RetrySeconds;

    private void OpenProcessTarget(long now)
    {
        _processLastRetry = now;
        ReleaseProcessCapture();
        _processLastPacketTicks = 0;
        _processLastFrameTicks = 0;
        _processWatchdog.Reset();
        _watchdogSilenceLogged = false;
        _processHasSignal = false;
        _processRawBass = 0;
        _processSignalState = CaptureSignalState.NoPackets;
        lock (_processSnapshotLock) Array.Clear(_processLevels);
        _processBrowser = false;
        _processLabel = null;
        _processError = null;
        if (string.IsNullOrEmpty(_processAumidActive)) return;
        try
        {
            _processOpenAttempts++;
            _processCandidates = AudioProcessResolver.ResolveCandidates(_processAumidActive);
            if (_processCandidates.Count == 0) return; // «Источник недоступен.» — повтор через RetrySeconds.
            _processProbe.Start(_processCandidates.Count, now);
            ActivateProcessCandidate(_processCandidates[0]);
        }
        catch (Exception ex)
        {
            _processError = FormatError(ex);
            Debug.WriteLine($"Process loopback unavailable: {_processError}");
        }
    }

    private void ActivateProcessCandidate(AudioProcessTarget target)
    {
        _processPid = target.Pid;
        _processLabel = target.Label;
        _processBrowser = target.IsBrowser;

        var capture = new ProcessLoopbackCapture();
        capture.DataAvailable += OnProcessData;
        if (!capture.ActivateProcess(target.Pid))
        {
            _processError = capture.LastError ?? "Не удалось активировать захват процесса.";
            PerfLog.Event($"process capture activate FAIL pid={target.Pid}: {_processError}");
            capture.DataAvailable -= OnProcessData;
            capture.Dispose();
            return;
        }
        _processCapture = capture;
        _processAnalyzer = new SpectrumAnalyzer(
            capture.WaveFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2));
        PerfLog.Event($"process capture open ok: {target.Label}, pid={target.Pid}, browser={target.IsBrowser}");
    }

    private void ReleaseProcessCapture()
    {
        ProcessLoopbackCapture? capture = _processCapture;
        _processCapture = null;
        _processAnalyzer = null;
        if (capture is null) return;
        capture.DataAvailable -= OnProcessData;
        try { capture.Dispose(); }
        catch (Exception ex) { Debug.WriteLine(ex.Message); }
    }

    private void OnProcessData(byte[] buffer)
    {
        if (buffer.Length == 0) return;
        long perfStart = Stopwatch.GetTimestamp();
        try
        {
            Interlocked.Exchange(ref _processLastPacketTicks, Stopwatch.GetTimestamp());
            SpectrumAnalyzer? analyzer = _processAnalyzer;
            if (analyzer is null) return;
            double peak = 0;
            if (analyzer.Process(buffer.AsSpan()))
            {
                lock (_processSnapshotLock)
                {
                    analyzer.Levels.CopyTo(_processLevels);
                    _processRawBass = analyzer.RawBass;
                    _processHasSignal = false;
                    foreach (float level in _processLevels)
                        if (level > .001f) { _processHasSignal = true; break; }
                    peak = _processLevels.Max();
                    _processLastFrameTicks = Stopwatch.GetTimestamp();
                }
            }
            PerfLog.Packet(perfStart, Stopwatch.GetTimestamp(), peak);
        }
        catch (Exception ex)
        {
            PerfLog.Event($"process OnData FAIL: {ex.Message}");
            Debug.WriteLine($"Process spectrum data: {ex.Message}");
        }
    }

    private CaptureSignalState UpdateProcessSignalState(long now)
    {
        lock (_processSnapshotLock)
        {
            _processSignalState = _processLastFrameTicks == 0
                ? (_processLastPacketTicks == 0 ? CaptureSignalState.NoPackets : CaptureSignalState.WarmingUp)
                : Stopwatch.GetElapsedTime(_processLastFrameTicks, now).TotalSeconds > StaleSeconds
                    ? CaptureSignalState.Stale
                    : _processHasSignal ? CaptureSignalState.Signal : CaptureSignalState.Silence;
        }
        return _processSignalState;
    }

    private string GetProcessStatus(long now)
    {
        if (_processCapture == null)
            return _processError is null
                ? "Источник недоступен. Ожидаем запуск приложения…"
                : $"Источник недоступен. {_processError} Повторяем…";
        bool recent = _processLastPacketTicks != 0 &&
            Stopwatch.GetElapsedTime(_processLastPacketTicks, now).TotalSeconds < 1;
        if (_processSignalState == CaptureSignalState.Signal || recent)
            return _processBrowser ? "Звук всего браузера" : $"Источник: {_processLabel}";
        return _processSignalState switch
        {
            CaptureSignalState.NoPackets or CaptureSignalState.WarmingUp => "Ожидаем звук…",
            _ => "На выходе сейчас тишина."
        };
    }

    private static bool TargetSilenced(CaptureRequest request, string? targetId,
        IReadOnlyList<SpectrumEndpointReading> endpoints)
    {
        if (SpectrumEndpointSelector.Same(targetId, request.DefaultId) && request.DefaultAvailable)
            return request.DefaultMuted || request.DefaultVolume <= 0;
        return SpectrumEndpointSelector.Find(endpoints, targetId) is { Silenced: true };
    }

    private bool TargetSilenced(CaptureRequest request) =>
        TargetSilenced(request, _targetId, _endpoints);

    private void PollEndpoints(long now, CaptureRequest request)
    {
        _lastPoll = now;
        try
        {
            var readings = new List<SpectrumEndpointReading>();
            string? scanError = null;
            using var enumerator = new MMDeviceEnumerator();
            foreach (var endpoint in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (endpoint)
                {
                    try
                    {
                        string id = endpoint.ID;
                        string name = endpoint.FriendlyName;
                        float peak = endpoint.AudioMeterInformation.MasterPeakValue;
                        bool muted = false;
                        float volume = 1;
                        try
                        {
                            muted = endpoint.AudioEndpointVolume.Mute;
                            volume = endpoint.AudioEndpointVolume.MasterVolumeLevelScalar;
                        }
                        catch (Exception ex)
                        {
                            // Some drivers expose the meter but not endpoint volume.
                            // Still allow detection from actual meter/captured signal.
                            scanError = $"Громкость {name}: {FormatError(ex)}";
                        }
                        readings.Add(new SpectrumEndpointReading(id, name, Math.Clamp(peak, 0, 1), muted, volume));
                    }
                    catch (Exception ex) { scanError = FormatError(ex); }
                }
            }
            CaptureRequest latest = Volatile.Read(ref _request);
            if (latest.Generation != request.Generation || !latest.Enabled || latest.Quit) return;
            _endpoints = readings;
            _scanError = scanError;

            now = Stopwatch.GetTimestamp();
            UpdateSignalState(now);
            bool currentSignal = !TargetSilenced(latest) && _signalState == CaptureSignalState.Signal;
            string? target = _selector.Select(_defaultId ?? "", _targetId, currentSignal, _endpoints);
            if (!SpectrumEndpointSelector.Same(target, _targetId))
            {
                SetTarget(target, now);
                return;
            }

            // A live meter with silence, missing or stale loopback data is a different
            // failure from genuine silence. Retry a different capture format after
            // several consistent observations, without repeatedly resetting playback.
            if (_session is { IsRunning: true } && !currentSignal &&
                SpectrumEndpointSelector.Find(_endpoints, _targetId) is { Audible: true })
            {
                if (++_emptyActivePolls >= 4 && RetryDue(now))
                {
                    _lastError = "Есть сигнал на индикаторе Windows, но нет данных спектра WASAPI.";
                    RetryTarget(now);
                }
            }
            else _emptyActivePolls = 0;
        }
        catch (Exception ex)
        {
            _scanError = FormatError(ex);
            Debug.WriteLine($"Spectrum endpoint scan: {_scanError}");
        }
    }

    /// <summary>Copy a smoothed spectrum without waiting for endpoint I/O.</summary>
    public void GetBands(Span<float> target)
    {
        if (target.Length != BandCount) return;
        long perfStart = Stopwatch.GetTimestamp();
        long now = Stopwatch.GetTimestamp();

        Span<float> fresh = stackalloc float[BandCount];
        fresh.Clear();
        _rawBass = 0;

        CaptureRequest request = Volatile.Read(ref _request);
        bool enabled = request.Enabled && !_disposed;
        string reason = enabled ? "rebinding" : "disabled";
        if (enabled)
        {
            request = RequestCapture(true);
            CaptureView? view = Volatile.Read(ref _view);
            if (view?.Generation == request.Generation)
            {
                StatusText = view.Status;
                if (request.ProcessAumid != null)
                {
                    if (_displaySession != null)
                    {
                        _displaySession = null;
                        _resetDisplay = true;
                    }
                    lock (_processSnapshotLock)
                    {
                        if (_processLastFrameTicks != 0 &&
                            Stopwatch.GetElapsedTime(_processLastFrameTicks, now).TotalSeconds <= StaleSeconds)
                        {
                            _processLevels.AsSpan().CopyTo(fresh);
                            _rawBass = _processRawBass;
                            reason = "process";
                        }
                        else
                            reason = _processLastFrameTicks == 0 ? "process-noframe" : "process-stale";
                    }
                }
                else
                {
                    if (!ReferenceEquals(_displaySession, view.Session))
                    {
                        _displaySession = view.Session;
                        _resetDisplay = true;
                    }
                    if (!TargetSilenced(request, view.TargetId, view.Endpoints))
                    {
                        CaptureSignalState signal =
                            view.Session?.TryCopySnapshot(fresh, now, out _rawBass) ?? CaptureSignalState.NoPackets;
                        reason = signal.ToString();
                    }
                    else
                    {
                        StatusText = "Выход звука отключён.";
                        reason = "silenced";
                    }
                }
            }
            else
            {
                _displaySession = null;
                _resetDisplay = true;
                StatusText = "Подключаем источник звука…";
                reason = "rebinding";
            }
        }
        else
        {
            StatusText = "Визуализатор остановлен.";
            reason = "disabled";
        }

        bool didReset = _resetDisplay;
        if (didReset)
        {
            target.Clear();
            _resetDisplay = false;
        }
        else
        {
            // Сглаживание атаки/спада живёт в SpectrumBar (единое на весь путь отрисовки).
            fresh.CopyTo(target);
        }
        bool zero = true;
        foreach (float level in target)
            if (level > 0) { zero = false; break; }
        PerfLog.GetBands(perfStart, Stopwatch.GetTimestamp(), enabled, zero, didReset ? "reset" : reason);
    }

    private string GetStatus(long now, CaptureRequest request)
    {
        bool meterActive = SpectrumEndpointSelector.Find(_endpoints, _targetId) is { Audible: true };
        bool recentSignal = _lastSignal != 0 && Stopwatch.GetElapsedTime(_lastSignal, now).TotalSeconds < 1;
        return _targetId == null ? "Не найден активный выход звука." :
            TargetSilenced(request) ? "Выход звука отключён." :
            _session is not { IsRunning: true } ? "Не удалось открыть WASAPI-захват. Повторяем…" :
            (_signalState == CaptureSignalState.Signal || recentSignal) ?
                (SpectrumEndpointSelector.Same(_targetId, _defaultId) ? "" : $"Источник: {_session.DeviceName}") :
            meterActive ? "Windows видит звук, но спектр пока не получен." :
            _signalState == CaptureSignalState.NoPackets ? "Ожидаем звук…" :
            _signalState == CaptureSignalState.Stale ? "Нет свежих данных звука." :
            "На выходе сейчас тишина.";
    }

    /// <summary>Clipboard-ready diagnostics; contains no recorded audio samples.</summary>
    public string GetDiagnostics()
    {
        long now = Stopwatch.GetTimestamp();
        CaptureRequest request = Volatile.Read(ref _request);
        CaptureView? view = Volatile.Read(ref _view);
        if (!request.Enabled || view?.Generation != request.Generation) view = null;
        var result = new StringBuilder();
        result.AppendLine($"SoundDock spectrum | {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        result.AppendLine($"Version: {typeof(SpectrumService).Assembly.GetName().Version}");
        result.AppendLine($"Windows: {Environment.OSVersion.Version}");
        result.AppendLine($"Status: {(string.IsNullOrEmpty(StatusText) ? "OK" : StatusText)}");
        result.AppendLine($"Enabled: {request.Enabled}; default: {_output.DeviceName}; ID: {request.DefaultId ?? "-"}");
        result.AppendLine($"Default available: {_output.IsAvailable}; mute: {_output.IsMuted}; volume: {_output.Volume.ToString("F3", CultureInfo.InvariantCulture)}");
        result.AppendLine($"Capture target: {view?.TargetId ?? "-"}; attempt: {view?.OpenAttempts ?? 0}; mode: {CaptureSession.FormatModeName(view?.FormatIndex ?? 0)}");
        result.AppendLine($"Analysis state: {view?.SignalState ?? CaptureSignalState.NoPackets}; last error: {view?.LastError ?? "-"}");
        if (request.ProcessAumid != null)
            result.AppendLine($"Process mode: AUMID {request.ProcessAumid}; target: {_processLabel ?? "-"}; PID: {_processPid}; attempts: {_processOpenAttempts}; packets: {_processCapture?.PacketsRead ?? 0}; silent: {_processCapture?.SilentPackets ?? 0}; bytes: {_processCapture?.BytesRead ?? 0}; error: {_processError ?? "-"}");
        view?.Session?.AppendDiagnostics(result, now);
        result.AppendLine($"Endpoint scan error: {view?.ScanError ?? "-"}");
        foreach (var endpoint in view?.Endpoints ?? Array.Empty<SpectrumEndpointReading>())
            result.AppendLine($"Render: {endpoint.Name}; peak={endpoint.Peak.ToString("F6", CultureInfo.InvariantCulture)}; mute={endpoint.Muted}; volume={endpoint.Volume.ToString("F3", CultureInfo.InvariantCulture)}; ID={endpoint.Id}");
        return result.ToString();
    }

    public void Stop()
    {
        if (_disposed) return;
        RequestCapture(false);
        ResetDisplay();
    }

    private void ResetDisplay()
    {
        _rawBass = 0;
        _resetDisplay = true;
        _displaySession = null;
        StatusText = "Визуализатор остановлен.";
    }

    private void ResetCapture()
    {
        ReleaseSession();
        ReleaseProcessCapture();
        _processAumidActive = null;
        _processLastPacketTicks = 0;
        _processLastFrameTicks = 0;
        _processHasSignal = false;
        _processRawBass = 0;
        _processSignalState = CaptureSignalState.NoPackets;
        lock (_processSnapshotLock) Array.Clear(_processLevels);
        _processLabel = null;
        _processBrowser = false;
        _processPid = 0;
        _processLastRetry = 0;
        _processLastAliveCheck = 0;
        _processOpenAttempts = 0;
        _processError = null;
        _processCandidates = Array.Empty<AudioProcessTarget>();
        _processProbe.Reset();
        _lastPoll = 0;
        _lastSignal = 0;
        _lastRetry = 0;
        _defaultId = null;
        _targetId = null;
        _selector.Reset();
        _endpoints = Array.Empty<SpectrumEndpointReading>();
        _emptyActivePolls = 0;
        _formatIndex = 0;
        _signalState = CaptureSignalState.NoPackets;
        _lastError = null;
        _scanError = null;
        Volatile.Write(ref _view, null);
    }

    private void ReleaseSession()
    {
        CaptureSession? session = _session;
        _session = null;
        session?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RequestCapture(false, quit: true);
        ResetDisplay();
    }

    private static string FormatError(Exception ex) => $"{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}";

    private enum CaptureSignalState { NoPackets, WarmingUp, Stale, Silence, Signal, Stopped }

    /// <summary>Each capture owns its endpoint, analyzer and synchronized snapshot.</summary>
    private sealed class CaptureSession : IDisposable
    {
        private readonly MMDeviceEnumerator _enumerator;
        private readonly MMDevice _device;
        private readonly WasapiLoopbackCapture _capture;
        private readonly SpectrumAnalyzer _analyzer;
        private readonly object _snapshotLock = new();
        private readonly float[] _snapshot = new float[BandCount];
        private readonly WaveFormat _format;
        private volatile bool _running;
        private volatile string? _error;
        private long _lastPacketTimestamp;
        private long _packetCount;
        private long _byteCount;
        private long _lastFrameTimestamp;
        private long _frameCount;
        private bool _hasSignal;
        private float _bass;

        internal string DeviceName { get; }
        internal bool IsRunning => _running;
        internal string? Error => _error;

        private CaptureSession(MMDeviceEnumerator enumerator, MMDevice device,
            WasapiLoopbackCapture capture, SpectrumAnalyzer analyzer)
        {
            DeviceName = device.FriendlyName;
            _enumerator = enumerator;
            _device = device;
            _capture = capture;
            _analyzer = analyzer;
            _format = capture.WaveFormat;
        }

        internal static string FormatModeName(int mode) => mode switch
        {
            1 => "IEEE float32 48000 Hz stereo",
            2 => "PCM16 48000 Hz stereo",
            _ => "Native Windows mix format"
        };

        internal static CaptureSession Open(string id, int formatMode)
        {
            MMDeviceEnumerator? enumerator = null;
            MMDevice? device = null;
            WasapiLoopbackCapture? capture = null;
            CaptureSession? session = null;
            try
            {
                enumerator = new MMDeviceEnumerator();
                device = enumerator.GetDevice(id);
                capture = new WasapiLoopbackCapture(device);
                if (formatMode == 1) capture.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
                if (formatMode == 2) capture.WaveFormat = new WaveFormat(48_000, 16, 2);
                var analyzer = new SpectrumAnalyzer(capture.WaveFormat);
                session = new CaptureSession(enumerator, device, capture, analyzer);
                capture.DataAvailable += session.OnData;
                capture.RecordingStopped += session.OnStopped;
                session._running = true;
                capture.StartRecording();
                return session;
            }
            catch
            {
                if (session != null) session.Dispose();
                else
                {
                    Release(capture);
                    Release(device);
                    Release(enumerator);
                }
                throw;
            }
        }

        private void OnData(object? sender, WaveInEventArgs e)
        {
            if (!_running || e.BytesRecorded <= 0) return;
            long perfStart = Stopwatch.GetTimestamp();
            try
            {
                int count = Math.Min(e.BytesRecorded, e.Buffer.Length);
                long now = Stopwatch.GetTimestamp();
                Interlocked.Increment(ref _packetCount);
                Interlocked.Add(ref _byteCount, count);
                Interlocked.Exchange(ref _lastPacketTimestamp, now);
                if (_analyzer.Process(e.Buffer.AsSpan(0, count)))
                {
                    lock (_snapshotLock)
                    {
                        if (!_running) return;
                        _analyzer.Levels.CopyTo(_snapshot);
                        _bass = _analyzer.RawBass;
                        _hasSignal = false;
                        foreach (float level in _snapshot)
                            if (level > .001f) { _hasSignal = true; break; }
                        _frameCount++;
                        _lastFrameTimestamp = Stopwatch.GetTimestamp();
                    }
                }
                PerfLog.Packet(perfStart, Stopwatch.GetTimestamp());
            }
            catch (Exception ex)
            {
                _error = FormatError(ex);
                _running = false;
                PerfLog.Event($"capture OnData FAIL: {_error}");
                Debug.WriteLine($"Spectrum capture error: {_error}");
            }
        }

        private void OnStopped(object? sender, StoppedEventArgs e)
        {
            if (e.Exception != null) _error = FormatError(e.Exception);
            _running = false;
            PerfLog.Event($"capture stopped: {DeviceName}; error={_error ?? "-"}");
            if (_error != null) Debug.WriteLine($"Spectrum capture stopped: {_error}");
        }

        internal CaptureSignalState TryCopySnapshot(Span<float> target, long now, out float bass)
        {
            lock (_snapshotLock)
            {
                bass = 0;
                if (!_running) return CaptureSignalState.Stopped;
                if (_lastFrameTimestamp == 0)
                    return Interlocked.Read(ref _packetCount) == 0 ? CaptureSignalState.NoPackets : CaptureSignalState.WarmingUp;
                if (Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalSeconds > StaleSeconds)
                    return CaptureSignalState.Stale;
                _snapshot.AsSpan().CopyTo(target);
                bass = _bass;
                return _hasSignal ? CaptureSignalState.Signal : CaptureSignalState.Silence;
            }
        }

        internal void AppendDiagnostics(StringBuilder result, long now)
        {
            result.AppendLine($"Capture name: {DeviceName}; running: {_running}");
            result.AppendLine($"Format: {_format.Encoding}; {_format.SampleRate} Hz; {_format.BitsPerSample} bit; {_format.Channels} ch; block {_format.BlockAlign}");
            result.AppendLine($"Packets: {Interlocked.Read(ref _packetCount)}; bytes: {Interlocked.Read(ref _byteCount)}; last packet: {Age(Interlocked.Read(ref _lastPacketTimestamp), now)}");
            lock (_snapshotLock)
                result.AppendLine($"FFT updates: {_frameCount}; last FFT: {Age(_lastFrameTimestamp, now)}");
        }

        private static string Age(long stamp, long now) => stamp == 0 ? "-" :
            $"{Math.Max(0, Stopwatch.GetElapsedTime(stamp, now).TotalMilliseconds):F0} ms ago";

        public void Dispose()
        {
            _running = false;
            _capture.DataAvailable -= OnData;
            _capture.RecordingStopped -= OnStopped;
            try { _capture.StopRecording(); }
            catch (Exception ex) { Debug.WriteLine(ex.Message); }
            Release(_capture);
            Release(_device);
            Release(_enumerator);
        }

        private static void Release(IDisposable? item)
        {
            try { item?.Dispose(); }
            catch (Exception ex) { Debug.WriteLine(ex.Message); }
        }
    }
}
