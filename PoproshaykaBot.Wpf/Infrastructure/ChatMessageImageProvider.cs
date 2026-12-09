using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Server.Images;
using PoproshaykaBot.Core.Settings.Obs;
using PoproshaykaBot.Wpf.Bootstrap;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PoproshaykaBot.Wpf.Infrastructure;

public sealed partial class ChatMessageImageHandle : ObservableObject
{
    public static readonly ChatMessageImageHandle None = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImage))]
    private ImageSource? _image;

    public IReadOnlyList<(BitmapSource Image, TimeSpan Delay)> Animation { get; internal set; } = [];

    public bool HasImage => Image is not null;
}

public sealed class ChatMessageImageProvider : IDisposable
{
    public const int DefaultMaxLoadedImages = 250;
    public const int MaxConcurrentFetches = 4;

    private readonly Func<Uri, ObsChatSettings, CancellationToken, Task<MessageImageContent?>> _fetchAsync;
    private readonly Func<Uri, CancellationToken, Task<MessageImageContent?>>? _fetchPlatformAssetAsync;
    private readonly ILogger<ChatMessageImageProvider> _logger;
    private readonly int _maxLoadedImages;
    private readonly SemaphoreSlim _fetchGate;
    private readonly Lock _sync = new();
    private readonly Lock _applyGate = new();
    private readonly Dictionary<CacheKey, ChatMessageImageHandle> _handles = new();
    private readonly Dictionary<CacheKey, Task> _inFlight = new();
    private readonly LinkedList<CacheKey> _lruOrder = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheKey>> _lruNodes = new();

    public ChatMessageImageProvider(MessageImageFetcher fetcher, ILogger<ChatMessageImageProvider> logger)
        : this(
            (uri, settings, cancellationToken) => fetcher.FetchAsync(uri, settings, cancellationToken),
            logger,
            DefaultMaxLoadedImages,
            MaxConcurrentFetches,
            (uri, cancellationToken) => fetcher.FetchPlatformAssetAsync(uri, cancellationToken))
    {
        ArgumentNullException.ThrowIfNull(fetcher);
    }

    internal ChatMessageImageProvider(
        Func<Uri, ObsChatSettings, CancellationToken, Task<MessageImageContent?>> fetchAsync,
        ILogger<ChatMessageImageProvider> logger,
        int maxLoadedImages = DefaultMaxLoadedImages,
        int maxConcurrentFetches = MaxConcurrentFetches,
        Func<Uri, CancellationToken, Task<MessageImageContent?>>? fetchPlatformAssetAsync = null)
    {
        ArgumentNullException.ThrowIfNull(fetchAsync);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLoadedImages, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentFetches, 1);

