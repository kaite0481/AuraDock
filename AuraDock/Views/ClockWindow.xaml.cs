using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AuraDock.Models;
using AuraDock.Services;

namespace AuraDock.Views;

public partial class ClockWindow : WidgetWindowBase
{
    private readonly DispatcherTimer _timer;
    private readonly CultureInfo _en = CultureInfo.GetCultureInfo("en-US");
    private readonly CultureInfo _zh = CultureInfo.GetCultureInfo("zh-CN");

    private App Host => (App)Application.Current;
    private AppConfig Cfg => Host.Config;

    public ClockWindow()
    {
        InitializeComponent();
        DragFinished += (_, _) => SavePlacement();
        EnableWidgetContextMenu(v => Cfg.ClockEnabled = v);
        Closed += (_, _) => _timer?.Stop();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => UpdateTime();
        _timer.Start();

        Loaded += (_, _) => EnsurePlacement();
        SizeChanged += (_, _) =>
        {
            if (!Cfg.ClockPlacement.Valid)
            {
                _placed = false;
                EnsurePlacement();
            }
        };

        UpdateTime();
    }

    public void ApplySettings()
    {
        var c = Cfg.Clock;
        Scaler.LayoutTransform = new ScaleTransform(c.Scale, c.Scale);
        Opacity = Math.Clamp(c.Opacity, 0.1, 1.0);
        WeekdayText.Opacity = Math.Clamp(c.WeekdayOpacity, 0.05, 1.0);
        UpdateTime();
        EnsurePlacement();
        SetBottomMost(true);
        SetClickThrough(Cfg.Locked);
    }

    private void UpdateTime()
    {
        var now = DateTime.Now;
        bool zh = string.Equals(Cfg.Clock.DateFormat, "zh", StringComparison.OrdinalIgnoreCase);

        // 背景大号连笔花体星期始终用英文（Great Vibes / Alex Brush 仅含拉丁花体字形），仅下方日期切换中/英
        WeekdayText.Text = now.ToString("dddd", _en);
        TimeText.Text = now.ToString("HH:mm");
        DateText.Text = zh ? now.ToString("M月d日", _zh) : now.ToString("d MMMM", _en);
    }

    private bool _placed;

    /// <summary>只在首次布局完成后定位一次，避免 Show() 后系统写入的坐标把默认位置覆盖掉。</summary>
    private void EnsurePlacement()
    {
        if (_placed || ActualWidth < 1) return;
        _placed = true;

        if (Cfg.ClockPlacement.Valid)
        {
            Left = Cfg.ClockPlacement.Left;
            Top = Cfg.ClockPlacement.Top;
            ClampToScreen();
            return;
        }

        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - ActualWidth) / 2;
        Top = wa.Top + 24;
    }

    private void ClampToScreen()
    {
        double vl = SystemParameters.VirtualScreenLeft;
        double vt = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth;
        double vh = SystemParameters.VirtualScreenHeight;

        if (Left + ActualWidth < vl + 30 || Left > vl + vw - 30 || Top + ActualHeight < vt + 10 || Top > vt + vh - 10)
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + (wa.Width - ActualWidth) / 2;
            Top = wa.Top + 24;
        }
    }

    private void SavePlacement()
    {
        Cfg.ClockPlacement = new Placement { Left = Left, Top = Top, Valid = true };
        Host.ConfigStore.Save(Cfg);
    }

    public void ResetPosition()
    {
        Cfg.ClockPlacement = new Placement();
        UpdateLayout();
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - ActualWidth) / 2;
        Top = wa.Top + 24;
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Cfg.Locked) return;
        BeginDrag();
    }
}
