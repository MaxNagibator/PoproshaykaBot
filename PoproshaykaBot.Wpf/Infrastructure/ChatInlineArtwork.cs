using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace PoproshaykaBot.Wpf.Infrastructure;

public sealed class ChatArtworkConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        return values is [string text, ChatFeedArtwork artwork, StreamingPlatform platform, double fontSize, double lineHeight,
            bool dark, bool animate, bool badges]
            ? new ChatArtworkPresentation(text, artwork, platform, fontSize, lineHeight, dark, animate, badges, parameter is "header")
            : parameter is not "header" && values is [string fallback, ..] ? fallback : string.Empty;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal sealed record ChatArtworkPresentation(
    string Text, ChatFeedArtwork Artwork, StreamingPlatform Platform, double FontSize, double LineHeight,
    bool Dark, bool Animate, bool ShowBadges, bool HeaderOnly);

public static class ChatInlineArtwork
{
    public static readonly DependencyProperty PresentationProperty = DependencyProperty.RegisterAttached(
        "Presentation", typeof(object), typeof(ChatInlineArtwork), new PropertyMetadata(null, OnPresentationChanged));

    public static object GetPresentation(DependencyObject target) => target.GetValue(PresentationProperty);

    public static void SetPresentation(DependencyObject target, object value) => target.SetValue(PresentationProperty, value);

