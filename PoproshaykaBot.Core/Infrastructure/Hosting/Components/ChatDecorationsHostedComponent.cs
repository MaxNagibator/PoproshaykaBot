using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Twitch;

namespace PoproshaykaBot.Core.Infrastructure.Hosting.Components;

internal sealed class ChatDecorationsHostedComponent(
    ChatDecorationsProvider provider,
    ILogger<ChatDecorationsHostedComponent> logger,
    IBroadcasterIdProvider broadcasterIdProvider)
    : IHostedComponent
{
    public string Name => "Загрузка эмодзи и бэйджей...";

    public int StartOrder => 200;

    public async Task StartAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        try
        {
            await provider.LoadAsync().ConfigureAwait(false);
            var channelId = await broadcasterIdProvider.GetAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(channelId))
            {
                await provider.LoadChannelAsync(channelId, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Не удалось загрузить каталог значков и эмотов Twitch");
        }

        logger.LogInformation("Успешно загружено {GlobalEmotesCount} глобальных эмодзи и {GlobalBadgeSetsCount} наборов глобальных бэйджей",
            provider.GlobalEmotesCount,
            provider.GlobalBadgeSetsCount);

        progress.Report($"Загружено {provider.GlobalEmotesCount} глобальных эмодзи и {provider.GlobalBadgeSetsCount} типов глобальных бэйджей");
    }

    public Task StopAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
