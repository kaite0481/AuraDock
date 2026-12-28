using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AuraDock.Services;

namespace AuraDock.Views;

public partial class FeedbackWindow : Window
{
    public const string AuthorEmail = "3556771439@qq.com";

    /// <summary>
    /// 预留免登录直发接口（如 Formspree / Web3Forms / 自建转发 Webhook URL）。
    /// 留空时默认走「自动复制完整反馈 + 一键唤起邮件客户端 / QQ 邮箱网页版」双通道方案，绝不在客户端存放 SMTP 授权码。
    /// </summary>
    private const string DirectWebhookUrl = "";

    private string _lastCompiledBody = "";
    private bool _previewMode;

    public FeedbackWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_previewMode) return;
            Opacity = 0;
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
            PopScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.93, 1.0, TimeSpan.FromMilliseconds(250)) { EasingFunction = ease });
            PopScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.93, 1.0, TimeSpan.FromMilliseconds(250)) { EasingFunction = ease });
            Dispatcher.BeginInvoke(new Action(() => TitleBox.Focus()), System.Windows.Threading.DispatcherPriority.Input);
        };
    }

    private void InnerClipGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 2 && e.NewSize.Height > 2)
            InnerClipGrid.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 19, 19);
    }

    private void Input_TextChanged(object sender, TextChangedEventArgs e)
    {
        TitlePlaceholder.Visibility = string.IsNullOrEmpty(TitleBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        BodyPlaceholder.Visibility = string.IsNullOrEmpty(BodyBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ContactPlaceholder.Visibility = string.IsNullOrEmpty(ContactBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ValidationText.Visibility = Visibility.Collapsed;
    }

    private string SelectedCategory()
    {
        foreach (var child in LogicalTreeHelper.GetChildren(this))
            _ = child;
        return FindCheckedCategory(Content as DependencyObject) ?? "功能异常";
    }

    private static string? FindCheckedCategory(DependencyObject? node)
    {
        if (node == null) return null;
        if (node is RadioButton rb && rb.GroupName == "FbCat" && rb.IsChecked == true)
            return rb.Tag as string;
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var found = FindCheckedCategory(VisualTreeHelper.GetChild(node, i));
            if (found != null) return found;
        }
        return null;
    }

    private string BuildFeedbackReport(string category, string title, string body, string contact)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"【AuraDock 反馈 · {category}】{title}");
        sb.AppendLine($"收件人：{AuthorEmail}");
        if (!string.IsNullOrWhiteSpace(contact))
            sb.AppendLine($"反馈人联系方式：{contact.Trim()}");
        sb.AppendLine($"提交时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("── 问题描述 ──");
        sb.AppendLine(body.Trim());

        if (AttachDiagToggle.IsChecked == true)
        {
            sb.AppendLine();
            sb.AppendLine("── 环境与诊断摘要 ──");
            var os = SystemOptimizerCatalog.DetectOs();
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            string verText = ver != null ? $"v{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "unknown";
            sb.AppendLine($"AuraDock：{verText}");
            sb.AppendLine($"系统版本：{os.FullLabel}");
            sb.AppendLine($"屏幕逻辑尺寸：{SystemParameters.PrimaryScreenWidth:0} × {SystemParameters.PrimaryScreenHeight:0}");
            try
            {
                var cfg = App.Current?.Config;
                if (cfg != null)
                    sb.AppendLine($"任务栏模式：{cfg.TaskbarMode} | 锁定：{cfg.Locked} | 壁纸启用：{cfg.Wallpaper.Enabled}");

                string errPath = Path.Combine(App.Current?.ConfigStore?.Folder ?? "", "error.log");
                if (File.Exists(errPath))
                {
                    var lines = File.ReadAllLines(errPath);
                    var tail = lines.Skip(Math.Max(0, lines.Length - 20)).ToArray();
                    if (tail.Length > 0)
                    {
                        sb.AppendLine("最近 error.log 摘要：");
                        foreach (var l in tail) sb.AppendLine("  " + l);
                    }
                }
            }
            catch { }
        }

        return sb.ToString();
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        string title = TitleBox.Text.Trim();
        string body = BodyBox.Text.Trim();
        if (string.IsNullOrEmpty(body) && string.IsNullOrEmpty(title))
        {
            ValidationText.Text = "请先填写反馈标题或具体描述后再发送。";
            ValidationText.Visibility = Visibility.Visible;
            UiFeedbackService.PlayTap();
            return;
        }

        if (string.IsNullOrEmpty(title))
            title = body.Length > 24 ? body.Substring(0, 24) + "…" : body;
        if (string.IsNullOrEmpty(body))
            body = title;

        string category = SelectedCategory();
        string contact = ContactBox.Text.Trim();
        string fullReport = BuildFeedbackReport(category, title, body, contact);
        _lastCompiledBody = fullReport;

        try { Clipboard.SetText(fullReport); } catch { }

        // 预留免登录直发通道
        if (!string.IsNullOrWhiteSpace(DirectWebhookUrl))
        {
            try
            {
                SendBtn.IsEnabled = false;
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var payload = JsonSerializer.Serialize(new
                {
                    email = AuthorEmail,
                    subject = $"[AuraDock {category}] {title}",
                    message = fullReport,
                    contact
                });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                var resp = await http.PostAsync(DirectWebhookUrl, content);
                if (resp.IsSuccessStatusCode)
                {
                    UiFeedbackService.PlaySparkle();
                    SentBannerText.Text = $"✓ 已直接发送至 {AuthorEmail}，同时已为你备份一份到剪贴板！";
                    SentBanner.Visibility = Visibility.Visible;
                    return;
                }
            }
            catch { }
            finally { SendBtn.IsEnabled = true; }
        }

        // 双通道免配置默认路径：自动复制完整内容 + 唤起 mailto: + 提供 QQ 邮箱网页版快捷入口
        string subject = $"[AuraDock {category}] {title}";
        string shortBody = fullReport.Length > 1400 ? fullReport.Substring(0, 1400) + "\n\n（完整内容已复制，可直接粘贴）" : fullReport;
        string mailto = $"mailto:{AuthorEmail}?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(shortBody)}";
        bool openedMail = false;
        try
        {
            Process.Start(new ProcessStartInfo(mailto) { UseShellExecute = true });
            openedMail = true;
        }
        catch { }

        UiFeedbackService.PlaySparkle();
        SentBannerText.Text = openedMail
            ? $"✓ 已唤起邮件客户端（收件人 {AuthorEmail}），并已将完整内容复制到剪贴板！"
            : $"✓ 未检测到本地邮件客户端，但完整反馈内容已复制到剪贴板，点击下方「打开 QQ 邮箱网页版」粘贴即可发送给 {AuthorEmail}。";
        SentBanner.Visibility = Visibility.Visible;
    }

    private void CopyEmail_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(AuthorEmail); } catch { }
        UiFeedbackService.PlayTick();
        if (EmailChipBtn.Template.FindName("EmailChipText", EmailChipBtn) is TextBlock tb)
            tb.Text = "✓ 已复制邮箱";
    }

    private void OpenQqMail_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        if (!string.IsNullOrEmpty(_lastCompiledBody))
            try { Clipboard.SetText(_lastCompiledBody); } catch { }
        try { Process.Start(new ProcessStartInfo("https://mail.qq.com/") { UseShellExecute = true }); } catch { }
    }

    private void RecopyContent_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_lastCompiledBody)) return;
        try { Clipboard.SetText(_lastCompiledBody); } catch { }
        UiFeedbackService.PlayTick();
        SentBannerText.Text = "✓ 已重新复制完整反馈内容到剪贴板。";
    }

    private void OpenIssues_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        try { Process.Start(new ProcessStartInfo(UpdateService.IssuesPageUrl) { UseShellExecute = true }); } catch { }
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
        CatUi.IsChecked = true;
        TitleBox.Text = "希望增加浅色磨砂玻璃主题";
        BodyBox.Text = "Win10 下全透明任务栏切换超顺滑！想建议下个版本增加浅色磨砂玻璃主题，顺便赞一下黑洞吞噬动画太炫酷啦~";
    }
}
