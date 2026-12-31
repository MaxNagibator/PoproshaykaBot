using Microsoft.Extensions.DependencyInjection;

namespace PoproshaykaBot.Wpf;

internal sealed record UpdateCycleRegistration(
    Action<bool> Prepare,
    Action<IServiceCollection> ConfigureServices,
    Action<App, ServiceProvider, bool> Run,
    Action BeforeSwap);

public partial class App
{
    private readonly UpdateCycleRegistration? _updateCycle = CreateUpdateCycle();

    internal static UpdateCycleRegistration? CreateUpdateCycle()
    {
#if POPROSHAYKA_UPDATE_CYCLE
        return RegisterUpdateCycle();
#else
        return null;
#endif
    }
}
