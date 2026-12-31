using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Infrastructure;

namespace PoproshaykaBot.Core.Settings.Stores;

public sealed class AutomaticMessageStore
{
    private readonly JsonStore<AutomaticMessageSettings> _store;

    public AutomaticMessageStore(
        SettingsManager legacySettings,
        PollsStore legacyPolls,
        ILogger<AutomaticMessageStore>? logger = null,
        string? filePath = null)
    {
        _store = new(filePath ?? AppPaths.SettingsFile(SettingsFileNames.AutomaticMessagesFileName), logger);
        _store.MutateIf(data =>
        {
            if (data.ImportedLegacyRules)
            {
                return false;
            }

            LegacyAutomaticMessageRules.Import(data, legacySettings.Current, legacyPolls.Load().ChatTemplates);
            return true;
        });
    }

    public event Action? Changed;

    public AutomaticMessageSettings Load() => _store.Load();

    public void Mutate(Action<AutomaticMessageSettings> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        _store.Mutate(settings =>
        {
            edit(settings);
            if (settings.FarewellCommandRule is null)
            {
                settings.FarewellCommandRuleId = null;
            }
        });
        Changed?.Invoke();
    }
}
