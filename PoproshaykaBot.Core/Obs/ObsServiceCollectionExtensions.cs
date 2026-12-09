using Microsoft.Extensions.DependencyInjection;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming.Switching;

namespace PoproshaykaBot.Core.Obs;

public static class ObsServiceCollectionExtensions
{
    public static IServiceCollection AddObsIntegration(this IServiceCollection services)
    {
        services.AddSingleton<IObsWebSocketClient, ObsWebSocketClient>();
        services.AddSingleton<ObsIntegrationService>();
        services.AddSingleton<IObsSceneController>(sp => sp.GetRequiredService<ObsIntegrationService>());
        services.AddSingleton<IAppLifetimeComponent, ObsIntegrationLifetimeAdapter>();
        services.AddSingleton<IAppLifetimeComponent, ObsSceneEventBridge>();
        services.AddSingleton<IAppLifetimeComponent, ObsStreamStartChatRefresher>();
        services.AddSingleton<IAppLifetimeComponent>(sp => new ObsOutputChannelBinder(
            sp.GetRequiredService<IObsWebSocketClient>(),
            sp.GetRequiredService<ObsIntegrationStore>(),
            sp.GetRequiredService<ChannelCatalogStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ObsOutputChannelBinder>>(),
            sp.GetService<IChannelSwitchCoordinator>(),
            sp.GetService<IBotConnectionController>(),
            sp.GetService<IChatPlatformRegistry>(),
            sp.GetService<ITargetChannelProvider>(),
            sp.GetService<IEventBus>()));

        return services;
    }
}
