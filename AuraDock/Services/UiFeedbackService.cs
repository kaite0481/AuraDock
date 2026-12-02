using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AuraDock.Services;

/// <summary>
/// 仿 iOS Taptic / 系统交互的轻量程序化触感音效引擎。
/// 启动时在内存中合成极短（7~22ms）柔和 PCM WAV 并固定到非托管内存，
/// 通过 Win32 PlaySound(SND_MEMORY | SND_ASYNC) 实现 <1ms 零延迟播放，无外置音频文件、无额外线程开销。
/// </summary>
public static class UiFeedbackService
{
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;
    private const int SampleRate = 44100;

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    private static readonly object InitGate = new();
    private static bool _initialized;

    private static IntPtr _wavSwitchOn;
    private static IntPtr _wavSwitchOff;
    private static IntPtr _wavTap;
    private static IntPtr _wavExpand;
    private static IntPtr _wavCollapse;
    private static IntPtr _wavTick;
    private static IntPtr _wavDockClick;
    private static IntPtr _wavSparkle;

    private static long _lastTickStamp;
    private static readonly long MinTickInterval = Stopwatch.Frequency * 48 / 1000; // 48ms 节流

    private static bool Enabled => App.Current?.Config?.SoundFeedback ?? true;

    public static void PlaySwitch(bool on)
    {
        if (!Enabled) return;
        EnsureInitialized();
        PlayBuffer(on ? _wavSwitchOn : _wavSwitchOff);
    }

    public static void PlayTap()
    {
        if (!Enabled) return;
        EnsureInitialized();
        PlayBuffer(_wavTap);
    }

    public static void PlayExpand(bool expanded)
    {
        if (!Enabled) return;
        EnsureInitialized();
        PlayBuffer(expanded ? _wavExpand : _wavCollapse);
    }

    /// <summary>滑块拖动刻度微响（自带 48ms 节流，呈现 iOS 滚轮轻脆触感）。</summary>
    public static void PlayTick()
    {
        if (!Enabled) return;
        long now = Stopwatch.GetTimestamp();
        if (now - _lastTickStamp < MinTickInterval) return;
        _lastTickStamp = now;

        EnsureInitialized();
        PlayBuffer(_wavTick);
    }

    public static void PlayDockClick()
    {
        if (!Enabled) return;
        EnsureInitialized();
        PlayBuffer(_wavDockClick);
    }

    /// <summary>轻柔愉悦的仿 iOS 双音气泡微鸣（用于戳小宠物 / 投喂打气反馈）。</summary>
    public static void PlaySparkle()
    {
        if (!Enabled) return;
        EnsureInitialized();
        PlayBuffer(_wavSparkle);
    }

    public static void Dispose()
    {
        lock (InitGate)
        {
            if (!_initialized) return;
            try { PlaySound(IntPtr.Zero, IntPtr.Zero, 0); } catch { }
            Free(ref _wavSwitchOn);
            Free(ref _wavSwitchOff);
            Free(ref _wavTap);
            Free(ref _wavExpand);
            Free(ref _wavCollapse);
            Free(ref _wavTick);
            Free(ref _wavDockClick);
            Free(ref _wavSparkle);
            _initialized = false;
        }
    }

