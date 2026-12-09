using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Services.Platform;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Streaming.Switching;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using PoproshaykaBot.Wpf.ViewModels.Tiles;

namespace PoproshaykaBot.Wpf.Tests.Channels;

public abstract class ChannelCatalogProfileTests
{
    protected string Root { get; private set; } = null!;

    [SetUp]
    public void SetUp()
    {
        Root = Path.Combine(Path.GetTempPath(), $"poproshayka-wpf-mc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}

internal static class ChannelCatalogTestSupport
{
    internal sealed class NullResolveAdapter(
        StreamingPlatform platform,
        Func<ChannelKey, PlatformAuthRole, string, ChannelAccessVerification>? verify = null,
        Func<string, string?, CancellationToken, Task<ResolvedChannelIdentity?>>? resolve = null,
        IReadOnlyList<PlatformAccount>? Accounts = null,
        PlatformCapabilities SupportedCapabilities = PlatformCapabilities.BackgroundStreamMonitoring | PlatformCapabilities.MultiChannelMonitoring,
        Func<ChannelCatalogEntry, Task<ChannelLiveProbeResult>>? probe = null)
        : IPlatformChannelAdapter
    {
        public StreamingPlatform Platform => platform;
        public PlatformCapabilities Capabilities => SupportedCapabilities;
        public IReadOnlyList<PlatformAccount>? ListAccounts() => Accounts;
        public Task<ResolvedChannelIdentity?> ResolveChannelIdentityAsync(string rawInput, string? preferredContextId, CancellationToken cancellationToken)
            => resolve?.Invoke(rawInput, preferredContextId, cancellationToken) ?? Task.FromResult<ResolvedChannelIdentity?>(null);
        public Task<ChannelAccessVerification> VerifyChannelAccessAsync(ChannelKey channel, PlatformAuthRole role, string contextId, CancellationToken cancellationToken)
            => Task.FromResult(verify?.Invoke(channel, role, contextId) ?? new(true, "sub"));
        public Task<ChannelLiveProbeResult> ProbeChannelLiveAsync(ChannelCatalogEntry channel, CancellationToken cancellationToken)
            => probe?.Invoke(channel) ?? Task.FromResult(new ChannelLiveProbeResult(false, true, null));
    }

    internal sealed class NoOpLauncher : IShellLauncher
    {
        public bool Open(string target) => true;
        public bool Reveal(string path) => true;
        public bool Start(string executable, params string[] arguments) => true;
    }

    internal sealed class StubSwitchCoordinator(ChannelCatalogStore? catalog = null) : IChannelSwitchCoordinator
    {
        public Func<ChannelKey, ChannelSwitchResult>? Switch { get; set; }
        public List<(StreamingPlatform Platform, ChannelKey Channel, bool PreservePreselectedNext)> Switched { get; } = [];
        public List<(StreamingPlatform Platform, ChannelKey Channel)> Confirmed { get; } = [];
        public List<StreamingPlatform> DismissedPlatforms { get; } = [];
        public List<StreamingPlatform> ClearedPlatforms { get; } = [];

        public AutoDiscoverPrompt? GetActivePrompt(StreamingPlatform platform) => null;
        public IReadOnlyList<AutoDiscoverPrompt> GetActivePrompts() => [];

        public Task<ChannelSwitchResult> SwitchActiveChannelAsync(StreamingPlatform platform, ChannelKey targetChannel,
            bool preservePreselectedNext, CancellationToken cancellationToken = default)
        {
            Switched.Add((platform, targetChannel, preservePreselectedNext));
            return SwitchActiveChannelAsync(platform, targetChannel, cancellationToken);
        }

        public Task<ChannelSwitchResult> SwitchActiveChannelAsync(StreamingPlatform platform, ChannelKey targetChannel,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Switch?.Invoke(targetChannel) ?? new ChannelSwitchResult(ChannelSwitchOutcome.Switched, targetChannel));

        public async Task<ChannelSwitchResult> SwitchCatalogChannelAsync(ChannelCatalogEntry targetChannel,
            CancellationToken cancellationToken = default)
        {
            var result = await SwitchActiveChannelAsync(targetChannel.Platform, targetChannel.Key, preservePreselectedNext: true, cancellationToken);
            if (result.Succeeded && catalog is not null)
            {
                catalog.Mutate(settings =>
                {
                    settings.Channels.RemoveAll(channel => channel.Key == targetChannel.Key);
                    settings.Channels.Add(targetChannel);
                    settings.Platforms.Single(routing => routing.Platform == targetChannel.Platform).ActiveChannelId = targetChannel.ChannelId;
                });
            }

            return result;
        }

        public async Task<ChannelSwitchResult> RemoveActiveCatalogChannelAsync(ChannelKey channel,
            ChannelCatalogEntry? replacement, CancellationToken cancellationToken = default)
        {
            if (replacement is not null)
            {
                var result = await SwitchCatalogChannelAsync(replacement, cancellationToken);
                if (!result.Succeeded)
                {
                    return result;
                }
            }
            else
            {
                await ClearActiveChannelAsync(channel.Platform, cancellationToken);
            }

            catalog?.Mutate(settings => settings.Channels.RemoveAll(entry => entry.Key == channel));
            return new(ChannelSwitchOutcome.Switched, replacement?.Key);
        }

        public Task<ChannelSwitchResult?> SetPreselectedNextAsync(StreamingPlatform platform, ChannelKey? targetChannel, CancellationToken cancellationToken = default)
            => Task.FromResult<ChannelSwitchResult?>(null);

        public Task SetSwitchModeAsync(StreamingPlatform platform, ChannelSwitchMode mode, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<ChannelSwitchResult> ConfirmAutoDiscoverCandidateAsync(StreamingPlatform platform, ChannelKey candidateChannel, CancellationToken cancellationToken = default)
        {
            Confirmed.Add((platform, candidateChannel));
            return Task.FromResult(new ChannelSwitchResult(ChannelSwitchOutcome.Switched, candidateChannel));
        }

        public Task DismissAutoDiscoverPromptAsync(StreamingPlatform platform, CancellationToken cancellationToken = default)
        {
            DismissedPlatforms.Add(platform);
            return Task.CompletedTask;
        }

        public Task EvaluateStartupPendingAsync(StreamingPlatform platform, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ClearActiveChannelAsync(StreamingPlatform platform, CancellationToken cancellationToken = default)
        {
            ClearedPlatforms.Add(platform);
            catalog?.Mutate(settings =>
            {
                var ps = settings.Platforms.FirstOrDefault(routing => routing.Platform == platform);
                if (ps is not null)
                {
                    ps.ActiveChannelId = null;
                    ps.PreselectedNextChannelId = null;
                }
            });
            return Task.CompletedTask;
        }
    }

    internal sealed class StubPlatformRegistry(params IChatPlatform[] platforms) : IChatPlatformRegistry
    {
        public IReadOnlyList<IChatPlatform> All => platforms;
        public bool TryGet(StreamingPlatform platform, [NotNullWhen(true)] out IChatPlatform? chatPlatform)
        {
            chatPlatform = platforms.FirstOrDefault(p => p.Id == platform);
            return chatPlatform is not null;
        }

        public IChatPlatform? Find(StreamingPlatform platform) => platforms.FirstOrDefault(p => p.Id == platform);
        public IChatPlatform GetRequired(StreamingPlatform platform) => Find(platform)!;
        public IReadOnlyList<IChatPlatform> GetEnabled() => platforms.Where(p => p.IsEnabled).ToArray();
        public IReadOnlyList<IChatPlatform> GetConnected() => platforms.Where(p => p.IsConnected).ToArray();
    }

    internal sealed class StubPlatform(StreamingPlatform id, string displayName, string configuredChannel) : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.None;
        public bool IsEnabled => true;
        public bool IsConnected => true;
        public IStreamStatus StreamStatus { get; } = new StubStreamStatus();
        public PlatformBotIdentity? BotIdentity => null;
        public string? ConfiguredChannel => configuredChannel;
        public bool UsesChannelCatalog { get; init; } = true;
        public IPlatformMessenger Messenger => null!;
        public IChatDecorations Decorations => NullChatDecorations.Instance;
        public string? BuildStreamUrl(StreamInfo? currentStream = null) => null;
    }

    internal sealed class StubStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus => StreamStatus.Offline;
        public StreamInfo? CurrentStream => null;
        public StreamStatusSnapshot GetSnapshot() => new(CurrentStatus, CurrentStream, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }
}
