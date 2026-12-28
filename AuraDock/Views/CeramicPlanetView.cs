using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AuraDock.Services;

namespace AuraDock.Views;

/// <summary>
/// 60fps 实时交互式 3D 陶瓷极光星球（纯原生 WPF 射线球体着色器）：
/// - 支持鼠标按住 360° 自由拖拽旋转 + 惯性滑行回稳；
/// - 悬停时两枚奶白陶瓷光瞳柔和跟随指针方向；
/// - 轻点触发弹性陶瓷果冻微颤与光晕涟漪；
/// - 隐藏/失焦/卸载时自动暂停渲染循环（后台 0 CPU 占用）。
/// </summary>
public sealed class CeramicPlanetView : FrameworkElement
{
    private const int TexSize = 112;
    private readonly WriteableBitmap _bmp;
    private readonly byte[] _pixels = new byte[TexSize * TexSize * 4];

    // 3D 球面姿态角与惯性角速度
    private double _yaw = 0.25;
    private double _pitch = 0.14;
    private double _velYaw = 0.34;
    private double _velPitch = 0.0;
    private double _flowPhase;
    private double _pulse;
    private double _blinkTimer = 3.2;
    private double _blinkAmt;

    // 弹性交互缩放
    private double _scale = 1.0;
    private double _scaleVel;
    private double _targetScale = 1.0;

    // 悬停目光偏移（[-1, 1]）
    private double _lookX, _lookY;
    private double _targetLookX, _targetLookY;
    private bool _hovered;

    // 拖拽状态
    private bool _dragging;
    private bool _dragMoved;
    private Point _lastMouse;
    private Point _downMouse;

    // 帧循环状态
    private bool _running;
    private TimeSpan _lastFrame;

