using Microsoft.Extensions.DependencyInjection;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Server.Endpoints;
using PoproshaykaBot.Core.Server.Images;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Users;

namespace PoproshaykaBot.Core.Server;

public static class ServerServiceCollectionExtensions
{
    public static IServiceCollection AddHttpServer(this IServiceCollection services)
    {
        services.AddSingleton<SseChannelOptions>(sp =>
        {
            var infrastructure = sp.GetRequiredService<SettingsManager>().Current.Twitch.Infrastructure;
            return new(infrastructure.SseGlobalChannelCapacity,
                infrastructure.SseClientChannelCapacity,
                infrastructure.SseDropLogThrottle,
                infrastructure.SseDropNotifyThreshold);
        });

        services.AddHttpClient(MessageImageFetcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                Credentials = null,
                ConnectTimeout = MessageImageFetcher.RequestTimeout,
                ConnectCallback = PublicAddressConnector.ConnectAsync,
            });

        services.AddSingleton<MessageImageFetcher>();

        services.AddSingleton(sp => new OverlayUserRankResolver(
            sp.GetService<IUserStatisticsRepository>(),
            sp.GetService<UserRankService>()));
        services.AddSingleton<SseDropMetrics>();
        services.AddSingleton<SseClientRegistry>();
        services.AddSingleton<SseService>();
        services.AddSingleton<KestrelHttpServer>();
        services.AddSingleton<IHttpServerStatus>(sp => sp.GetRequiredService<KestrelHttpServer>());

        services.AddSingleton<IEndpointMapper, OAuthCallbackEndpoint>();
        services.AddSingleton<IEndpointMapper, SseEndpoint>();
        services.AddSingleton<IEndpointMapper, ChatHistoryEndpoint>();
        services.AddSingleton<IEndpointMapper, ChatSettingsEndpoint>();
        services.AddSingleton<IEndpointMapper, AnimationsEndpoint>();
        services.AddSingleton<IEndpointMapper, AvatarEndpoint>();
        services.AddSingleton(_ => OverlayImageStore.Current);
        services.AddSingleton<IEndpointMapper, OverlayImageEndpoint>();
        services.AddSingleton<IEndpointMapper, ImageProxyEndpoint>();
        services.AddSingleton<IEndpointMapper, StaticAssetsEndpoint>();

        return services;
    }
}
