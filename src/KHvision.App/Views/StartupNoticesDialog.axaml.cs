using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using KHvision.App.Services;
using KHvision.Core.Localization;
using KHvision.Core.Updates;

namespace KHvision.App.Views;

/// <summary>
/// Dialogo Broadcast Dark Matte per gli avvisi operativi programmati attivi.
/// Restituisce alla chiusura la lista degli Id con ShowOnce == true marcati come "Non mostrare più questo avviso".
/// </summary>
public partial class StartupNoticesDialog : Window
{
    private readonly List<(string NoticeId, CheckBox CheckBox)> _dismissCheckBoxes = [];

    public StartupNoticesDialog()
        : this([])
    {
    }

    public StartupNoticesDialog(IReadOnlyList<RemoteNotice> notices)
    {
        InitializeComponent();
        BuildNoticeCards(notices ?? []);
    }

    private void BuildNoticeCards(IReadOnlyList<RemoteNotice> notices)
    {
        NoticesContainer.Children.Clear();
        _dismissCheckBoxes.Clear();

        CountBadgeText.Text = notices.Count == 1
            ? LocalizationService.Instance.Get("Notices_CountSingle")
            : LocalizationService.Instance.Format("Notices_CountMultiple", notices.Count);

        if (notices.Count == 0)
        {
            NoticesContainer.Children.Add(new TextBlock
            {
                Text = LocalizationService.Instance.Get("Notices_Empty"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.Parse("#8E95A2")),
                Margin = new Thickness(4, 12)
            });
            return;
        }

        foreach (RemoteNotice notice in notices)
        {
            NoticesContainer.Children.Add(CreateNoticeCard(notice));
        }
    }

    private Control CreateNoticeCard(RemoteNotice notice)
    {
        (string badgeLabel, string accentHex, string badgeBgHex) = notice.Severity.ToLowerInvariant() switch
        {
            "critical" => (LocalizationService.Instance.Get("Notices_Severity_Critical"), "#EF4444", "#351618"),
            "warning" => (LocalizationService.Instance.Get("Notices_Severity_Warning"), "#F59E0B", "#35250D"),
            _ => (LocalizationService.Instance.Get("Notices_Severity_Info"), "#3B82F6", "#13233A")
        };

        var accentBrush = new SolidColorBrush(Color.Parse(accentHex));
        var badgeBgBrush = new SolidColorBrush(Color.Parse(badgeBgHex));

        var cardBorder = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#181A1E")),
            BorderBrush = new SolidColorBrush(Color.Parse(notice.Severity == "critical" ? "#EF4444" : "#2E323B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(12, 10)
        };

        var stack = new StackPanel { Spacing = 8 };

        // Riga titolo + badge gravità
        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,8,*")
        };

        var severityBadge = new Border
        {
            Background = badgeBgBrush,
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = badgeLabel,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New, Monospace"),
                FontSize = 9.5,
                FontWeight = FontWeight.Bold,
                Foreground = accentBrush
            }
        };

        var titleText = new TextBlock
        {
            Text = notice.Title,
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#E6E8EC")),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleText, 2);

        headerGrid.Children.Add(severityBadge);
        headerGrid.Children.Add(titleText);
        stack.Children.Add(headerGrid);

        // Messaggio corpo
        stack.Children.Add(new TextBlock
        {
            Text = notice.Message,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.Parse("#C9CED8")),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17
        });

        // Azioni opzionali (ActionUrl https:// + checkbox ShowOnce)
        bool hasAction = !string.IsNullOrWhiteSpace(notice.ActionLabel) &&
                         !string.IsNullOrWhiteSpace(notice.ActionUrl);

        if (hasAction || notice.ShowOnce)
        {
            var actionsGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(0, 2, 0, 0)
            };

            if (notice.ShowOnce)
            {
                var checkBox = new CheckBox
                {
                    Content = LocalizationService.Instance.Get("Notices_DontShowAgain"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                checkBox.Classes.Add("bc-check");
                _dismissCheckBoxes.Add((notice.Id, checkBox));
                actionsGrid.Children.Add(checkBox);
            }

            if (hasAction)
            {
                string actionUrl = notice.ActionUrl!;
                var actionBtn = new Button
                {
                    Content = notice.ActionLabel,
                    Height = 26,
                    Padding = new Thickness(10, 0),
                    FontSize = 10.5,
                    VerticalAlignment = VerticalAlignment.Center
                };
                actionBtn.Classes.Add("bc-btn");
                actionBtn.Click += (_, _) => SafeExternalUrlLauncher.TryOpenHttpsUrl(actionUrl);
                Grid.SetColumn(actionBtn, 1);
                actionsGrid.Children.Add(actionBtn);
            }

            stack.Children.Add(actionsGrid);
        }

        cardBorder.Child = stack;
        return cardBorder;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        var dismissed = new List<string>();
        foreach ((string noticeId, CheckBox cb) in _dismissCheckBoxes)
        {
            if (cb.IsChecked == true && !string.IsNullOrWhiteSpace(noticeId))
            {
                dismissed.Add(noticeId);
            }
        }

        Close(dismissed);
    }
}
