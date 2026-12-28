using System.Diagnostics;

namespace SoundDock.Services;

/// <summary>Решение опроса кандидата процесса-источника.</summary>
public enum ProbeDecision
{
    /// <summary>Ждём дальше: окно пробы не прошло, сигнала нет.</summary>
    None,
    /// <summary>Кандидат подтверждён сигналом — захват остаётся на нём.</summary>
    Settled,
    /// <summary>Кандидат молчит дольше окна — пробовать следующий.</summary>
    NextCandidate,
    /// <summary>Все кандидаты смолчали — источник недоступен.</summary>
    Exhausted,
}

/// <summary>
/// Опрос кандидатов процесса-источника по сигнару.
/// Мультипроцессный плеер (например, Chromium-приложение с main/renderer/gpu/
/// audio-service) даёт резолву несколько процессов; настоящий рендерер звука
/// подтверждается только пробой: захват привязан, пакеты идут, а сигнал
/// молчит дольше окна пробы — переходим к следующему кандидату.
/// Владелец — worker-поток захвата, состояние между циклами.
/// </summary>
public sealed class ProcessProbe
{
    private int _index = -1;          // -1 = не активируется
    private int _count;
    private long _silentSinceTicks = -1;
    private bool _settled;

    /// <summary>Текущий кандидат (индекс в списке); -1 — опрос не активен.</summary>
    public int CurrentIndex => _index;

    /// <summary>Начать опрос с первого из count кандидатов.</summary>
    public void Start(int count, long nowTicks)
    {
        _count = count;
        _index = 0;
        _settled = false;
        _silentSinceTicks = nowTicks;
    }

    /// <summary>
    /// Обновить состояние на цикле опроса. Вызывается, пока опрос активен.
    /// </summary>
    public ProbeDecision Update(long nowTicks, bool hasSignal, double probeSeconds)
    {
        if (_index < 0) return ProbeDecision.None;
        if (_settled) return ProbeDecision.Settled;

        if (hasSignal)
        {
            _settled = true;
            return ProbeDecision.Settled;
        }

        if (_silentSinceTicks < 0) _silentSinceTicks = nowTicks;
        double elapsed = Stopwatch.GetElapsedTime(_silentSinceTicks, nowTicks).TotalSeconds;
        if (elapsed < probeSeconds) return ProbeDecision.None;

        if (_index + 1 < _count)
        {
            _index++;
            _silentSinceTicks = nowTicks;
            return ProbeDecision.NextCandidate;
        }
        return ProbeDecision.Exhausted;
    }

    /// <summary>Сбросить опрос (закрытие захвата, смена источника).</summary>
    public void Reset()
    {
        _index = -1;
        _count = 0;
        _settled = false;
        _silentSinceTicks = -1;
    }
}