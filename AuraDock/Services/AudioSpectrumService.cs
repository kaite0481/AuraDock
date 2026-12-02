using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace AuraDock.Services;

/// <summary>
/// 全局共享音频频谱服务：WASAPI Loopback 捕获 → 去直流 → RMS/Peak 噪声门 → Hann 窗 FFT
/// → 对数频段（带线性插值）→ dBFS 固定参考映射 → 快起慢落平滑。
/// 两个音频条共用同一份数据；全部关闭时停止采集，0 占用。
/// </summary>
public sealed class AudioSpectrumService : IDisposable
{
    public const int BandCount = 64;
    public const int FftSize = 2048;

    private const float Attack = 0.55f;
    private const float ReleaseK = 0.22f;

    /// <summary>硬静音门限：低于此值整帧判为静音（-62 dBFS 左右）。</summary>
    private const float SilenceRms = 0.0008f;
    private const float SilencePeak = 0.002f;

    /// <summary>渲染死区：小于此值直接归零，杜绝 1px 微颤。</summary>
    private const float SnapToZero = 0.012f;

    private const double FreqMin = 55.0;    // 跳过直流与主瓣泄漏
    private const double FreqMax = 14000.0;
    private const double DbFloor = -52.0;   // 映射下限
    private const double DbCeil = -8.0;     // 映射上限

    public static AudioSpectrumService Instance { get; } = new();

    private readonly object _gate = new();
    private readonly float[] _ring = new float[8192];
    private int _ringPos;
    private int _ringCount;
    private long _lastDataTicks;

    private readonly float[] _targets = new float[BandCount];
    private readonly float[] _values = new float[BandCount];
    private readonly float[] _re = new float[FftSize];
    private readonly float[] _im = new float[FftSize];
    private readonly float[] _window = new float[FftSize];

    private WasapiLoopbackCapture? _capture;
    private MMDevice? _device;
    private MMDeviceEnumerator? _enumerator;
    private DeviceNotificationClient? _notify;
    private DispatcherTimer? _timer;
    private int _sampleRate = 48000;
    private bool _active;
    private bool _restarting;

    /// <summary>每帧（约 60fps）触发，UI 线程。</summary>
    public event Action? Frame;

    public float[] Values => _values;
    public bool HasSignal { get; private set; }
    public bool IsCapturing => _capture != null;

    /// <summary>最近一帧是否被噪声门判定为静音（调试/自检用）。</summary>
    public bool LastFrameSilent { get; private set; } = true;

