using System.IO;
using System.Windows;
using System.Windows.Controls;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using DiskIoStats.Support;

namespace DiskIoStats.Views;

public partial class FeedbackWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Func<SupportClient?> _clientFactory;
    private readonly Func<DateTimeOffset> _clock;
    // 窗口级取消源:关窗时取消在途提交并释放,避免提交完成后对已关闭窗口设置 DialogResult。
    private readonly CancellationTokenSource _windowCts;
    private bool _sending;
    private bool _windowClosed;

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
        _windowCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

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
            AttachErrorLogCheckBox.ToolTip = L.Get("Feedback.NoErrorLogToday");
        }

        RefreshCooldownState();
    }

    private void RefreshCooldownState()
    {
        var state = SupportStateStore.Load();
        if (UpdateCheckPolicy.IsFeedbackCoolingDown(state, _clock()))
        {
            SendButton.IsEnabled = false;
            StatusText.Text = L.Get("Feedback.CooldownNotice");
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
            StatusText.Text = L.Get("Feedback.CooldownNotice");
            return;
        }

        using var client = _clientFactory();
        if (client is null)
        {
            StatusText.Text = L.Get("Common.NoOrigin");
            return;
        }

        _sending = true;
        SendButton.IsEnabled = false;
        StatusText.Text = L.Get("Feedback.Sending");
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

            var token = _windowCts.Token;
            var outcome = await client.SendFeedbackAsync(request, token).ConfigureAwait(true);
            if (_windowClosed || token.IsCancellationRequested)
            {
                return;
            }
            if (outcome.Succeeded)
            {
                state.LastFeedbackSubmitUtc = UpdateCheckPolicy.FormatUtc(_clock());
                SupportStateStore.Save(state);
                // 提交期间窗口可能已被关闭,仅在仍打开时设置 DialogResult。
                if (!_windowClosed)
                {
                    DialogResult = true;
                }
                return;
            }

            StatusText.Text = outcome.Message;
            SendButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭或主程序退出时取消,不写账本
        }
        catch (Exception ex)
        {
            if (_windowClosed)
            {
                return;
            }
            ErrorLogger.Log(ex, "FeedbackWindow.OnSendClick");
            StatusText.Text = L.Get("Support.Feedback.SendFailed");
            SendButton.IsEnabled = true;
        }
        finally
        {
            _sending = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowClosed = true;
        try
        {
            _windowCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _windowCts.Dispose();
        base.OnClosed(e);
    }
}