        _fetchAsync = fetchAsync;
        _fetchPlatformAssetAsync = fetchPlatformAssetAsync;
        _logger = logger;
        _maxLoadedImages = maxLoadedImages;
        _fetchGate = new SemaphoreSlim(maxConcurrentFetches, maxConcurrentFetches);
    }

    internal int TrackedHandleCount
    {
        get
        {
            lock (_sync)
            {
                return _handles.Count;
            }
        }
    }

    public ChatMessageImageHandle Request(Uri uri, int maxHeightPixels, ObsChatSettings settings)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(settings);

        return RequestCore(uri, maxHeightPixels, settings, animate: false);
    }

    public ChatMessageImageHandle RequestPlatformAsset(Uri uri, int maxHeightPixels, bool animate = false)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return _fetchPlatformAssetAsync is not null && MessageImageUrlValidator.IsPlatformAsset(uri)
            ? RequestCore(uri, maxHeightPixels, settings: null, animate)
            : ChatMessageImageHandle.None;
    }

    private ChatMessageImageHandle RequestCore(Uri uri, int maxHeightPixels, ObsChatSettings? settings, bool animate)
    {
        var key = new CacheKey(uri.AbsoluteUri, maxHeightPixels, settings is null, animate);

        lock (_sync)
        {
            if (!_handles.TryGetValue(key, out var handle))
            {
                handle = new ChatMessageImageHandle();
                _handles[key] = handle;
            }

            if (handle.HasImage && _lruNodes.ContainsKey(key))
            {
                TouchLruCore(key);
                return handle;
            }

            if (!_inFlight.ContainsKey(key))
            {
                _inFlight[key] = Task.Run(() => LoadAsync(key, uri, maxHeightPixels, settings, handle));
            }

            return handle;
        }
    }

    internal async Task WaitForPendingAsync()
    {
        while (true)
        {
            Task[] pending;

            lock (_sync)
            {
                if (_inFlight.Count == 0)
                {
                    return;
                }

                pending = [.. _inFlight.Values];
            }

            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    private async Task LoadAsync(
        CacheKey key,
        Uri uri,
        int maxHeightPixels,
        ObsChatSettings? settings,
        ChatMessageImageHandle handle)
    {
        var loaded = false;

        try
        {
            await _fetchGate.WaitAsync().ConfigureAwait(false);

            try
            {
                var content = settings is not null
                    ? await _fetchAsync(uri, settings, CancellationToken.None).ConfigureAwait(false)
                    : await _fetchPlatformAssetAsync!(uri, CancellationToken.None).ConfigureAwait(false);

                if (content is null)
                {
                    return;
                }

                var decoded = TryDecode(content.Content, maxHeightPixels, uri);

                if (decoded is null)
                {
                    return;
                }

                var animation = key.Animate && string.Equals(content.MediaType, "image/gif", StringComparison.OrdinalIgnoreCase)
                    ? DecodeAnimation(content.Content, uri)
                    : [];
                lock (_applyGate)
                {
                    lock (_sync)
                    {
                        TouchLruCore(key);
                    }

                    handle.Animation = animation;
                    handle.Image = decoded;
                    loaded = true;
                    EvictExcessLocked();
                }
            }
            finally
            {
                _fetchGate.Release();
            }
        }
        catch (Exception exception)
        {
            _logger.ChatMessageImageLoadFailed(exception, uri);
        }
        finally
        {
            lock (_sync)
            {
                _inFlight.Remove(key);

                if (!loaded && _handles.TryGetValue(key, out var current) && ReferenceEquals(current, handle))
                {
                    _handles.Remove(key);
                }
            }
        }
    }

    private void TouchLruCore(CacheKey key)
    {
        if (_lruNodes.TryGetValue(key, out var existing))
        {
            _lruOrder.Remove(existing);
            _lruOrder.AddLast(existing);
            return;
        }

        _lruNodes[key] = _lruOrder.AddLast(key);
    }

    private void EvictExcessLocked()
    {
        while (true)
        {
            ChatMessageImageHandle? victim;

            lock (_sync)
            {
                if (_lruOrder.Count <= _maxLoadedImages || _lruOrder.First is not { } oldest)
                {
                    return;
                }

                var victimKey = oldest.Value;
                _lruOrder.RemoveFirst();
                _lruNodes.Remove(victimKey);
                _handles.Remove(victimKey, out victim);
            }

            if (victim is not null)
            {
                victim.Animation = [];
                victim.Image = null;
            }
        }
    }

    private ImageSource? TryDecode(byte[] bytes, int maxHeightPixels, Uri uri)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = stream;

            if (maxHeightPixels > 0)
            {
                bitmap.DecodePixelHeight = maxHeightPixels;
            }

            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();

            return bitmap;
        }
        catch (Exception exception)
        {
            _logger.ChatMessageImageDecodeFailed(exception, uri);
            return null;
        }
    }

    private IReadOnlyList<(BitmapSource Image, TimeSpan Delay)> DecodeAnimation(byte[] bytes, Uri uri)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count < 2)
            {
                return [];
            }

            var frames = new List<(BitmapSource Image, TimeSpan Delay)>(decoder.Frames.Count);
            foreach (var frame in decoder.Frames)
            {
                var delay = (frame.Metadata as BitmapMetadata)?.GetQuery("/grctlext/Delay") as ushort?;
                frame.Freeze();
                frames.Add((frame, TimeSpan.FromMilliseconds(delay is > 0 ? delay.Value * 10 : 100)));
            }

            return frames;
        }
        catch (Exception exception)
        {
            _logger.ChatMessageImageDecodeFailed(exception, uri);
            return [];
        }
    }

    public void Dispose()
    {
        _fetchGate.Dispose();
    }

    private readonly record struct CacheKey(string AbsoluteUri, int MaxHeightPixels, bool IsPlatformAsset, bool Animate);
}
