using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AuraDock.Services;

namespace AuraDock.Views;

public partial class SupportAuthorWindow : Window
{
    private Storyboard? _heartStory;
    private bool _loadedCompleted;

    public SupportAuthorWindow()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            _loadedCompleted = true;
            Opacity = 0;

            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.28 };
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
            PopScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
            PopScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });

            StartHeartPulse();

            // 确保弹出后小宠物就开心欢迎一下
            Dispatcher.BeginInvoke(new Action(() =>
            {
                PetPlayground.TriggerCelebrate(customQuote: "欢迎光临~ 点我贴贴 ♥");
            }), System.Windows.Threading.DispatcherPriority.Background);
        };

        Closed += (_, _) => StopHeartPulse();
    }

    private void StartHeartPulse()
    {
        if (_heartStory != null) return;
        var sx = new DoubleAnimation(1.0, 1.22, TimeSpan.FromMilliseconds(650))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var sy = new DoubleAnimation(1.0, 1.22, TimeSpan.FromMilliseconds(650))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(sx, HeartPulseScale);
        Storyboard.SetTargetProperty(sx, new PropertyPath(ScaleTransform.ScaleXProperty));
        Storyboard.SetTarget(sy, HeartPulseScale);
        Storyboard.SetTargetProperty(sy, new PropertyPath(ScaleTransform.ScaleYProperty));

        _heartStory = new Storyboard();
        _heartStory.Children.Add(sx);
        _heartStory.Children.Add(sy);
        _heartStory.Begin();
    }

    private void StopHeartPulse()
    {
        _heartStory?.Stop();
        _heartStory = null;
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try { DragMove(); } catch { }
    }

    private void TreatPill_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loadedCompleted) return;
        if (sender is not RadioButton rb || rb.Tag is not string quote) return;
        PetPlayground.TriggerCelebrate(customQuote: quote);
    }

    private void PokePets_Click(object sender, RoutedEventArgs e)
    {
        PokeBtnText.Text = "收到超多爱心 ♥ 再戳一下!";
        PetPlayground.TriggerCelebrate();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            UiFeedbackService.PlayTap();
            Close();
        }
    }
}
