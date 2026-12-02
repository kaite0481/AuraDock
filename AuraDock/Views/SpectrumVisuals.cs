using System.Windows;
using System.Windows.Media;
using AuraDock.Services;

namespace AuraDock.Views;

/// <summary>短白色音频条：静默为圆点排，有声时拉伸为白色胶囊柱。</summary>
public class ShortSpectrumElement : FrameworkElement
{
    public int BarCount { get; set; } = 13;
    public double BarWidth { get; set; } = 8;
    public double Gap { get; set; } = 7;
    public double IdleHeight { get; set; } = 8;
    public double MaxBarHeight { get; set; } = 76;
    public double CornerRadius { get; set; } = 4;
    public double Sensitivity { get; set; } = 1.2;
    public bool Symmetric { get; set; }
    public double BarOpacity { get; set; } = 0.95;

    private float[] _levels = Array.Empty<float>();

    /// <summary>开发期预览用：直接注入一组电平。</summary>
    public void SetLevelsForPreview(float[] levels)
    {
        _levels = (float[])levels.Clone();
        InvalidateVisual();
    }

    public double ContentWidth => BarCount * BarWidth + Math.Max(0, BarCount - 1) * Gap;
    public double ContentHeight => Symmetric ? MaxBarHeight : MaxBarHeight;

    protected override Size MeasureOverride(Size availableSize)
        => new(ContentWidth, ContentHeight);

    public void Update()
    {
        if (_levels.Length != BarCount) _levels = new float[BarCount];

        var values = AudioSpectrumService.Instance.Values;
        bool changed = false;
        double center = (BarCount - 1) / 2.0;
        double maxDist = Math.Max(1.0, center);
        int usableBands = Math.Max(8, (int)(AudioSpectrumService.BandCount * 0.82));

        for (int i = 0; i < BarCount; i++)
        {
            // 中间高、两侧渐收的音乐感分布（左右微错位避免死板镜像）
            double dist = Math.Abs(i - center) / maxDist;
            double sideShift = i < center ? 0.0 : 0.03;
            double pos = Math.Clamp(dist * 0.92 + sideShift, 0.0, 1.0);
            int midBand = (int)Math.Round(pos * (usableBands - 1));
            int halfSpan = Math.Max(1, usableBands / Math.Max(6, BarCount));
            int b0 = Math.Max(0, midBand - halfSpan);
            int b1 = Math.Min(values.Length, midBand + halfSpan + 1);

            float m = 0;
            for (int b = b0; b < b1; b++)
                if (values[b] > m) m = values[b];

            float envelope = (float)(1.0 - 0.28 * dist * dist);
            m = Math.Clamp(m * envelope * (float)Sensitivity, 0f, 1f);
            // 静默死区：低于阈值直接归零，保证无声时绝对静止
            if (m < 0.015f) m = 0f;
            if (Math.Abs(m - _levels[i]) > 0.004f) changed = true;
            _levels[i] = m;
        }

        if (changed) InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 1 || h <= 1) return;
        if (_levels.Length != BarCount) _levels = new float[BarCount];

        double total = ContentWidth;
        double x0 = (w - total) / 2;

        var white = new SolidColorBrush(Color.FromArgb((byte)(BarOpacity * 255), 255, 255, 255));
        white.Freeze();
        var shadow = new SolidColorBrush(Color.FromArgb(70, 0, 0, 0));
        shadow.Freeze();

        for (int i = 0; i < BarCount; i++)
        {
            float lv = _levels[i];
            double bh = IdleHeight + (MaxBarHeight - IdleHeight) * lv;
            double x = x0 + i * (BarWidth + Gap);
            double y = Symmetric ? (h - bh) / 2 : h - bh;
            double r = Math.Min(CornerRadius, Math.Min(BarWidth, bh) / 2);

            dc.DrawRoundedRectangle(shadow, null, new Rect(x, y + 1.2, BarWidth, bh), r, r);
            dc.DrawRoundedRectangle(white, null, new Rect(x, y, BarWidth, bh), r, r);
        }
    }
}

/// <summary>长条紫青渐变音频条：静默为渐变细线，有声时向上展开渐变频谱柱。</summary>
public class LongSpectrumElement : FrameworkElement
{
    public int BarCount { get; set; } = 72;
    public double Gap { get; set; } = 2.5;
    public double MaxBarHeight { get; set; } = 92;
    public double IdleThickness { get; set; } = 3.5;
    public double CornerRadius { get; set; } = 2;
    public double Sensitivity { get; set; } = 1.3;
    public bool Symmetric { get; set; }
    public bool Glow { get; set; } = true;

