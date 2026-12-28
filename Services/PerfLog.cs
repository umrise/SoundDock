using System.Diagnostics;
using System.IO;
using System.Text;

namespace SoundDock.Services;

// Временная инструментация диагностики фризов визуализатора (3.0.1).
// Пишет в %TEMP%\SoundDock-perf.log. Удалить после расследования.
internal static class PerfLog
{
    private static readonly long Freq = Stopwatch.Frequency;
    private static readonly StreamWriter Writer = new(
        Path.Combine(Path.GetTempPath(), "SoundDock-perf.log"), false, new UTF8Encoding(false));
    private static readonly object Io = new();
    private static readonly System.Threading.Timer Bg = new(_ => Dump("bg"), null, 5000, 5000);

    private static long _lastPacketEnd;
    private static long _lastRenderEnd;
    private static long _lastDumpTicks;
    private static int _packets;
    private static int _renders;
    private static int _ticks;
    private static int _mediaCalls;
    private static volatile bool _visible;
    private static long _maxPacketGapMs;
    private static long _maxProcessMs;
    private static long _maxGetBandsMs;
    private static long _maxStaleMs;
    private static long _maxTickMs;
    private static long _maxUiGapMs;
    private static long _maxDrawMs;
    private static long _maxMediaMs;
    private static int _zeroFrames;
    private static int _staleZeroFrames;
    private static long _lastZeroEventMs;
    private static double _lastPeak; // v4: амплитуда последнего непустого пакета (0 = тишина).
    private static double _maxPeak;

    // Пакет захвата: start — вход колбэка, end — после анализа и копирования снапшота.
    // peak — максимальная амплитуда полосы за пакет (v4: отличает «пакеты есть, звук тихий» от мёртвого захвата).
    public static void Packet(long start, long end, double peak = 0)
    {
        long gapMs = _lastPacketEnd == 0 ? 0 : (start - _lastPacketEnd) * 1000 / Freq;
        long procMs = (end - start) * 1000 / Freq;
        _lastPacketEnd = end;
        _packets++;
        _lastPeak = peak;
        if (peak > _maxPeak) _maxPeak = peak;
        if (gapMs > _maxPacketGapMs) _maxPacketGapMs = gapMs;
        if (procMs > _maxProcessMs) _maxProcessMs = procMs;
        if (gapMs > 150) Event($"packet gap {gapMs}ms");
        if (_packets % 3000 == 0) Dump("auto");
    }

    // GetBands на UI-потоке: staleness — насколько данные пакета устарели к моменту тика.
    // zero/reason — вернулся ли пустой спектр и почему (stale/tiшина/нет захвата).
    public static void GetBands(long start, long end, bool enabled, bool zero, string reason)
    {
        long workMs = (end - start) * 1000 / Freq;
        long staleMs = _lastPacketEnd == 0 ? 0 : (start - _lastPacketEnd) * 1000 / Freq;
        if (workMs > _maxGetBandsMs) _maxGetBandsMs = workMs;
        if (staleMs > _maxStaleMs) _maxStaleMs = staleMs;
        if (enabled && zero)
        {
            _zeroFrames++;
            if (reason.EndsWith("stale", StringComparison.Ordinal)) _staleZeroFrames++;
            long nowMs = Environment.TickCount64;
            if (nowMs - _lastZeroEventMs >= 2000)
            {
                _lastZeroEventMs = nowMs;
                Event($"zero reason={reason} staleMs={staleMs}");
            }
        }
    }

    // Полный тик таймера спектра на UI-потоке.
    public static void Tick(long start, long end)
    {
        long workMs = (end - start) * 1000 / Freq;
        _ticks++;
        if (workMs > _maxTickMs) _maxTickMs = workMs;
    }

    // UpdateMediaPosition на UI-потоке (WinRT SMTC-чтения).
    public static void Media(long start, long end)
    {
        long workMs = (end - start) * 1000 / Freq;
        _mediaCalls++;
        if (workMs > _maxMediaMs) _maxMediaMs = workMs;
    }

    // OnRender: gap — реальный интервал между кадрами отрисовки, draw — стоимость кадра.
    public static void Render(long start, long end)
    {
        long gapMs = _lastRenderEnd == 0 ? 0 : (start - _lastRenderEnd) * 1000 / Freq;
        long drawMs = (end - start) * 1000 / Freq;
        _lastRenderEnd = end;
        _renders++;
        if (gapMs > _maxUiGapMs) _maxUiGapMs = gapMs;
        if (drawMs > _maxDrawMs) _maxDrawMs = drawMs;
    }

    public static void Visible(bool visible) => _visible = visible;

    public static void Dump(string tag)
    {
        long now = Stopwatch.GetTimestamp();
        long sinceMs = _lastDumpTicks == 0 ? 0 : (now - _lastDumpTicks) * 1000 / Freq;
        _lastDumpTicks = now;
        lock (Io)
        {
            Writer.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {tag} vis={(_visible ? 1 : 0)} sinceMs={sinceMs} " +
                $"packets={_packets} renders={_renders} ticks={_ticks} media={_mediaCalls} " +
                $"zeroFrames={_zeroFrames} staleZero={_staleZeroFrames} " +
                $"lastPeak={_lastPeak:F3} maxPeak={_maxPeak:F3} " +
                $"maxPacketGapMs={_maxPacketGapMs} maxProcessMs={_maxProcessMs} " +
                $"maxGetBandsMs={_maxGetBandsMs} maxStaleMs={_maxStaleMs} " +
                $"maxTickMs={_maxTickMs} maxUiGapMs={_maxUiGapMs} maxDrawMs={_maxDrawMs} maxMediaMs={_maxMediaMs}");
            Writer.Flush();
        }
    }

    // Строчка-событие с меткой времени: жизненный цикл захвата, затыки, пустые спектры.
    public static void Event(string text)
    {
        lock (Io)
        {
            Writer.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] event {text}");
            Writer.Flush();
        }
    }
}