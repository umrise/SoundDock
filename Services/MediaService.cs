using System.Diagnostics;
using System.Windows.Threading;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace SoundDock.Services;

public sealed record MediaSessionItem(string Id, string Name);

/// <summary>Управление системными медиасессиями. Состояние читается и обновляется на UI-потоке.</summary>
public sealed class MediaService : IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly List<(MediaSessionItem Item, GlobalSystemMediaTransportControlsSession Session)> _sessions = new();
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private GlobalSystemMediaTransportControlsSessionMediaProperties? _properties;
    private GlobalSystemMediaTransportControlsSessionPlaybackInfo? _playback;
    private GlobalSystemMediaTransportControlsSessionTimelineProperties? _timeline;
    private TimeSpan _anchorPosition;
    private long _anchorTimestamp;
    private bool _initializing;
    private bool _disposed;
    private long _metadataRequest;

    public event Action? StateChanged;
    public event Action<IRandomAccessStreamReference?>? ThumbnailChanged;

    public IReadOnlyList<MediaSessionItem> Sessions => _sessions.Select(entry => entry.Item).ToArray();
    public string? SelectedSessionId { get; private set; }
    public string? CurrentSessionId { get; private set; }
    public long MediaVersion { get; private set; }
    public bool HasSession => _session != null;
    /// <summary>AUMID выбранной медиасессии (или текущей playing) — для привязки per-process захвата спектра.</summary>
    public string? CurrentSourceAppUserModelId => _session?.SourceAppUserModelId;
    public string? Title => _properties?.Title;
    public string? Artist => _properties?.Artist;
    public bool IsPlaying => _playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
    private GlobalSystemMediaTransportControlsSessionPlaybackControls? Controls => _playback?.Controls;
    private double PlaybackRate => _playback?.PlaybackRate is double rate && double.IsFinite(rate) && rate != 0 ? rate : 1.0;
    public bool CanPlayPause => Controls?.IsPlayPauseToggleEnabled == true ||
        (IsPlaying ? Controls?.IsPauseEnabled == true : Controls?.IsPlayEnabled == true);
    public bool CanPrev => Controls?.IsPreviousEnabled == true;
    public bool CanNext => Controls?.IsNextEnabled == true;
    public bool HasTimeline => _timeline != null && _timeline.EndTime > _timeline.StartTime;
    public bool CanSeek => HasTimeline && Controls?.IsPlaybackPositionEnabled == true &&
        MaxSeekTime > MinSeekTime;
    public TimeSpan? StartTime => HasTimeline ? _timeline!.StartTime : null;
    public TimeSpan? EndTime => HasTimeline ? _timeline!.EndTime : null;
    public TimeSpan? MinSeekTime => HasTimeline
        ? Clamp(_timeline!.MinSeekTime, _timeline.StartTime, _timeline.EndTime) : null;
    public TimeSpan? MaxSeekTime => HasTimeline
        ? Clamp(_timeline!.MaxSeekTime, _timeline.StartTime, _timeline.EndTime) : null;

    public TimeSpan? Position
    {
        get
        {
            if (!HasTimeline) return null;
            var position = _anchorPosition;
            if (IsPlaying)
            {
                var elapsed = Stopwatch.GetElapsedTime(_anchorTimestamp).TotalSeconds;
                var rate = PlaybackRate;
                var seconds = Math.Clamp(position.TotalSeconds + elapsed * rate,
                    _timeline!.StartTime.TotalSeconds, _timeline.EndTime.TotalSeconds);
                position = TimeSpan.FromSeconds(seconds);
            }
            return Clamp(position, _timeline!.StartTime, _timeline.EndTime);
        }
    }

    public void Init()
    {
        if (!_disposed && !_initializing && _manager == null)
            _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        _initializing = true;
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_disposed) return;
            _manager = manager;
            manager.CurrentSessionChanged += OnCurrentSessionChanged;
            manager.SessionsChanged += OnSessionsChanged;
            RefreshSessions();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(ex);
            if (!_disposed) StateChanged?.Invoke();
        }
        finally { _initializing = false; }
    }

    public void SelectSession(string? id)
    {
        if (_disposed) return;
        SelectedSessionId = string.IsNullOrEmpty(id) ? null : id;
        RefreshSessions();
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        => Post(RefreshSessions);

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
        => Post(RefreshSessions);

    private void Post(Action action)
    {
        if (_dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_disposed) action();
        }));
    }

    private void RefreshSessions()
    {
        if (_manager == null || _disposed) return;
        try
        {
            var current = _manager.GetCurrentSession();
            var active = _manager.GetSessions();
            var oldSessions = _sessions.ToArray();
            _sessions.Clear();
            var usedIds = new HashSet<string>();
            foreach (var session in active)
            {
                var source = session.SourceAppUserModelId;
                var prior = oldSessions.FirstOrDefault(entry => Equals(entry.Session, session));
                var id = prior.Item?.Id;
                if (id == null || !usedIds.Add(id))
                {
                    var index = 1;
                    do { id = source + "#" + index++; } while (!usedIds.Add(id));
                }
                var name = FriendlyName(source);
                if (_sessions.Any(entry => entry.Item.Name == name))
                    name += " (" + id.Substring(id.LastIndexOf('#') + 1) + ")";
                _sessions.Add((new MediaSessionItem(id, name), session));
            }

            var target = _sessions.FindIndex(entry => entry.Item.Id == SelectedSessionId);
            if (SelectedSessionId != null && target < 0) SelectedSessionId = null;
            if (target < 0 && current != null)
                target = _sessions.FindIndex(entry => Equals(entry.Session, current));
            if (target < 0)
                target = _sessions.FindIndex(entry => ReadPlayback(entry.Session)?.PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
            if (target < 0 && _sessions.Count > 0) target = 0;

            if (target < 0) SwitchSession(null, null);
            else SwitchSession(_sessions[target].Session, _sessions[target].Item.Id);
        }
        catch (Exception ex)
        {
            Trace.WriteLine(ex);
            _sessions.Clear();
            SelectedSessionId = null;
            SwitchSession(null, null);
        }
        StateChanged?.Invoke();
    }

    private static string FriendlyName(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "Медиаплеер";
        var file = System.IO.Path.GetFileName(source);
        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return System.IO.Path.GetFileNameWithoutExtension(file);
        return file.Split('!')[0];
    }

    private static GlobalSystemMediaTransportControlsSessionPlaybackInfo? ReadPlayback(
        GlobalSystemMediaTransportControlsSession session)
    {
        try { return session.GetPlaybackInfo(); }
        catch (Exception ex) { Trace.WriteLine(ex); return null; }
    }

    private void SwitchSession(GlobalSystemMediaTransportControlsSession? session, string? id)
    {
        if (Equals(_session, session))
        {
            CurrentSessionId = id;
            return;
        }
        Unhook();
        _session = session;
        CurrentSessionId = id;
        MediaVersion++;
        _metadataRequest++;
        _properties = null;
        _playback = null;
        _timeline = null;
        _anchorPosition = TimeSpan.Zero;
        ThumbnailChanged?.Invoke(null);
        if (session == null) return;

        session.PlaybackInfoChanged += OnPlaybackChanged;
        session.TimelinePropertiesChanged += OnTimelineChanged;
        session.MediaPropertiesChanged += OnMediaChanged;
        RefreshTimeline();
        _ = LoadPropertiesAsync(session, ++_metadataRequest);
    }

    private void Unhook()
    {
        if (_session == null) return;
        try
        {
            _session.PlaybackInfoChanged -= OnPlaybackChanged;
            _session.TimelinePropertiesChanged -= OnTimelineChanged;
            _session.MediaPropertiesChanged -= OnMediaChanged;
        }
        catch (Exception ex) { Trace.WriteLine(ex); }
    }

    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        => Post(() => RefreshIfCurrent(sender));

    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
        => Post(() => RefreshIfCurrent(sender));

    private void OnMediaChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        => Post(() =>
        {
            if (!Equals(_session, sender)) return;
            MediaVersion++;
            RefreshTimeline(reset: true);
            _ = LoadPropertiesAsync(sender, ++_metadataRequest);
            StateChanged?.Invoke();
        });

    private void RefreshIfCurrent(GlobalSystemMediaTransportControlsSession sender)
    {
        if (!Equals(_session, sender)) return;
        RefreshTimeline();
        StateChanged?.Invoke();
    }

    private void RefreshTimeline(bool reset = false)
    {
        if (_session == null) return;
        var precedingPosition = Position;
        var precedingTimeline = _timeline;
        var wasPlaying = IsPlaying;
        var precedingRate = PlaybackRate;
        _playback = ReadPlayback(_session);
        try { _timeline = _session.GetTimelineProperties(); }
        catch (Exception ex) { Trace.WriteLine(ex); _timeline = null; }
        if (!HasTimeline) return;

        var timeline = _timeline!;
        var position = timeline.Position;
        if (!reset && precedingTimeline != null && precedingTimeline.LastUpdatedTime == timeline.LastUpdatedTime &&
            precedingTimeline.Position == position && precedingTimeline.StartTime == timeline.StartTime &&
            precedingTimeline.EndTime == timeline.EndTime && precedingPosition.HasValue)
        {
            // Повторные события с неизменившейся позицией не должны сбрасывать интерполяцию.
            // При паузе или возобновлении фиксируем текущую позицию, дожидаясь нового таймлайна.
            if (wasPlaying != IsPlaying || precedingRate != PlaybackRate) SetAnchor(precedingPosition.Value);
            return;
        }
        else if (IsPlaying)
        {
            var elapsed = Math.Max(0, (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalSeconds);
            var rate = PlaybackRate;
            position = TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds + elapsed * rate,
                timeline.StartTime.TotalSeconds, timeline.EndTime.TotalSeconds));
        }
        SetAnchor(Clamp(position, timeline.StartTime, timeline.EndTime));
    }

    private void SetAnchor(TimeSpan position)
    {
        _anchorPosition = position;
        _anchorTimestamp = Stopwatch.GetTimestamp();
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : value > max ? max : value;

    private async Task LoadPropertiesAsync(GlobalSystemMediaTransportControlsSession session, long request)
    {
        GlobalSystemMediaTransportControlsSessionMediaProperties? properties = null;
        try { properties = await session.TryGetMediaPropertiesAsync(); }
        catch (Exception ex) { Trace.WriteLine(ex); }
        if (_disposed || request != _metadataRequest || !Equals(_session, session)) return;
        _properties = properties;
        ThumbnailChanged?.Invoke(properties?.Thumbnail);
        StateChanged?.Invoke();
    }

    public Task PlayPauseToggle()
    {
        if (!CanPlayPause || _session == null) return Task.CompletedTask;
        var session = _session;
        if (Controls?.IsPlayPauseToggleEnabled == true)
            return RunCommand(session, async () => await session.TryTogglePlayPauseAsync());
        if (IsPlaying) return RunCommand(session, async () => await session.TryPauseAsync());
        return RunCommand(session, async () => await session.TryPlayAsync());
    }

    public Task Next() => CanNext && _session is { } session
        ? RunCommand(session, async () => await session.TrySkipNextAsync()) : Task.CompletedTask;

    public Task Prev() => CanPrev && _session is { } session
        ? RunCommand(session, async () => await session.TrySkipPreviousAsync()) : Task.CompletedTask;

    public async Task Seek(double seconds)
    {
        if (!CanSeek || !double.IsFinite(seconds) || _session is not { } session ||
            MinSeekTime is not { } min || MaxSeekTime is not { } max) return;

        var target = TimeSpan.FromSeconds(Math.Clamp(seconds, min.TotalSeconds, max.TotalSeconds));
        var version = MediaVersion;
        try
        {
            if (await session.TryChangePlaybackPositionAsync(target.Ticks) &&
                !_disposed && Equals(_session, session) && version == MediaVersion)
            {
                SetAnchor(target);
                StateChanged?.Invoke();
            }
        }
        catch (Exception ex) { Trace.WriteLine(ex); }
    }

    private async Task RunCommand(GlobalSystemMediaTransportControlsSession session, Func<Task<bool>> command)
    {
        try { await command(); }
        catch (Exception ex) { Trace.WriteLine(ex); }
        if (!_disposed && Equals(_session, session)) RefreshIfCurrent(session);
    }

    public Task<IRandomAccessStreamReference?> GetThumbnailStream() => Task.FromResult(_properties?.Thumbnail);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _metadataRequest++;
        Unhook();
        if (_manager != null)
        {
            try
            {
                _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
                _manager.SessionsChanged -= OnSessionsChanged;
            }
            catch (Exception ex) { Trace.WriteLine(ex); }
        }
        _sessions.Clear();
        _session = null;
        _manager = null;
        _properties = null;
    }
}
