using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AuraDock.Models;
using AuraDock.Services;

namespace AuraDock.Views;

public partial class ShortWhiteVisualizerWindow : WidgetWindowBase
{
    private App Host => (App)Application.Current;
    private AppConfig Cfg => Host.Config;

    public ShortWhiteVisualizerWindow()
    {
        InitializeComponent();
        DragFinished += (_, _) => SavePlacement();
        EnableWidgetContextMenu(v => Cfg.ShortVisualizerEnabled = v);
        Closed += (_, _) => AudioSpectrumService.Instance.Frame -= OnFrame;
        AudioSpectrumService.Instance.Frame += OnFrame;

        Loaded += (_, _) => EnsurePlacement();
        SizeChanged += (_, _) =>
        {
            if (!Cfg.ShortPlacement.Valid)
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
        var s = Cfg.ShortVisualizer;
        Bars.BarCount = Math.Clamp(s.BarCount, 5, 40);
        Bars.Sensitivity = Math.Clamp(s.Sensitivity, 0.4, 3.0);
        Bars.Symmetric = string.Equals(s.GrowthMode, "symmetric", StringComparison.OrdinalIgnoreCase);
        Bars.BarOpacity = Math.Clamp(s.Opacity, 0.1, 1.0);
        Bars.InvalidateMeasure();
        Bars.InvalidateVisual();

        ScaleTx.ScaleX = Math.Clamp(s.Scale, 0.4, 3.0);
        ScaleTx.ScaleY = ScaleTx.ScaleX;

        SetBottomMost(true);
        SetClickThrough(Cfg.Locked);
        EnsurePlacement();
    }

    /// <summary>应用栏尺寸/位置变化时同步默认位置（用户手动拖过则不覆盖）。</summary>
    public void SyncToDock()
    {
        if (Cfg.ShortPlacement.Valid || ActualWidth < 1) return;
        _placed = false;
        EnsurePlacement();
    }

    private double EffectiveWidth => ActualWidth > 1 ? ActualWidth : Bars.ContentWidth + 20;
    private double EffectiveHeight => ActualHeight > 1 ? ActualHeight : Bars.ContentHeight + 20;

    private bool _placed;

    private void EnsurePlacement()
    {
        if (_placed || ActualWidth < 1) return;
        _placed = true;

        double w = EffectiveWidth;
        double h = EffectiveHeight;

        if (Cfg.ShortPlacement.Valid)
        {
            Left = Cfg.ShortPlacement.Left;
            Top = Cfg.ShortPlacement.Top;
            ClampToScreen(w, h);
            return;
        }

        var dock = Host.Dock;
        var wa = SystemParameters.WorkArea;
        double centerX = wa.Left + wa.Width / 2;
        double bottom = wa.Bottom - 120;

        if (dock != null && dock.IsVisible && dock.Width > 1)
        {
            centerX = dock.Left + dock.Width / 2;
            // 对齐到图标实际顶边上方约 14px，避开 Dock 顶部的透明弹性预留区
            bottom = dock.Top + dock.VisualTopOffset - 14;
        }

        Left = centerX - w / 2;
        Top = bottom - h;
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
            Top = wa.Bottom - 130 - h;
        }
    }

    private void SavePlacement()
    {
        Cfg.ShortPlacement = new Placement { Left = Left, Top = Top, Valid = true };
        Host.ConfigStore.Save(Cfg);
    }

    public void ResetPosition()
    {
        Cfg.ShortPlacement = new Placement();
        UpdateLayout();
        double w = EffectiveWidth;
        double h = EffectiveHeight;
        var dock = Host.Dock;
        var wa = SystemParameters.WorkArea;
        double centerX = wa.Left + wa.Width / 2;
        double bottom = wa.Bottom - 120;
        if (dock != null && dock.IsVisible && dock.Width > 1)
        {
            centerX = dock.Left + dock.Width / 2;
            // 对齐到图标实际顶边上方约 14px，避开 Dock 顶部的透明弹性预留区
            bottom = dock.Top + dock.VisualTopOffset - 14;
        }
        Left = centerX - w / 2;
        Top = bottom - h;
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Cfg.Locked) return;
        BeginDrag();
    }
}
