using System.Windows;
using System.Windows.Input;
using AuraDock.Models;
using AuraDock.Services;

namespace AuraDock.Views;

public partial class LongGradientVisualizerWindow : WidgetWindowBase
{
    private App Host => (App)Application.Current;
    private AppConfig Cfg => Host.Config;

    public LongGradientVisualizerWindow()
    {
        InitializeComponent();
        DragFinished += (_, _) => SavePlacement();
        EnableWidgetContextMenu(v => Cfg.LongVisualizerEnabled = v);
        Closed += (_, _) => AudioSpectrumService.Instance.Frame -= OnFrame;
        AudioSpectrumService.Instance.Frame += OnFrame;

        Loaded += (_, _) => EnsurePlacement();
        SizeChanged += (_, _) =>
        {
            if (!Cfg.LongPlacement.Valid)
            {
                _placed = false;
                EnsurePlacement();
            }
        };
    }

    private void OnFrame()
    {
        if (!IsVisible) return;
        Bars.Update();
    }

    public void ApplySettings()
    {
        var s = Cfg.LongVisualizer;
        Bars.Width = Math.Clamp(s.Width, 200, 2000);
        Bars.MaxBarHeight = Math.Clamp(s.MaxHeight, 40, 260);
        Bars.Height = Bars.MaxBarHeight + 16; // 上下各预留 8px 霓虹发光区，防止底边裁切
        Bars.Sensitivity = Math.Clamp(s.Sensitivity, 0.4, 3.0);
        Bars.Symmetric = string.Equals(s.GrowthMode, "symmetric", StringComparison.OrdinalIgnoreCase);
        Bars.Glow = s.Glow;
        Bars.InvalidateMeasure();
        Bars.InvalidateVisual();

        ScaleTx.ScaleX = Math.Clamp(s.Scale, 0.4, 3.0);
        ScaleTx.ScaleY = ScaleTx.ScaleX;

        SetBottomMost(true);
        SetClickThrough(Cfg.Locked);
        EnsurePlacement();
    }

    private double EffectiveWidth => ActualWidth > 1 ? ActualWidth : Bars.Width * ScaleTx.ScaleX + 16;
    private double EffectiveHeight => ActualHeight > 1 ? ActualHeight : Bars.Height * ScaleTx.ScaleY + 16;

    private bool _placed;

    private void EnsurePlacement()
    {
        if (_placed || ActualWidth < 1) return;
        _placed = true;

        double w = EffectiveWidth;
        double h = EffectiveHeight;

        if (Cfg.LongPlacement.Valid)
        {
            Left = Cfg.LongPlacement.Left;
            Top = Cfg.LongPlacement.Top;
            ClampToScreen(w, h);
            return;
        }

        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - w) / 2;
        Top = wa.Bottom - h - 220;
        ClampToScreen(w, h);
    }

    private void ClampToScreen(double w, double h)
    {
        double vl = SystemParameters.VirtualScreenLeft;
        double vt = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth;
        double vh = SystemParameters.VirtualScreenHeight;

        if (Left + w < vl + 30 || Left > vl + vw - 30 || Top + h < vt + 10 || Top > vt + vh - 10)
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + (wa.Width - w) / 2;
            Top = wa.Bottom - h - 220;
        }
    }

    private void SavePlacement()
    {
        Cfg.LongPlacement = new Placement { Left = Left, Top = Top, Valid = true };
        Host.ConfigStore.Save(Cfg);
    }

    public void ResetPosition()
    {
        Cfg.LongPlacement = new Placement();
        UpdateLayout();
        double w = EffectiveWidth;
        double h = EffectiveHeight;
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - w) / 2;
        Top = wa.Bottom - h - 220;
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Cfg.Locked) return;
        BeginDrag();
    }
}
