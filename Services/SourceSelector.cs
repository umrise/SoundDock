using System.Diagnostics;

namespace SoundDock.Services;

/// <summary>Кандидат в источник звука: медиасессия SMTC (AUMID + состояние воспроизведения).</summary>
public sealed record SourceCandidate(string Aumid, string Label, bool IsPlaying);

/// <summary>
/// Липкий выбор источника спектра. Держит текущий AUMID, пока он есть в списке;
/// уступает только челленджу, который непрерывно играет не меньше SwitchHoldSeconds.
/// Гасит flip-flop «текущей» SMTC-сессии между плеерами: короткое переключение
/// внимания системы на другой плеер не переподключает захват.
/// Чистая логика без COM/WinRT — тестируется напрямую.
/// </summary>
public sealed class SourceSelector
{
    /// <summary>Сколько секунд непрерывной игры чужого плеера нужны, чтобы забрать источник.</summary>
    public const double SwitchHoldSeconds = 3.0;

    private string? _stickyAumid;
    private string? _challengerAumid;
    private long _challengerSinceTicks;

    public string? StickyAumid => _stickyAumid;

    /// <summary>Принудительно закрепить источник (например, при ручном выборе сессии пользователем).</summary>
    public void SetSticky(string? aumid)
    {
        _stickyAumid = aumid;
        _challengerAumid = null;
    }

    /// <summary>
    /// Возвращает AUMID выбранного источника или null при пустом списке.
    /// preferredAumid — системная «текущая» сессия SMTC; учитывается только
    /// при отсутствии закреплённого источника (первичный выбор).
    /// </summary>
    public string? Select(IReadOnlyList<SourceCandidate> candidates, long nowTicks, string? preferredAumid = null)
    {
        if (candidates.Count == 0)
        {
            _stickyAumid = null;
            _challengerAumid = null;
            return null;
        }

        SourceCandidate? sticky = _stickyAumid is null
            ? null
            : candidates.FirstOrDefault(c => Same(c.Aumid, _stickyAumid));

        if (sticky is null)
        {
            // Первичный выбор: предпочтение системы > играющий > первый в списке.
            string chosen = preferredAumid is not null && candidates.Any(c => Same(c.Aumid, preferredAumid))
                ? preferredAumid
                : candidates.FirstOrDefault(c => c.IsPlaying)?.Aumid ?? candidates[0].Aumid;
            _stickyAumid = chosen;
            _challengerAumid = null;
            return chosen;
        }

        if (sticky.IsPlaying)
        {
            _challengerAumid = null;
            return sticky.Aumid;
        }

        // Закреплённый источник на паузе: ждём устойчивого играющего челленджа.
        SourceCandidate? challenger = candidates.FirstOrDefault(c => c.IsPlaying && !Same(c.Aumid, sticky.Aumid));
        if (challenger is null)
        {
            _challengerAumid = null;
            return sticky.Aumid;
        }

        if (!Same(_challengerAumid, challenger.Aumid))
        {
            _challengerAumid = challenger.Aumid;
            _challengerSinceTicks = nowTicks;
            return sticky.Aumid;
        }

        double heldSeconds = (nowTicks - _challengerSinceTicks) / (double)Stopwatch.Frequency;
        if (heldSeconds >= SwitchHoldSeconds)
        {
            _stickyAumid = challenger.Aumid;
            _challengerAumid = null;
            return challenger.Aumid;
        }
        return sticky.Aumid;
    }

    private static bool Same(string? a, string? b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}