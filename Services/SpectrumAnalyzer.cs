using System.Buffers.Binary;
using NAudio.Dsp;
using NAudio.Wave;

namespace SoundDock.Services;

/// <summary>
/// Converts incoming PCM frames into real one-sided band powers. The analyzer is
/// owned by one capture callback thread and does not retain capture buffers.
/// </summary>
internal sealed class SpectrumAnalyzer
{
    internal const int BandCount = 44;
    private const double MinFrequency = 35;
    private const double MaxFrequency = 16_000;
    private const double BassMinFrequency = 30;
    private const double BassMaxFrequency = 180;

    private readonly PcmSampleDecoder _decoder;
    private readonly int _channels;
    private readonly int _sampleBytes;
    private readonly int _blockAlign;
    private readonly int _fftSize;
    private readonly int _fftOrder;
    private readonly int _hopSize;
    private readonly float[][] _history;
    private readonly float[] _window;
    private readonly Complex[] _fft;
    private readonly double[] _binPowers;
    private readonly double[] _bandPowers = new double[BandCount];
    private readonly float[] _levels = new float[BandCount];
    private readonly (int First, int Last, double FirstWeight, double LastWeight)[] _bands =
        new (int, int, double, double)[BandCount];
    private readonly (int First, int Last, double FirstWeight, double LastWeight) _bassBand;
    private readonly double _binPowerScale;
    private readonly byte[] _partial;
    private int _partialLength;
    private int _writePosition;
    private int _samplesFilled;
    private int _samplesSinceAnalysis;

    internal SpectrumAnalyzer(WaveFormat format)
    {
        _decoder = new PcmSampleDecoder(format);
        _channels = _decoder.Channels;
        _sampleBytes = _decoder.SampleBytes;
        _blockAlign = _decoder.BlockAlign;

        // Approximately 43 ms window and 11 ms hops at ordinary device rates.
        // Follow the actual device rate so the lowest log bands retain resolution.
        _fftOrder = Math.Clamp((int)Math.Round(Math.Log2(format.SampleRate * .04)), 10, 15);
        _fftSize = 1 << _fftOrder;
        _hopSize = _fftSize / 4;

        _history = new float[_channels][];
        for (int c = 0; c < _channels; c++)
            _history[c] = new float[_fftSize];

        _window = new float[_fftSize];
        double windowSquareSum = 0;
        for (int i = 0; i < _fftSize; i++)
        {
            double w = .5 - .5 * Math.Cos(2 * Math.PI * i / (_fftSize - 1));
            _window[i] = (float)w;
            windowSquareSum += w * w;
        }
        _fft = new Complex[_fftSize];
        _binPowers = new double[_fftSize / 2 + 1];

        // NAudio forward FFT uses 1/N normalization. Multiply by 2 for a one-sided
        // real spectrum, compensate Hann mean-square gain, then channel-average
        // power (not samples) to avoid cancellation of opposite-polarity channels.
        _binPowerScale = 2.0 * _fftSize / (windowSquareSum * _channels);
        _partial = new byte[_blockAlign];

        double binHz = format.SampleRate / (double)_fftSize;
        double nyquist = format.SampleRate / 2.0;
        // A small linear component prevents the first bands sharing a single FFT bin.
        // Leave the ultrasonic tail out of the display; retain all audible bins up to 16 kHz.
        double limit = Math.Min(MaxFrequency, nyquist);
        double offset = Math.Min(100, (limit - MinFrequency) / 10);
        double ratio = (limit + offset) / (MinFrequency + offset);
        double low = MinFrequency;
        for (int b = 0; b < BandCount; b++)
        {
            double high = (MinFrequency + offset) * Math.Pow(ratio, (b + 1.0) / BandCount) - offset;
            _bands[b] = BuildRange(low, high, binHz, nyquist);
            low = high;
        }
        _bassBand = BuildRange(BassMinFrequency, BassMaxFrequency, binHz, nyquist);
    }

    internal ReadOnlySpan<float> Levels => _levels;

    /// <summary>Absolute bass RMS in the 30–180 Hz range, mapped -60 to 0 dBFS onto 0–1.</summary>
    internal float RawBass { get; private set; }

    /// <returns>True when there is a new completed analysis frame.</returns>
    internal bool Process(ReadOnlySpan<byte> bytes)
    {
        bool updated = false;

        if (_partialLength != 0)
        {
            int take = Math.Min(bytes.Length, _blockAlign - _partialLength);
            bytes[..take].CopyTo(_partial.AsSpan(_partialLength));
            _partialLength += take;
            bytes = bytes[take..];
            if (_partialLength != _blockAlign)
                return false;

            updated |= AddFrame(_partial);
            _partialLength = 0;
        }

        int offset = 0;
        while (bytes.Length - offset >= _blockAlign)
        {
            updated |= AddFrame(bytes.Slice(offset, _blockAlign));
            offset += _blockAlign;
        }
        if (offset < bytes.Length)
        {
            bytes[offset..].CopyTo(_partial);
            _partialLength = bytes.Length - offset;
        }
        return updated;
    }

    private bool AddFrame(ReadOnlySpan<byte> frame)
    {
        for (int c = 0; c < _channels; c++)
            _history[c][_writePosition] = _decoder.Decode(frame.Slice(c * _sampleBytes, _sampleBytes));
        if (++_writePosition == _fftSize)
            _writePosition = 0;

        if (_samplesFilled < _fftSize)
        {
            if (++_samplesFilled < _fftSize)
                return false;
        }
        else if (++_samplesSinceAnalysis < _hopSize)
        {
            return false;
        }

        _samplesSinceAnalysis = 0;
        Analyze();
        return true;
    }