    private const double GlowPad = 8.0;

    private float[] _levels = Array.Empty<float>();
    private LinearGradientBrush? _brush;
    private double _brushWidth;

    /// <summary>开发期预览用：直接注入一组电平。</summary>
    public void SetLevelsForPreview(float[] levels)
    {
        _levels = (float[])levels.Clone();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
        => new(double.IsInfinity(availableSize.Width) ? 620 : availableSize.Width, MaxBarHeight + GlowPad * 2);

    public void Update()
    {
        if (_levels.Length != BarCount) _levels = new float[BarCount];

        var values = AudioSpectrumService.Instance.Values;
        bool changed = false;
        int srcLen = values.Length;

        for (int i = 0; i < BarCount; i++)
        {
            // 长条渐变频谱保持经典左低频→右高频平滑插值，72 根柱子过渡细腻无锯齿台阶
            double fIdx = BarCount > 1 ? i * (srcLen - 1.0) / (BarCount - 1.0) : 0.0;
            int idx0 = Math.Clamp((int)Math.Floor(fIdx), 0, srcLen - 1);
            int idx1 = Math.Clamp(idx0 + 1, 0, srcLen - 1);
            float frac = (float)(fIdx - idx0);
            float m = values[idx0] * (1f - frac) + values[idx1] * frac;

            m = Math.Clamp(m * (float)Sensitivity, 0f, 1f);
            if (m < 0.015f) m = 0f;
            if (Math.Abs(m - _levels[i]) > 0.004f) changed = true;
            _levels[i] = m;
        }

        if (changed) InvalidateVisual();
    }

    private Brush GetBrush(double width)
    {
        if (_brush == null || Math.Abs(_brushWidth - width) > 0.5)
        {
            var b = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(0, 0),
                EndPoint = new Point(width, 0)
            };
            b.GradientStops.Add(new GradientStop(Color.FromRgb(0xD0, 0x24, 0xD8), 0.00));
            b.GradientStops.Add(new GradientStop(Color.FromRgb(0x93, 0x55, 0xCF), 0.25));
            b.GradientStops.Add(new GradientStop(Color.FromRgb(0x63, 0x84, 0xDE), 0.50));
            b.GradientStops.Add(new GradientStop(Color.FromRgb(0x37, 0xB1, 0xE8), 0.75));
            b.GradientStops.Add(new GradientStop(Color.FromRgb(0x19, 0xD2, 0xF2), 1.00));
            b.Freeze();
            _brush = b;
            _brushWidth = width;
        }
        return _brush;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 1 || h <= 1) return;
        if (_levels.Length != BarCount) _levels = new float[BarCount];

        var brush = GetBrush(w);
        double barW = Math.Max(0.8, (w - (BarCount - 1) * Gap) / BarCount);
        double baseline = Symmetric ? h / 2 : h - GlowPad;

        // 静默底线（带霓虹发光）
        if (Glow)
        {
            dc.PushOpacity(0.10);
            dc.DrawRoundedRectangle(brush, null, new Rect(0, baseline - 8, w, 16), 8, 8);
            dc.Pop();
            dc.PushOpacity(0.22);
            dc.DrawRoundedRectangle(brush, null, new Rect(0, baseline - 3.2, w, 6.4), 3.2, 3.2);
            dc.Pop();
        }
        dc.DrawRoundedRectangle(brush, null, new Rect(0, baseline - IdleThickness / 2, w, IdleThickness), IdleThickness / 2, IdleThickness / 2);

        // 频谱柱
        for (int i = 0; i < BarCount; i++)
        {
            float lv = _levels[i];
            if (lv <= 0.002f) continue;

            double bh = IdleThickness + (MaxBarHeight - IdleThickness) * lv;
            double x = i * (barW + Gap);
            double y = Symmetric ? baseline - bh / 2 : baseline - bh;
            double r = Math.Min(CornerRadius, Math.Min(barW, bh) / 2);

            if (Glow)
            {
                dc.PushOpacity(0.18);
                dc.DrawRoundedRectangle(brush, null, new Rect(x - 1.2, y, barW + 2.4, bh), r + 1, r + 1);
                dc.Pop();
            }

            dc.DrawRoundedRectangle(brush, null, new Rect(x, y, barW, bh), r, r);
        }
    }
}
