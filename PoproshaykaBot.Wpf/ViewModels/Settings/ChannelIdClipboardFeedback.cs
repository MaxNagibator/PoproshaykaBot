using KeepShell.Services.Platform;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

internal sealed class ChannelIdClipboardFeedback(
    IClipboardService? clipboard,
    IUiDispatcher? dispatcher,
    TimeProvider timeProvider,
    ILogger<ChannelCatalogSettingsSectionViewModel>? logger,
    Func<bool> isDisposed)
{
    private readonly Dictionary<ChannelKey, CancellationTokenSource> _copyFeedbackCts = [];
    private readonly Dictionary<ChannelKey, IUiTimer> _copyFeedbackTimers = [];

    public void Copy(ChannelCatalogItemViewModel item)
    {
        if (isDisposed() || clipboard is null || !clipboard.TrySetText(item.ChannelId))
        {
            return;
        }

        var key = new ChannelKey(item.Platform, item.ChannelId);
        Cancel(key);
        item.IsIdCopied = true;

        if (dispatcher is not null)
        {
            IUiTimer? timer = null;
            timer = dispatcher.CreateTimer(TimeSpan.FromSeconds(2), () =>
            {
                timer?.Stop();
                if (_copyFeedbackTimers.TryGetValue(key, out var active) && ReferenceEquals(active, timer))
                {
                    _copyFeedbackTimers.Remove(key);
                }

                item.IsIdCopied = false;
            });
            _copyFeedbackTimers[key] = timer;
            timer.Start();
            return;
        }

        var cts = new CancellationTokenSource();
        _copyFeedbackCts[key] = cts;
        _ = UiAsync.RunGuardedAsync(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2), timeProvider, cts.Token);
            if (!cts.IsCancellationRequested && !isDisposed())
            {
                item.IsIdCopied = false;
            }
        }, exception => logger?.LogDebug(exception, "Ошибка сброса индикатора копирования ID канала"));
    }

    public void Cancel(ChannelKey key)
    {
        if (_copyFeedbackTimers.Remove(key, out var timer))
        {
            timer.Stop();
        }

        if (_copyFeedbackCts.Remove(key, out var cts))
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

    public void CancelAll()
    {
        foreach (var timer in _copyFeedbackTimers.Values)
        {
            timer.Stop();
        }

        _copyFeedbackTimers.Clear();
        foreach (var cts in _copyFeedbackCts.Values)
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

        _copyFeedbackCts.Clear();
    }
}
