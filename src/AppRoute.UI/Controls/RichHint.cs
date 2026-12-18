using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace AppRoute.UI.Controls;

/// <summary>
/// Attached behavior providing a custom dark-themed animated hover popup
/// with a configurable delay (default 3000 ms) for important UI controls.
/// </summary>
public static class RichHint
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.RegisterAttached(
            "Title",
            typeof(string),
            typeof(RichHint),
            new PropertyMetadata(null, OnHintPropertyChanged));

    public static readonly DependencyProperty BodyProperty =
        DependencyProperty.RegisterAttached(
            "Body",
            typeof(string),
            typeof(RichHint),
            new PropertyMetadata(null, OnHintPropertyChanged));

    public static readonly DependencyProperty BadgeProperty =
        DependencyProperty.RegisterAttached(
            "Badge",
            typeof(string),
            typeof(RichHint),
            new PropertyMetadata("INFO"));

    public static readonly DependencyProperty TipProperty =
        DependencyProperty.RegisterAttached(
            "Tip",
            typeof(string),
            typeof(RichHint),
            new PropertyMetadata(null));

    public static readonly DependencyProperty DelayMsProperty =
        DependencyProperty.RegisterAttached(
            "DelayMs",
            typeof(int),
            typeof(RichHint),
            new PropertyMetadata(3000));

    private static readonly DependencyProperty ControllerProperty =
        DependencyProperty.RegisterAttached(
            "Controller",
            typeof(HintController),
            typeof(RichHint),
            new PropertyMetadata(null));

    public static string? GetTitle(DependencyObject obj) => (string?)obj.GetValue(TitleProperty);
    public static void SetTitle(DependencyObject obj, string? value) => obj.SetValue(TitleProperty, value);

    public static string? GetBody(DependencyObject obj) => (string?)obj.GetValue(BodyProperty);
    public static void SetBody(DependencyObject obj, string? value) => obj.SetValue(BodyProperty, value);

    public static string? GetBadge(DependencyObject obj) => (string?)obj.GetValue(BadgeProperty);
    public static void SetBadge(DependencyObject obj, string? value) => obj.SetValue(BadgeProperty, value);

    public static string? GetTip(DependencyObject obj) => (string?)obj.GetValue(TipProperty);
    public static void SetTip(DependencyObject obj, string? value) => obj.SetValue(TipProperty, value);

    public static int GetDelayMs(DependencyObject obj) => (int)obj.GetValue(DelayMsProperty);
    public static void SetDelayMs(DependencyObject obj, int value) => obj.SetValue(DelayMsProperty, value);

    private static void OnHintPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;

        var hasContent = !string.IsNullOrWhiteSpace(GetTitle(element)) || !string.IsNullOrWhiteSpace(GetBody(element));
        var controller = (HintController?)element.GetValue(ControllerProperty);

        if (hasContent && controller is null)
        {
            controller = new HintController(element);
            element.SetValue(ControllerProperty, controller);
        }
        else if (!hasContent && controller is not null)
        {
            controller.Detach();
            element.ClearValue(ControllerProperty);
        }
    }

    private sealed class HintController
    {
        private static HintController? activeOpenController;

        private readonly FrameworkElement target;
        private readonly DispatcherTimer hoverTimer;
        private Popup? popup;
        private Border? cardRoot;
        private TranslateTransform? cardTranslate;
        private Window? ownerWindow;

        public HintController(FrameworkElement target)
        {
            this.target = target;
            hoverTimer = new DispatcherTimer();
            hoverTimer.Tick += OnHoverTimerTick;

            target.MouseEnter += OnMouseEnter;
            target.MouseLeave += OnMouseLeave;
            target.PreviewMouseDown += OnCancelInteraction;
            target.PreviewKeyDown += OnCancelInteraction;
            target.Unloaded += OnTargetUnloaded;
            target.IsVisibleChanged += OnTargetVisibleChanged;
        }

        public void Detach()
        {
            CloseImmediate();
            target.MouseEnter -= OnMouseEnter;
            target.MouseLeave -= OnMouseLeave;
            target.PreviewMouseDown -= OnCancelInteraction;
            target.PreviewKeyDown -= OnCancelInteraction;
            target.Unloaded -= OnTargetUnloaded;
            target.IsVisibleChanged -= OnTargetVisibleChanged;
            UnhookWindow();
        }

        private void OnMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (!target.IsVisible) return;
            var delay = Math.Max(200, GetDelayMs(target));
            hoverTimer.Interval = TimeSpan.FromMilliseconds(delay);
            hoverTimer.Stop();
            hoverTimer.Start();
        }

        private void OnMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            hoverTimer.Stop();
            FadeOutAndClose();
        }

        private void OnCancelInteraction(object sender, RoutedEventArgs e)
        {
            hoverTimer.Stop();
            CloseImmediate();
        }

        private void OnTargetUnloaded(object sender, RoutedEventArgs e)
        {
            hoverTimer.Stop();
            CloseImmediate();
            UnhookWindow();
        }

        private void OnTargetVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is false)
            {
                hoverTimer.Stop();
                CloseImmediate();
            }
        }

        private void OnHoverTimerTick(object? sender, EventArgs e)
        {
            hoverTimer.Stop();
            if (!target.IsMouseOver || !target.IsVisible)
                return;

            var win = Window.GetWindow(target);
            if (win is not null && !win.IsActive)
                return;

            var title = GetTitle(target);
            var body = GetBody(target);
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
                return;

            ShowPopup(title, body, GetBadge(target), GetTip(target), win);
        }

        private void ShowPopup(string? title, string? body, string? badge, string? tip, Window? win)
        {
            if (activeOpenController is not null && !ReferenceEquals(activeOpenController, this))
                activeOpenController.CloseImmediate();

            HookWindow(win);

            var content = BuildPopupContent(title, body, badge, tip, out var rootBorder, out var translate);
            cardRoot = rootBorder;
            cardTranslate = translate;

            popup ??= new Popup
            {
                AllowsTransparency = true,
                StaysOpen = true,
                Focusable = false,
                PopupAnimation = PopupAnimation.None,
                Placement = PlacementMode.Bottom,
                VerticalOffset = 8,
                HorizontalOffset = 0,
                IsHitTestVisible = false
            };

            popup.PlacementTarget = target;
            popup.Child = content;
            popup.IsOpen = true;
            activeOpenController = this;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
            var slideIn = new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };

            cardRoot.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            cardTranslate.BeginAnimation(TranslateTransform.YProperty, slideIn);
        }

        private void FadeOutAndClose()
        {
            if (popup is null || !popup.IsOpen) return;
            if (cardRoot is null)
            {
                CloseImmediate();
                return;
            }

            var currentPopup = popup;
            var fadeOut = new DoubleAnimation(cardRoot.Opacity, 0, TimeSpan.FromMilliseconds(140));
            fadeOut.Completed += (_, _) =>
            {
                if (!target.IsMouseOver)
                {
                    currentPopup.IsOpen = false;
                    if (ReferenceEquals(activeOpenController, this))
                        activeOpenController = null;
                }
            };
            cardRoot.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        }

        private void CloseImmediate()
        {
            hoverTimer.Stop();
            if (popup is not null && popup.IsOpen)
                popup.IsOpen = false;
            if (ReferenceEquals(activeOpenController, this))
                activeOpenController = null;
        }

        private void HookWindow(Window? win)
        {
            if (ReferenceEquals(ownerWindow, win)) return;
            UnhookWindow();
            ownerWindow = win;
            if (ownerWindow is not null)
            {
                ownerWindow.Deactivated += OnOwnerWindowEvent;
                ownerWindow.LocationChanged += OnOwnerWindowEvent;
                ownerWindow.SizeChanged += OnOwnerWindowSizeChanged;
            }
        }

        private void UnhookWindow()
        {
            if (ownerWindow is null) return;
            ownerWindow.Deactivated -= OnOwnerWindowEvent;
            ownerWindow.LocationChanged -= OnOwnerWindowEvent;
            ownerWindow.SizeChanged -= OnOwnerWindowSizeChanged;
            ownerWindow = null;
        }

        private void OnOwnerWindowEvent(object? sender, EventArgs e) => CloseImmediate();
        private void OnOwnerWindowSizeChanged(object sender, SizeChangedEventArgs e) => CloseImmediate();

        private static System.Windows.Media.Brush ResolveBrush(string key, byte r, byte g, byte b)
        {
            if (System.Windows.Application.Current?.TryFindResource(key) is System.Windows.Media.Brush brush)
                return brush;
            return new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        }

        private static System.Windows.Media.Color ResolveColor(string key, byte r, byte g, byte b)
        {
            if (System.Windows.Application.Current?.TryFindResource(key) is System.Windows.Media.Color color)
                return color;
            return System.Windows.Media.Color.FromRgb(r, g, b);
        }

        private static UIElement BuildPopupContent(
            string? title,
            string? body,
            string? badge,
            string? tip,
            out Border rootBorder,
            out TranslateTransform translate)
        {
            translate = new TranslateTransform(0, 8);
            var isDark = ThemeManager.IsDarkEffective;

            var stack = new StackPanel();

            // Header row: Badge + Title
            var headerPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            if (!string.IsNullOrWhiteSpace(badge))
            {
                var badgeText = new TextBlock
                {
                    Text = $"// {badge.Trim().ToUpperInvariant()}",
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = ResolveBrush("AccentCyanBrush", 56, 189, 248),
                    Margin = new Thickness(0, 0, 0, 3)
                };
                headerPanel.Children.Add(badgeText);
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                var titleText = new TextBlock
                {
                    Text = title.Trim(),
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI Semibold"),
                    FontSize = 13,
                    Foreground = ResolveBrush("TextPrimaryBrush", 232, 240, 250),
                    TextWrapping = TextWrapping.Wrap
                };
                headerPanel.Children.Add(titleText);
            }
            stack.Children.Add(headerPanel);

            if (!string.IsNullOrWhiteSpace(body))
            {
                var bodyText = new TextBlock
                {
                    Text = body.Trim(),
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = ResolveBrush("RichHintBodyBrush", 180, 198, 222),
                    TextWrapping = TextWrapping.Wrap
                };
                stack.Children.Add(bodyText);
            }

            if (!string.IsNullOrWhiteSpace(tip))
            {
                var divider = new Border
                {
                    Height = 1,
                    Background = ResolveBrush("RichHintDividerBrush", 32, 46, 72),
                    Margin = new Thickness(0, 8, 0, 7)
                };
                stack.Children.Add(divider);

                var tipPanel = new DockPanel();
                var tipBadge = new TextBlock
                {
                    Text = "TIP ",
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = ResolveBrush("AccentGreenBrush", 0, 229, 155),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 1, 4, 0)
                };
                DockPanel.SetDock(tipBadge, Dock.Left);
                var tipText = new TextBlock
                {
                    Text = tip.Trim(),
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                    FontSize = 11.5,
                    LineHeight = 16.5,
                    Foreground = ResolveBrush("RichHintTipBrush", 148, 170, 198),
                    TextWrapping = TextWrapping.Wrap
                };
                tipPanel.Children.Add(tipBadge);
                tipPanel.Children.Add(tipText);
                stack.Children.Add(tipPanel);
            }

            // Outer glowing card with top accent stripe
            var innerGrid = new Grid();
            innerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2) });
            innerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var topStripe = new Border
            {
                CornerRadius = new CornerRadius(5, 5, 0, 0),
                Background = new LinearGradientBrush(
                    ResolveColor("RichHintStripeStartColor", 56, 189, 248),
                    ResolveColor("RichHintStripeEndColor", 0, 229, 155),
                    0)
            };
            Grid.SetRow(topStripe, 0);

            var bodyPad = new Border
            {
                Padding = new Thickness(14, 11, 14, 12),
                Child = stack
            };
            Grid.SetRow(bodyPad, 1);

            innerGrid.Children.Add(topStripe);
            innerGrid.Children.Add(bodyPad);

            rootBorder = new Border
            {
                MaxWidth = 350,
                MinWidth = 220,
                Background = ResolveBrush("RichHintBgBrush", 14, 21, 37),
                BorderBrush = ResolveBrush("RichHintBorderBrush", 46, 68, 104),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Opacity = 0,
                RenderTransform = translate,
                Child = innerGrid,
                Effect = new DropShadowEffect
                {
                    BlurRadius = isDark ? 18 : 20,
                    ShadowDepth = isDark ? 6 : 5,
                    Direction = 270,
                    Opacity = isDark ? 0.65 : 0.22,
                    Color = ResolveColor("RichHintShadowColor", 0, 0, 0)
                }
            };

            // Wrapper with margin so drop shadow never clips at popup bounds
            return new Border
            {
                Padding = new Thickness(12, 4, 16, 18),
                Background = System.Windows.Media.Brushes.Transparent,
                IsHitTestVisible = false,
                Child = rootBorder
            };
        }
    }
}
