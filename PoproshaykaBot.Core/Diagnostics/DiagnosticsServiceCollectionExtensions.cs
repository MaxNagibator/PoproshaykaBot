using Microsoft.Extensions.DependencyInjection;

using Microsoft.Extensions.Logging;

namespace PoproshaykaBot.Core.Diagnostics;

public static class DiagnosticsServiceCollectionExtensions
{
    public static IServiceCollection AddDiagnostics(this IServiceCollection services, string? memoryHistoryPath = null)
    {
        services.AddSingleton(provider => memoryHistoryPath is null
            ? new MemoryUsageSink()
            : new MemoryUsageSink(memoryHistoryPath, provider.GetRequiredService<ILogger<MemoryUsageSink>>()));
        services.AddSingleton<DiagnosticsSnapshotSource>();

        return services;
    }
}
