using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AuraDock.Services;

namespace AuraDock.Views;

/// <summary>
/// 专属打赏页的可爱像素萌宠互动舞台（纯 WPF 矢量像素矩阵 + 60/30fps 轻量帧循环）：
/// 包含彩虹跑道、巡逻栗子仔、呼呼大睡小蓝鲸、三层叠叠乐萌宠塔、巫师帽小精灵，
/// 点击任意小宠物会跳跃、飘出像素爱心气泡并伴随轻柔提示音效。
/// </summary>
public sealed class PixelPetPlayground : UserControl
{
    private const double PixelUnit = 3.0;
    private const double GroundY = 108.0;

    private readonly Canvas _stage;
    private readonly DispatcherTimer _timer;
    private readonly Random _rng = new();

    private readonly List<TowerMember> _tower = new();
    private readonly List<ParticleItem> _particles = new();
    private readonly List<WalkerPet> _walkers = new();
    private SleepyWhale? _whale;
    private double _clockSec;
    private double _nextZzzSec = 0.25;
    private double _nextBlinkSec = 2.4;
    private double _blinkUntilSec = -1;
    private Border? _activeBubble;
    private double _bubbleHideAtSec = -1;

    private static readonly string[] CuteQuotes =
    {
        "干杯! 快乐水 +1 ♥",
        "rua~ 谢谢投喂!",
        "贴贴~ 今天也要开心",
        "熬夜写代码能量 +99",
        "喵呜~ 祝你暴富!",
        "呼噜噜~ 好喜欢你"
    };

    private sealed class WalkerPet
    {
        public required Canvas Root { get; init; }
        public required TranslateTransform Translate { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required FrameworkElement WalkA { get; init; }
        public required FrameworkElement WalkB { get; init; }
        public required string Name { get; init; }
        public double X { get; set; }
        public double MinX { get; init; }
        public double MaxX { get; init; }
        public double Speed { get; init; }
        public int Dir { get; set; } = 1;
        public double WidthPx { get; init; }
        public double HeightPx { get; init; }
        public double HopVelocity { get; set; }
        public double HopOffset { get; set; }
        public double PauseUntilSec { get; set; }
    }

    private sealed class TowerMember
    {
        public required Canvas Root { get; init; }
        public required TranslateTransform Translate { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required FrameworkElement OpenEyes { get; init; }
        public required FrameworkElement BlinkEyes { get; init; }
        public double BaseX { get; init; }
        public double BaseY { get; init; }
        public double WidthPx { get; init; }
        public double HeightPx { get; init; }
        public double HopOffset { get; set; }
        public double HopVelocity { get; set; }
        public double Phase { get; init; }
    }

    private sealed class SleepyWhale
    {
        public required Canvas Root { get; init; }
        public required TranslateTransform Translate { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required FrameworkElement SleepFace { get; init; }
        public required FrameworkElement AwakeFace { get; init; }
        public double CenterX { get; init; }
        public double BaseY { get; init; }
        public double AwakeUntilSec { get; set; } = -1;
        public double HopOffset { get; set; }
        public double HopVelocity { get; set; }
    }

    private sealed class ParticleItem
    {
        public required FrameworkElement Visual { get; init; }
        public required TranslateTransform Translate { get; init; }
        public double Age { get; set; }
        public double Life { get; init; }
        public double Vx { get; init; }
        public double Vy { get; init; }
    }

    public PixelPetPlayground()
    {
        Height = 122;
        Background = Brushes.Transparent;
        Cursor = Cursors.Hand;
        ClipToBounds = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        _stage = new Canvas
        {
            Height = 122,
            Background = Brushes.Transparent,
            ClipToBounds = true
        };
        RenderOptions.SetEdgeMode(_stage, EdgeMode.Aliased);
        Content = _stage;

        BuildStageVisuals();

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _timer.Tick += OnTick;

        Loaded += (_, _) =>
        {
            if (!_timer.IsEnabled) _timer.Start();
        };
        Unloaded += (_, _) => _timer.Stop();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && IsLoaded) _timer.Start();
            else _timer.Stop();
        };
        SizeChanged += (_, _) => LayoutGroundLine();
        MouseLeftButtonDown += OnStageClick;
    }

