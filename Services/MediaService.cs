using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace SoundDock.Services;

/// <summary>Медиа-сессия через GlobalSystemMediaTransportControlsSessionManager (SMTC).</summary>
public sealed class MediaService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private GlobalSystemMediaTransportControlsSessionMediaProperties? _props;
    private TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, CurrentSessionChangedEventArgs>? _onCurrentSessionChanged;
    private TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, SessionsChangedEventArgs>? _onSessionsChanged;

    public event Action? StateChanged;
    public event Action<IRandomAccessStreamReference?>? ThumbnailChanged;

    public bool HasSession => _session != null;
    private GlobalSystemMediaTransportControlsSessionPlaybackControls? Controls
    {
        get { try { return _session?.GetPlaybackInfo()?.Controls; } catch { return null; } }
    }
    public bool CanPlayPause => Controls?.IsPlayPauseToggleEnabled ?? false;
    public bool CanPrev => Controls?.IsPreviousEnabled ?? false;
    public bool CanNext => Controls?.IsNextEnabled ?? false;
    public bool HasTimeline
    {
        get { try { return _session?.GetTimelineProperties() != null; } catch { return false; } }
    }

    public string? Title { get { try { return _props?.Title; } catch { return null; } } }
    public string? Artist { get { try { return _props?.Artist; } catch { return null; } } }

    public bool IsPlaying
    {
        get
        {
            try
            {
                return _session?.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
            catch { return false; }
        }
    }

    // Кэш позиции: некоторые плееры (SMTC-источники) не обновляют Position
    // в реальном времени — значение замирает. Тогда локально интерполируем:
    // Position = последняя известная позиция + время с момента её получения.
    private TimeSpan _reportedPos = TimeSpan.Zero;   // значение от плеера при последнем обновлении
    private DateTime _reportedAt = DateTime.MinValue; // когда его получили
    private TimeSpan _reportedEnd = TimeSpan.Zero;
    private bool _wasPlaying;                         // предыдущее состояние воспроизведения

    public TimeSpan? Position
    {
        get
        {
            try
            {
                if (_session == null) return null;
                var t = _session.GetTimelineProperties();
                if (t == null) return null;

                var playing = IsPlaying;

                // плеер сдвинул позицию сам (seek, смена трека) — сбрасываем базу
                if (t.Position != _reportedPos)
                {
                    _reportedPos = t.Position;
                    _reportedAt = DateTime.Now;
                }
                _reportedEnd = t.EndTime;

                // возобновили после паузы — отсчёт заново, иначе пауза попалает в позицию
                if (playing && !_wasPlaying)
                {
                    _reportedAt = DateTime.Now;
                    _reportedPos = t.Position;
                }
                _wasPlaying = playing;

                if (!playing || _reportedAt == DateTime.MinValue) return _reportedPos;

                var pos = _reportedPos + (DateTime.Now - _reportedAt);
                if (pos > _reportedEnd) pos = _reportedEnd;
                return pos;
            }
            catch { return null; }
        }
    }

    public TimeSpan? EndTime
    {
        get
        {
            try { return _session?.GetTimelineProperties()?.EndTime; }
            catch { return null; }
        }
    }

    public async void Init()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _onCurrentSessionChanged = (_, _) => SwitchToCurrent();
            _onSessionsChanged = (_, _) => SwitchToCurrent();
            _manager.CurrentSessionChanged += _onCurrentSessionChanged;
            _manager.SessionsChanged += _onSessionsChanged;
            SwitchToCurrent();
        }
        catch { _manager = null; StateChanged?.Invoke(); }
    }

    private void SwitchToCurrent()
    {
        Unhook();
        try { _session = _manager?.GetCurrentSession(); } catch { _session = null; }
        // Фолбэк: если «текущей сессии» нет (например, Яндекс Музыка ещё не стала current),
        // берём сессию, которая сейчас играет.
        if (_session == null && _manager != null)
        {
            foreach (var s in _manager.GetSessions())
            {
                try
                {
                    if (s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    { _session = s; break; }
                }
                catch { }
            }
        }
        // новая сессия/трек — сбрасываем кэш интерполяции
        _reportedPos = TimeSpan.Zero;
        _reportedAt = DateTime.MinValue;
        _reportedEnd = TimeSpan.Zero;
        _wasPlaying = false;
        if (_session != null)
        {
            _session.PlaybackInfoChanged += OnPlaybackChanged;
            _session.TimelinePropertiesChanged += OnTimelineChanged;
            _session.MediaPropertiesChanged += OnMediaChanged;
        }
        StateChanged?.Invoke();
        _ = LoadThumbAsync();
    }

    private void Unhook()
    {
        if (_session == null) return;
        _session.PlaybackInfoChanged -= OnPlaybackChanged;
        _session.TimelinePropertiesChanged -= OnTimelineChanged;
        _session.MediaPropertiesChanged -= OnMediaChanged;
    }

    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession s, object e) => StateChanged?.Invoke();
    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession s, object e) => StateChanged?.Invoke();
    private void OnMediaChanged(GlobalSystemMediaTransportControlsSession s, object e) { StateChanged?.Invoke(); _ = LoadThumbAsync(); }

    private async System.Threading.Tasks.Task LoadThumbAsync()
    {
        try
        {
            if (_session == null) { _props = null; ThumbnailChanged?.Invoke(null); StateChanged?.Invoke(); return; }
            _props = await _session.TryGetMediaPropertiesAsync();
            ThumbnailChanged?.Invoke(_props?.Thumbnail);
            StateChanged?.Invoke();
        }
        catch { _props = null; ThumbnailChanged?.Invoke(null); StateChanged?.Invoke(); }
    }

    public async System.Threading.Tasks.Task PlayPauseToggle() { if (_session != null) await _session.TryTogglePlayPauseAsync(); }
    public async System.Threading.Tasks.Task Next() { if (_session != null) await _session.TrySkipNextAsync(); }
    public async System.Threading.Tasks.Task Prev() { if (_session != null) await _session.TrySkipPreviousAsync(); }
    public async System.Threading.Tasks.Task Seek(double seconds) { if (_session != null) await _session.TryChangePlaybackPositionAsync((long)(seconds * 10_000_000)); }

    public async System.Threading.Tasks.Task<IRandomAccessStreamReference?> GetThumbnailStream()
    {
        try
        {
            if (_session == null) return null;
            var props = await _session.TryGetMediaPropertiesAsync();
            return props?.Thumbnail;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        Unhook();
        if (_manager != null && _onCurrentSessionChanged != null)
            _manager.CurrentSessionChanged -= _onCurrentSessionChanged;
        if (_manager != null && _onSessionsChanged != null)
            _manager.SessionsChanged -= _onSessionsChanged;
        _onCurrentSessionChanged = null;
        _onSessionsChanged = null;
    }
}