using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AuraDock.Services;

namespace AuraDock.Views;

public partial class EasterEggWindow : Window
{
    private readonly Action? _openOptimizerCallback;
    private Storyboard? _auraStory;
    private bool _previewMode;
    private string _secret = "";

    public EasterEggWindow(Action? openOptimizerCallback = null)
    {
        _openOptimizerCallback = openOptimizerCallback;
        InitializeComponent();
        _secret = SystemOptimizerService.RevealEasterEggPassword();
        SecretPasswordText.Text = _secret;

        Loaded += (_, _) =>
        {
            if (_previewMode) return;
            Opacity = 0;
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.34 };
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            PopScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.88, 1.0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
            PopScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.88, 1.0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
            StartAura();
            UiFeedbackService.PlaySparkle();
        };
        Closed += (_, _) => _auraStory?.Stop();
    }

    private void StartAura()
    {
        var sx = new DoubleAnimation(0.92, 1.18, TimeSpan.FromMilliseconds(1600))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var sy = new DoubleAnimation(0.92, 1.18, TimeSpan.FromMilliseconds(1600))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(sx, AuraScale);
        Storyboard.SetTargetProperty(sx, new PropertyPath(ScaleTransform.ScaleXProperty));
        Storyboard.SetTarget(sy, AuraScale);
        Storyboard.SetTargetProperty(sy, new PropertyPath(ScaleTransform.ScaleYProperty));
        _auraStory = new Storyboard();
        _auraStory.Children.Add(sx);
        _auraStory.Children.Add(sy);
        _auraStory.Begin();
    }

    private void InnerClipGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 2 && e.NewSize.Height > 2)
            InnerClipGrid.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 21, 21);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_secret); } catch { }
        UiFeedbackService.PlayTick();
        CopyBtn.IsEnabled = false;
        CopyBtn.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (CopyBtn.Template.FindName("CopyLabel", CopyBtn) is System.Windows.Controls.TextBlock tb)
                tb.Text = "✓ 已复制";
        }));
    }

    private void GoOptimizer_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_secret); } catch { }
        UiFeedbackService.PlaySparkle();
        Close();
        _openOptimizerCallback?.Invoke();
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            try { DragMove(); } catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    internal void ConfigureForPreview()
    {
        _previewMode = true;
        Opacity = 1;
        PopScale.ScaleX = 1;
        PopScale.ScaleY = 1;
        // 预览图使用脱敏占位符，避免截图里暴露真实密码
        SecretPasswordText.Text = "a309•••••••";
    }
}
