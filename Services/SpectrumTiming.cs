using System.Diagnostics;
using System.Text;

namespace SoundDock.Services;

// Timestamp and duration only. No PCM, track metadata or file I/O.
internal sealed class SpectrumTiming
{
    private readonly record struct Sample(long Time, double Gap, double AudioAge, double Draw);
    private readonly Queue<Sample> _ticks = new(6000);
    private readonly Queue<Sample> _renders = new(6000);
    private long _lastTick, _lastDraw;
    private bool _waiting;
    private const int FreezeMs = 80;

    public void Pause()
    {
        _lastTick = _lastDraw = 0;
        _waiting = false;
    }

    public void Tick(long audio)
    {
        long now = Stopwatch.GetTimestamp();
        double age = audio == 0 ? -1 : Math.Max(0, Stopwatch.GetElapsedTime(audio, now).TotalMilliseconds);
        Append(_ticks, now, ref _lastTick, age, 0);
    }

    public void Requested() => _waiting = true;

    public void Idle()
    {
        if (!_waiting) _lastDraw = 0;
    }

    public void Rendered(long start)
    {
        long now = Stopwatch.GetTimestamp();
        // A static spectrum during silence does not require continuous repaints.
        if (_waiting) Append(_renders, now, ref _lastDraw, 0, Stopwatch.GetElapsedTime(start, now).TotalMilliseconds);
        _waiting = false;
    }

    private static void Append(Queue<Sample> samples, long now, ref long previous, double age, double cost)
    {
        double gap = previous == 0 ? 0 : Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds;
        previous = now;
        samples.Enqueue(new Sample(now, gap, age, cost));
        Trim(samples, now);
    }

    private static void Trim(Queue<Sample> samples, long now)
    {
        while (samples.TryPeek(out var first) && Stopwatch.GetElapsedTime(first.Time, now).TotalSeconds > 60)
            samples.Dequeue();
    }

    public string Report(int fps, SpectrumPriority priority)
    {
        long now = Stopwatch.GetTimestamp();
        Trim(_ticks, now);
        Trim(_renders, now);
        var text = new StringBuilder();
        text.AppendLine($"Визуализатор · последние 60 секунд · текущая цель {fps} кадров/с");
        text.AppendLine($"Приоритет обновления: {priority switch { SpectrumPriority.Balanced => "Обычный", SpectrumPriority.High => "Высокий", _ => "Максимальный" }}");
        foreach (var (name, data) in new[] { ("Таймер", _ticks), ("Отрисовка WPF", _renders) })
        {
            var gaps = data.Where(s => s.Gap > 0).Select(s => s.Gap).Order().ToArray();
            if (gaps.Length == 0) { text.AppendLine($"{name}: мало данных"); continue; }
            text.AppendLine($"{name}: {1000 / gaps.Average():F1}/с, p95 {gaps[(int)((gaps.Length - 1) * .95)]:F1} мс, макс. {gaps[^1]:F1} мс, пауз > {FreezeMs} мс: {gaps.Count(g => g > FreezeMs)}");
        }
        text.AppendLine($"Запросов без свежих данных спектра: {_ticks.Count(t => t.AudioAge < 0)} из {_ticks.Count}");
        var ages = _ticks.Where(s => s.AudioAge >= 0).Select(s => s.AudioAge).ToArray();
        text.AppendLine(ages.Length == 0 ? "Нет данных спектра" : $"Возраст спектра при чтении: максимум {ages.Max():F1} мс, старше {FreezeMs} мс: {ages.Count(x => x > FreezeMs)}");
        if (_renders.Count > 0) text.AppendLine($"Подготовка кадра: максимум {_renders.Max(s => s.Draw):F2} мс");
        return text.ToString();
    }
}
