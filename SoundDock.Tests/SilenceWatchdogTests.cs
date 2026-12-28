using System.Diagnostics;
using SoundDock.Services;
using Xunit;

namespace SoundDock.Tests;

/// <summary>
/// Контракт SilenceWatchdog: детект «пакеты идут, но на выходе тишина».
/// Ровно это состояние = замерший спектр: захват привязан к процессу, который
/// не воспроизводит звук (flip-flop SMTC или мультипроцессный резолв не в тот PID).
/// </summary>
public class SilenceWatchdogTests
{
    private static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);

    [Fact]
    public void До_тишины_порог_не_пройден()
    {
        var watchdog = new SilenceWatchdog();
        watchdog.Update(Ticks(0), packetsFresh: true, hasSignal: true);
        Assert.False(watchdog.SilenceExceeded(Ticks(1), 6.0));
    }

    [Fact]
    public void Тишина_меньше_порога_не_срабатывает()
    {
        var watchdog = new SilenceWatchdog();
        watchdog.Update(Ticks(0), packetsFresh: true, hasSignal: false);
        watchdog.Update(Ticks(5), packetsFresh: true, hasSignal: false);
        Assert.False(watchdog.SilenceExceeded(Ticks(5), 6.0));
    }

    [Fact]
    public void Длительная_тишина_проходит_порог()
    {
        var watchdog = new SilenceWatchdog();
        watchdog.Update(Ticks(0), packetsFresh: true, hasSignal: false);
        watchdog.Update(Ticks(7), packetsFresh: true, hasSignal: false);
        Assert.True(watchdog.SilenceExceeded(Ticks(7), 6.0));
    }

    [Fact]
    public void Появление_сигнала_сбрасывает_отсчёт()
    {
        var watchdog = new SilenceWatchdog();
        watchdog.Update(Ticks(0), packetsFresh: true, hasSignal: false);
        watchdog.Update(Ticks(7), packetsFresh: true, hasSignal: true);
        Assert.False(watchdog.SilenceExceeded(Ticks(7), 6.0));
        // Снова тишина — отсчёт начинается заново.
        watchdog.Update(Ticks(8), packetsFresh: true, hasSignal: false);
        Assert.False(watchdog.SilenceExceeded(Ticks(9), 6.0));
        Assert.True(watchdog.SilenceExceeded(Ticks(15), 6.0));
    }

    [Fact]
    public void Пакеты_старые_тишина_не_считается()
    {
        // Пакеты не приходят совсем — это другой отказ (захват встал),
        // watchdog по тишине не срабатывает.
        var watchdog = new SilenceWatchdog();
        watchdog.Update(Ticks(0), packetsFresh: false, hasSignal: false);
        watchdog.Update(Ticks(10), packetsFresh: false, hasSignal: false);
        Assert.False(watchdog.SilenceExceeded(Ticks(10), 6.0));
    }

    [Fact]
    public void Нет_захвата_тишина_не_считается()
    {
        var watchdog = new SilenceWatchdog();
        Assert.False(watchdog.SilenceExceeded(Ticks(10), 6.0));
    }

    [Fact]
    public void Reset_обнуляет_отсчёт()
    {
        var watchdog = new SilenceWatchdog();
        watchdog.Update(Ticks(0), packetsFresh: true, hasSignal: false);
        watchdog.Update(Ticks(7), packetsFresh: true, hasSignal: false);
        Assert.True(watchdog.SilenceExceeded(Ticks(7), 6.0));
        watchdog.Reset();
        Assert.False(watchdog.SilenceExceeded(Ticks(7), 6.0));
    }
}