    private Border _groundBar = null!;
    private Border _groundGlow = null!;

    private void BuildStageVisuals()
    {
        var rainbow = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0xFB, 0x71, 0x85), 0.00),
                new GradientStop(Color.FromRgb(0xF5, 0x9E, 0x0B), 0.25),
                new GradientStop(Color.FromRgb(0x34, 0xD3, 0x99), 0.50),
                new GradientStop(Color.FromRgb(0x60, 0xA5, 0xFA), 0.75),
                new GradientStop(Color.FromRgb(0xBD, 0x30, 0xC7), 1.00)
            }
        };

        _groundGlow = new Border
        {
            Height = 6,
            Opacity = 0.28,
            CornerRadius = new CornerRadius(3),
            Background = rainbow,
            IsHitTestVisible = false
        };
        Canvas.SetTop(_groundGlow, GroundY - 1);
        _stage.Children.Add(_groundGlow);

        _groundBar = new Border
        {
            Height = 2.5,
            CornerRadius = new CornerRadius(1.25),
            Background = rainbow,
            IsHitTestVisible = false
        };
        Canvas.SetTop(_groundBar, GroundY);
        _stage.Children.Add(_groundBar);

        // 1) 左侧巡逻小栗子蘑菇仔
        BuildChestnutWalker(startX: 38, minX: 16, maxX: 92);

        // 2) 中左呼呼大睡小蓝鲸
        BuildSleepyWhale(x: 140);

        // 3) 中右三层叠叠乐萌宠塔（橘子熊底座 + 紫团子中层 + 奶白小龙猫顶层）
        BuildPetTower(towerX: 222);

        // 4) 右侧巡逻巫师帽小紫精
        BuildWizardWalker(startX: 320, minX: 286, maxX: 356);
    }

    private void LayoutGroundLine()
    {
        double w = ActualWidth > 10 ? ActualWidth : 410;
        _groundBar.Width = w;
        _groundGlow.Width = w;
    }

    private void BuildChestnutWalker(double startX, double minX, double maxX)
    {
        var palette = new Dictionary<char, Color>
        {
            ['C'] = Color.FromRgb(0x8D, 0x55, 0x38), // 深栗子帽
            ['H'] = Color.FromRgb(0xB3, 0x73, 0x50), // 帽高光
            ['B'] = Color.FromRgb(0xDA, 0x7B, 0x58), // 暖橘身体
            ['E'] = Color.FromRgb(0x1E, 0x1E, 0x28), // 黑眼睛
            ['P'] = Color.FromRgb(0xFB, 0x8F, 0xA8), // 腮红
            ['L'] = Color.FromRgb(0xB9, 0x5E, 0x42), // 小脚丫
        };

        string[] frameA =
        {
            "   CCCCCC   ",
            "  CHHHHHHC  ",
            " CCCCCCCCCC ",
            " BBBBBBBBBB ",
            "BBEBPPPPBEBB",
            " BBBBBBBBBB ",
            "  LL    LL  "
        };
        string[] frameB =
        {
            "   CCCCCC   ",
            "  CHHHHHHC  ",
            " CCCCCCCCCC ",
            " BBBBBBBBBB ",
            "BBEBPPPPBEBB",
            " BBBBBBBBBB ",
            "   LL  LL   "
        };

        double w = frameA[0].Length * PixelUnit;
        double h = frameA.Length * PixelUnit;

        var wa = BuildSprite(frameA, palette, PixelUnit);
        var wb = BuildSprite(frameB, palette, PixelUnit);
        wb.Visibility = Visibility.Collapsed;

        var shadow = new Rectangle
        {
            Width = w * 0.72,
            Height = 3,
            RadiusX = 1.5,
            RadiusY = 1.5,
            Fill = new SolidColorBrush(Color.FromArgb(70, 0, 0, 0))
        };
        Canvas.SetLeft(shadow, w * 0.14);
        Canvas.SetTop(shadow, h - 1);

        var root = new Canvas { Width = w, Height = h, RenderTransformOrigin = new Point(0.5, 1.0) };
        root.Children.Add(shadow);
        root.Children.Add(wa);
        root.Children.Add(wb);

        var scale = new ScaleTransform(1, 1);
        var tx = new TranslateTransform(startX, GroundY - h + 1);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(tx);
        root.RenderTransform = tg;

        _stage.Children.Add(root);
        _walkers.Add(new WalkerPet
        {
            Root = root,
            Translate = tx,
            Scale = scale,
            WalkA = wa,
            WalkB = wb,
            Name = "小栗子",
            X = startX,
            MinX = minX,
            MaxX = maxX,
            Speed = 24,
            WidthPx = w,
            HeightPx = h
        });
    }

    private void BuildWizardWalker(double startX, double minX, double maxX)
    {
        var palette = new Dictionary<char, Color>
        {
            ['W'] = Color.FromRgb(0x4F, 0x41, 0x9B), // 巫师帽
            ['G'] = Color.FromRgb(0xFA, 0xCC, 0x15), // 小金星
            ['V'] = Color.FromRgb(0x7C, 0x62, 0xCF), // 紫色身体
            ['E'] = Color.FromRgb(0x16, 0x16, 0x22), // 眼睛
            ['P'] = Color.FromRgb(0xF4, 0x72, 0xB6), // 腮红
            ['F'] = Color.FromRgb(0x5B, 0x47, 0xA8), // 小脚
        };

        string[] frameA =
        {
            "    WW     ",
            "   WGWW    ",
            "  WWWWWW   ",
            " WWWWWWWW  ",
            " VVVVVVVV  ",
            "VVEVPPVEVV ",
            " VVVVVVVV  ",
            "  FF  FF   "
        };
        string[] frameB =
        {
            "    WW     ",
            "   WGWW    ",
            "  WWWWWW   ",
            " WWWWWWWW  ",
            " VVVVVVVV  ",
            "VVEVPPVEVV ",
            " VVVVVVVV  ",
            "   FFFF    "
        };

        double w = frameA[0].Length * PixelUnit;
        double h = frameA.Length * PixelUnit;

        var wa = BuildSprite(frameA, palette, PixelUnit);
        var wb = BuildSprite(frameB, palette, PixelUnit);
        wb.Visibility = Visibility.Collapsed;

        var root = new Canvas { Width = w, Height = h, RenderTransformOrigin = new Point(0.5, 1.0) };
        root.Children.Add(wa);
        root.Children.Add(wb);

        var scale = new ScaleTransform(-1, 1);
        var tx = new TranslateTransform(startX, GroundY - h + 1);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(tx);
        root.RenderTransform = tg;

        _stage.Children.Add(root);
        _walkers.Add(new WalkerPet
        {
            Root = root,
            Translate = tx,
            Scale = scale,
            WalkA = wa,
            WalkB = wb,
            Name = "星帽精灵",
            X = startX,
            MinX = minX,
            MaxX = maxX,
            Speed = 19,
            Dir = -1,
            WidthPx = w,
            HeightPx = h
        });
    }

    private void BuildSleepyWhale(double x)
    {
        var palette = new Dictionary<char, Color>
        {
            ['B'] = Color.FromRgb(0x25, 0x63, 0xEB), // 深宝蓝背
            ['L'] = Color.FromRgb(0x60, 0xA5, 0xFA), // 亮天蓝腰线
            ['W'] = Color.FromRgb(0xDB, 0xEA, 0xFE), // 奶白肚皮
            ['E'] = Color.FromRgb(0x0F, 0x17, 0x2A), // 眼睛
            ['P'] = Color.FromRgb(0xFB, 0x71, 0x85), // 腮红
        };

        string[] sleepGrid =
        {
            "  BBBBBBBBB     ",
            " BBBBBBBBBBB  B ",
            "BBEEBBBBBEEBBBB ",
            "BBPBBBBBBBPBBB  ",
            " LLLLLLLLLLL    ",
            "  WWWWWWWWW     "
        };
        string[] awakeGrid =
        {
            "  BBBBBBBBB   B ",
            " BBBBBBBBBBB BB ",
            "BBWEBBBBBEWBBB  ",
            "BBPBBBBBBBPBBB  ",
            " LLLLLLLLLLL    ",
            "  WWWWWWWWW     "
        };

        double w = sleepGrid[0].Length * PixelUnit;
        double h = sleepGrid.Length * PixelUnit;
        double baseY = GroundY - h + 1;

        var sf = BuildSprite(sleepGrid, palette, PixelUnit);
        var af = BuildSprite(awakeGrid, palette, PixelUnit);
        af.Visibility = Visibility.Collapsed;

        var pad = new Rectangle
        {
            Width = w * 0.72,
            Height = 3,
            RadiusX = 1.5,
            RadiusY = 1.5,
            Fill = new SolidColorBrush(Color.FromArgb(95, 190, 210, 255))
        };
        Canvas.SetLeft(pad, 3);
        Canvas.SetTop(pad, h - 2);

        var root = new Canvas { Width = w, Height = h, RenderTransformOrigin = new Point(0.5, 1.0) };
        root.Children.Add(pad);
        root.Children.Add(sf);
        root.Children.Add(af);

        var scale = new ScaleTransform(1, 1);
        var tx = new TranslateTransform(x, baseY);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(tx);
        root.RenderTransform = tg;

        _stage.Children.Add(root);
        _whale = new SleepyWhale
        {
            Root = root,
            Translate = tx,
            Scale = scale,
            SleepFace = sf,
            AwakeFace = af,
            CenterX = x + w * 0.45,
            BaseY = baseY
        };
    }

    private void BuildPetTower(double towerX)
    {
        // 1) 底层 · 暖橘方糕兽（带小茶杯）
        var bottomPal = new Dictionary<char, Color>
        {
            ['O'] = Color.FromRgb(0xD9, 0x6B, 0x4B),
            ['H'] = Color.FromRgb(0xEA, 0x8F, 0x70),
            ['C'] = Color.FromRgb(0xE2, 0xE8, 0xF0), // 头顶托盘/垫子
            ['E'] = Color.FromRgb(0x18, 0x18, 0x24),
            ['P'] = Color.FromRgb(0xFB, 0x8F, 0xA8),
            ['M'] = Color.FromRgb(0xC8, 0xB8, 0x9A), // 旁边小茶杯
        };
        string[] botOpen =
        {
            "  CCCCCCCCCC  ",
            " OOOOOOOOOOOO ",
            "OHOOOOOOOOOOHO",
            "OOEOOOOOOOEOOO",
            "OOOPOOOOOOPOOO",
            " OOOOOOOOOOOO ",
            " OOOOOOOOOOOO ",
            "  OO  OO  OO M"
        };
        string[] botBlink =
        {
            "  CCCCCCCCCC  ",
            " OOOOOOOOOOOO ",
            "OHOOOOOOOOOOHO",
            "OOHHOOOOOOHHOO",
            "OOOPOOOOOOPOOO",
            " OOOOOOOOOOOO ",
            " OOOOOOOOOOOO ",
            "  OO  OO  OO M"
        };

        // 2) 中层 · 薰衣草紫团子
        var midPal = new Dictionary<char, Color>
        {
            ['V'] = Color.FromRgb(0x95, 0x75, 0xE6),
            ['L'] = Color.FromRgb(0xB9, 0xA3, 0xF7),
            ['S'] = Color.FromRgb(0xE2, 0xE8, 0xF0),
            ['E'] = Color.FromRgb(0x18, 0x18, 0x24),
            ['P'] = Color.FromRgb(0xF4, 0x72, 0xB6),
        };
        string[] midOpen =
        {
            "  LL      LL ",
            " VVVVVVVVVVV ",
            "VVEVVVVVVEVVV",
            "VVPBBBBBBPVVV".Replace('B', 'V'),
            " VVVVVVVVVVV ",
            " VVVVVVVVVVV ",
            "  VV  VV  VV "
        };
        string[] midBlink =
        {
            "  LL      LL ",
            " VVVVVVVVVVV ",
            "VVLVVVVVVLVVV",
            "VVPVVVVVVPVVV",
            " VVVVVVVVVVV ",
            " VVVVVVVVVVV ",
            "  VV  VV  VV "
        };

        // 3) 顶层 · 奶白六角小龙猫
        var topPal = new Dictionary<char, Color>
        {
            ['W'] = Color.FromRgb(0xE8, 0xEE, 0xFA),
            ['S'] = Color.FromRgb(0xC0, 0xCE, 0xEB),
            ['A'] = Color.FromRgb(0x9A, 0xAF, 0xDC), // 羽翼耳尖
            ['E'] = Color.FromRgb(0x18, 0x18, 0x28),
            ['P'] = Color.FromRgb(0xFB, 0x71, 0x85),
        };
        string[] topOpen =
        {
            "A  SS    SS  A",
            "AAWWWWWWWWWWAA",
            " SWWWWWWWWWWS ",
            " WWEWWWWWWWEW ",
            " WWPWWWWWWPWW ",
            " WWWWWWWWWWWW ",
            "  SS      SS  "
        };
        string[] topBlink =
        {
            "A  SS    SS  A",
            "AAWWWWWWWWWWAA",
            " SWWWWWWWWWWS ",
            " WWSSWWWWSSWW ",
            " WWPWWWWWWPWW ",
            " WWWWWWWWWWWW ",
            "  SS      SS  "
        };

        double botH = botOpen.Length * PixelUnit;
        double midH = midOpen.Length * PixelUnit;
        double topH = topOpen.Length * PixelUnit;

        double botY = GroundY - botH + 1;
        double midY = botY - midH + 3;
        double topY = midY - topH + 3;

        AddTowerMember(botOpen, botBlink, bottomPal, towerX, botY, phase: 0.0);
        AddTowerMember(midOpen, midBlink, midPal, towerX + 3, midY, phase: 0.9);
        AddTowerMember(topOpen, topBlink, topPal, towerX + 1, topY, phase: 1.8);
    }

    private void AddTowerMember(string[] openGrid, string[] blinkGrid, Dictionary<char, Color> pal, double x, double y, double phase)
    {
        double w = openGrid[0].Length * PixelUnit;
        double h = openGrid.Length * PixelUnit;

        var open = BuildSprite(openGrid, pal, PixelUnit);
        var blink = BuildSprite(blinkGrid, pal, PixelUnit);
        blink.Visibility = Visibility.Collapsed;

        var root = new Canvas { Width = w, Height = h, RenderTransformOrigin = new Point(0.5, 1.0) };
        root.Children.Add(open);
        root.Children.Add(blink);

        var scale = new ScaleTransform(1, 1);
        var tx = new TranslateTransform(x, y);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(tx);
        root.RenderTransform = tg;

        _stage.Children.Add(root);
        _tower.Add(new TowerMember
        {
            Root = root,
            Translate = tx,
            Scale = scale,
            OpenEyes = open,
            BlinkEyes = blink,
            BaseX = x,
            BaseY = y,
            WidthPx = w,
            HeightPx = h,
            Phase = phase
        });
    }

    private static Canvas BuildSprite(string[] rows, Dictionary<char, Color> palette, double u)
    {
        var canvas = new Canvas
        {
            Width = rows[0].Length * u,
            Height = rows.Length * u
        };

        for (int r = 0; r < rows.Length; r++)
        {
            string row = rows[r];
            int c = 0;
            while (c < row.Length)
            {
                char ch = row[c];
                if (ch == ' ' || !palette.TryGetValue(ch, out Color color))
                {
                    c++;
                    continue;
                }

                int runEnd = c + 1;
                while (runEnd < row.Length && row[runEnd] == ch)
                    runEnd++;

                var rect = new Rectangle
                {
                    Width = (runEnd - c) * u,
                    Height = u,
                    Fill = new SolidColorBrush(color)
                };
                Canvas.SetLeft(rect, c * u);
                Canvas.SetTop(rect, r * u);
                canvas.Children.Add(rect);
                c = runEnd;
            }
        }

        return canvas;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        const double dt = 0.033;
        _clockSec += dt;

        // 统一偶尔眨眼
        if (_clockSec >= _nextBlinkSec)
        {
            _blinkUntilSec = _clockSec + 0.14;
            _nextBlinkSec = _clockSec + 2.4 + _rng.NextDouble() * 2.2;
        }
        bool blinking = _clockSec < _blinkUntilSec;

        // 1) 更新地面巡逻小宠
        foreach (var w in _walkers)
        {
            if (_clockSec >= w.PauseUntilSec)
            {
                w.X += w.Dir * w.Speed * dt;
                if (w.X <= w.MinX)
                {
                    w.X = w.MinX;
                    w.Dir = 1;
                    w.PauseUntilSec = _clockSec + 0.65;
                }
                else if (w.X >= w.MaxX)
                {
                    w.X = w.MaxX;
                    w.Dir = -1;
                    w.PauseUntilSec = _clockSec + 0.65;
                }
            }

            if (w.HopOffset != 0 || w.HopVelocity != 0)
            {
                w.HopVelocity += 280 * dt;
                w.HopOffset += w.HopVelocity * dt;
                if (w.HopOffset >= 0)
                {
                    w.HopOffset = 0;
                    w.HopVelocity = 0;
                }
            }

            bool stepB = ((int)(_clockSec * 6.5) % 2) == 1 && _clockSec >= w.PauseUntilSec;
            w.WalkA.Visibility = stepB ? Visibility.Collapsed : Visibility.Visible;
            w.WalkB.Visibility = stepB ? Visibility.Visible : Visibility.Collapsed;

            w.Scale.ScaleX = w.Dir >= 0 ? 1 : -1;
            w.Scale.ScaleY = w.HopOffset < -2 ? 1.08 : 1.0;
            w.Translate.X = w.X;
            w.Translate.Y = GroundY - w.HeightPx + 1 + w.HopOffset;
        }

        // 2) 更新睡觉小蓝鲸（呼吸 + 飘 Zzz）
        if (_whale != null)
        {
            bool awake = _clockSec < _whale.AwakeUntilSec;
            _whale.SleepFace.Visibility = awake ? Visibility.Collapsed : Visibility.Visible;
            _whale.AwakeFace.Visibility = awake ? Visibility.Visible : Visibility.Collapsed;

            if (_whale.HopOffset != 0 || _whale.HopVelocity != 0)
            {
                _whale.HopVelocity += 240 * dt;
                _whale.HopOffset += _whale.HopVelocity * dt;
                if (_whale.HopOffset >= 0)
                {
                    _whale.HopOffset = 0;
                    _whale.HopVelocity = 0;
                }
            }

            double breath = Math.Sin(_clockSec * 2.2) * 0.045;
            _whale.Scale.ScaleX = 1.0 - breath * 0.6;
            _whale.Scale.ScaleY = 1.0 + breath;
            _whale.Translate.Y = _whale.BaseY + _whale.HopOffset;

            if (!awake && _clockSec >= _nextZzzSec)
            {
                _nextZzzSec = _clockSec + 1.05;
                SpawnZzz(_whale.CenterX + 12, _whale.BaseY - 4);
            }
        }

        // 3) 更新叠叠乐三宝塔（波浪式轻盈弹动）
        foreach (var m in _tower)
        {
            m.OpenEyes.Visibility = blinking ? Visibility.Collapsed : Visibility.Visible;
            m.BlinkEyes.Visibility = blinking ? Visibility.Visible : Visibility.Collapsed;

            if (m.HopOffset != 0 || m.HopVelocity != 0)
            {
                m.HopVelocity += 260 * dt;
                m.HopOffset += m.HopVelocity * dt;
                if (m.HopOffset >= 0)
                {
                    m.HopOffset = 0;
                    m.HopVelocity = 0;
                }
            }

            double bob = Math.Sin(_clockSec * 3.1 + m.Phase) * 1.4;
            m.Scale.ScaleY = 1.0 + Math.Sin(_clockSec * 3.1 + m.Phase) * 0.03;
            m.Translate.Y = m.BaseY + bob * 0.6 + m.HopOffset;
        }

        // 4) 更新漂浮粒子（爱心 & Zzz）
        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            p.Age += dt;
            if (p.Age >= p.Life)
            {
                _stage.Children.Remove(p.Visual);
                _particles.RemoveAt(i);
                continue;
            }

            p.Translate.X += p.Vx * dt;
            p.Translate.Y += p.Vy * dt;
            double ratio = p.Age / p.Life;
            p.Visual.Opacity = ratio < 0.2 ? ratio / 0.2 : Math.Max(0, 1.0 - (ratio - 0.2) / 0.8);
        }

        // 5) 气泡超时收起
        if (_activeBubble != null && _clockSec >= _bubbleHideAtSec)
        {
            var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
            var dead = _activeBubble;
            _activeBubble = null;
            fadeOut.Completed += (_, _) => _stage.Children.Remove(dead);
            dead.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    private void OnStageClick(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(_stage);
        TriggerCelebrate(pos.X, pos.Y, customQuote: null);
    }

    /// <summary>外部按钮或点击舞台均可触发小宠物开心蹦跳与爱心气泡。</summary>
    public void TriggerCelebrate(double? clickX = null, double? clickY = null, string? customQuote = null)
    {
        UiFeedbackService.PlaySparkle();

        foreach (var w in _walkers)
            w.HopVelocity = -95 - _rng.Next(0, 35);

        for (int i = 0; i < _tower.Count; i++)
            _tower[i].HopVelocity = -65 - i * 24;

        if (_whale != null)
        {
            _whale.AwakeUntilSec = _clockSec + 2.4;
            _whale.HopVelocity = -72;
        }

        double hx = clickX ?? (_whale != null ? _whale.CenterX + 18 : 170);
        double hy = clickY ?? 68;

        for (int i = 0; i < 5; i++)
        {
            double spreadX = _tower.Count > 0 && clickX == null ? _rng.Next(20, 96) : _rng.Next(-32, 33);
            SpawnHeart(
                Math.Clamp((clickX ?? _whale?.CenterX ?? 180) + spreadX, 24, 376),
                Math.Clamp(hy + _rng.Next(-14, 14), 38, GroundY - 12));
        }

        string quote = !string.IsNullOrWhiteSpace(customQuote)
            ? customQuote
            : CuteQuotes[_rng.Next(CuteQuotes.Length)];
        // 气泡固定落在左侧低矮宠物上方的开阔天空区，永不遮挡右侧三层叠叠乐高塔
        ShowSpeechBubble(centerX: 112, topY: 14, quote);
    }

    private void SpawnZzz(double x, double y)
    {
        var tb = new TextBlock
        {
            Text = _rng.NextDouble() > 0.45 ? "z" : "Z",
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontWeight = FontWeights.Bold,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA5, 0xB4, 0xFC)),
            IsHitTestVisible = false
        };
        var tx = new TranslateTransform(x, y);
        tb.RenderTransform = tx;
        _stage.Children.Add(tb);

        _particles.Add(new ParticleItem
        {
            Visual = tb,
            Translate = tx,
            Life = 1.45,
            Vx = 8 + _rng.NextDouble() * 6,
            Vy = -18
        });
    }

    private void SpawnHeart(double x, double y)
    {
        var pal = new Dictionary<char, Color>
        {
            ['R'] = _rng.Next(3) switch
            {
                0 => Color.FromRgb(0xFB, 0x71, 0x85),
                1 => Color.FromRgb(0xF4, 0x72, 0xB6),
                _ => Color.FromRgb(0x38, 0xBD, 0xF8)
            }
        };
        string[] grid =
        {
            " R R ",
            "RRRRR",
            "RRRRR",
            " RRR ",
            "  R  "
        };
        var sprite = BuildSprite(grid, pal, 2.2);
        sprite.IsHitTestVisible = false;
        var tx = new TranslateTransform(x, y);
        sprite.RenderTransform = tx;
        _stage.Children.Add(sprite);

        _particles.Add(new ParticleItem
        {
            Visual = sprite,
            Translate = tx,
            Life = 1.15 + _rng.NextDouble() * 0.35,
            Vx = (_rng.NextDouble() - 0.5) * 28,
            Vy = -32 - _rng.NextDouble() * 18
        });
    }

    private void ShowSpeechBubble(double centerX, double topY, string text)
    {
        if (_activeBubble != null)
        {
            _stage.Children.Remove(_activeBubble);
            _activeBubble = null;
        }

        var label = new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold
        };

        var bubble = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(230, 32, 36, 52)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 244, 114, 182)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 4, 9, 4),
            Child = label,
            Opacity = 0,
            IsHitTestVisible = false
        };

        Canvas.SetLeft(bubble, Math.Clamp(centerX - 64, 14, 152));
        Canvas.SetTop(bubble, topY);
        _stage.Children.Add(bubble);

        bubble.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        _activeBubble = bubble;
        _bubbleHideAtSec = _clockSec + 2.2;
    }
}
