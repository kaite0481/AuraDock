using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AuraDock.Views;

/// <summary>
/// 60fps 黑洞吞噬动效舞台：螺旋星尘、倾斜吸积盘、带尾迹并触发引力拉丝形变（面条化）的待清理软件/垃圾卡片、
/// 光子环进度弧与实时百分比核心。所有静态笔刷均冻结复用，低 CPU 占用，兼容虚拟机软件渲染。
/// </summary>
public sealed class BlackHoleVortexView : FrameworkElement
{
    private sealed class SoftwareChip
    {
        public required string Label;
        public required string Glyph;
        public required Color Accent;
        public double Angle;
        public double Radius;
        public double AngularSpeed;
        public double RadialSpeed;
        public double SpinAngle;
        public double SpinRate;
        public double MaxRadius;
        public double PhaseSeed;
    }

    private sealed class DustMote
    {
        public double Angle;
        public double Radius;
        public double Speed;
        public double Size;
        public double Opacity;
        public bool Cyan;
    }

    private sealed class PulseRing
    {
        public double Radius;
        public double Opacity;
        public bool Cyan;
    }

    private static readonly (string Label, string Glyph, Color Color)[] ChipTemplates =
    {
        ("广告", "\uE7BA", Color.FromRgb(0xF4, 0x72, 0xB6)),
        ("遥测", "\uE72E", Color.FromRgb(0xBD, 0x30, 0xC7)),
        ("缓存", "\uE74D", Color.FromRgb(0x19, 0xD2, 0xF2)),
        ("临时", "\uE8B7", Color.FromRgb(0x38, 0xBD, 0xF8)),
        ("常驻", "\uE7E8", Color.FromRgb(0xFB, 0x92, 0x3C)),
        ("更新", "\uE895", Color.FromRgb(0x60, 0xA5, 0xFA)),
        ("热点", "\uE774", Color.FromRgb(0xA7, 0x8B, 0xFA)),
        ("日志", "\uE7C3", Color.FromRgb(0x34, 0xD3, 0x99)),
        ("插件", "\uEA86", Color.FromRgb(0xC0, 0x84, 0xFC)),
        ("残留", "\uE75C", Color.FromRgb(0x2D, 0xD4, 0xBF)),
        ("进程", "\uE9D9", Color.FromRgb(0x81, 0x8C, 0xF8))
    };

