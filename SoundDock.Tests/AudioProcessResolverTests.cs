using SoundDock.Services;
using Xunit;

namespace SoundDock.Tests;

/// <summary>
/// Контракт порядка кандидатов AudioProcessResolver: AUMID мультипроцессного
/// плеера (Chromium: main/renderer/gpu/audio-service) матчится несколькими
/// процессами; рендерит звук только тот, чья аудиосессия Active.
/// Активные — первыми, дедуп по PID, порядок внутри группы — порядок перечисления.
/// </summary>
public class AudioProcessResolverTests
{
    [Fact]
    public void Активные_сессии_идут_перед_неактивными()
    {
        var ordered = AudioProcessResolver.OrderCandidatePids(new[]
        {
            (Pid: 100u, Active: false),
            (Pid: 200u, Active: true),
            (Pid: 300u, Active: false),
        });
        Assert.Equal(new uint[] { 200, 100, 300 }, ordered);
    }

    [Fact]
    public void Дедуп_по_pid_первое_вхождение_выигрывает()
    {
        var ordered = AudioProcessResolver.OrderCandidatePids(new[]
        {
            (Pid: 100u, Active: false),
            (Pid: 100u, Active: true),
            (Pid: 200u, Active: true),
        });
        Assert.Equal(new uint[] { 100, 200 }, ordered);
    }

    [Fact]
    public void Пустой_список_даёт_пусто()
    {
        Assert.Empty(AudioProcessResolver.OrderCandidatePids(Array.Empty<(uint Pid, bool Active)>()));
    }

    [Fact]
    public void Только_неактивные_сохраняют_порядок()
    {
        var ordered = AudioProcessResolver.OrderCandidatePids(new[]
        {
            (Pid: 7u, Active: false),
            (Pid: 8u, Active: false),
        });
        Assert.Equal(new uint[] { 7, 8 }, ordered);
    }
}