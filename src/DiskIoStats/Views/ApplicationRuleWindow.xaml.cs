using System.Globalization;
using System.Windows;
using DiskIoStats.Anomaly;
using DiskIoStats.Localization;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Views;

public partial class ApplicationRuleWindow : Window
{
    private const double BytesPerMegabyte = 1024d * 1024d;
    private const double BytesPerGigabyte = 1024d * 1024d * 1024d;
    private readonly string _processName;
    private readonly string? _executablePath;

    public ApplicationRuleWindow(ProcessItemViewModel process, ApplicationAnomalyRuleSettings? existingRule = null)
        : this(
            process.ProcessName,
            process.ExecutablePath,
            existingRule ?? CreateDefaultRule(process))
    {
    }

    public ApplicationRuleWindow(ApplicationAnomalyRuleSettings rule)
        : this(rule.ProcessName, rule.ExecutablePath, rule)
    {
    }

    private ApplicationRuleWindow(string processName, string? executablePath, ApplicationAnomalyRuleSettings rule)
    {
        InitializeComponent();
        // WP5:窗口 handle 创建后按当前 resolved 主题切换标题栏(沉浸式暗色)。
        App.WireTitleBarThemeOnSourceInitialized(this);
        _processName = string.IsNullOrWhiteSpace(processName) ? "N/A" : processName;
        _executablePath = executablePath;

        ProcessNameTextBlock.Text = _processName;
        ExecutablePathTextBlock.Text = string.IsNullOrWhiteSpace(_executablePath) ? "N/A" : _executablePath;
        EnabledCheckBox.IsChecked = rule.Enabled;
        WriteLimitTextBox.Text = FormatNumber(rule.WriteBytesPerSecLimit / BytesPerMegabyte);
        ReadLimitTextBox.Text = FormatNumber(rule.ReadBytesPerSecLimit / BytesPerMegabyte);
        SustainedMinutesTextBox.Text = Math.Max(1, rule.SustainedMinutes).ToString(CultureInfo.CurrentCulture);
        LastHourWriteLimitTextBox.Text = FormatNumber(rule.LastHourWriteBytesLimit / BytesPerGigabyte);
        LastHourReadLimitTextBox.Text = FormatNumber(rule.LastHourReadBytesLimit / BytesPerGigabyte);
    }

    public ApplicationAnomalyRuleSettings? Rule { get; private set; }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!TryReadPositiveDouble(WriteLimitTextBox.Text, L.Get("AppRule.Field.WriteLimit"), out var writeLimitMbps)
            || !TryReadPositiveDouble(ReadLimitTextBox.Text, L.Get("AppRule.Field.ReadLimit"), out var readLimitMbps)
            || !TryReadPositiveInt(SustainedMinutesTextBox.Text, L.Get("AppRule.Field.SustainedMinutes"), out var sustainedMinutes)
            || !TryReadPositiveDouble(LastHourWriteLimitTextBox.Text, L.Get("AppRule.Field.LastHourWriteLimit"), out var lastHourWriteGb)
            || !TryReadPositiveDouble(LastHourReadLimitTextBox.Text, L.Get("AppRule.Field.LastHourReadLimit"), out var lastHourReadGb))
        {
            return;
        }

        Rule = new ApplicationAnomalyRuleSettings
        {
            Enabled = EnabledCheckBox.IsChecked == true,
            ProcessName = _processName,
            ExecutablePath = _executablePath,
            WriteBytesPerSecLimit = ToBytes(writeLimitMbps, BytesPerMegabyte),
            ReadBytesPerSecLimit = ToBytes(readLimitMbps, BytesPerMegabyte),
            SustainedMinutes = sustainedMinutes,
            LastHourWriteBytesLimit = ToBytes(lastHourWriteGb, BytesPerGigabyte),
            LastHourReadBytesLimit = ToBytes(lastHourReadGb, BytesPerGigabyte)
        };
        DialogResult = true;
    }

    private static ApplicationAnomalyRuleSettings CreateDefaultRule(ProcessItemViewModel process)
    {
        return new ApplicationAnomalyRuleSettings
        {
            ProcessName = process.ProcessName,
            ExecutablePath = process.ExecutablePath,
            WriteBytesPerSecLimit = Math.Max(5L * 1024 * 1024, process.WriteBytesPerSec * 2),
            ReadBytesPerSecLimit = Math.Max(20L * 1024 * 1024, process.ReadBytesPerSec * 2),
            SustainedMinutes = 10,
            LastHourWriteBytesLimit = Math.Max(5L * 1024 * 1024 * 1024, process.LastHourWriteBytes * 2),
            LastHourReadBytesLimit = Math.Max(10L * 1024 * 1024 * 1024, process.LastHourReadBytes * 2)
        };
    }

    private bool TryReadPositiveInt(string text, string label, out int value)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out value) && value > 0)
        {
            return true;
        }

        MessageBox.Show(
            this,
            L.Format("Settings.Error.PositiveInt", label),
            L.Get("AppRule.Title"),
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return false;
    }

    private bool TryReadPositiveDouble(string text, string label, out double value)
    {
        if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            && value > 0)
        {
            return true;
        }

        MessageBox.Show(
            this,
            L.Format("Settings.Error.PositiveDouble", label),
            L.Get("AppRule.Title"),
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return false;
    }

    private static long ToBytes(double value, double unit)
    {
        var bytes = value * unit;
        return bytes >= long.MaxValue ? long.MaxValue : (long)Math.Round(bytes);
    }

    private static string FormatNumber(double value)
    {
        return value.ToString("0.##", CultureInfo.CurrentCulture);
    }
}
