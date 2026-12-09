using System.IO;
using KeepShell.Services.Platform;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

internal sealed class ChannelCatalogAutosave
{
    private readonly ChannelCatalogStore _catalogStore;
    private readonly ChannelCatalogDraft _draft;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ChannelCatalogSettingsSectionViewModel>? _logger;
    private readonly Func<bool> _isDisposed;
    private readonly Action<bool, StreamingPlatform> _commit;
    private readonly Action _pendingChanged;
    private readonly TimeSpan _textEditDebounceDelay;
    private readonly IUiTimer? _textEditTimer;
    private CancellationTokenSource? _textEditDelayCts;
    private StreamingPlatform? _pendingCommitPlatform;
    private bool _pendingApplyActive;

    public ChannelCatalogAutosave(
        ChannelCatalogStore catalogStore,
        ChannelCatalogDraft draft,
        TimeProvider timeProvider,
        ILogger<ChannelCatalogSettingsSectionViewModel>? logger,
        IUiDispatcher? dispatcher,
        TimeSpan? textEditDebounceDelay,
        Func<bool> isDisposed,
        Action<bool, StreamingPlatform> commit,
        Action pendingChanged)
    {
        _catalogStore = catalogStore;
        _draft = draft;
        _timeProvider = timeProvider;
        _logger = logger;
        _isDisposed = isDisposed;
        _commit = commit;
        _pendingChanged = pendingChanged;
        _textEditDebounceDelay = textEditDebounceDelay ?? TimeSpan.FromMilliseconds(500);
        if (dispatcher is not null && _textEditDebounceDelay > TimeSpan.Zero)
        {
            _textEditTimer = dispatcher.CreateTimer(_textEditDebounceDelay, FlushPendingEdits);
        }
    }

    public bool HasPendingEdits => _pendingCommitPlatform.HasValue;

    public void FlushPendingEdits()
    {
        if (_isDisposed() || _pendingCommitPlatform is not { } platform)
        {
            return;
        }

        _commit(false, platform);
    }

    public void ScheduleTextCommit(StreamingPlatform platform)
    {
        if (_isDisposed())
        {
            return;
        }

        StopTextDebounce();
        SetPendingCommitPlatform(platform);
        if (_textEditDebounceDelay <= TimeSpan.Zero)
        {
            FlushPendingEdits();
            return;
        }

        if (_textEditTimer is not null)
        {
            _textEditTimer.Start();
            return;
        }

        var cts = new CancellationTokenSource();
        _textEditDelayCts = cts;
        _ = UiAsync.RunGuardedAsync(async () =>
        {
            await Task.Delay(_textEditDebounceDelay, _timeProvider, cts.Token);
            if (!cts.IsCancellationRequested && !_isDisposed())
            {
                FlushPendingEdits();
            }
        }, exception => _logger?.LogWarning(exception, "Ошибка автосохранения каталога каналов"));
    }

    public void StopTextDebounce()
    {
        _textEditTimer?.Stop();
        var cts = _textEditDelayCts;
        _textEditDelayCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }
    }

    public void ClearPendingCommit()
    {
        _pendingApplyActive = false;
        SetPendingCommitPlatform(null);
    }

    private void SetPendingCommitPlatform(StreamingPlatform? platform)
    {
        var wasPending = HasPendingEdits;
        _pendingCommitPlatform = platform;
        if (wasPending != HasPendingEdits)
        {
            _pendingChanged();
        }
    }

    public bool Save(bool applyActive, StreamingPlatform platform, Action beforeWrite, Action<ChannelsSettings> accept)
    {
        StopTextDebounce();
        _pendingApplyActive |= applyActive;
        SetPendingCommitPlatform(platform);
        beforeWrite();
        bool written;
        try
        {
            written = _catalogStore.Mutate(settings => _draft.ApplyTo(settings, _pendingApplyActive));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            written = false;
        }

        if (written)
        {
            accept(_catalogStore.Load());
            ClearPendingCommit();
        }

        return written;
    }
}
