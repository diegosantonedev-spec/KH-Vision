using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using KHvision.App.Services;
using KHvision.Core.Localization;
using KHvision.Core.Updates;

namespace KHvision.App.Views;

public enum UpdateDialogOutcome
{
    Later = 0,
    DownloadOpened = 1,
    CloseApplication = 2,
    EmergencyBypass = 3
}

/// <summary>
/// Dialogo Broadcast Dark Matte per notifica aggiornamenti (opzionali o obbligatori sotto min_version).
/// </summary>
public partial class UpdateNotificationDialog : Window
{
    private readonly UpdateCheckResult _result;
    private readonly string _downloadUrl;
    private bool _allowExplicitClose;

    public UpdateNotificationDialog()
        : this(new UpdateCheckResult
        {
            Succeeded = true,
            CurrentVersion = "0.7.0-beta",
            IsUpdateAvailable = true,
            TargetVersion = "0.8.0",
            TargetChannel = "stable",
            DownloadUrl = UpdateManifestConfig.FallbackReleasesUrl
        })
    {
    }

    public UpdateNotificationDialog(UpdateCheckResult result)
    {
        InitializeComponent();
        _result = result ?? throw new ArgumentNullException(nameof(result));
        _downloadUrl = string.IsNullOrWhiteSpace(result.DownloadUrl)
            ? UpdateManifestConfig.FallbackReleasesUrl
            : result.DownloadUrl;

        Closing += OnDialogClosing;
        ApplyResultToUi();
    }

    private void ApplyResultToUi()
    {
        bool isMandatory = _result.IsMandatoryUpdate;
        string currentDisplay = FormatVersion(_result.CurrentVersion);
        string targetDisplay = FormatVersion(_result.TargetVersion);

        CurrentVersionText.Text = currentDisplay;
        TargetVersionText.Text = targetDisplay;

        if (isMandatory)
        {
            Title = LocalizationService.Instance.Get("Update_WindowTitle_Mandatory");
            HeaderTitleText.Text = LocalizationService.Instance.Get("Update_Header_Mandatory");
            HeaderAccentDot.Background = new SolidColorBrush(Color.Parse("#EF4444"));
            ChannelBadgeText.Text = LocalizationService.Instance.Get("Update_Channel_Mandatory");
            ChannelBadgeText.Foreground = new SolidColorBrush(Color.Parse("#FCA5A5"));
            ChannelBadgeBorder.Background = new SolidColorBrush(Color.Parse("#351618"));
            ChannelBadgeBorder.BorderBrush = new SolidColorBrush(Color.Parse("#EF4444"));
            TargetVersionText.Foreground = new SolidColorBrush(Color.Parse("#FCA5A5"));

            MandatoryBannerBorder.IsVisible = true;
            MandatoryReasonText.Text = string.IsNullOrWhiteSpace(_result.MandatoryReason)
                ? LocalizationService.Instance.Get("Update_MandatoryDefaultReason")
                : _result.MandatoryReason;

            LaterBtn.IsVisible = false;
            LaterBtn.IsCancel = false;
            CloseAppBtn.IsVisible = true;
            EmergencyBypassLinkBtn.IsVisible = true;
        }
        else if (string.Equals(_result.TargetChannel, "beta", StringComparison.OrdinalIgnoreCase))
        {
            Title = LocalizationService.Instance.Get("Update_WindowTitle_Beta");
            HeaderTitleText.Text = LocalizationService.Instance.Get("Update_Header_Beta");
            HeaderAccentDot.Background = new SolidColorBrush(Color.Parse("#F59E0B"));
            ChannelBadgeText.Text = LocalizationService.Instance.Get("Update_Channel_Beta");
            ChannelBadgeText.Foreground = new SolidColorBrush(Color.Parse("#F59E0B"));
            ChannelBadgeBorder.Background = new SolidColorBrush(Color.Parse("#35250D"));
            ChannelBadgeBorder.BorderBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
            TargetVersionText.Foreground = new SolidColorBrush(Color.Parse("#F59E0B"));
        }
        else
        {
            Title = LocalizationService.Instance.Get("Update_WindowTitle_Available");
            HeaderTitleText.Text = LocalizationService.Instance.Get("Update_Header_Available");
            HeaderAccentDot.Background = new SolidColorBrush(Color.Parse("#22C55E"));
            ChannelBadgeText.Text = LocalizationService.Instance.Get("Update_Channel_Stable");
            ChannelBadgeText.Foreground = new SolidColorBrush(Color.Parse("#22C55E"));
            ChannelBadgeBorder.Background = new SolidColorBrush(Color.Parse("#132A1C"));
            ChannelBadgeBorder.BorderBrush = new SolidColorBrush(Color.Parse("#22C55E"));
            TargetVersionText.Foreground = new SolidColorBrush(Color.Parse("#22C55E"));
        }

        PopulateChangelog(_result.Changelog);
    }

