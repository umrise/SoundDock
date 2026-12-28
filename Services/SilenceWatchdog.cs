using System.Diagnostics;

namespace SoundDock.Services;

/// <summary>
/// Детект состояния «пакеты идут, но на выходе тишина» — замерший спектр.
/// Отсчёт тишины ведётся с момента, когда пакеты свежие, но сигнала нет;
/// любой сигнал или пропадание пакетов сбрасывает отсчёт.
/// </summary>
public sealed class SilenceWatchdog
{
    private long _silentSinceTicks = -1; // -1 = тишина не идёт

    /// <summary>Обновить состояние. Вызывается на каждом цикле опроса захвата.</summary>
    public void Update(long nowTicks, bool packetsFresh, bool hasSignal)
    {
        if (!packetsFresh || hasSignal)
        {
            _silentSinceTicks = -1;
            return;
        }
        if (_silentSinceTicks < 0) _silentSinceTicks = nowTicks;
    }

    /// <summary>Тишина непрерывно длится не меньше thresholdSeconds.</summary>
    public bool SilenceExceeded(long nowTicks, double thresholdSeconds)
    {
        if (_silentSinceTicks < 0) return false;
        return Stopwatch.GetElapsedTime(_silentSinceTicks, nowTicks).TotalSeconds >= thresholdSeconds;
    }

    /// <summary>Сбросить отсчёт (например, при открытии нового захвата).</summary>
    public void Reset() => _silentSinceTicks = -1;
}