    // 暖陶花瓣柔光底衬（静态冻结，零分配）
    private static readonly Brush HaloBrush = Freeze(new RadialGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(0x52, 0xEC, 0x99, 0x62), 0.0),
            new(Color.FromArgb(0x28, 0x7A, 0x9D, 0xF8), 0.56),
            new(Color.FromArgb(0x00, 0xFA, 0xF6, 0xF0), 1.0)
        }));

    private static readonly Brush ShadowBrush = Freeze(new RadialGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(0x38, 0x3A, 0x26, 0x16), 0.0),
            new(Color.FromArgb(0x16, 0x3A, 0x26, 0x16), 0.55),
            new(Color.FromArgb(0x00, 0x3A, 0x26, 0x16), 1.0)
        }));

    private static T Freeze<T>(T obj) where T : Freezable { obj.Freeze(); return obj; }

    public CeramicPlanetView()
    {
        Cursor = Cursors.Hand;
        ToolTip = "拖动可 360° 旋转极光陶瓷星球，轻点可互动";
        _bmp = new WriteableBitmap(TexSize, TexSize, 96, 96, PixelFormats.Pbgra32, null);

        Loaded += (_, _) => StartLoop();
        Unloaded += (_, _) => StopLoop();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && IsLoaded) StartLoop();
            else StopLoop();
        };

        MouseEnter += (_, _) =>
        {
            _hovered = true;
            _targetScale = 1.055;
        };
        MouseLeave += (_, _) =>
        {
            _hovered = false;
            if (!_dragging)
            {
                _targetScale = 1.0;
                _targetLookX = 0;
                _targetLookY = 0;
            }
        };
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;

        // 构造时立即渲染首帧，确保离线截图 / 首屏立即可见
        RenderSphereTexture();
    }

    private void StartLoop()
    {
        if (_running) return;
        _running = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopLoop()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _dragMoved = false;
        _downMouse = e.GetPosition(this);
        _lastMouse = _downMouse;
        _targetScale = 0.94;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        double w = Math.Max(1, ActualWidth);
        double h = Math.Max(1, ActualHeight);

        _targetLookX = Math.Clamp((p.X / w - 0.5) * 2.0, -1.0, 1.0);
        _targetLookY = Math.Clamp((0.5 - p.Y / h) * 2.0, -1.0, 1.0);

        if (!_dragging) return;

        double dx = p.X - _lastMouse.X;
        double dy = p.Y - _lastMouse.Y;
        _lastMouse = p;

        if (!_dragMoved && (Math.Abs(p.X - _downMouse.X) > 3 || Math.Abs(p.Y - _downMouse.Y) > 3))
            _dragMoved = true;

        double dYaw = dx * 0.026;
        double dPitch = -dy * 0.024;
        _yaw += dYaw;
        _pitch = Math.Clamp(_pitch + dPitch, -1.15, 1.15);

        // 记录瞬时角速度供松手后惯性滑行
        _velYaw = _velYaw * 0.45 + (dYaw * 48.0) * 0.55;
        _velPitch = _velPitch * 0.45 + (dPitch * 48.0) * 0.55;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        _targetScale = _hovered ? 1.055 : 1.0;

        if (!_dragMoved)
        {
            // 轻点星球：趣味陶瓷弹跳 + 轻推旋转 + 眨眼 + 柔音
            _scaleVel = 2.6;
            _velYaw += 4.2;
            _velPitch += 0.65;
            _pulse = 1.0;
            _blinkAmt = 1.0;
            UiFeedbackService.PlayTap();
        }
        e.Handled = true;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var args = (RenderingEventArgs)e;
        if (_lastFrame == TimeSpan.Zero)
        {
            _lastFrame = args.RenderingTime;
            return;
        }
        double dt = Math.Clamp((args.RenderingTime - _lastFrame).TotalSeconds, 0.001, 0.05);
        _lastFrame = args.RenderingTime;

        _flowPhase += dt * 0.72;

        if (!_dragging)
        {
            // 惯性阻尼滑行，平稳过渡回舒缓自转
            _yaw += _velYaw * dt;
            _pitch += _velPitch * dt;

            double idleSpin = 0.34;
            _velYaw += (idleSpin - _velYaw) * Math.Min(1.0, dt * 2.2);
            _velPitch *= Math.Pow(0.08, dt);

            // 俯仰角轻柔回正至微倾姿态 (0.14 rad)
            double restPitch = 0.14 + Math.Sin(_flowPhase * 0.8) * 0.04;
            _pitch += (restPitch - _pitch) * Math.Min(1.0, dt * 1.4);
            _pitch = Math.Clamp(_pitch, -1.2, 1.2);
        }

        // 弹簧缩放物理
        double springF = (_targetScale - _scale) * 180.0 - _scaleVel * 14.0;
        _scaleVel += springF * dt;
        _scale = Math.Clamp(_scale + _scaleVel * dt, 0.84, 1.18);

        // 目光平滑插值
        double lookK = Math.Min(1.0, dt * 8.5);
        _lookX += (_targetLookX - _lookX) * lookK;
        _lookY += (_targetLookY - _lookY) * lookK;

        // 点击涟漪衰减
        if (_pulse > 0.001) _pulse = Math.Max(0, _pulse - dt * 1.9);

        // 自然随机眨眼
        _blinkTimer -= dt;
        if (_blinkTimer <= 0)
        {
            _blinkAmt = 1.0;
            _blinkTimer = 3.6 + (Math.Abs(Math.Sin(_flowPhase * 7.3)) * 3.0);
        }
        if (_blinkAmt > 0.001) _blinkAmt = Math.Max(0, _blinkAmt - dt * 6.5);

        RenderSphereTexture();
        InvalidateVisual();
    }

    /// <summary>
    /// 在 112x112 离屏纹理上实时射线渲染 3D 陶瓷极光星球 + 3D 倾斜瓷环（前后遮挡完全正确）。
    /// </summary>
    private void RenderSphereTexture()
    {
        const double sphereR = 0.67;
        const double ringInner = 0.79;
        const double ringOuter = 0.965;

        double cosY = Math.Cos(_yaw), sinY = Math.Sin(_yaw);
        double cosP = Math.Cos(_pitch), sinP = Math.Sin(_pitch);

        // 瓷环倾角（随星球轻盈俯仰，带优雅行星斜角）
        double tiltX = 1.12 + _pitch * 0.35;
        double tiltZ = -0.34;
        double crx = Math.Cos(tiltX), srx = Math.Sin(tiltX);
        double crz = Math.Cos(tiltZ), srz = Math.Sin(tiltZ);

        // 3D 光源方向（左上柔光箱主光 + 右侧补光）
        const double lx = -0.48, ly = 0.64, lz = 0.60;
        const double hx = -0.256, hy = 0.342, hz = 0.904; // normalize(L + (0,0,1))

        double tFlow = _flowPhase;
        double eyeOffX = _lookX * 0.14;
        double eyeOffY = _lookY * 0.11;
        double blinkScale = 1.0 - Math.Sin(_blinkAmt * Math.PI) * 0.78;

        for (int py = 0; py < TexSize; py++)
        {
            double ny = (TexSize * 0.5 - (py + 0.5)) / (TexSize * 0.5);
            int rowOff = py * TexSize * 4;

            for (int px = 0; px < TexSize; px++)
            {
                double nx = ((px + 0.5) - TexSize * 0.5) / (TexSize * 0.5);
                int idx = rowOff + px * 4;

                double r2 = nx * nx + ny * ny;
                double sphereR2 = sphereR * sphereR;

                // ---------- 1. 计算 3D 倾斜行星瓷环与射线的交点 ----------
                // 环平面法向量：先绕 Z 旋转 -tiltZ，再绕 X 旋转 tiltX -> 求环坐标系中的交点 (rx, ry, rz=0)
                // 正交投影射线 (nx, ny, z)：旋转到环局部空间
                double u0 = nx * crz - ny * srz;
                double v0 = nx * srz + ny * crz;
                // 在环平面上：vLocal = v0 * crx + z * srx = 0 => 实际平面方程 y_ring = v0*crx - z*srx = 0 -> 不，标准平面 z_ring = v0*srx + z*crx = 0
                // 让环平面的局部法线朝上(+Y_local)，则平面方程为 y_local = v0*crx + z*srx = 0 => z_ring = -v0 * crx / srx
                double ringZ = -10.0;
                double ringA = 0.0;
                double ringR = 0, ringG = 0, ringB = 0;

                if (Math.Abs(srx) > 0.05)
                {
                    double zHit = -v0 * crx / srx;
                    double ringPlaneY = -v0 * srx + zHit * crx; // 沿环面深度的轴
                    double ringDist = Math.Sqrt(u0 * u0 + ringPlaneY * ringPlaneY);
                    if (ringDist >= ringInner - 0.025 && ringDist <= ringOuter + 0.025)
                    {
                        ringZ = zHit;
                        double edgeIn = SmoothStep(ringInner - 0.022, ringInner + 0.022, ringDist);
                        double edgeOut = 1.0 - SmoothStep(ringOuter - 0.022, ringOuter + 0.022, ringDist);
                        double band = edgeIn * edgeOut;

                        // 瓷环沿径向和角度呈现「钴蓝 + 天青 + 暖陶金」窑变双釉光泽
                        double radial = Math.Clamp((ringDist - ringInner) / (ringOuter - ringInner), 0.0, 1.0);
                        double ang = Math.Atan2(ringPlaneY, u0) + _yaw * 0.55;
                        double shimmer = 0.5 + 0.5 * Math.Sin(ang * 2.0 + tFlow * 1.1);
                        double ringShade = 0.62 + 0.38 * Math.Clamp((u0 * -0.45 + ringPlaneY * 0.35) + 0.5, 0.0, 1.0);
                        double glazeSpec = Math.Pow(Math.Max(0, Math.Sin(ang + 0.9)), 8.0) * 0.45;

                        // 内圈天青釉 -> 中圈钴蓝釉 -> 外缘一点暖陶珠光
                        ringR = Lerp(0.56, 0.24, shimmer * 0.7) * ringShade + glazeSpec * 0.95;
                        ringG = Lerp(0.75, 0.48, shimmer * 0.7) * ringShade + glazeSpec * 0.97;
                        ringB = Lerp(0.98, 0.94, shimmer * 0.7) * ringShade + glazeSpec;

                        // 外边缘一点暖杏陶釉边线
                        double warmRim = SmoothStep(0.68, 0.98, radial) * 0.42;
                        ringR = Lerp(ringR, 0.96, warmRim);
                        ringG = Lerp(ringG, 0.62, warmRim);
                        ringB = Lerp(ringB, 0.42, warmRim);

                        ringA = band * 0.88;
                    }
                }

                // ---------- 2. 计算 3D 球体命中与陶瓷极光着色 ----------
                double spA = 0.0;
                double spR = 0, spG = 0, spB = 0;
                double spZ = -10.0;

                double edgeDist = Math.Sqrt(r2);
                if (edgeDist < sphereR + 0.022)
                {
                    double clampedR2 = Math.Min(r2, sphereR2 * 0.9999);
                    double sx = nx / sphereR;
                    double sy = ny / sphereR;
                    double sz = Math.Sqrt(Math.Max(0.0, 1.0 - clampedR2 / sphereR2));
                    spZ = sz * sphereR;

                    // 反锯齿边缘 Alpha
                    spA = 1.0 - SmoothStep(sphereR - 0.018, sphereR + 0.018, edgeDist);

                    // 将球面法线按当前 (yaw, pitch) 旋转到星球本地 3D 坐标系 -> 实现真实 360° 拖拽自转！
                    double y1 = sy * cosP - sz * sinP;
                    double z1 = sy * sinP + sz * cosP;
                    double x2 = sx * cosY + z1 * sinY;
                    double z2 = -sx * sinY + z1 * cosY;
                    double y2 = y1;

                    // 3D 球面流彩极光釉纹（连续无接缝的三角波流体扰动，Borealis 陶瓷色阶）
                    double w1 = Math.Sin(x2 * 3.2 + y2 * 1.9 + tFlow * 0.85) * 0.5 + 0.5;
                    double w2 = Math.Cos(y2 * 3.4 - z2 * 2.5 - tFlow * 0.62) * 0.5 + 0.5;
                    double swirl = Math.Sin((x2 + z2) * 2.7 + w1 * 2.6 - w2 * 1.9 + tFlow * 0.45) * 0.5 + 0.5;
                    double band2 = Math.Cos((y2 - x2) * 2.9 + swirl * 2.2) * 0.5 + 0.5;

                    // Borealis 釉色：鸢尾淡紫 -> 天青冰蓝 -> 青瓷薄荷 -> 暖桃杏釉
                    double aR = Lerp(0.60, 0.36, swirl);
                    double aG = Lerp(0.49, 0.78, swirl);
                    double aB = Lerp(0.95, 0.98, swirl);

                    double mintK = SmoothStep(0.38, 0.88, band2) * 0.52;
                    aR = Lerp(aR, 0.44, mintK);
                    aG = Lerp(aG, 0.88, mintK);
                    aB = Lerp(aB, 0.82, mintK);

                    double peachK = SmoothStep(0.28, 0.86, -y2 * 0.55 + w2 * 0.65) * 0.62;
                    aR = Lerp(aR, 0.96, peachK);
                    aG = Lerp(aG, 0.60, peachK);
                    aB = Lerp(aB, 0.56, peachK);

                    double cobaltK = SmoothStep(0.55, 0.95, y2 * 0.5 + w1 * 0.55) * 0.42;
                    aR = Lerp(aR, 0.25, cobaltK);
                    aG = Lerp(aG, 0.46, cobaltK);
                    aB = Lerp(aB, 0.94, cobaltK);

                    // 陶瓷包裹漫反射 + 柔和次表面暖光
                    double ndl = sx * lx + sy * ly + sz * lz;
                    double wrapDiff = Math.Clamp((ndl + 0.46) / 1.46, 0.0, 1.0);
                    double fill = Math.Clamp((sx * 0.65 - sy * 0.25 + sz * 0.68 + 0.4) / 1.4, 0.0, 1.0);
                    double shade = 0.44 + wrapDiff * 0.58 + fill * 0.14;

                    spR = aR * shade;
                    spG = aG * shade;
                    spB = aB * shade;

                    // 珠光菲涅尔边缘彩虹釉光
                    double fres = Math.Pow(1.0 - sz, 2.7);
                    spR = Lerp(spR, 0.99, fres * 0.52);
                    spG = Lerp(spG, 0.92, fres * 0.46);
                    spB = Lerp(spB, 1.00, fres * 0.58);

                    // 窑变双层高光（左上窗格柔光 + 清晰主高光点）
                    double ndh = Math.Max(0.0, sx * hx + sy * hy + sz * hz);
                    double specSoft = Math.Pow(ndh, 18.0) * 0.24;
                    double specSharp = Math.Pow(ndh, 130.0) * 0.95;
                    spR += specSoft * 0.98 + specSharp;
                    spG += specSoft * 0.98 + specSharp;
                    spB += specSoft * 1.00 + specSharp;

                    // 标志性灵动双光瞳（跟随鼠标轻柔注视，并支持点击眨眼）
                    double ex = sx - eyeOffX;
                    double ey = sy - eyeOffY;
                    // 微微倾斜 -12°
                    double rx = ex * 0.978 + ey * 0.208;
                    double ry = -ex * 0.208 + ey * 0.978;
                    double dEye1 = Capsule2D(rx + 0.14, ry + 0.01, 0.056, 0.115 * blinkScale);
                    double dEye2 = Capsule2D(rx - 0.15, ry - 0.02, 0.052, 0.088 * blinkScale);
                    double eyeMask = Math.Max(1.0 - SmoothStep(0.75, 1.15, dEye1), 1.0 - SmoothStep(0.75, 1.15, dEye2));
                    eyeMask *= SmoothStep(0.32, 0.58, sz);
                    if (eyeMask > 0.001)
                    {
                        spR = Lerp(spR, 1.0, eyeMask * 0.94);
                        spG = Lerp(spG, 0.99, eyeMask * 0.94);
                        spB = Lerp(spB, 0.98, eyeMask * 0.94);
                    }

                    // 点击微光脉冲
                    if (_pulse > 0.001)
                    {
                        double pGlow = _pulse * 0.22 * (0.4 + 0.6 * fres);
                        spR += pGlow; spG += pGlow * 0.94; spB += pGlow * 0.88;
                    }
                }

                // ---------- 3. 正确的前后深度合成（瓷环后半段在球后，前半段在球前！） ----------
                double outR = 0, outG = 0, outB = 0, outA = 0;

                if (ringA > 0.001 && spA > 0.001)
                {
                    if (ringZ > spZ)
                    {
                        // 瓷环在星球前方（over）
                        outA = ringA + spA * (1.0 - ringA);
                        outR = (ringR * ringA + spR * spA * (1.0 - ringA)) / outA;
                        outG = (ringG * ringA + spG * spA * (1.0 - ringA)) / outA;
                        outB = (ringB * ringA + spB * spA * (1.0 - ringA)) / outA;
                    }
                    else
                    {
                        // 星球在瓷环前方（over）
                        outA = spA + ringA * (1.0 - spA);
                        outR = (spR * spA + ringR * ringA * (1.0 - spA)) / outA;
                        outG = (spG * spA + ringG * ringA * (1.0 - spA)) / outA;
                        outB = (spB * spA + ringB * ringA * (1.0 - spA)) / outA;
                    }
                }
                else if (spA > 0.001)
                {
                    outR = spR; outG = spG; outB = spB; outA = spA;
                }
                else if (ringA > 0.001)
                {
                    outR = ringR; outG = ringG; outB = ringB; outA = ringA;
                }

                // Pbgra32（预乘 Alpha）
                double a = Math.Clamp(outA, 0.0, 1.0);
                _pixels[idx + 0] = (byte)(Math.Clamp(outB, 0.0, 1.0) * a * 255.0 + 0.5);
                _pixels[idx + 1] = (byte)(Math.Clamp(outG, 0.0, 1.0) * a * 255.0 + 0.5);
                _pixels[idx + 2] = (byte)(Math.Clamp(outR, 0.0, 1.0) * a * 255.0 + 0.5);
                _pixels[idx + 3] = (byte)(a * 255.0 + 0.5);
            }
        }

        _bmp.WritePixels(new Int32Rect(0, 0, TexSize, TexSize), _pixels, TexSize * 4, 0);
    }

    private static double SmoothStep(double e0, double e1, double x)
    {
        double t = Math.Clamp((x - e0) / (e1 - e0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private static double Capsule2D(double x, double y, double r, double halfH)
    {
        double dy = Math.Max(Math.Abs(y) - halfH, 0.0);
        return Math.Sqrt(x * x + dy * dy) / Math.Max(0.001, r);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4) return;

        double cx = w * 0.5;
        double cy = h * 0.5;
        double sz = Math.Min(w, h);

        // 1. 柔和暖陶 + 天青陶瓷光晕背衬
        dc.DrawEllipse(HaloBrush, null, new Point(cx, cy), sz * 0.52, sz * 0.52);

        // 2. 柔暖石器悬浮底影
        dc.DrawEllipse(ShadowBrush, null, new Point(cx, cy + sz * 0.42), sz * 0.30 * _scale, sz * 0.08 * _scale);

        // 3. 点击扩散涟漪圈
        if (_pulse > 0.01)
        {
            double pr = sz * (0.36 + (1.0 - _pulse) * 0.24);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb((byte)(130 * _pulse), 0x35, 0x63, 0xF0)), 1.6);
            pen.Freeze();
            dc.DrawEllipse(null, pen, new Point(cx, cy), pr, pr);
        }

        // 4. 实时 3D 陶瓷极光星球主体（带微弱呼吸浮动 + 弹簧交互缩放）
        double floatY = Math.Sin(_flowPhase * 1.45) * 2.2;
        double drawSz = sz * 0.94 * _scale;
        dc.DrawImage(_bmp, new Rect(cx - drawSz * 0.5, cy - drawSz * 0.5 + floatY, drawSz, drawSz));
    }
}