    private AudioSpectrumService()
    {
        for (int i = 0; i < FftSize; i++)
            _window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1)));
    }

    #region 启停控制（幂等）

    /// <summary>幂等开关音频采集：重复调用 SetActive(true) 不会叠加计数，彻底杜绝关闭组件后采集不停止的问题。</summary>
    public void SetActive(bool active)
    {
        lock (_gate)
        {
            if (_active == active) return;
            _active = active;
            if (active) StartCapture();
            else StopCapture();
        }
    }

    public void Acquire() => SetActive(true);
    public void Release() => SetActive(false);

    #endregion

    #region 采集

    private void StartCapture()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(StartCapture));
            return;
        }

        if (!_active || _capture != null || _restarting) return;

        try
        {
            _enumerator ??= new MMDeviceEnumerator();
            var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _device = device;
            _sampleRate = device.AudioClient.MixFormat.SampleRate;

            _capture = new WasapiLoopbackCapture(device);
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
            _capture.StartRecording();

            _notify ??= new DeviceNotificationClient(ScheduleRestart);
            _enumerator.RegisterEndpointNotificationCallback(_notify);
        }
        catch
        {
            CleanupCapture();
            ScheduleRetry();
        }

        EnsureTimer();
    }

    private void StopCapture()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(StopCapture));
            return;
        }

        CleanupCapture();
        _timer?.Stop();
        lock (_gate)
        {
            _ringPos = 0;
            _ringCount = 0;
            _lastDataTicks = 0;
        }
        for (int i = 0; i < BandCount; i++)
        {
            _targets[i] = 0;
            _values[i] = 0;
        }
        HasSignal = false;
        LastFrameSilent = true;
        Frame?.Invoke();
    }

    private void CleanupCapture()
    {
        var cap = _capture;
        _capture = null;
        if (cap != null)
        {
            try { cap.DataAvailable -= OnDataAvailable; } catch { }
            try { cap.RecordingStopped -= OnRecordingStopped; } catch { }
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }

        var dev = _device;
        _device = null;
        if (dev != null)
        {
            try { dev.Dispose(); } catch { }
        }

        if (_enumerator != null && _notify != null)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(_notify); } catch { }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (_active) ScheduleRestart();
    }

    /// <summary>
    /// 只取前两个声道（L/R）求平均，过滤 NaN/Inf，避免 6/8 声道声卡的空声道与 LFE 混入垃圾。
    /// </summary>
    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var cap = _capture;
        if (cap == null || e.BytesRecorded <= 0) return;

        var format = cap.WaveFormat;
        int channels = Math.Max(1, format.Channels);
        int bps = format.BitsPerSample / 8;
        if (bps <= 0) return;

        lock (_gate)
        {
            double energy = 0;
            int counted = 0;

            if (format.Encoding == WaveFormatEncoding.IeeeFloat && bps == 4)
            {
                int frames = e.BytesRecorded / (4 * channels);
                for (int f = 0; f < frames; f++)
                {
                    int baseIdx = f * channels * 4;
                    float sum = 0;
                    int used = 0;
                    for (int c = 0; c < channels && c < 2; c++)
                    {
                        float s = BitConverter.ToSingle(e.Buffer, baseIdx + c * 4);
                        if (float.IsNaN(s) || float.IsInfinity(s)) continue;
                        sum += s;
                        used++;
                    }
                    if (used == 0) continue;
                    var mono = sum / used;
                    PushSample(mono);
                    energy += mono * mono;
                    counted++;
                }
            }
            else if (format.Encoding == WaveFormatEncoding.Pcm && bps == 2)
            {
                int frames = e.BytesRecorded / (2 * channels);
                for (int f = 0; f < frames; f++)
                {
                    int baseIdx = f * channels * 2;
                    float sum = 0;
                    int used = 0;
                    for (int c = 0; c < channels && c < 2; c++)
                    {
                        sum += BitConverter.ToInt16(e.Buffer, baseIdx + c * 2) / 32768f;
                        used++;
                    }
                    if (used == 0) continue;
                    var mono = sum / used;
                    PushSample(mono);
                    energy += mono * mono;
                    counted++;
                }
            }

            // 静音包也算“有数据”，必须按能量判断，否则会一直跑 FFT
            if (counted > 0 && Math.Sqrt(energy / counted) > SilenceRms)
                _lastDataTicks = Stopwatch.GetTimestamp();
        }
    }

    private void PushSample(float v)
    {
        _ring[_ringPos] = v;
        _ringPos = (_ringPos + 1) & (_ring.Length - 1);
        if (_ringCount < _ring.Length) _ringCount++;
    }

    #endregion

    #region 渲染循环

    private void EnsureTimer()
    {
        if (_timer == null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += (_, _) => Tick();
        }
        if (!_timer.IsEnabled) _timer.Start();
    }

    private void Tick()
    {
        bool noData;
        lock (_gate)
        {
            noData = _ringCount < FftSize ||
                     (Stopwatch.GetTimestamp() - _lastDataTicks) * 1000.0 / Stopwatch.Frequency > 80;
        }

        if (noData)
        {
            LastFrameSilent = true;
            for (int i = 0; i < BandCount; i++) _targets[i] = 0;
        }
        else
        {
            ComputeSpectrum();
        }

        for (int i = 0; i < BandCount; i++)
        {
            var target = _targets[i];
            var cur = _values[i];
            var k = target > cur ? Attack : ReleaseK;
            cur += (target - cur) * k;
            if (cur < SnapToZero) cur = 0;
            _values[i] = cur;
        }

        bool signal = false;
        for (int i = 0; i < BandCount; i++)
        {
            if (_values[i] > 0.02f) { signal = true; break; }
        }
        HasSignal = signal;

        Frame?.Invoke();

        if (_timer != null)
        {
            var want = signal ? TimeSpan.FromMilliseconds(16) : TimeSpan.FromMilliseconds(66);
            if (_timer.Interval != want) _timer.Interval = want;
        }
    }

    /// <summary>取窗口 → 去直流 → 门限判定 → FFT → 对数频段。</summary>
    private void ComputeSpectrum()
    {
        lock (_gate)
        {
            if (_ringCount < FftSize) return;
            for (int i = 0; i < FftSize; i++)
            {
                int idx = (_ringPos - FftSize + i + _ring.Length * 2) % _ring.Length;
                _re[i] = _ring[idx];
            }
        }

        // 1) 去直流偏置（声卡/音效驱动静音时的 DC offset 会全部泄漏到低频）
        double mean = 0;
        for (int i = 0; i < FftSize; i++) mean += _re[i];
        mean /= FftSize;

        double energy = 0, peakAbs = 0;
        for (int i = 0; i < FftSize; i++)
        {
            double v = _re[i] - mean;
            _re[i] = (float)v;
            energy += v * v;
            if (Math.Abs(v) > peakAbs) peakAbs = Math.Abs(v);
        }

        double rms = Math.Sqrt(energy / FftSize);

        // 2) 硬静音门限：直接清零，不跑 FFT
        if (rms < SilenceRms && peakAbs < SilencePeak)
        {
            LastFrameSilent = true;
            for (int i = 0; i < BandCount; i++) _targets[i] = 0;
            return;
        }
        LastFrameSilent = false;

        // 3) 加窗 + FFT
        for (int i = 0; i < FftSize; i++)
        {
            _im[i] = 0;
            _re[i] *= _window[i];
        }
        Fft(_re, _im);

        double binHz = _sampleRate / (double)FftSize;
        double ratio = FreqMax / FreqMin;
        int maxBin = FftSize / 2 - 2;

        for (int i = 0; i < BandCount; i++)
        {
            double f0 = FreqMin * Math.Pow(ratio, i / (double)BandCount);
            double f1 = FreqMin * Math.Pow(ratio, (i + 1) / (double)BandCount);

            double b0 = Math.Max(2.0, f0 / binHz);   // 跳过 bin0(直流) 与 bin1(主瓣泄漏)
            double b1 = Math.Max(b0 + 1.0, f1 / binHz);

            float mag;
            if (b1 - b0 < 1.0)
            {
                // 窄带（低频段）：在几何中心频率处线性插值，避免多根柱子共用一个 bin 形成平顶块
                double fc = Math.Sqrt(f0 * f1) / binHz;
                int i0 = (int)Math.Floor(fc);
                int i1 = i0 + 1;
                if (i0 < 2) { i0 = 2; i1 = 3; }
                double frac = Math.Clamp(fc - i0, 0, 1);
                i0 = Math.Min(i0, maxBin);
                i1 = Math.Min(i1, maxBin);
                mag = (float)(Magnitude(i0) * (1 - frac) + Magnitude(i1) * frac);
            }
            else
            {
                int a = Math.Clamp((int)Math.Round(b0), 2, maxBin);
                int b = Math.Clamp((int)Math.Round(b1), a, maxBin);
                float peak = 0;
                for (int k = a; k <= b; k++)
                {
                    float m = Magnitude(k);
                    if (m > peak) peak = m;
                }
                mag = peak;
            }

            // Hann 窗相干增益 0.5 → 幅值 = 4*|X|/N，满量程正弦 ≈ 1.0
            float amplitude = 4f * mag / FftSize;
            float db = 20f * MathF.Log10(amplitude + 1e-9f);
            float v = (float)((db - DbFloor) / (DbCeil - DbFloor));
            v = Math.Clamp(v, 0f, 1f);

            // 高频轻微补偿
            float tilt = 1f + 0.35f * (i / (float)(BandCount - 1));
            v = Math.Clamp(v * tilt, 0f, 1f);

            _targets[i] = v;
        }
    }

    private float Magnitude(int bin)
    {
        if (bin < 0 || bin >= FftSize / 2) return 0;
        return MathF.Sqrt(_re[bin] * _re[bin] + _im[bin] * _im[bin]);
    }

    private static void Fft(float[] re, float[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            float wRe = (float)Math.Cos(ang);
            float wIm = (float)Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                float curRe = 1, curIm = 0;
                for (int j = 0; j < half; j++)
                {
                    int a = i + j, b = i + j + half;
                    float tRe = re[b] * curRe - im[b] * curIm;
                    float tIm = re[b] * curIm + im[b] * curRe;
                    re[b] = re[a] - tRe;
                    im[b] = im[a] - tIm;
                    re[a] += tRe;
                    im[a] += tIm;
                    float nRe = curRe * wRe - curIm * wIm;
                    curIm = curRe * wIm + curIm * wRe;
                    curRe = nRe;
                }
            }
        }
    }

    #endregion

    #region 设备热切换

    private void ScheduleRestart()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.BeginInvoke(new Action(async () =>
        {
            if (_restarting || !_active) return;
            _restarting = true;
            try
            {
                CleanupCapture();
                await Task.Delay(320);
                if (_active) StartCapture();
            }
            finally
            {
                _restarting = false;
            }
        }));
    }

    private void ScheduleRetry()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.BeginInvoke(new Action(async () =>
        {
            await Task.Delay(3000);
            if (_active && _capture == null) StartCapture();
        }));
    }

    private sealed class DeviceNotificationClient : IMMNotificationClient
    {
        private readonly Action _onChanged;
        public DeviceNotificationClient(Action onChanged) => _onChanged = onChanged;

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia) _onChanged();
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    #endregion

    public void Dispose()
    {
        _active = false;
        CleanupCapture();
        _timer?.Stop();
        try { _enumerator?.Dispose(); } catch { }
        _enumerator = null;
    }
}
