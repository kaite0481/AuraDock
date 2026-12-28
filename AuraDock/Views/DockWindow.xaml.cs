using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AuraDock.Models;
using AuraDock.Services;

namespace AuraDock.Views;

public partial class DockWindow : WidgetWindowBase
{
    private sealed class ItemAnim
    {
        public double Sx = 1, Sy = 1, Vsx, Vsy;
        public double Lift, VLift;
        public double Angle, VAngle;
        public double Glow, VGlow;
        public double Dot, VDot;
        public double OffsetX, VOffsetX;

        public double TSx = 1, TSy = 1, TLift, TAngle, TGlow, TDot, TOffsetX;
    }

    private readonly List<DockItemView> _views = new();
    private readonly List<ItemAnim> _anims = new();
    private readonly DispatcherTimer _binTimer;
    private readonly DispatcherTimer _runningTimer;

    private DockItemView? _dragView;
    private Point _dragStart;
    private bool _dragging;
    private bool _removeArmed;
    private bool _binFull;

    private int _hoverIndex = -1;
    private bool _animating;
    private TimeSpan _lastFrame;

    private App Host => (App)Application.Current;
    private AppConfig Cfg => Host.Config;

    /// <summary>窗口顶边到图标实际顶部的透明预留距离（供短白音频条精准对齐）。</summary>
    public double VisualTopOffset => ItemsPanel.TopPad;

    public DockWindow()
    {
        InitializeComponent();
        DragFinished += (_, _) => SavePlacement();

        // 回收站状态查询会枚举所有驱动器，必须放后台线程且低频执行
        _binTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _binTimer.Tick += async (_, _) => await RefreshRecycleBinAsync();
        _binTimer.Start();

        // 每 1.2 秒刷新一次「运行中」指示点
        _runningTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _runningTimer.Tick += (_, _) => RefreshRunningState();
        _runningTimer.Start();

        Closed += (_, _) =>
        {
            _binTimer.Stop();
            _runningTimer.Stop();
            CompositionTarget.Rendering -= OnRendering;
            _animating = false;
        };
    }

    #region 构建

    public void Rebuild()
    {
        Cfg.EnsureItems();
        ItemsPanel.Children.Clear();
        _views.Clear();
        _anims.Clear();
        _hoverIndex = -1;

        var tipStyle = (Style)FindResource("DockToolTip");
        foreach (var item in Cfg.Items!)
        {
            var view = new DockItemView(item)
            {
                BaseSize = Cfg.Dock.IconSize,
                BottomPad = ItemsPanel.BottomPad,
                ShowReflection = Cfg.Dock.ShowReflection,
                ReflectionRatio = Cfg.Dock.ReflectionRatio,
                CeramicBase = Cfg.Dock.CeramicBase,
                Icon = ShellInteropService.GetIcon(item, Host.ConfigStore.IconCacheFolder)
            };

            var tip = new ToolTip { Content = item.Name, Style = tipStyle, Placement = PlacementMode.Top };
            view.ToolTip = tip;
            ToolTipService.SetInitialShowDelay(view, 380);
            ToolTipService.SetBetweenShowDelay(view, 60);

            view.MouseLeftButtonDown += Item_MouseDown;
            view.MouseDown += Item_AnyMouseDown;
            view.MouseMove += Item_MouseMove;
            view.MouseLeftButtonUp += Item_MouseUp;
            view.MouseRightButtonUp += Item_MouseRight;

            ItemsPanel.Children.Add(view);
            _views.Add(view);
            _anims.Add(new ItemAnim());
        }

        RefreshRecycleBin(force: true);
        UpdateSizeAndPosition();
    }

    public void ApplySettings()
    {
        var d = Cfg.Dock;
        ItemsPanel.BaseSize = d.IconSize;
        ItemsPanel.Spacing = d.Spacing;
        ItemsPanel.ReflectionRatio = d.ReflectionRatio;
        ItemsPanel.CeramicBase = d.CeramicBase;
        ItemsPanel.InvalidateMeasure();
        ItemsPanel.InvalidateVisual();

        Opacity = Math.Clamp(d.Opacity, 0.2, 1.0);

        foreach (var v in _views)
        {
            v.BaseSize = d.IconSize;
            v.BottomPad = ItemsPanel.BottomPad;
            v.ShowReflection = d.ShowReflection;
            v.ReflectionRatio = d.ReflectionRatio;
            v.CeramicBase = d.CeramicBase;
            v.InvalidateVisual();
        }

        UpdateSizeAndPosition();
        SetClickThrough(false);
        SetBottomMost(!Cfg.DockTopmost);
        if (Cfg.DockTopmost) ApplyTopmost(true);

        OnHoverChanged(-1);
    }