    private static readonly Typeface UiTypeface = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface BoldTypeface = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface IconTypeface = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static readonly Brush BackdropBrush = Freeze(new RadialGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromRgb(0x12, 0x16, 0x2B), 0.0),
            new(Color.FromRgb(0x0B, 0x0E, 0x1B), 0.55),
            new(Color.FromRgb(0x06, 0x08, 0x11), 1.0)
        }));

    private static readonly Brush MagentaNebula = Freeze(new RadialGradientBrush(
        Color.FromArgb(0x42, 0xBD, 0x30, 0xC7),
        Color.FromArgb(0x00, 0xBD, 0x30, 0xC7)));

    private static readonly Brush CyanNebula = Freeze(new RadialGradientBrush(
        Color.FromArgb(0x3E, 0x19, 0xD2, 0xF2),
        Color.FromArgb(0x00, 0x19, 0xD2, 0xF2)));

    private static readonly Brush HorizonCoreBrush = Freeze(new RadialGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromRgb(0x01, 0x01, 0x04), 0.0),
            new(Color.FromRgb(0x03, 0x04, 0x0A), 0.80),
            new(Color.FromRgb(0x14, 0x10, 0x2A), 1.0)
        }));

    private static readonly Brush HorizonAuraBrush = Freeze(new RadialGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(0x88, 0xBD, 0x30, 0xC7), 0.52),
            new(Color.FromArgb(0x52, 0x19, 0xD2, 0xF2), 0.72),
            new(Color.FromArgb(0x00, 0x19, 0xD2, 0xF2), 1.0)
        }));

    private static readonly Brush ProgressArcBrush = Freeze(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromRgb(0xBD, 0x30, 0xC7), 0.0),
            new(Color.FromRgb(0x63, 0x84, 0xDE), 0.5),
            new(Color.FromRgb(0x19, 0xD2, 0xF2), 1.0)
        }, 0.0));

    private static readonly Brush RestoreArcBrush = Freeze(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromRgb(0xF5, 0x9E, 0x0B), 0.0),
            new(Color.FromRgb(0xFB, 0x92, 0x3C), 0.5),
            new(Color.FromRgb(0x19, 0xD2, 0xF2), 1.0)
        }, 0.0));

    private static readonly Pen OuterBorderPen = FreezePen(Color.FromArgb(0x38, 0x63, 0x84, 0xDE), 1.0);
    private static readonly Pen ArcTrackPen = FreezePen(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF), 4.6);
    private static readonly Pen ProgressPen = FreezePen(ProgressArcBrush, 4.6, roundCaps: true);
    private static readonly Pen RestorePen = FreezePen(RestoreArcBrush, 4.6, roundCaps: true);
    private static readonly Pen PhotonRingPen = FreezePen(Color.FromArgb(0xD8, 0x9E, 0xF4, 0xFF), 1.4);
    private static readonly Pen InnerVioletRimPen = FreezePen(Color.FromArgb(0xAA, 0xD9, 0x46, 0xEF), 1.0);
    private static readonly Pen DiskBackGlowPen = FreezePen(Color.FromArgb(0x28, 0xBD, 0x30, 0xC7), 16.0);
    private static readonly Pen DiskFrontGlowPen = FreezePen(Color.FromArgb(0x26, 0x19, 0xD2, 0xF2), 11.0);
    private static readonly Pen DiskBackPen = FreezePen(Color.FromArgb(0x78, 0xBD, 0x30, 0xC7), 5.0);
    private static readonly Pen DiskFrontPen = FreezePen(Color.FromArgb(0x88, 0x19, 0xD2, 0xF2), 2.8);
    private static readonly Pen DiskHotPen = FreezePen(Color.FromArgb(0xBA, 0xE0, 0xF2, 0xFE), 1.4);
    private static readonly Brush DustCyanBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC)));
    private static readonly Brush DustVioletBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xD8, 0xB4, 0xFE)));
    private static readonly Brush ChipFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xD8, 0x12, 0x16, 0x26)));
    private static readonly Brush PercentTextBrush = Freeze(new SolidColorBrush(Colors.White));
    private static readonly Brush PercentUnitBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC)));
    private static readonly Brush PhaseTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xB8, 0xC2, 0xD8)));

    private readonly List<SoftwareChip> _chips = new(11);
    private readonly List<DustMote> _dust = new(44);
    private readonly List<PulseRing> _pulses = new(8);
    private readonly Random _rng = new(20261229);

    private bool _running;
    private bool _isRestore;
    private DateTime _lastFrameUtc;
    private double _swirlTime;
    private double _displayRatio;
    private double _targetRatio;
    private string _phaseText = "正在吞噬清理";

    public BlackHoleVortexView()
    {
        InitParticles();
        Unloaded += (_, _) => Stop();
    }

    private void InitParticles()
    {
        _chips.Clear();
        for (int i = 0; i < ChipTemplates.Length; i++)
        {
            var t = ChipTemplates[i];
            double angle = (i / (double)ChipTemplates.Length) * Math.PI * 2.0 + _rng.NextDouble() * 0.35;
            double maxR = 175.0 + _rng.NextDouble() * 48.0;
            // 错落分布在不同半径，确保首帧就充满吞噬动感
            double startR = 64.0 + ((i * 29.0) % 135.0);
            _chips.Add(new SoftwareChip
            {
                Label = t.Label,
                Glyph = t.Glyph,
                Accent = t.Color,
                Angle = angle,
                Radius = startR,
                MaxRadius = maxR,
                AngularSpeed = 1.05 + _rng.NextDouble() * 0.45,
                RadialSpeed = 28.0 + _rng.NextDouble() * 18.0,
                SpinAngle = _rng.NextDouble() * 360.0,
                SpinRate = (_rng.Next(2) == 0 ? 1 : -1) * (40.0 + _rng.NextDouble() * 45.0),
                PhaseSeed = _rng.NextDouble() * Math.PI * 2
            });
        }

        _dust.Clear();
        for (int i = 0; i < 44; i++)
        {
            _dust.Add(new DustMote
            {
                Angle = _rng.NextDouble() * Math.PI * 2.0,
                Radius = 46.0 + _rng.NextDouble() * 170.0,
                Speed = 0.55 + _rng.NextDouble() * 0.9,
                Size = 0.9 + _rng.NextDouble() * 1.9,
                Opacity = 0.28 + _rng.NextDouble() * 0.55,
                Cyan = i % 2 == 0
            });
        }
    }

    public void Start(bool isRestore)
    {
        _isRestore = isRestore;
        _phaseText = isRestore ? "正在还原系统" : "吞噬清理中";
        _displayRatio = 0;
        _targetRatio = 0;
        _pulses.Clear();
        InitParticles();
        _lastFrameUtc = DateTime.UtcNow;

        if (!_running)
        {
            _running = true;
            CompositionTarget.Rendering += OnRenderFrame;
        }
        InvalidateVisual();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnRenderFrame;
    }

    public void UpdateTargetProgress(double ratio, string? phaseText = null)
    {
        _targetRatio = Math.Clamp(ratio, 0, 1);
        if (!string.IsNullOrWhiteSpace(phaseText))
            _phaseText = phaseText;
    }

    public void SetFinalProgress(double ratio, string phaseText)
    {
        _targetRatio = Math.Clamp(ratio, 0, 1);
        _displayRatio = _targetRatio;
        _phaseText = phaseText;
        InvalidateVisual();
    }

    public void TriggerAbsorbBurst()
    {
        if (_pulses.Count >= 8) _pulses.RemoveAt(0);
        _pulses.Add(new PulseRing
        {
            Radius = 40,
            Opacity = 0.85,
            Cyan = _pulses.Count % 2 == 0
        });
    }

    public void SetPreviewSnapshot(double ratio, string phaseText)
    {
        _isRestore = false;
        _displayRatio = Math.Clamp(ratio, 0, 1);
        _targetRatio = _displayRatio;
        _phaseText = phaseText;
        _swirlTime = 1.65;
        _pulses.Clear();
        _pulses.Add(new PulseRing { Radius = 64, Opacity = 0.42, Cyan = true });
        _pulses.Add(new PulseRing { Radius = 88, Opacity = 0.22, Cyan = false });

        // 确定性排布：全部处于光子环外侧（>= 74），呈现顺时针螺旋加速吸入层次
        (double Angle, double R)[] layout =
        {
            (0.16, 178),   // 广告（远端飞入）
            (2.96, 168),   // 遥测（左侧飞入）
            (0.68, 126),   // 缓存（中轨螺旋）
            (3.72, 134),   // 临时（左下螺旋）
            (5.52, 152),   // 常驻（右上飞入）
            (2.26, 102),   // 更新（内轨准备吞噬）
            (4.32, 150),   // 热点（左上飞入）
            (1.38, 104),   // 日志（底部中轨）
            (6.02, 118),   // 插件（右侧中轨）
            (3.22, 86),    // 残留（临界拉丝）
            (4.92, 122)    // 进程（上方中轨）
        };

        for (int i = 0; i < Math.Min(_chips.Count, layout.Length); i++)
        {
            _chips[i].Angle = layout[i].Angle;
            _chips[i].Radius = layout[i].R;
            _chips[i].SpinAngle = i * 32.0;
        }

        InvalidateVisual();
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastFrameUtc).TotalSeconds, 0.005, 0.05);
        _lastFrameUtc = now;
        _swirlTime += dt;

        // 平滑追赶目标进度
        double diff = _targetRatio - _displayRatio;
        if (Math.Abs(diff) < 0.0008) _displayRatio = _targetRatio;
        else _displayRatio += diff * Math.Min(1.0, dt * 8.5);

        // 更新螺旋星尘
        foreach (var d in _dust)
        {
            double pull = 1.0 + 75.0 / Math.Max(26.0, d.Radius);
            d.Angle += d.Speed * pull * dt;
            d.Radius -= (18.0 + d.Speed * 12.0) * pull * dt;
            if (d.Radius < 37.0)
            {
                d.Radius = 155.0 + _rng.NextDouble() * 65.0;
                d.Angle = _rng.NextDouble() * Math.PI * 2.0;
            }
        }

        // 更新待吞噬软件/垃圾卡片（距离越近角速度与吸入加速度越强）
        foreach (var c in _chips)
        {
            double gravity = 1.0 + Math.Pow(115.0 / Math.Max(34.0, c.Radius), 1.45) * 0.55;
            double dir = _isRestore ? -1.0 : 1.0;
            c.Angle += c.AngularSpeed * gravity * dt * dir;
            c.SpinAngle += c.SpinRate * gravity * dt;

            if (_isRestore)
            {
                c.Radius += c.RadialSpeed * 1.15 * dt;
                if (c.Radius > c.MaxRadius)
                {
                    c.Radius = 42.0;
                    c.Angle = _rng.NextDouble() * Math.PI * 2.0;
                }
            }
            else
            {
                c.Radius -= c.RadialSpeed * gravity * dt;
                if (c.Radius < 61.0)
                {
                    c.Radius = c.MaxRadius;
                    c.Angle = _rng.NextDouble() * Math.PI * 2.0;
                    if (_pulses.Count < 8)
                    {
                        _pulses.Add(new PulseRing
                        {
                            Radius = 42.0,
                            Opacity = 0.62,
                            Cyan = _rng.Next(2) == 0
                        });
                    }
                }
            }
        }

        // 更新引力吸收冲击波
        for (int i = _pulses.Count - 1; i >= 0; i--)
        {
            var p = _pulses[i];
            p.Radius += 62.0 * dt;
            p.Opacity -= 0.92 * dt;
            if (p.Opacity <= 0.02)
                _pulses.RemoveAt(i);
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth > 10 ? ActualWidth : 434.0;
        double h = ActualHeight > 10 ? ActualHeight : 214.0;
        double cx = w * 0.5;
        double cy = h * 0.5;
        var stageRect = new Rect(0, 0, w, h);

        dc.PushClip(new RectangleGeometry(stageRect, 14, 14));

        // 1) 深空宇宙背景与双侧星云晕
        dc.DrawRoundedRectangle(BackdropBrush, null, stageRect, 14, 14);
        dc.DrawEllipse(MagentaNebula, null, new Point(cx - 105, cy - 35), 155, 115);
        dc.DrawEllipse(CyanNebula, null, new Point(cx + 115, cy + 32), 160, 118);

        // 2) 螺旋星尘粒子
        foreach (var d in _dust)
        {
            double px = cx + Math.Cos(d.Angle) * d.Radius;
            double py = cy + Math.Sin(d.Angle) * d.Radius * 0.62;
            double alpha = Math.Clamp(d.Opacity * Math.Min(1.0, (d.Radius - 35.0) / 30.0), 0.0, 0.85);
            if (alpha <= 0.03) continue;
            dc.PushOpacity(alpha);
            dc.DrawEllipse(d.Cyan ? DustCyanBrush : DustVioletBrush, null, new Point(px, py), d.Size, d.Size);
            dc.Pop();
        }

        // 3) 倾斜旋转的吸积盘（后半环）
        DrawAccretionDisk(dc, cx, cy);

        // 4) 三道旋转能量螺旋臂
        DrawSpiralFilaments(dc, cx, cy);

        // 5) 吸收脉冲冲击波
        foreach (var p in _pulses)
        {
            if (p.Opacity <= 0.02) continue;
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(
                (byte)(Math.Clamp(p.Opacity, 0, 1) * 200),
                p.Cyan ? (byte)0x19 : (byte)0xBD,
                p.Cyan ? (byte)0xD2 : (byte)0x30,
                p.Cyan ? (byte)0xF2 : (byte)0xC7)), 1.6);
            dc.DrawEllipse(null, pen, new Point(cx, cy), p.Radius, p.Radius);
        }

        // 6) 被吞噬的软件/垃圾卡片（按距离排序：外层压内层）
        var ordered = _chips.OrderByDescending(c => c.Radius);
        foreach (var c in ordered)
            DrawSoftwareChip(dc, cx, cy, c);

        // 7) 事件视界辉光光晕 + 进度光子环 + 纯黑奇点核心
        dc.DrawEllipse(HorizonAuraBrush, null, new Point(cx, cy), 68, 68);
        dc.DrawEllipse(null, ArcTrackPen, new Point(cx, cy), 51, 51);
        DrawProgressArc(dc, cx, cy, 51, _displayRatio, _isRestore ? RestorePen : ProgressPen);

        dc.DrawEllipse(HorizonCoreBrush, null, new Point(cx, cy), 38.5, 38.5);
        dc.DrawEllipse(null, PhotonRingPen, new Point(cx, cy), 39.2, 39.2);
        dc.DrawEllipse(null, InnerVioletRimPen, new Point(cx, cy), 41.2, 41.2);

        // 8) 中心百分比与状态文字
        DrawCenterReadout(dc, cx, cy);

        // 9) 精致外描边
        dc.DrawRoundedRectangle(null, OuterBorderPen, new Rect(0.5, 0.5, w - 1, h - 1), 14, 14);
        dc.Pop();
    }

    private void DrawAccretionDisk(DrawingContext dc, double cx, double cy)
    {
        dc.PushTransform(new RotateTransform(-14.0, cx, cy));
        dc.DrawEllipse(null, DiskBackGlowPen, new Point(cx, cy), 92, 26);
        dc.DrawEllipse(null, DiskFrontGlowPen, new Point(cx, cy), 76, 20);
        dc.DrawEllipse(null, DiskBackPen, new Point(cx, cy), 92, 26);
        dc.DrawEllipse(null, DiskFrontPen, new Point(cx, cy), 76, 20);
        dc.DrawEllipse(null, DiskHotPen, new Point(cx, cy), 62, 14);
        dc.Pop();
    }

    private void DrawSpiralFilaments(DrawingContext dc, double cx, double cy)
    {
        for (int arm = 0; arm < 3; arm++)
        {
            double baseAngle = arm * (Math.PI * 2.0 / 3.0) + _swirlTime * 0.85;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                const int segs = 20;
                for (int s = 0; s <= segs; s++)
                {
                    double t = s / (double)segs;
                    double r = 42.0 + t * 92.0;
                    double a = baseAngle - t * 1.95;
                    var pt = new Point(cx + Math.Cos(a) * r, cy + Math.Sin(a) * r * 0.62);
                    if (s == 0) ctx.BeginFigure(pt, false, false);
                    else ctx.LineTo(pt, true, false);
                }
            }
            geo.Freeze();

            Color col = arm == 0
                ? Color.FromArgb(0x5A, 0x19, 0xD2, 0xF2)
                : arm == 1
                    ? Color.FromArgb(0x52, 0xBD, 0x30, 0xC7)
                    : Color.FromArgb(0x46, 0x63, 0x84, 0xDE);
            var pen = new Pen(new SolidColorBrush(col), 1.8)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            pen.Freeze();
            dc.DrawGeometry(null, pen, geo);
        }
    }

    private void DrawSoftwareChip(DrawingContext dc, double cx, double cy, SoftwareChip chip)
    {
        double rx = chip.Radius;
        double ry = chip.Radius * 0.56;
        double x = cx + Math.Cos(chip.Angle) * rx;
        double y = cy + Math.Sin(chip.Angle) * ry;

        // 接近光子环外缘（r=62）前平滑收缩与淡出，绝不遮挡或被进度弧切断
        double horizonFactor = Math.Clamp((chip.Radius - 62.0) / 48.0, 0.0, 1.0);
        double scale = 0.42 + 0.58 * Math.Pow(horizonFactor, 0.68);
        double stretchX = horizonFactor < 0.55 ? 1.0 + (0.55 - horizonFactor) * 0.42 : 1.0;
        double stretchY = horizonFactor < 0.55 ? 1.0 - (0.55 - horizonFactor) * 0.24 : 1.0;
        double alpha = Math.Clamp(horizonFactor * 1.45, 0.0, 0.96);
        if (alpha <= 0.05) return;

        // 统一顺时针向内螺旋尾迹（4 段渐细渐隐）
        double dir = _isRestore ? -1.0 : 1.0;
        for (int k = 0; k < 4; k++)
        {
            double ta0 = chip.Angle - k * 0.065 * dir;
            double tr0 = chip.Radius + k * 6.5 * dir;
            double ta1 = chip.Angle - (k + 1) * 0.065 * dir;
            double tr1 = chip.Radius + (k + 1) * 6.5 * dir;
            byte segAlpha = (byte)(alpha * (120 - k * 28));
            var segPen = new Pen(new SolidColorBrush(Color.FromArgb(segAlpha, chip.Accent.R, chip.Accent.G, chip.Accent.B)), (2.8 - k * 0.5) * scale)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawLine(segPen,
                new Point(cx + Math.Cos(ta0) * tr0, cy + Math.Sin(ta0) * tr0 * 0.56),
                new Point(cx + Math.Cos(ta1) * tr1, cy + Math.Sin(ta1) * tr1 * 0.56));
        }

        // 芯片本体（柔和微倾，保持中文标签清晰易读）
        double gentleTilt = Math.Sin(chip.PhaseSeed + _swirlTime * 1.4) * 10.0 + (1.0 - horizonFactor) * 14.0;
        dc.PushOpacity(alpha);
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new RotateTransform(gentleTilt));
        dc.PushTransform(new ScaleTransform(scale * stretchX, scale * stretchY));

        var tileRect = new Rect(-15, -15, 30, 30);
        var borderBrush = new SolidColorBrush(Color.FromArgb(0xC0, chip.Accent.R, chip.Accent.G, chip.Accent.B));
        var tintBrush = new SolidColorBrush(Color.FromArgb(0x30, chip.Accent.R, chip.Accent.G, chip.Accent.B));
        var borderPen = new Pen(borderBrush, 1.15);

        dc.DrawRoundedRectangle(ChipFillBrush, null, tileRect, 7.5, 7.5);
        dc.DrawRoundedRectangle(tintBrush, borderPen, tileRect, 7.5, 7.5);

        // 图标
        var glyphText = new FormattedText(
            chip.Glyph,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            IconTypeface,
            11.0,
            borderBrush,
            1.0);
        dc.DrawText(glyphText, new Point(-glyphText.Width / 2.0, -11.5));

        // 中文标签
        var labelText = new FormattedText(
            chip.Label,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            UiTypeface,
            7.8,
            Brushes.White,
            1.0);
        dc.DrawText(labelText, new Point(-labelText.Width / 2.0, 2.2));

        dc.Pop();
        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    private static void DrawProgressArc(DrawingContext dc, double cx, double cy, double r, double ratio, Pen pen)
    {
        if (ratio <= 0.002) return;
        double angleDeg = Math.Min(359.95, Math.Clamp(ratio, 0, 1) * 360.0);
        double rad = angleDeg * Math.PI / 180.0;
        var start = new Point(cx, cy - r);
        var end = new Point(cx + r * Math.Sin(rad), cy - r * Math.Cos(rad));

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(r, r), 0, angleDeg > 180.0, SweepDirection.Clockwise, true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    private void DrawCenterReadout(DrawingContext dc, double cx, double cy)
    {
        string num = $"{Math.Round(_displayRatio * 100):0}";
        var numFt = new FormattedText(
            num,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            BoldTypeface,
            27.0,
            PercentTextBrush,
            1.0);
        var pctFt = new FormattedText(
            "%",
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            UiTypeface,
            11.5,
            PercentUnitBrush,
            1.0);

        double totalW = numFt.Width + pctFt.Width + 1.5;
        double baseX = cx - totalW / 2.0;
        double baseY = cy - 22.0;
        dc.DrawText(numFt, new Point(baseX, baseY));
        dc.DrawText(pctFt, new Point(baseX + numFt.Width + 1.5, baseY + 12.0));

        var phaseFt = new FormattedText(
            _phaseText,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            UiTypeface,
            9.2,
            PhaseTextBrush,
            1.0);
        dc.DrawText(phaseFt, new Point(cx - phaseFt.Width / 2.0, cy + 8.5));
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private static Pen FreezePen(Color color, double thickness, bool roundCaps = false)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return FreezePen(b, thickness, roundCaps);
    }

    private static Pen FreezePen(Brush brush, double thickness, bool roundCaps = false)
    {
        var pen = new Pen(brush, thickness);
        if (roundCaps)
        {
            pen.StartLineCap = PenLineCap.Round;
            pen.EndLineCap = PenLineCap.Round;
        }
        pen.Freeze();
        return pen;
    }
}
