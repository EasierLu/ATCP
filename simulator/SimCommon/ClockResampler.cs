namespace SimCommon;

/// <summary>
/// 两端采样晶振存在固定频差时的连续重采样器。用整数相位保持任意分块下的采样数和输出完全一致。
/// 此处使用独立的 32 点插值器，与原生接收器的符号内校正算法分开。
/// </summary>
internal sealed class ClockResampler
{
    private const int Taps = 32;
    private const int Phases = 2048;
    private static readonly float[] Coefficients = BuildTable();
    private readonly int _source, _destination;
    private long _phase;
    private float[] _history = new float[Taps - 1];
    private float[] _output = [];

    // 频率只取比值。上位机用 1_000_000，下位机用 1_000_000 + ppm。
    public ClockResampler(int source, int destination)
    {
        _source = source;
        _destination = destination;
    }

    private static float[] BuildTable()
    {
        var table = new float[(Phases + 1) * Taps];
        for (int phase = 0; phase <= Phases; phase++)
        {
            double sum = 0;
            for (int j = 0; j < Taps; j++)
            {
                double x = Math.PI * (j - (Taps / 2 - 1) - (double)phase / Phases);
                double window = x / (Taps / 2);
                double c = x == 0 ? 1 : Math.Sin(x) * Math.Sin(window) / (x * window);
                table[phase * Taps + j] = (float)c;
                sum += c;
            }
            for (int j = 0; j < Taps; j++) table[phase * Taps + j] /= (float)sum;
        }
        return table;
    }

    public int InputCapacity(int free) => (int)((free * (long)_source + _phase) / _destination);

    public float[] Process(float[] samples, int n, out int written)
    {
        // 滤波中心延迟 16 个输入采样，每个输出仅依赖已收到的采样。
        int size = checked(n + Taps - 1);
        if (_history.Length < size) Array.Resize(ref _history, size);
        Array.Copy(samples, 0, _history, Taps - 1, n);
        long end = (long)n * _destination;
        int capacity = checked((int)((end + _source - 1) / _source));
        if (_output.Length < capacity) _output = new float[capacity];
        written = 0;
        for (; _phase < end; _phase += _source)
        {
            int k = (int)(_phase / _destination);
            int phase = (int)(((_phase % _destination) * Phases + _destination / 2) / _destination);
            double y = 0;
            for (int j = 0; j < Taps; j++)
                y += _history[k + j] * Coefficients[phase * Taps + j];
            _output[written++] = (float)y;
        }
        _phase -= end;
        Array.Copy(_history, n, _history, 0, Taps - 1);
        return _output;
    }
}
