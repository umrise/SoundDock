using System.Diagnostics;
using SoundDock.Services;
using Xunit;

namespace SoundDock.Tests;

/// <summary>
/// Контракт SourceSelector: липкий выбор источника спектра.
/// Держим текущий AUMID, пока он в списке и не проигран альтернативой,
/// которая непрерывно играет не меньше SwitchHoldSeconds.
/// Гасит flip-flop SMTC между плеерами (Яндекс <-> Telegram).
/// </summary>
public class SourceSelectorTests
{
    private static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);

    private static SourceCandidate Y(bool playing) => new("ru.yandex.desktop.music", "Yandex", playing);
    private static SourceCandidate Tg(bool playing) => new("Telegram", "Telegram", playing);
    private static SourceCandidate Other(bool playing) => new("Spotify", "Spotify", playing);

    [Fact]
    public void Первый_выбор_берёт_играющую_сессию()
    {
        var selector = new SourceSelector();
        var result = selector.Select(new[] { Y(false), Tg(true) }, Ticks(0));
        Assert.Equal("Telegram", result);
    }

    [Fact]
    public void Никто_не_играет_и_есть_предпочтение_берём_его()
    {
        var selector = new SourceSelector();
        var result = selector.Select(new[] { Y(false), Tg(false) }, Ticks(0), preferredAumid: "ru.yandex.desktop.music");
        Assert.Equal("ru.yandex.desktop.music", result);
    }

    [Fact]
    public void Никто_не_играет_без_предпочтения_берём_первого()
    {
        var selector = new SourceSelector();
        var result = selector.Select(new[] { Y(false), Tg(false) }, Ticks(0));
        Assert.Equal("ru.yandex.desktop.music", result);
    }

    [Fact]
    public void Липкий_играет_остаётся_даже_когда_другой_тоже_играет()
    {
        var selector = new SourceSelector();
        selector.Select(new[] { Y(true), Tg(false) }, Ticks(0));
        // Событие SMTC: Telegram тоже играет — Яндекс не отдаём.
        var result = selector.Select(new[] { Y(true), Tg(true) }, Ticks(5));
        Assert.Equal("ru.yandex.desktop.music", result);
    }

    [Fact]
    public void Липкий_на_паузе_молчаливый_челлендж_не_отбирает_источник()
    {
        var selector = new SourceSelector();
        selector.Select(new[] { Y(true), Tg(false) }, Ticks(0));
        // Яндекс на паузе, Telegram заиграл всего 2 с (< hold) — держим Яндекс.
        var result = selector.Select(new[] { Y(false), Tg(true) }, Ticks(2));
        Assert.Equal("ru.yandex.desktop.music", result);
    }

    [Fact]
    public void Липкий_на_паузе_устойчивый_челлендж_отбирает_источник()
    {
        var selector = new SourceSelector();
        selector.Select(new[] { Y(true), Tg(false) }, Ticks(0));
        // Telegram непрерывно играет с t=0; на t=5 с удержание пройдено.
        selector.Select(new[] { Y(false), Tg(true) }, Ticks(1));
        var result = selector.Select(new[] { Y(false), Tg(true) }, Ticks(5));
        Assert.Equal("Telegram", result);
    }

    [Fact]
    public void Липкий_исчез_переключаемся_на_играющего()
    {
        var selector = new SourceSelector();
        selector.Select(new[] { Y(true), Tg(false) }, Ticks(0));
        var result = selector.Select(new[] { Tg(true) }, Ticks(1));
        Assert.Equal("Telegram", result);
    }

    [Fact]
    public void Липкий_исчез_никто_не_играет_берём_первого()
    {
        var selector = new SourceSelector();
        selector.Select(new[] { Y(true) }, Ticks(0));
        var result = selector.Select(new[] { Tg(false) }, Ticks(1));
        Assert.Equal("Telegram", result);
    }

    [Fact]
    public void Смена_челленджа_сбрасывает_отсчёт_удержания()
    {
        var selector = new SourceSelector();
        selector.Select(new[] { Y(true) }, Ticks(0));
        // Telegram играет 2.5 с, потом переключается внимание на Spotify.
        selector.Select(new[] { Y(false), Tg(true) }, Ticks(1));
        selector.Select(new[] { Y(false), Other(true) }, Ticks(2.5));
        // Spotify играет только что — уhold не пройден, держим Яндекс.
        var result = selector.Select(new[] { Y(false), Other(true) }, Ticks(3));
        Assert.Equal("ru.yandex.desktop.music", result);
        // Spotify держится 5+ с — отбирает.
        result = selector.Select(new[] { Y(false), Other(true) }, Ticks(8));
        Assert.Equal("Spotify", result);
    }

    [Fact]
    public void Пустой_список_сбрасывает_липкость()
    {
        var selector = new SourceSelector();
        selector.Select(new[] { Y(true) }, Ticks(0));
        var result = selector.Select(Array.Empty<SourceCandidate>(), Ticks(1));
        Assert.Null(result);
        // После возврата Яндекса он снова выбирается как единственный.
        result = selector.Select(new[] { Y(false) }, Ticks(2));
        Assert.Equal("ru.yandex.desktop.music", result);
    }

    [Fact]
    public void Ручной_выбор_закрепляется_и_переживает_челлендж()
    {
        var selector = new SourceSelector();
        selector.Select(new[] { Y(true), Tg(false) }, Ticks(0));
        // Пользователь вручную выбрал Telegram.
        selector.SetSticky("Telegram");
        selector.Select(new[] { Y(true), Tg(false) }, Ticks(0));
        // Яндекс непрерывно играет 10 с — удержание пройдено, челлендж побеждает.
        var result = selector.Select(new[] { Y(true), Tg(false) }, Ticks(10));
        Assert.Equal("ru.yandex.desktop.music", result);
    }
}