    private static void OnPresentationChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Span span)
        {
            return;
        }

        span.Inlines.Clear();
        if (args.NewValue is not ChatArtworkPresentation state)
        {
            span.Inlines.Add(new Run(args.NewValue as string ?? string.Empty));
            return;
        }

        if (state.HeaderOnly)
        {
            RenderHeader(span, state);
        }
        else
        {
            RenderText(span, state);
        }
    }

    private static void RenderHeader(Span span, ChatArtworkPresentation state)
    {
        var avatarSize = Math.Min(state.FontSize * 1.3, state.LineHeight);
        var avatarHandle = GetAsset(state, state.Artwork.AvatarUrl, avatarSize, span, animate: false);
        if (!ReferenceEquals(avatarHandle, ChatMessageImageHandle.None))
        {
            AppendAsset(span, avatarHandle, string.Empty, avatarSize, badge: false, round: true);
        }

        if (!state.ShowBadges)
        {
            return;
        }

        foreach (var badge in state.Artwork.Badges)
        {
            var size = state.FontSize * 1.05;
            var url = state.Platform == StreamingPlatform.Twitch ? ScaleBadgeUrl(badge.ImageUrl, PixelSize(size, span)) : badge.ImageUrl;
            var handle = GetAsset(state, url, size, span, animate: false);
            AppendAsset(span, handle, badge.Label, size, badge: true, round: false);
        }
    }

    private static void RenderText(Span span, ChatArtworkPresentation state)
    {
        var offset = 0;
        foreach (var emote in state.Artwork.Emotes.OrderBy(static emote => emote.StartIndex))
        {
            var start = emote.StartIndex;
            var end = emote.EndIndex;
            if (start < offset || end < start || end >= state.Text.Length)
            {
                continue;
            }

            var text = state.Text[start..(end + 1)];
            if (!string.IsNullOrEmpty(emote.Name) && !string.Equals(text, emote.Name, StringComparison.Ordinal))
            {
                continue;
            }

            AppendPlainText(span, state, state.Text[offset..start]);
            var size = Math.Min(state.FontSize * 1.5, state.LineHeight);
            var animate = state.Animate && SystemParameters.ClientAreaAnimation;
            var url = state.Platform == StreamingPlatform.Twitch
                ? TwitchEmoteUrl(emote, PixelSize(size, span), state.Dark, animate)
                : emote.ImageUrl;
            if (state.Platform == StreamingPlatform.YouTube && TryParseAssetUrl(url, out var suppliedUri)
                && suppliedUri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                url = YouTubeUnicodeEmoji.GetImageUrl(text);
                animate = false;
            }

            var handle = GetAsset(state, url, size, span, animate);
            if (ReferenceEquals(handle, ChatMessageImageHandle.None))
            {
                AppendPlainText(span, state, text);
            }
            else
            {
                AppendAsset(span, handle, text, size, badge: false, round: false);
            }

            offset = end + 1;
        }

        AppendPlainText(span, state, state.Text[offset..]);
    }

    private static void AppendPlainText(Span span, ChatArtworkPresentation state, string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (state.Platform != StreamingPlatform.YouTube || App.IsHeadless || state.Artwork.ImageProvider is null
            || text.AsSpan().IndexOfAnyInRange('\u0080', char.MaxValue) < 0)
        {
            span.Inlines.Add(new Run(text));
            return;
        }

        var plainStart = 0;
        var size = Math.Min(state.FontSize * 1.5, state.LineHeight);
        for (var start = 0; start < text.Length;)
        {
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(start));
            var element = text.AsSpan(start, length);
            if (element[0] >= '\u0080' || element[^1] == '\u20E3')
            {
                var url = YouTubeUnicodeEmoji.GetImageUrl(element);
                var handle = GetAsset(state, url, size, span, animate: false);
                if (!ReferenceEquals(handle, ChatMessageImageHandle.None))
                {
                    if (start > plainStart)
                    {
                        span.Inlines.Add(new Run(text[plainStart..start]));
                    }

                    AppendAsset(span, handle, element.ToString(), size, badge: false, round: false);
                    plainStart = start + length;
                }
            }

            start += length;
        }

        if (plainStart < text.Length)
        {
            span.Inlines.Add(new Run(text[plainStart..]));
        }
    }

    private static ChatMessageImageHandle GetAsset(ChatArtworkPresentation state, string? url, double size, Span span, bool animate)
    {
        return !App.IsHeadless && state.Artwork.ImageProvider is { } provider
            && TryParseAssetUrl(url, out var uri)
            ? provider.RequestPlatformAsset(uri, PixelSize(size, span), animate)
            : ChatMessageImageHandle.None;
    }

    private static bool TryParseAssetUrl(string? url, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(url?.StartsWith("//", StringComparison.Ordinal) == true ? "https:" + url : url, UriKind.Absolute, out uri);

    private static int PixelSize(double size, Span span) =>
        (int)Math.Ceiling(size * (span.Parent is Visual parent ? VisualTreeHelper.GetDpi(parent).DpiScaleY : 1));

    private static string TwitchEmoteUrl(EmoteInfo emote, int size, bool dark, bool animate)
    {
        var scale = size <= 28 ? "1.0" : size <= 56 ? "2.0" : "3.0";
        var format = animate ? "default" : "static";
        var theme = dark ? "dark" : "light";
        return $"https://static-cdn.jtvnw.net/emoticons/v2/{Uri.EscapeDataString(emote.Id)}/{format}/{theme}/{scale}";
    }

    private static string? ScaleBadgeUrl(string? url, int size)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var badge)
            || !string.Equals(badge.Host, "static-cdn.jtvnw.net", StringComparison.OrdinalIgnoreCase)
            || !badge.AbsolutePath.StartsWith("/badges/v1/", StringComparison.Ordinal)
            || badge.Segments[^1] is not ("1" or "2" or "4"))
        {
            return url;
        }

        var scale = size <= 18 ? "1" : size <= 36 ? "2" : "4";
        return badge.AbsoluteUri[..(badge.AbsoluteUri.LastIndexOf('/') + 1)] + scale;
    }

    private static void AppendAsset(Span span, ChatMessageImageHandle handle, string label, double size, bool badge, bool round)
    {
        var asset = new InlineAsset(handle, label, size, badge, round);
        span.Inlines.Add(new InlineUIContainer(asset) { BaselineAlignment = BaselineAlignment.Center });
    }

    private sealed class InlineAsset : Grid
    {
        private readonly ChatMessageImageHandle _handle;
        private readonly Image _image;
        private readonly TextBlock _fallback;
        private DispatcherTimer? _timer;
        private int _frame;

        public InlineAsset(ChatMessageImageHandle handle, string label, double size, bool badge, bool round)
        {
            _handle = handle;
            _image = new() { Width = size, Height = size, Stretch = Stretch.Uniform };
            if (round)
            {
                _image.Clip = new EllipseGeometry(new Point(size / 2, size / 2), size / 2, size / 2);
            }

            _fallback = new() { Text = label, VerticalAlignment = VerticalAlignment.Center };
            if (badge)
            {
                Margin = new(0, 0, 4, 0);
                _fallback.FontSize = Math.Max(10, size - 3);
                _fallback.Padding = new(4, 0, 4, 0);
                _fallback.SetResourceReference(TextBlock.ForegroundProperty, "Fg.Secondary");
                _fallback.SetResourceReference(TextBlock.BackgroundProperty, "Bg.SurfaceAlt");
                ToolTip = label;
            }
            else if (round)
            {
                Margin = new(0, 0, 4, 0);
            }

            Children.Add(_image);
            Children.Add(_fallback);
            Loaded += (_, _) =>
            {
                PropertyChangedEventManager.AddHandler(_handle, OnImageChanged, nameof(ChatMessageImageHandle.Image));
                Refresh();
            };
            Unloaded += (_, _) =>
            {
                _timer?.Stop();
                PropertyChangedEventManager.RemoveHandler(_handle, OnImageChanged, nameof(ChatMessageImageHandle.Image));
            };
            IsVisibleChanged += (_, _) => Refresh();
            Refresh();
        }

        private void OnImageChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (Dispatcher.CheckAccess())
            {
                Refresh();
                return;
            }

            _ = Dispatcher.InvokeAsync(Refresh, DispatcherPriority.DataBind);
        }

        private void Refresh()
        {
            _timer?.Stop();
            _frame = 0;
            _image.Source = _handle.Image;
            _image.Visibility = _handle.HasImage ? Visibility.Visible : Visibility.Collapsed;
            _fallback.Visibility = _handle.HasImage ? Visibility.Collapsed : Visibility.Visible;
            if (IsLoaded && IsVisible && _handle.Animation.Count > 1)
            {
                if (_timer is null)
                {
                    _timer = new(DispatcherPriority.Background, Dispatcher);
                    _timer.Tick += (_, _) => AdvanceFrame();
                }

                AdvanceFrame();
                _timer.Start();
            }
        }

        private void AdvanceFrame()
        {
            var frames = _handle.Animation;
            if (_timer is null || frames.Count <= 1)
            {
                _timer?.Stop();
                return;
            }

            var frame = frames[_frame % frames.Count];
            _image.Source = frame.Image;
            _timer.Interval = frame.Delay;
            _frame = (_frame + 1) % frames.Count;
        }
    }
}
