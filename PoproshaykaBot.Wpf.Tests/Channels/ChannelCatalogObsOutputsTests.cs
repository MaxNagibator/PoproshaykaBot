using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Wpf.ViewModels.Settings;

namespace PoproshaykaBot.Wpf.Tests.Channels;

[TestFixture]
public sealed class ChannelCatalogObsOutputsTests : ChannelCatalogProfileTests
{
    [TestCase("current")]
    [TestCase("reload")]
    [TestCase("switch")]
    [TestCase("dispose")]
    public async Task Obs_response_updates_only_its_original_view(string transition)
    {
        const string output = "Дополнительный выход";
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels.json"));
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var obsStore = new ObsIntegrationStore(bus, filePath: Path.Combine(Root, "obs.json"));
        obsStore.Save(new() { Enabled = true });
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(Root, "settings.json"));
        var client = new DelayedObsClient();
        using var integration = new ObsIntegrationService(client, settings, NullLogger<ObsIntegrationService>.Instance);
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, obsIntegration: integration,
            obsIntegrationStore: obsStore);
        editor.Load();
        client.IsConnected = true;

        var refresh = editor.RefreshObsOutputsCommand.ExecuteAsync(null);
        Assert.That(client.OutputListRequested, Is.True);
        switch (transition)
        {
            case "reload":
                client.IsConnected = false;
                editor.Load();
                break;
            case "switch":
                editor.SelectedPlatform = StreamingPlatform.YouTube;
                break;
            case "dispose":
                editor.Dispose();
                break;
        }

        client.OutputList.SetResult(JsonSerializer.SerializeToElement(new
        {
            outputs = new[] { new { outputName = output, outputKind = "rtmp_output", outputActive = true } },
        }));
        await refresh;

        Assert.That(editor.AvailableObsOutputs, Is.EqualTo(transition == "current"
            ? new[] { ObsOutputNames.PrimaryStreamDisplayName, output }
            : [ObsOutputNames.PrimaryStreamDisplayName]));
    }

    private sealed class DelayedObsClient : IObsWebSocketClient
    {
        public event EventHandler<ObsWebSocketEventArgs>? EventReceived
        {
            add { }
            remove { }
        }

        public bool IsConnected { get; set; }
        public DateTimeOffset? LastExchangeAt => null;
        public bool OutputListRequested { get; private set; }
        public TaskCompletionSource<JsonElement?> OutputList { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ObsConnectionSnapshot> ConnectAsync(ObsConnectionOptions options, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<JsonElement?> SendRequestAsync(string requestType, object? requestData, CancellationToken cancellationToken)
        {
            if (requestType == "GetOutputList")
            {
                OutputListRequested = true;
                return OutputList.Task;
            }

            return Task.FromResult<JsonElement?>(null);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
