using NAudio.Wave;

namespace Egoist.Voice.Services;

// Противофазная копия микрофона гасит голос при сложении. Решение принимаем
// на фиксированных окнах 40 мс независимо от размера чтения ресемплера.
internal sealed class StereoSpeechReader(ISampleProvider source) : ISampleProvider
{
    private readonly float[] _block = new float[2 * Math.Max(1, source.WaveFormat.SampleRate / 25)];
    private int _offset;
    private int _frames;
    private float? _previousMix;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

    public int Read(float[] buffer, int offset, int count)
    {
        var written = 0;
        while (written < count)
        {
            if (_offset == _frames && !ReadBlock()) break;
            int take = Math.Min(count - written, _frames - _offset);
            _block.AsSpan(_offset, take).CopyTo(buffer.AsSpan(offset + written, take));
            _offset += take;
            written += take;
        }
        return written;
    }

    private bool ReadBlock()
    {
        int filled = 0;
        while (filled < _block.Length)
        {
            int n = source.Read(_block, filled, _block.Length - filled);
            if (n == 0) break;
            filled += n;
        }
        _offset = 0;
        _frames = filled / 2;
        if (_frames == 0) return false;
        double mid = 0, side = 0;
        for (int i = 0; i < _frames; i++)
        {
            float l = _block[2 * i], r = _block[2 * i + 1];
            mid += (l + r) * (l + r);
            side += (l - r) * (l - r);
        }
        // Разность берём только при подавлении суммы более чем на 20 дБ.
        // Обычное стерео, тишина и разговор с разными голосами сохраняют прежний микс.
        float mix = side > 100 * mid ? -1f : 1f;
        float previous = _previousMix ?? mix;
        var fade = previous == mix ? 0 : Math.Min(_frames, Math.Max(1, WaveFormat.SampleRate / 200));
        for (int i = 0; i < _frames; i++)
        {
            float l = _block[2 * i], r = _block[2 * i + 1];
            // Плавный переход 5 мс при смене полярности, без скачка на границе блока.
            var gain = i < fade ? previous + (mix - previous) * (i + 1) / fade : mix;
            _block[i] = (l + r * gain) * 0.5f;
        }
        if (mid + side > 0) _previousMix = mix;
        return true;
    }
}
