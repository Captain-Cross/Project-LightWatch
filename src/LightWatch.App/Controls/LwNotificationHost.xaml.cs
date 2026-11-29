// File: Project-LightWatch-App/src/LightWatch.App/Controls/LwNotificationHost.xaml.cs
// Purpose: Overwatch-authentic snappy 135ms exponential drop-in + unfurl / 110ms retract
//          HUD notification host with draining timer bar and full-width high-contrast buttons.

using LightWatch.App.Services;
using LightWatch.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace LightWatch.App.Controls;

public sealed partial class LwNotificationHost : UserControl
{
    private InAppNotificationRequest? _current;
    private CancellationTokenSource? _autoHideCts;
    private Storyboard? _activeTimerStoryboard;

    public LwNotificationHost()
    {
        InitializeComponent();
    }

    public void Show(InAppNotificationRequest request)
    {
        CancelPendingTimers();

        _current = request;
        TitleText.Text = request.Title.ToUpperInvariant();
        SubtitleText.Text = request.Subtitle;

        (string glyph, Color accent) = request.Trigger switch
        {
            NotificationTriggerType.PanicDeactivated => ("\uE7BA", Color.FromArgb(255, 239, 68, 68)),
            NotificationTriggerType.NewServerFound   => ("\uE774", Color.FromArgb(255, 217, 179, 95)),
            NotificationTriggerType.ProfileChanged   => ("\uE72E", Color.FromArgb(255, 40, 200, 255)),
            NotificationTriggerType.PartyActivity    => ("\uE716", Color.FromArgb(255, 40, 200, 255)),
            NotificationTriggerType.GameLaunched     => ("\uE7FC", Color.FromArgb(255, 40, 200, 255)),
            NotificationTriggerType.GameClosed       => ("\uE7E8", Color.FromArgb(255, 159, 176, 199)),
            NotificationTriggerType.GameStarted      => ("\uE768", Color.FromArgb(255, 34, 197, 94)),
            NotificationTriggerType.GameEnded        => ("\uE73E", Color.FromArgb(255, 217, 179, 95)),
            _                                        => ("\uE916", Color.FromArgb(255, 40, 200, 255))
        };

        TriggerIcon.Glyph = glyph;
        TriggerIcon.Foreground = new SolidColorBrush(accent);
        IconBadge.Background = new SolidColorBrush(Color.FromArgb(42, accent.R, accent.G, accent.B));
        IconBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(145, accent.R, accent.G, accent.B));
        BannerCard.BorderBrush = new SolidColorBrush(Color.FromArgb(200, accent.R, accent.G, accent.B));
        TimerFillRect.Fill = new SolidColorBrush(accent);

        ActionButtonsPanel.Children.Clear();
        if (request.Actions.Count > 0)
        {
            foreach (NotificationActionOption opt in request.Actions)
            {
                var btn = new Button
                {
                    Content = opt.Label,
                    MinWidth = 112,
                    Padding = new Thickness(18, 9, 18, 9),
                    CornerRadius = new CornerRadius(6),
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold
                };

                if (opt.IsPrimary)
                {
                    btn.Background = new SolidColorBrush(Color.FromArgb(255, 40, 200, 255));
                    btn.Foreground = new SolidColorBrush(Color.FromArgb(255, 7, 16, 26));
                    btn.BorderBrush = new SolidColorBrush(Color.FromArgb(230, 217, 179, 95));
                    btn.BorderThickness = new Thickness(1.2);
                }
                else
                {
                    btn.Background = new SolidColorBrush(Color.FromArgb(230, 24, 34, 52));
                    btn.Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 241, 234));
                    btn.BorderBrush = new SolidColorBrush(Color.FromArgb(110, 148, 163, 184));
                    btn.BorderThickness = new Thickness(1);
                }

                string capturedKey = opt.Key;
                btn.Click += (_, _) =>
                {
                    Action<string>? cb = _current?.OnActionSelected;
                    Hide(invokeDismissCallback: false);
                    cb?.Invoke(capturedKey);
                };