    private void UpdateSizeAndPosition()
    {
        var d = Cfg.Dock;
        int n = ItemsPanel.Children.Count;
        double slot = d.IconSize + d.Spacing;
        double content = n > 0 ? n * slot - d.Spacing : 40;
        double w = content + ItemsPanel.SidePad * 2;
        double h = d.IconSize * (1 + d.ReflectionRatio) + 2 + ItemsPanel.TopPad + ItemsPanel.BottomPad;

        bool had = !double.IsNaN(Left) && Width > 0;
        double oldW = had ? Width : 0;
        double oldLeft = had ? Left : 0;
        double oldH = had ? Height : 0;

        Width = w;
        Height = h;

        // 高度变化时保持底边不动（图标大小切换后不会整体漂移）
        if (had) Top += oldH - h;

        if (Cfg.DockPlacement.Valid)
        {
            if (had)
            {
                Left = oldLeft + (oldW - w) / 2;
                Cfg.DockPlacement.Left = Left;
                Cfg.DockPlacement.Top = Top;
            }
            else
            {
                Left = Cfg.DockPlacement.Left;
                Top = Cfg.DockPlacement.Top;
            }
        }
        else
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + (wa.Width - w) / 2;
            Top = wa.Bottom - h - 14;
        }

        ClampToScreen();
        if (!Cfg.ShortPlacement.Valid) Host.ShortVis?.SyncToDock();
    }

    private void ClampToScreen()
    {
        double vl = SystemParameters.VirtualScreenLeft;
        double vt = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth;
        double vh = SystemParameters.VirtualScreenHeight;

        bool off = Left + Width < vl + 40 || Left > vl + vw - 40 ||
                   Top + Height < vt + 20 || Top > vt + vh - 20;

        if (off)
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + (wa.Width - Width) / 2;
            Top = wa.Bottom - Height - 14;
        }
    }

    private void SavePlacement()
    {
        Cfg.DockPlacement = new Placement { Left = Left, Top = Top, Valid = true };
        Host.ConfigStore.Save(Cfg);
    }

    public void CenterOnScreen()
    {
        Cfg.DockPlacement = new Placement();
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Bottom - Height - 14;
    }

    #endregion

    #region 弹簧动画引擎

    private void OnHoverChanged(int index)
    {
        if (index == _hoverIndex) return;

        if (index >= 0 && index < _anims.Count)
        {
            var a = _anims[index];
            switch (Cfg.Dock.HoverEffect)
            {
                case DockHoverEffect.JellySquash:
                    a.Vsy = -3.4;
                    a.Vsx = 2.4;
                    break;
                case DockHoverEffect.PlayfulTilt:
                    a.VAngle = 140;
                    break;
                case DockHoverEffect.SpringBounce:
                    a.VLift = 55;
                    break;
            }
        }

        _hoverIndex = index;
        EnsureAnimating();
    }

    private void EnsureAnimating()
    {
        if (_animating) return;
        _animating = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs args) return;
        var now = args.RenderingTime;
        if (now == _lastFrame) return;

        double dt = _lastFrame == TimeSpan.Zero ? 0.016 : (now - _lastFrame).TotalSeconds;
        _lastFrame = now;
        dt = Math.Clamp(dt, 0.001, 0.033);

        if (!Step(dt))
        {
            CompositionTarget.Rendering -= OnRendering;
            _animating = false;
        }
    }

    private bool Step(double dt)
    {
        int n = _views.Count;
        if (n == 0) return false;

        var d = Cfg.Dock;
        bool magnify = d.HoverMagnify;
        var effect = d.HoverEffect;
        double baseSize = d.IconSize;

        // 1) 目标值
        for (int i = 0; i < n; i++)
        {
            var a = _anims[i];
            double dist = _hoverIndex < 0 ? 99 : Math.Abs(i - _hoverIndex);
            double f = 0;
            if (magnify && _hoverIndex >= 0)
            {
                double sigma = effect switch
                {
                    DockHoverEffect.SpringBounce => 0.72,
                    DockHoverEffect.JellySquash => 0.62,
                    DockHoverEffect.FloatGlow => 1.20,
                    DockHoverEffect.PlayfulTilt => 0.90,
                    DockHoverEffect.SubtleFocus => 0.80,
                    _ => 1.00
                };
                f = Math.Exp(-(dist * dist) / sigma);
            }

            a.TAngle = 0;
            switch (effect)
            {
                case DockHoverEffect.SpringBounce:
                    a.TSx = a.TSy = 1 + 0.16 * f;
                    a.TLift = 14 * f;
                    a.TGlow = 0;
                    a.TDot = 0;
                    break;
                case DockHoverEffect.MacMagnify:
                    double para = magnify && _hoverIndex >= 0
                        ? Math.Max(0, 1 - (dist / 2.2) * (dist / 2.2))
                        : 0;
                    a.TSx = a.TSy = 1 + 0.38 * para;
                    a.TLift = 0;
                    a.TGlow = 0;
                    a.TDot = 0;
                    break;
                case DockHoverEffect.JellySquash:
                    a.TSx = a.TSy = 1 + 0.12 * f;
                    a.TLift = 0;
                    a.TGlow = 0;
                    a.TDot = 0;
                    break;
                case DockHoverEffect.FloatGlow:
                    a.TSx = a.TSy = 1 + 0.10 * f;
                    a.TLift = 10 * f;
                    a.TGlow = f;
                    a.TDot = 0;
                    break;
                case DockHoverEffect.PlayfulTilt:
                    a.TSx = a.TSy = 1 + 0.18 * f;
                    a.TLift = 6 * f;
                    a.TGlow = 0;
                    a.TDot = 0;
                    break;
                default: // SubtleFocus
                    a.TSx = a.TSy = 1 + 0.14 * f;
                    a.TLift = 0;
                    a.TGlow = 0;
                    a.TDot = f;
                    break;
            }
        }

        // 2) 波浪放大：横向外推，让出空间（纯位移，不改布局）
        if (effect == DockHoverEffect.MacMagnify)
        {
            double total = 0;
            var expand = new double[n];
            for (int i = 0; i < n; i++)
            {
                expand[i] = Math.Max(0, baseSize * (_anims[i].TSx - 1));
                total += expand[i];
            }
            double acc = 0;
            for (int i = 0; i < n; i++)
            {
                _anims[i].TOffsetX = acc - total / 2;
                acc += expand[i];
            }
        }
        else
        {
            for (int i = 0; i < n; i++) _anims[i].TOffsetX = 0;
        }

        // 3) 弹簧积分
        bool moving = false;
        for (int i = 0; i < n; i++)
        {
            var a = _anims[i];
            var v = _views[i];

            double k = 320, c = 14;
            switch (effect)
            {
                case DockHoverEffect.MacMagnify: k = 380; c = 26; break;
                case DockHoverEffect.JellySquash: k = 260; c = 9; break;
                case DockHoverEffect.FloatGlow: k = 220; c = 22; break;
                case DockHoverEffect.PlayfulTilt: k = 300; c = 12; break;
                case DockHoverEffect.SubtleFocus: k = 300; c = 24; break;
            }

            a.Sx = Spring(a.Sx, ref a.Vsx, a.TSx, k, c, dt, ref moving);
            a.Sy = Spring(a.Sy, ref a.Vsy, a.TSy, k, c, dt, ref moving);
            a.Lift = Spring(a.Lift, ref a.VLift, a.TLift, k, c, dt, ref moving);
            a.Angle = Spring(a.Angle, ref a.VAngle, a.TAngle, 200, 8, dt, ref moving);
            a.Glow = Spring(a.Glow, ref a.VGlow, a.TGlow, 180, 20, dt, ref moving);
            a.Dot = Spring(a.Dot, ref a.VDot, a.TDot, 300, 24, dt, ref moving);
            a.OffsetX = Spring(a.OffsetX, ref a.VOffsetX, a.TOffsetX, 380, 26, dt, ref moving);

            v.ScaleX = a.Sx;
            v.ScaleY = a.Sy;
            v.Lift = a.Lift;
            v.Angle = a.Angle;
            v.Glow = a.Glow;
            v.Dot = a.Dot;
            v.OffsetX = a.OffsetX;
            v.InvalidateVisual();
        }

        return moving;
    }

    private static double Spring(double x, ref double v, double target, double k, double c, double dt, ref bool moving)
    {
        double a = (target - x) * k - v * c;
        v += a * dt;
        x += v * dt;

        if (Math.Abs(x - target) < 0.0006 && Math.Abs(v) < 0.004)
        {
            x = target;
            v = 0;
        }
        else
        {
            moving = true;
        }
        return x;
    }

    #endregion

    #region 悬停 / 拖动

    private void Root_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragging) return;
        var p = e.GetPosition(ItemsPanel);
        double x = p.X - ItemsPanel.SidePad;
        int idx = (int)Math.Floor(x / ItemsPanel.SlotWidth);
        if (idx < 0 || idx >= _views.Count) idx = -1;
        if (p.Y < ItemsPanel.TopPad - 14) idx = -1;
        OnHoverChanged(idx);
    }

    private void Root_MouseLeave(object sender, MouseEventArgs e) => OnHoverChanged(-1);

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DockItemView) return;
        if (Cfg.Locked) return;
        BeginDrag();
    }

    private void Item_AnyMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && sender is DockItemView view)
        {
            ShellInteropService.Launch(view.Item);
            e.Handled = true;
        }
    }

    private void Item_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        _dragView = (DockItemView)sender;
        _dragStart = e.GetPosition(this);
        _dragging = false;
        _removeArmed = false;
        _dragView.CaptureMouse();
        e.Handled = true;
    }

    private void Item_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragView == null || e.LeftButton != MouseButtonState.Pressed) return;

        var p = e.GetPosition(this);
        if (!_dragging && (Math.Abs(p.X - _dragStart.X) > 6 || Math.Abs(p.Y - _dragStart.Y) > 6))
        {
            _dragging = true;
            _dragView.Opacity = 0.55;
            OnHoverChanged(-1);
        }

        if (!_dragging) return;

        var local = e.GetPosition(ItemsPanel);
        ItemsPanel.InsertIndex = IndexFromX(local.X);

        _removeArmed = p.Y < -70 || p.Y > Height + 70 || p.X < -70 || p.X > Width + 70;
        RemoveHint.Visibility = _removeArmed ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void Item_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragView == null) return;
        var view = _dragView;
        _dragView = null;
        int to = ItemsPanel.InsertIndex;
        bool remove = _removeArmed;

        view.ReleaseMouseCapture();
        view.Opacity = 1;
        ItemsPanel.InsertIndex = -1;
        RemoveHint.Visibility = Visibility.Collapsed;

        int from = _views.IndexOf(view);

        if (_dragging)
        {
            _dragging = false;
            if (remove && from >= 0) RemoveAt(from);
            else if (from >= 0) MoveItem(from, to);
        }
        else
        {
            // iOS 风格轻量点击反馈：轻微按压回弹 + 柔润微音
            if (from >= 0 && from < _anims.Count)
            {
                var a = _anims[from];
                a.Vsx = -1.8;
                a.Vsy = -2.2;
                a.VLift = Math.Max(a.VLift, 36);
                EnsureAnimating();
            }
            UiFeedbackService.PlayDockClick();

            // Shift+左键强制新开实例；普通点击若已在运行则切到它的窗口，否则启动
            bool forceNew = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (forceNew || view.Item.IsSpecial || !DockWindowTracker.Activate(view.Item))
                ShellInteropService.Launch(view.Item);
            else
                DockWindowTracker.Invalidate();
        }

        _removeArmed = false;
        e.Handled = true;
    }

    private int IndexFromX(double x)
    {
        double slot = ItemsPanel.SlotWidth;
        if (slot <= 1) return 0;
        int idx = (int)Math.Round((x - ItemsPanel.SidePad) / slot);
        return Math.Clamp(idx, 0, Cfg.Items?.Count ?? 0);
    }

    private void MoveItem(int from, int to)
    {
        var items = Cfg.Items!;
        if (from < 0 || from >= items.Count) return;
        var item = items[from];
        items.RemoveAt(from);
        if (to > from) to--;
        to = Math.Clamp(to, 0, items.Count);
        items.Insert(to, item);
        Rebuild();
        Host.ConfigStore.Save(Cfg);
    }

    private void RemoveAt(int index)
    {
        var items = Cfg.Items!;
        if (index < 0 || index >= items.Count) return;
        items.RemoveAt(index);
        Rebuild();
        Host.ConfigStore.Save(Cfg);
    }

    #endregion

    #region 右键菜单

    private void Root_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DockItemView) return;
        ShowMenu(null);
        e.Handled = true;
    }

    private void Item_MouseRight(object sender, MouseButtonEventArgs e)
    {
        ShowMenu((DockItemView)sender);
        e.Handled = true;
    }

    private void ShowMenu(DockItemView? view)
    {
        var style = (Style)FindResource("DarkMenuItem");
        var sepStyle = (Style)FindResource("DarkSeparator");
        var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu") };

        if (view != null)
        {
            var item = view.Item;
            bool running = !item.IsSpecial && DockWindowTracker.IsRunning(item);

            if (running)
            {
                var focus = new MenuItem { Header = "切换到窗口", Style = style };
                focus.Click += (_, _) => DockWindowTracker.Activate(item);
                menu.Items.Add(focus);

                var newWin = new MenuItem { Header = "新建窗口 / 再开一个", Style = style };
                newWin.Click += (_, _) => ShellInteropService.Launch(item);
                menu.Items.Add(newWin);

                var closeWin = new MenuItem { Header = "关闭窗口", Style = style };
                closeWin.Click += (_, _) =>
                {
                    DockWindowTracker.CloseWindows(item);
                    RefreshRunningState();
                };
                menu.Items.Add(closeWin);
            }
            else
            {
                var open = new MenuItem { Header = "打开", Style = style };
                open.Click += (_, _) => ShellInteropService.Launch(item);
                menu.Items.Add(open);
            }

            if (!item.IsSpecial)
            {
                var admin = new MenuItem { Header = "以管理员身份运行", Style = style };
                admin.Click += (_, _) => ShellInteropService.Launch(item, asAdmin: true);
                menu.Items.Add(admin);

                var locate = new MenuItem { Header = "打开文件所在位置", Style = style };
                locate.Click += (_, _) => ShellInteropService.OpenFileLocation(item);
                menu.Items.Add(locate);
            }
            else if (item.Kind == DockItemKind.RecycleBin)
            {
                var empty = new MenuItem { Header = "清空回收站", Style = style };
                empty.Click += (_, _) =>
                {
                    ShellInteropService.EmptyRecycleBin();
                    RefreshRecycleBin(force: true);
                };
                menu.Items.Add(empty);
            }

            var remove = new MenuItem { Header = "从应用栏移除", Style = style };
            remove.Click += (_, _) =>
            {
                int i = _views.IndexOf(view);
                if (i >= 0) RemoveAt(i);
            };
            menu.Items.Add(remove);

            menu.Items.Add(new Separator { Style = sepStyle });
        }

        // —— 快捷设置区 ——
        var fxMenu = new MenuItem { Header = "悬停特效", Style = style };
        foreach (var (effect, name) in DockEffects.All)
        {
            var mi = new MenuItem
            {
                Header = name,
                Style = style,
                IsCheckable = true,
                IsChecked = Cfg.Dock.HoverEffect == effect
            };
            var captured = effect;
            mi.Click += (_, _) =>
            {
                Cfg.Dock.HoverEffect = captured;
                Host.ConfigStore.Save(Cfg);
                Host.NotifyConfigChanged();
                OnHoverChanged(-1);
                EnsureAnimating();
            };
            fxMenu.Items.Add(mi);
        }
        menu.Items.Add(fxMenu);

        var sizeMenu = new MenuItem { Header = "图标大小", Style = style };
        foreach (var (px, name) in new[] { (48.0, "小 48px"), (56.0, "中 56px"), (64.0, "大 64px"), (72.0, "特大 72px") })
        {
            var mi = new MenuItem
            {
                Header = name,
                Style = style,
                IsCheckable = true,
                IsChecked = Math.Abs(Cfg.Dock.IconSize - px) < 0.5
            };
            var captured = px;
            mi.Click += (_, _) =>
            {
                Cfg.Dock.IconSize = captured;
                ApplySettings();
                Host.ConfigStore.Save(Cfg);
                Host.NotifyConfigChanged();
            };
            sizeMenu.Items.Add(mi);
        }
        menu.Items.Add(sizeMenu);

        var refl = new MenuItem
        {
            Header = "显示镜面倒影",
            Style = style,
            IsCheckable = true,
            IsChecked = Cfg.Dock.ShowReflection
        };
        refl.Click += (_, _) =>
        {
            Cfg.Dock.ShowReflection = !Cfg.Dock.ShowReflection;
            ApplySettings();
            Host.ConfigStore.Save(Cfg);
            Host.NotifyConfigChanged();
        };
        menu.Items.Add(refl);

        var topmost = new MenuItem
        {
            Header = "应用栏始终置顶",
            Style = style,
            IsCheckable = true,
            IsChecked = Cfg.DockTopmost
        };
        topmost.Click += (_, _) =>
        {
            Cfg.DockTopmost = !Cfg.DockTopmost;
            Host.ApplyConfig();
            Host.ConfigStore.Save(Cfg);
            Host.NotifyConfigChanged();
        };
        menu.Items.Add(topmost);

        var center = new MenuItem { Header = "一键底部居中", Style = style };
        center.Click += (_, _) =>
        {
            CenterOnScreen();
            SavePlacement();
        };
        menu.Items.Add(center);

        menu.Items.Add(new Separator { Style = sepStyle });

        var locked = new MenuItem
        {
            Header = "锁定组件位置",
            Style = style,
            IsCheckable = true,
            IsChecked = Cfg.Locked
        };
        locked.Click += (_, _) =>
        {
            Cfg.Locked = !Cfg.Locked;
            Host.ApplyConfig();
            Host.ConfigStore.Save(Cfg);
            Host.NotifyConfigChanged();
        };
        menu.Items.Add(locked);

        var panel = new MenuItem { Header = "打开完整控制面板…", Style = style };
        panel.Click += (_, _) => Host.ShowControlPanel();
        menu.Items.Add(panel);

        if (view != null)
        {
            menu.PlacementTarget = view;
            menu.Placement = PlacementMode.Top;
        }
        else
        {
            menu.Placement = PlacementMode.MousePoint;
        }

        menu.IsOpen = true;
    }

    #endregion

    #region 外部拖入

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        ItemsPanel.InsertIndex = IndexFromX(e.GetPosition(ItemsPanel).X);
        e.Handled = true;
    }

    private void Root_DragLeave(object sender, DragEventArgs e)
    {
        ItemsPanel.InsertIndex = -1;
    }

    private void Root_Drop(object sender, DragEventArgs e)
    {
        ItemsPanel.InsertIndex = -1;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (files == null || files.Length == 0) return;

        var items = Cfg.Items!;
        int idx = Math.Clamp(IndexFromX(e.GetPosition(ItemsPanel).X), 0, items.Count);

        foreach (var path in files.Take(16))
        {
            try
            {
                var item = ShellInteropService.CreateFromPath(path);
                // 兼容微软商店 / UWP 快捷方式（.lnk 解析出的 Target 可能为空，但 SourcePath 可正常启动）
                if (string.IsNullOrEmpty(item.Target) && string.IsNullOrEmpty(item.SourcePath) && item.Kind != DockItemKind.Folder)
                    continue;

                // 避免重复拖入同一个条目
                bool dup = items.Any(existing =>
                    (!string.IsNullOrEmpty(item.SourcePath) &&
                     string.Equals(existing.SourcePath, item.SourcePath, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(item.Target) &&
                     string.Equals(existing.Target, item.Target, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(existing.Arguments, item.Arguments, StringComparison.OrdinalIgnoreCase)));
                if (dup) continue;

                items.Insert(idx++, item);
            }
            catch { }
        }

        Rebuild();
        Host.ConfigStore.Save(Cfg);
        e.Handled = true;
    }

    #endregion

    #region 运行中指示

    private void RefreshRunningState()
    {
        if (_views.Count == 0) return;
        DockWindowTracker.Invalidate();

        bool changed = false;
        foreach (var v in _views)
        {
            bool running = DockWindowTracker.IsRunning(v.Item);
            if (v.IsRunning != running)
            {
                v.IsRunning = running;
                changed = true;
            }
        }

        if (changed)
        {
            foreach (var v in _views) v.InvalidateVisual();
        }
    }

    #endregion

    #region 回收站状态

    private async Task RefreshRecycleBinAsync(bool force = false)
    {
        bool hasBin = Cfg.Items?.Any(i => i.Kind == DockItemKind.RecycleBin) == true;
        if (!hasBin) return;

        bool full = await Task.Run(() => ShellInteropService.GetRecycleBinItemCount() > 0);
        if (!force && full == _binFull) return;
        _binFull = full;

        var icon = ShellInteropService.GetRecycleBinIcon(full);
        if (icon == null) return;

        foreach (var v in _views.Where(v => v.Item.Kind == DockItemKind.RecycleBin))
        {
            v.Icon = icon;
            v.InvalidateVisual();
        }
    }

    private void RefreshRecycleBin(bool force = false)
    {
        _ = RefreshRecycleBinAsync(force);
    }

    #endregion
}
