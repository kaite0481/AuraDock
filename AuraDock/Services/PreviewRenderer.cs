using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AuraDock.Views;

namespace AuraDock.Services;

/// <summary>离屏渲染各组件为 PNG，用于开发期视觉核对（AuraDock.exe --preview 目录）。</summary>
public static class PreviewRenderer
{
    public static void RenderAll(string dir)
    {
        Directory.CreateDirectory(dir);

        var dock = new DockWindow();
        dock.Rebuild();
        Capture(dock, Path.Combine(dir, "01_dock.png"));

        var clock = new ClockWindow();
        Capture(clock, Path.Combine(dir, "02_clock.png"));

        var shortIdle = new ShortWhiteVisualizerWindow();
        shortIdle.ApplySettings();
        shortIdle.Bars.SetLevelsForPreview(new float[Math.Max(1, shortIdle.Bars.BarCount)]);
        Capture(shortIdle, Path.Combine(dir, "03_short_idle.png"));

        var shortActive = new ShortWhiteVisualizerWindow();
        shortActive.ApplySettings();
        shortActive.Bars.SetLevelsForPreview(DemoLevels(shortActive.Bars.BarCount, 0.15));
        Capture(shortActive, Path.Combine(dir, "04_short_active.png"));

        var longIdle = new LongGradientVisualizerWindow();
        longIdle.ApplySettings();
        longIdle.Bars.SetLevelsForPreview(new float[Math.Max(1, longIdle.Bars.BarCount)]);
        Capture(longIdle, Path.Combine(dir, "05_long_idle.png"));

        var longActive = new LongGradientVisualizerWindow();
        longActive.ApplySettings();
        longActive.Bars.SetLevelsForPreview(DemoLevels(longActive.Bars.BarCount, 0.3));
        Capture(longActive, Path.Combine(dir, "06_long_active.png"));

        var panel = new ControlPanelWindow();
        Capture(panel, Path.Combine(dir, "07_panel.png"));

        var optLock = new SystemOptimizerWindow();
        optLock.ConfigureForPreview("lock");
        Capture(optLock, Path.Combine(dir, "08_optimizer_lock.png"));

        var optConfirm = new SystemOptimizerWindow();
        optConfirm.ConfigureForPreview("confirm");
        Capture(optConfirm, Path.Combine(dir, "09_optimizer_confirm.png"));

        var optRunning = new SystemOptimizerWindow();
        optRunning.ConfigureForPreview("running");
        Capture(optRunning, Path.Combine(dir, "10_optimizer_running.png"));

        var optDone = new SystemOptimizerWindow();
        optDone.ConfigureForPreview("done");
        Capture(optDone, Path.Combine(dir, "11_optimizer_done.png"));

        var upd = new UpdateWindow();
        upd.ConfigureForPreview("available");
        Capture(upd, Path.Combine(dir, "12_update_available.png"));

        var fb = new FeedbackWindow();
        fb.ConfigureForPreview();
        Capture(fb, Path.Combine(dir, "13_feedback.png"));

        var egg = new EasterEggWindow();
        egg.ConfigureForPreview();
        Capture(egg, Path.Combine(dir, "14_easter_egg.png"));
    }

    private static float[] DemoLevels(int count, double seed)
    {
        var rnd = new Random(42);
        var arr = new float[count];
        for (int i = 0; i < count; i++)
        {
            double t = i / (double)Math.Max(1, count - 1);
            double envelope = Math.Sin(t * Math.PI);
            double v = envelope * (0.35 + 0.65 * rnd.NextDouble()) + seed * rnd.NextDouble();
            arr[i] = (float)Math.Clamp(v, 0.05, 1);
        }
        return arr;
    }

    private static void InvalidateAll(DependencyObject node)
    {
        if (node is UIElement element) element.InvalidateVisual();
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
            InvalidateAll(VisualTreeHelper.GetChild(node, i));
    }

    private static void Capture(Window window, string path)
    {
        try
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -30000;
            window.Top = -30000;
            window.ShowInTaskbar = false;
            window.Show();
            window.UpdateLayout();

            if (window.Content is not FrameworkElement root) return;
            root.UpdateLayout();

            // 离屏窗口 WPF 可能不跑首次渲染，这里强制把整棵可视树标记为脏再刷新
            InvalidateAll(root);
            window.Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
            root.UpdateLayout();
            window.Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));

            int w = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
            int h = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));

            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(root);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(path);
            encoder.Save(fs);
        }
        catch (Exception ex)
        {
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(path) ?? ".", "preview_error.log"), ex + "\r\n");
        }
        finally
        {
            window.Close();
        }
    }
}