    private static void Free(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(ptr);
            ptr = IntPtr.Zero;
        }
    }

    private static void PlayBuffer(IntPtr wavPtr)
    {
        if (wavPtr == IntPtr.Zero) return;
        try
        {
            PlaySound(wavPtr, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        }
        catch { }
    }

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (InitGate)
        {
            if (_initialized) return;

            // iOS 开关开启：轻脆柔和的上升双击感（22ms）
            _wavSwitchOn = PinWav(SynthesizeSwitch(on: true));
            // iOS 开关关闭：略低沉收束的轻叩感（22ms）
            _wavSwitchOff = PinWav(SynthesizeSwitch(on: false));
            // iOS 按钮/胶囊/分段轻触：干净细腻的微叩（14ms）
            _wavTap = PinWav(SynthesizeTap(fStart: 660, fEnd: 480, snapFreq: 2500, ms: 14, gain: 0.28));
            // 抽屉展开 / 收起：柔和空气感微音（16ms）
            _wavExpand = PinWav(SynthesizeTap(fStart: 580, fEnd: 880, snapFreq: 2100, ms: 16, gain: 0.20));
            _wavCollapse = PinWav(SynthesizeTap(fStart: 780, fEnd: 500, snapFreq: 1750, ms: 16, gain: 0.18));
            // 滑块滚轮微刻度（8ms）
            _wavTick = PinWav(SynthesizeTick());
            // Dock 图标点击反馈：温润轻弹（22ms）
            _wavDockClick = PinWav(SynthesizeTap(fStart: 420, fEnd: 680, snapFreq: 1900, ms: 22, gain: 0.25));
            // 可爱气泡双音（48ms）：清脆温润的 C6 -> G6 轻叩
            _wavSparkle = PinWav(SynthesizeSparkle());

            _initialized = true;
        }
    }

    private static short[] SynthesizeSwitch(bool on)
    {
        int n = SampleRate * 22 / 1000;
        var pcm = new short[n];
        double f0 = on ? 460.0 : 620.0;
        double f1 = on ? 760.0 : 350.0;
        double snapF = on ? 2650.0 : 1850.0;
        double settleF = on ? 1280.0 : 760.0;
        double gain = on ? 0.30 : 0.25;

        double phase1 = 0, phase2 = 0, phase3 = 0;
        double dt = 1.0 / SampleRate;

        for (int i = 0; i < n; i++)
        {
            double t = i * dt;
            double frac = i / (double)(n - 1);

            // 极短平滑起音包络，彻底消除爆音
            double attack = t < 0.0007 ? 0.5 - 0.5 * Math.Cos(Math.PI * t / 0.0007) : 1.0;
            double tailFade = frac > 0.85 ? (1.0 - frac) / 0.15 : 1.0;

            double freq = f0 + (f1 - f0) * Math.Min(1.0, t / 0.012);
            phase1 += 2.0 * Math.PI * freq * dt;
            double body = Math.Sin(phase1) * Math.Exp(-t / 0.0052) * 0.72;

            phase2 += 2.0 * Math.PI * snapF * dt;
            double snap = Math.Sin(phase2) * Math.Exp(-t / 0.0018) * 0.36;

            // 第二个微弱落位回弹脉冲（类似 iOS 拨动滑块到位）
            double settle = 0;
            if (t >= 0.0055)
            {
                double ts = t - 0.0055;
                double sAtk = ts < 0.0005 ? ts / 0.0005 : 1.0;
                phase3 += 2.0 * Math.PI * settleF * dt;
                settle = Math.Sin(phase3) * sAtk * Math.Exp(-ts / 0.0032) * (on ? 0.34 : 0.24);
            }

            double sample = (body + snap + settle) * attack * tailFade * gain;
            pcm[i] = ToInt16(sample);
        }
        return pcm;
    }

    private static short[] SynthesizeTap(double fStart, double fEnd, double snapFreq, int ms, double gain)
    {
        int n = SampleRate * ms / 1000;
        var pcm = new short[n];
        double dt = 1.0 / SampleRate;
        double phase1 = 0, phase2 = 0;
        double dur = ms / 1000.0;

        for (int i = 0; i < n; i++)
        {
            double t = i * dt;
            double frac = i / (double)(n - 1);
            double attack = t < 0.0006 ? 0.5 - 0.5 * Math.Cos(Math.PI * t / 0.0006) : 1.0;
            double tailFade = frac > 0.82 ? (1.0 - frac) / 0.18 : 1.0;

            double freq = fStart + (fEnd - fStart) * frac;
            phase1 += 2.0 * Math.PI * freq * dt;
            double body = Math.Sin(phase1) * Math.Exp(-t / (dur * 0.30)) * 0.78;

            phase2 += 2.0 * Math.PI * snapFreq * dt;
            double snap = Math.Sin(phase2) * Math.Exp(-t / 0.0015) * 0.32;

            double sample = (body + snap) * attack * tailFade * gain;
            pcm[i] = ToInt16(sample);
        }
        return pcm;
    }

    private static short[] SynthesizeTick()
    {
        int n = SampleRate * 8 / 1000;
        var pcm = new short[n];
        double dt = 1.0 / SampleRate;
        double phase = 0;

        for (int i = 0; i < n; i++)
        {
            double t = i * dt;
            double frac = i / (double)(n - 1);
            double attack = t < 0.0004 ? 0.5 - 0.5 * Math.Cos(Math.PI * t / 0.0004) : 1.0;
            double tailFade = frac > 0.75 ? (1.0 - frac) / 0.25 : 1.0;

            phase += 2.0 * Math.PI * (1550.0 - 350.0 * frac) * dt;
            double sample = Math.Sin(phase) * Math.Exp(-t / 0.0016) * attack * tailFade * 0.17;
            pcm[i] = ToInt16(sample);
        }
        return pcm;
    }

    private static short[] SynthesizeSparkle()
    {
        int n = SampleRate * 56 / 1000;
        var pcm = new short[n];
        double dt = 1.0 / SampleRate;
        double p1 = 0, p2 = 0;

        for (int i = 0; i < n; i++)
        {
            double t = i * dt;
            double frac = i / (double)(n - 1);
            double tailFade = frac > 0.85 ? (1.0 - frac) / 0.15 : 1.0;

            double atk1 = t < 0.001 ? 0.5 - 0.5 * Math.Cos(Math.PI * t / 0.001) : 1.0;
            p1 += 2.0 * Math.PI * 1046.5 * dt; // C6
            double note1 = Math.Sin(p1) * atk1 * Math.Exp(-t / 0.014) * 0.55;

            double note2 = 0;
            if (t >= 0.016)
            {
                double t2 = t - 0.016;
                double atk2 = t2 < 0.001 ? 0.5 - 0.5 * Math.Cos(Math.PI * t2 / 0.001) : 1.0;
                p2 += 2.0 * Math.PI * 1567.98 * dt; // G6
                note2 = Math.Sin(p2) * atk2 * Math.Exp(-t2 / 0.016) * 0.58;
            }

            pcm[i] = ToInt16((note1 + note2) * tailFade * 0.22);
        }
        return pcm;
    }

    private static short ToInt16(double s)
    {
        double clamped = Math.Clamp(s, -0.95, 0.95);
        return (short)Math.Round(clamped * short.MaxValue);
    }

    private static IntPtr PinWav(short[] pcm)
    {
        int dataBytes = pcm.Length * 2;
        int totalBytes = 44 + dataBytes;
        using var ms = new MemoryStream(totalBytes);
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + dataBytes);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);              // PCM chunk size
            bw.Write((short)1);        // AudioFormat = PCM
            bw.Write((short)1);        // NumChannels = Mono
            bw.Write(SampleRate);      // SampleRate
            bw.Write(SampleRate * 2);  // ByteRate
            bw.Write((short)2);        // BlockAlign
            bw.Write((short)16);       // BitsPerSample
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(dataBytes);
            for (int i = 0; i < pcm.Length; i++)
                bw.Write(pcm[i]);
        }

        byte[] wav = ms.ToArray();
        IntPtr ptr = Marshal.AllocHGlobal(wav.Length);
        Marshal.Copy(wav, 0, ptr, wav.Length);
        return ptr;
    }
}
