using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AuraDock.Models;

namespace AuraDock.Views;

/// <summary>
/// 单个 Dock 图标：所有动效只改绘制参数（缩放/上浮/旋转/光晕），
/// 不触碰 WPF 布局，因此不会有 1px 抖动。
/// </summary>
public class DockItemView : FrameworkElement
{
    public DockItem Item { get; }
    public ImageSource? Icon { get; set; }
    public bool ShowReflection { get; set; } = true;
    public double ReflectionRatio { get; set; } = 0.42;
    public double BaseSize { get; set; } = 48;
    public double BottomPad { get; set; } = 4;

    // —— 由弹簧引擎每帧写入 ——
    public double ScaleX = 1;
    public double ScaleY = 1;
    public double Lift;
    public double Angle;
    public double Glow;
    public double Dot;
    public double OffsetX;
    public bool IsRunning;

    public DockItemView(DockItem item) => Item = item;

    protected override Size MeasureOverride(Size availableSize)
        => new(BaseSize + 8, BaseSize * (1 + ReflectionRatio) + 34);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (Icon == null || w <= 1) return;

        double cx = w / 2 + OffsetX;
        double bottom = h - BottomPad;
        double reflH = BaseSize * ReflectionRatio;
        double iconBottom = bottom - reflH - 2;
        double sw = BaseSize * ScaleX;
        double sh = BaseSize * ScaleY;

        // 霓虹光晕
        if (Glow > 0.01)
        {
            var glow = new RadialGradientBrush
            {
                GradientOrigin = new Point(0.5, 0.5),
                Center = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            glow.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(110 * Glow), 0xBD, 0x30, 0xC7), 0));
            glow.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(80 * Glow), 0x19, 0xD2, 0xF2), 0.55));
            glow.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0x19, 0xD2, 0xF2), 1));
            glow.Freeze();
            dc.DrawEllipse(glow, null, new Point(cx, iconBottom - sh / 2), sw * 0.95, sh * 0.95);
        }

        // 图标（以底部中心为轴旋转/缩放）
        dc.PushTransform(new RotateTransform(Angle, cx, iconBottom));
        dc.DrawImage(Icon, new Rect(cx - sw / 2, iconBottom - sh - Lift, sw, sh));
        dc.Pop();

        // 镜面倒影：随离地高度轻微下移并变淡
        if (ShowReflection && reflH > 1)
        {
            double ry = iconBottom + 2 + Lift * 0.45;
            double rw = sw;
            double op = 0.42 * Math.Clamp(1 - Lift / 46.0, 0.25, 1.0);

            var mask = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(0, ry),
                EndPoint = new Point(0, ry + reflH)
            };
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 255, 255, 255), 0));
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));

            dc.PushOpacity(op);
            dc.PushOpacityMask(mask);
            dc.PushTransform(new ScaleTransform(1, -1, 0, ry + reflH / 2));
            dc.DrawImage(Icon, new Rect(cx - rw / 2, ry, rw, reflH));
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        // 极简轻呼吸的指示点
        if (Dot > 0.01)
        {
            var halo = new SolidColorBrush(Color.FromArgb((byte)(70 * Dot), 255, 255, 255));
            var core = new SolidColorBrush(Color.FromArgb((byte)(255 * Dot), 255, 255, 255));
            halo.Freeze();
            core.Freeze();
            dc.DrawEllipse(halo, null, new Point(cx, h - 5), 5.5, 5.5);
            dc.DrawEllipse(core, null, new Point(cx, h - 5), 2.0, 2.0);
        }

        // 运行中指示点：画在图标正下方（倒影区上方），白点 = 该应用有打开的窗口
        if (IsRunning)
        {
            double dotY = Math.Min(h - 3, iconBottom + reflH * 0.55);
            var glow = new RadialGradientBrush
            {
                GradientOrigin = new Point(0.5, 0.5),
                Center = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            glow.GradientStops.Add(new GradientStop(Color.FromArgb(120, 255, 255, 255), 0));
            glow.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));
            glow.Freeze();
            dc.DrawEllipse(glow, null, new Point(cx, dotY), 6, 6);

            var dot = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255));
            dot.Freeze();
            dc.DrawEllipse(dot, null, new Point(cx, dotY), 1.8, 1.8);
        }
    }
}

/// <summary>Dock 布局面板：固定槽位排列，动画期间不做任何布局重排。</summary>
public class DockStrip : Panel
{
    public double BaseSize { get; set; } = 48;
    public double Spacing { get; set; } = 18;
    public double ReflectionRatio { get; set; } = 0.42;

    /// <summary>上方预留：按图标大小动态计算，保证弹跳/波浪放大不切顶。</summary>
    public double TopPad => Math.Ceiling(Math.Max(48, BaseSize * 0.70));
    /// <summary>左右预留：保证 72px 图标在经典波浪放大横向外推时也绝不裁切边缘。</summary>
    public double SidePad => Math.Ceiling(Math.Max(64, BaseSize * 1.15));
    /// <summary>下方预留：倒影与光晕不被裁切。</summary>
    public double BottomPad => Math.Ceiling(Math.Max(16, BaseSize * 0.25));

    private int _insertIndex = -1;

    public int InsertIndex
    {
        get => _insertIndex;
        set
        {
            if (_insertIndex == value) return;
            _insertIndex = value;
            InvalidateVisual();
        }
    }

    public double SlotWidth => BaseSize + Spacing;
    public double IconAreaHeight => BaseSize * (1 + ReflectionRatio) + 2;

    public double ContentWidth => InternalChildren.Count == 0
        ? 0
        : InternalChildren.Count * SlotWidth - Spacing;

    public double DesiredWidth => ContentWidth + SidePad * 2;
    public double DesiredHeight => IconAreaHeight + TopPad + BottomPad;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement child in InternalChildren)
            child.Measure(new Size(SlotWidth, DesiredHeight));
        return new Size(DesiredWidth, DesiredHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int n = InternalChildren.Count;
        double offset = SidePad + Math.Max(0, (finalSize.Width - DesiredWidth) / 2);

        for (int i = 0; i < n; i++)
        {
            var child = InternalChildren[i];
            child.Arrange(new Rect(offset + i * SlotWidth, 0, SlotWidth, finalSize.Height));
        }
        return finalSize;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_insertIndex < 0) return;
        double x = Math.Clamp(SidePad + _insertIndex * SlotWidth - Spacing / 2, 2, Math.Max(3, ActualWidth - 3));
        double top = TopPad - 4;
        double h = Math.Max(12, ActualHeight - top - 6);
        var brush = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));
        brush.Freeze();
        dc.DrawRoundedRectangle(brush, null, new Rect(x - 1.5, top, 3, h), 1.5, 1.5);
    }
}