                ActionButtonsPanel.Children.Add(btn);
            }
            ActionButtonsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            ActionButtonsPanel.Visibility = Visibility.Collapsed;
        }

        OverlayRoot.Visibility = Visibility.Visible;
        AnimateEnter();

        if (!request.RequiresResponse && request.AutoDismissMs > 0)
        {
            TimerTrack.Visibility = Visibility.Visible;
            StartTimerBarAnimation(request.AutoDismissMs);

            _autoHideCts = new CancellationTokenSource();
            CancellationToken token = _autoHideCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(request.AutoDismissMs, token).ConfigureAwait(false);
                    DispatcherQueue.TryEnqueue(() => Hide(invokeDismissCallback: false));
                }
                catch (OperationCanceledException) { }
            });
        }
        else
        {
            TimerTrack.Visibility = Visibility.Collapsed;
        }
    }

    public void Hide(bool invokeDismissCallback = true)
    {
        CancelPendingTimers();

        Action? dismissCb = invokeDismissCallback ? _current?.OnDismissed : null;
        _current = null;

        if (OverlayRoot.Visibility != Visibility.Visible)
        {
            dismissCb?.Invoke();
            return;
        }

        var sb = new Storyboard();
        var slideUp = new DoubleAnimation
        {
            To = -85,
            Duration = TimeSpan.FromMilliseconds(110),
            EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseIn, Exponent = 4 }
        };
        var fadeOut = new DoubleAnimation
        {
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(110)
        };

        sb.Children.Add(slideUp);
        sb.Children.Add(fadeOut);
        Storyboard.SetTarget(slideUp, BannerTransform);
        Storyboard.SetTargetProperty(slideUp, "TranslateY");
        Storyboard.SetTarget(fadeOut, BannerContainer);
        Storyboard.SetTargetProperty(fadeOut, "Opacity");

        sb.Completed += (_, _) =>
        {
            if (_current == null)
            {
                OverlayRoot.Visibility = Visibility.Collapsed;
                BannerContainer.Opacity = 1.0;
            }
        };
        sb.Begin();

        dismissCb?.Invoke();
    }

    private void OnDismissClick(object sender, RoutedEventArgs e) => Hide(invokeDismissCallback: true);

    private void AnimateEnter()
    {
        BannerContainer.Opacity = 0.0;
        BannerTransform.TranslateY = -75;
        BannerTransform.ScaleX = 0.95;
        BannerTransform.ScaleY = 0.90;

        var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
        TimeSpan dur = TimeSpan.FromMilliseconds(135);

        var slide = new DoubleAnimation { From = -75, To = 0, Duration = dur, EasingFunction = ease };
        var scaleX = new DoubleAnimation { From = 0.95, To = 1.0, Duration = dur, EasingFunction = ease };
        var scaleY = new DoubleAnimation { From = 0.90, To = 1.0, Duration = dur, EasingFunction = ease };
        var fade = new DoubleAnimation { From = 0.0, To = 1.0, Duration = TimeSpan.FromMilliseconds(110) };

        var sb = new Storyboard();
        sb.Children.Add(slide);
        sb.Children.Add(scaleX);
        sb.Children.Add(scaleY);
        sb.Children.Add(fade);

        Storyboard.SetTarget(slide, BannerTransform);
        Storyboard.SetTargetProperty(slide, "TranslateY");
        Storyboard.SetTarget(scaleX, BannerTransform);
        Storyboard.SetTargetProperty(scaleX, "ScaleX");
        Storyboard.SetTarget(scaleY, BannerTransform);
        Storyboard.SetTargetProperty(scaleY, "ScaleY");
        Storyboard.SetTarget(fade, BannerContainer);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Begin();
    }

    private void StartTimerBarAnimation(int durationMs)
    {
        TimerFillScale.ScaleX = 1.0;
        var drain = new DoubleAnimation
        {
            From = 1.0,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(durationMs)
        };
        var sb = new Storyboard();
        sb.Children.Add(drain);
        Storyboard.SetTarget(drain, TimerFillScale);
        Storyboard.SetTargetProperty(drain, "ScaleX");
        _activeTimerStoryboard = sb;
        sb.Begin();
    }

    private void CancelPendingTimers()
    {
        _autoHideCts?.Cancel();
        _autoHideCts?.Dispose();
        _autoHideCts = null;

        _activeTimerStoryboard?.Stop();
        _activeTimerStoryboard = null;
    }
}