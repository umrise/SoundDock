using System.Diagnostics;
using SoundDock.Services;
using Xunit;

namespace SoundDock.Tests;

/// <summary>
/// Контракт ProcessProbe: опрос кандидатов процесса-источника.
/// Мультипроцессный плеер (Chromium: main/renderer/gpu/audio-service) —
/// резолв по AUMID даёт список процессов; настоящий рендерер звука
/// определяется только пробой: захват жив, но сигнал идёт не от всех.
/// </summary>
public class ProcessProbeTests
{
    private static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);

    [Fact]
    public void Старт_в_окне_пробы_решения_нет()
    {
        var probe = new ProcessProbe();
        probe.Start(3, Ticks(0));
        Assert.Equal(0, probe.CurrentIndex);
        Assert.Equal(ProbeDecision.None, probe.Update(Ticks(1), hasSignal: false, probeSeconds: 2.0));
    }

    [Fact]
    public void Сигнал_означает_оседание()
    {
        var probe = new ProcessProbe();
        probe.Start(3, Ticks(0));
        Assert.Equal(ProbeDecision.Settled, probe.Update(Ticks(1), hasSignal: true, probeSeconds: 2.0));
    }

    [Fact]
    public void Тишина_меньше_окна_ждём_дальше()
    {
        var probe = new ProcessProbe();
        probe.Start(3, Ticks(0));
        Assert.Equal(ProbeDecision.None, probe.Update(Ticks(1.5), hasSignal: false, probeSeconds: 2.0));
    }

    [Fact]
    public void Тишина_меньше_окна_переходит_к_следующему_кандидату()
    {
        var probe = new ProcessProbe();
        probe.Start(3, Ticks(0));
        Assert.Equal(ProbeDecision.NextCandidate, probe.Update(Ticks(2), hasSignal: false, probeSeconds: 2.0));
        Assert.Equal(1, probe.CurrentIndex);
        // Отсчёт следующего кандидата начинается заново.
        Assert.Equal(ProbeDecision.None, probe.Update(Ticks(3), hasSignal: false, probeSeconds: 2.0));
        Assert.Equal(ProbeDecision.NextCandidate, probe.Update(Ticks(4), hasSignal: false, probeSeconds: 2.0));
        Assert.Equal(2, probe.CurrentIndex);
    }

    [Fact]
    public void Последний_кандидат_молчит_источник_исчерпан()
    {
        var probe = new ProcessProbe();
        probe.Start(1, Ticks(0));
        Assert.Equal(ProbeDecision.Exhausted, probe.Update(Ticks(2), hasSignal: false, probeSeconds: 2.0));
    }

    [Fact]
    public void Осевший_проб_больше_не_менится()
    {
        var probe = new ProcessProbe();
        probe.Start(3, Ticks(0));
        Assert.Equal(ProbeDecision.Settled, probe.Update(Ticks(1), hasSignal: true, probeSeconds: 2.0));
        Assert.Equal(ProbeDecision.Settled, probe.Update(Ticks(5), hasSignal: true, probeSeconds: 2.0));
        Assert.Equal(ProbeDecision.Settled, probe.Update(Ticks(10), hasSignal: false, probeSeconds: 2.0));
    }

    [Fact]
    public void Reset_возвращает_в_исходное_состояние()
    {
        var probe = new ProcessProbe();
        probe.Start(3, Ticks(0));
        probe.Update(Ticks(2), hasSignal: false, probeSeconds: 2.0);
        probe.Reset();
        Assert.Equal(-1, probe.CurrentIndex);
        Assert.Equal(ProbeDecision.None, probe.Update(Ticks(2), hasSignal: false, probeSeconds: 2.0));
    }
}