    private void Analyze()
    {
        Array.Clear(_binPowers);
        for (int channel = 0; channel < _channels; channel++)
        {
            float[] history = _history[channel];
            int pos = _writePosition;
            for (int i = 0; i < _fftSize; i++)
            {
                _fft[i].X = history[pos] * _window[i];
                _fft[i].Y = 0;
                if (++pos == _fftSize)
                    pos = 0;
            }

            FastFourierTransform.FFT(true, _fftOrder, _fft);
            // Skip DC: it is not an audible band and is not bass signal.
            int half = _fftSize / 2;
            for (int i = 1; i < half; i++)
            {
                Complex value = _fft[i];
                _binPowers[i] += (double)value.X * value.X + (double)value.Y * value.Y;
            }
            // Nyquist has no mirrored bin, so its one-sided power is halved.
            _binPowers[half] += ((double)_fft[half].X * _fft[half].X +
                                 (double)_fft[half].Y * _fft[half].Y) * .5;
        }

        for (int b = 0; b < BandCount; b++)
        {
            _bandPowers[b] = ReadPower(_bands[b]) * _binPowerScale;
            // Deliberately leave room at the top even for full-scale signals.
            // Every band has the same absolute scale; there is no per-band AGC.
            // Keep a fixed noise floor and give transients more room than sustained tones.
            // Make quiet cymbals visible without lifting silent bands.
            double position = b / (BandCount - 1.0);
            double tilt = 6 * position + 13 * position * position;
            float level = MapPower(_bandPowers[b], -64 - .65 * tilt, -6 - tilt);
            _levels[b] = level * (.45f + .55f * level);
        }
        RawBass = MapPower(ReadPower(_bassBand) * _binPowerScale, -60, 0);
    }

    private double ReadPower((int First, int Last, double FirstWeight, double LastWeight) range)
    {
        if (range.First > range.Last)
            return 0;
        if (range.First == range.Last)
            return _binPowers[range.First] * range.FirstWeight;

        double sum = _binPowers[range.First] * range.FirstWeight +
                     _binPowers[range.Last] * range.LastWeight;
        for (int i = range.First + 1; i < range.Last; i++)
            sum += _binPowers[i];
        return sum;
    }

    private static (int First, int Last, double FirstWeight, double LastWeight) BuildRange(
        double low, double high, double binHz, double nyquist)
    {
        high = Math.Min(high, nyquist);
        if (low >= high)
            return (1, 0, 0, 0);

        // Account for fractional bin overlap instead of selecting just one bin.
        // This keeps narrow low-frequency bands distinct and avoids duplicate power.
        int maxBin = (int)Math.Round(nyquist / binHz);
        int first = Math.Clamp((int)Math.Floor(low / binHz + .5), 1, maxBin);
        int last = Math.Clamp((int)Math.Ceiling(high / binHz - .5), 1, maxBin);
        if (first > last)
            return (1, 0, 0, 0);

        double Overlap(int bin)
        {
            double binLow = (bin - .5) * binHz;
            double binHigh = Math.Min(nyquist, (bin + .5) * binHz);
            return Math.Clamp((Math.Min(high, binHigh) - Math.Max(low, binLow)) /
                              (binHigh - binLow), 0, 1);
        }

        return (first, last, Overlap(first), Overlap(last));
    }

    private static float MapPower(double power, double floorDb, double topDb)
    {
        if (power <= 0 || !double.IsFinite(power))
            return 0;
        double db = 10 * Math.Log10(power);
        return (float)Math.Clamp((db - floorDb) / (topDb - floorDb), 0, 1);
    }
}


/// <summary>Decoder for complete little-endian WASAPI PCM and IEEE float samples.</summary>
internal readonly struct PcmSampleDecoder
{
    private static readonly Guid PcmSubType = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid FloatSubType = new("00000003-0000-0010-8000-00AA00389B71");
    private readonly bool _floatingPoint;

    internal int Channels { get; }
    internal int SampleBytes { get; }
    internal int BlockAlign { get; }

    internal PcmSampleDecoder(WaveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        Channels = format.Channels;
        SampleBytes = format.BitsPerSample / 8;
        BlockAlign = format.BlockAlign;

        if (Channels <= 0 || format.SampleRate <= 0 ||
            format.BitsPerSample % 8 != 0 || BlockAlign < Channels * SampleBytes)
            throw new NotSupportedException($"Invalid capture format: {format}");

        _floatingPoint = format.Encoding == WaveFormatEncoding.IeeeFloat;
        bool pcm = format.Encoding == WaveFormatEncoding.Pcm;
        if (format is WaveFormatExtensible extensible)
        {
            _floatingPoint = extensible.SubFormat == FloatSubType;
            pcm = extensible.SubFormat == PcmSubType;
        }
        if ((_floatingPoint && SampleBytes is not (4 or 8)) ||
            (pcm && SampleBytes is not (1 or 2 or 3 or 4)) ||
            (!_floatingPoint && !pcm))
            throw new NotSupportedException($"Unsupported capture format: {format}");
    }

    internal float Decode(ReadOnlySpan<byte> sample)
    {
        float value;
        if (_floatingPoint)
        {
            value = SampleBytes == 4
                ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(sample))
                : (float)BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(sample));
        }
        else
        {
            value = SampleBytes switch
            {
                1 => (sample[0] - 128) / 128f,
                2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
                3 => ((sample[0] | sample[1] << 8 | sample[2] << 16) << 8 >> 8) / 8388608f,
                4 => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f,
                _ => 0
            };
        }
        return float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
    }
}