    private void PopulateChangelog(IReadOnlyList<string> entries)
    {
        ChangelogItemsPanel.Children.Clear();

        if (entries is null || entries.Count == 0)
        {
            ChangelogItemsPanel.Children.Add(new TextBlock
            {
                Text = LocalizationService.Instance.Get("Update_ChangelogFallback"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.Parse("#8E95A2")),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var bulletBrush = new SolidColorBrush(Color.Parse("#8E95A2"));
        var textBrush = new SolidColorBrush(Color.Parse("#E6E8EC"));

        foreach (string item in entries)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("14,*")
            };

            var bullet = new TextBlock
            {
                Text = "•",
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Foreground = bulletBrush,
                VerticalAlignment = VerticalAlignment.Top
            };

            var text = new TextBlock
            {
                Text = item,
                FontSize = 11.5,
                Foreground = textBrush,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(text, 1);

            row.Children.Add(bullet);
            row.Children.Add(text);
            ChangelogItemsPanel.Children.Add(row);
        }
    }

    private void OnDialogClosing(object? sender, WindowClosingEventArgs e)
    {
        // Impedisce la chiusura accidentale tramite X / Esc in caso di aggiornamento obbligatorio
        if (_result.IsMandatoryUpdate && !_allowExplicitClose)
        {
            e.Cancel = true;
        }
    }

    private void OnDownloadClick(object? sender, RoutedEventArgs e)
    {
        bool opened = SafeExternalUrlLauncher.TryOpenHttpsUrl(_downloadUrl) ||
                      SafeExternalUrlLauncher.TryOpenHttpsUrl(UpdateManifestConfig.FallbackReleasesUrl);

        if (_result.IsMandatoryUpdate)
        {
            ActionFeedbackText.IsVisible = true;
            if (opened)
            {
                ActionFeedbackText.Text = LocalizationService.Instance.Get("Update_Feedback_BrowserOpened");
                ActionFeedbackText.Foreground = new SolidColorBrush(Color.Parse("#22C55E"));
            }
            else
            {
                ActionFeedbackText.Text = LocalizationService.Instance.Get("Update_Feedback_BrowserFailed");
                ActionFeedbackText.Foreground = new SolidColorBrush(Color.Parse("#F59E0B"));
            }

            return;
        }

        _allowExplicitClose = true;
        Close(opened ? UpdateDialogOutcome.DownloadOpened : UpdateDialogOutcome.Later);
    }

    private void OnLaterClick(object? sender, RoutedEventArgs e)
    {
        _allowExplicitClose = true;
        Close(UpdateDialogOutcome.Later);
    }

    private void OnCloseAppClick(object? sender, RoutedEventArgs e)
    {
        _allowExplicitClose = true;
        Close(UpdateDialogOutcome.CloseApplication);
    }

    private void OnEmergencyBypassClick(object? sender, RoutedEventArgs e)
    {
        EmergencyConfirmBorder.IsVisible = true;
        EmergencyBypassLinkBtn.IsVisible = false;
    }

    private void OnCancelEmergencyClick(object? sender, RoutedEventArgs e)
    {
        EmergencyConfirmBorder.IsVisible = false;
        EmergencyBypassLinkBtn.IsVisible = true;
    }

    private void OnConfirmEmergencyClick(object? sender, RoutedEventArgs e)
    {
        _allowExplicitClose = true;
        Close(UpdateDialogOutcome.EmergencyBypass);
    }

    private static string FormatVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "v0.0.0";
        }

        string trimmed = version.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V')
            ? $"v{trimmed[1..]}"
            : $"v{trimmed}";
    }
}
