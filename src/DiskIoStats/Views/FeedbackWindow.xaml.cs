using System.IO;
using System.Windows;
using System.Windows.Controls;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Support;

namespace DiskIoStats.Views;

public partial class FeedbackWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Func<SupportClient?> _clientFactory;
    private readonly Func<DateTimeOffset> _clock;
    private readonly CancellationToken _cancellation;
    private bool _sending;

    internal FeedbackWindow(
        AppSettings settings,
        Func<SupportClient?>? clientFactory = null,
        Func<DateTimeOffset>? clock = null,
        CancellationToken cancellation = default)
    {
        InitializeComponent();
        App.WireTitleBarThemeOnSourceInitialized(this);
        _settings = settings;
        _clientFactory = clientFactory ?? SupportClient.TryCreateProduction;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _cancellation = cancellation;

        foreach (var pair in FeedbackComposer.Categories)
        {
            CategoryComboBox.Items.Add(new ComboBoxItem { Content = pair.Value, Tag = pair.Key });
        }

        if (CategoryComboBox.Items.Count > 0)
        {
            CategoryComboBox.SelectedIndex = 0;
        }

        var logDir = ErrorLogger.CurrentLogDir;
        var todayLog = Path.Combine(logDir, $"error-{_clock().ToLocalTime():yyyy-MM-dd}.log");
        if (!File.Exists(todayLog))
        {
            AttachErrorLogCheckBox.IsEnabled = false;
            AttachErrorLogCheckBox.ToolTip = "今天还没有错误日志";
        }

        RefreshCooldownState();
    }

    private void RefreshCooldownState()
    {
        var state = SupportStateStore.Load();
        if (UpdateCheckPolicy.IsFeedbackCoolingDown(state, _clock()))
        {
            SendButton.IsEnabled = false;
            StatusText.Text = "发送过于频繁，请稍后再试";
        }
    }

    private async void OnSendClick(object sender, RoutedEventArgs e)
    {
        if (_sending)
        {
            return;
        }

        var category = (CategoryComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var body = BodyTextBox.Text ?? "";
        var email = string.IsNullOrWhiteSpace(EmailTextBox.Text) ? null : EmailTextBox.Text.Trim();
        var error = FeedbackComposer.Validate(category, body, email);
        if (error is not null)
        {
            StatusText.Text = error;
            return;
        }

        var state = SupportStateStore.Load();
        if (UpdateCheckPolicy.IsFeedbackCoolingDown(state, _clock()))
        {
            SendButton.IsEnabled = false;
            StatusText.Text = "发送过于频繁，请稍后再试";
            return;
        }

        using var client = _clientFactory();
        if (client is null)
        {
            StatusText.Text = "此构建未配置发布服务器。";
            return;
        }

        _sending = true;
        SendButton.IsEnabled = false;
        StatusText.Text = "正在发送…";
        try
        {
            string? errorLog = null;
            var truncated = false;
            if (AttachErrorLogCheckBox.IsChecked == true)
            {
                (errorLog, truncated) = FeedbackComposer.ReadTodayErrorLog(ErrorLogger.CurrentLogDir, _clock());
                if (!string.IsNullOrEmpty(errorLog))
                {
                    errorLog = FeedbackComposer.Redact(
                        errorLog,
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        Environment.UserName);
                }
            }

            var request = new FeedbackRequest
            {
                SchemaVersion = 1,
                Category = category!,
                Body = body.Trim(),
                Email = email,
                Envelope = UpdateCoordinator.CreateEnvelope(_settings, UpdateCoordinator.FindTraceHostBesideEntry()),
                ErrorLog = errorLog,
                ErrorLogTruncated = truncated
            };

            var outcome = await client.SendFeedbackAsync(request, _cancellation).ConfigureAwait(true);
            if (_cancellation.IsCancellationRequested)
            {
                return;
            }
            if (outcome.Succeeded)
            {
                state.LastFeedbackSubmitUtc = UpdateCheckPolicy.FormatUtc(_clock());
                SupportStateStore.Save(state);
                DialogResult = true;
                return;
            }

            StatusText.Text = outcome.Message;
            SendButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            // 主程序退出时取消,不写账本
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "FeedbackWindow.OnSendClick");
            StatusText.Text = "发送失败";
            SendButton.IsEnabled = true;
        }
        finally
        {
            _sending = false;
        }
    }
}
