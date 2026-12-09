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

[TestFixture]
public sealed class ChannelCatalogCardTests : ChannelCatalogProfileTests
{
    [Test]
    public async Task RemoveChannel_requires_confirmation_and_keeps_channel_when_cancelled()
    {
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels-confirm.json"));
        catalog.Save(new()
        {
            Channels = [new() { Platform = StreamingPlatform.Twitch, ChannelId = "10", DisplayName = "Канал 10", IsConfigured = true }],
            Platforms = [new() { Platform = StreamingPlatform.Twitch, ActiveChannelId = "10" }],
        });

        var dialogs = new StubDialogService { ConfirmResult = false };
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, dialogService: dialogs);
        editor.Load();

        await editor.VisibleChannels.Single().RemoveCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(dialogs.ConfirmCalls, Is.EqualTo(1));
            Assert.That(editor.VisibleChannels, Has.Count.EqualTo(1));
            Assert.That(catalog.Load().Channels, Has.Count.EqualTo(1));
        });

        dialogs.ConfirmResult = true;
        await editor.VisibleChannels.Single().RemoveCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(dialogs.ConfirmCalls, Is.EqualTo(2));
            Assert.That(editor.VisibleChannels, Is.Empty);
            Assert.That(catalog.Load().Channels, Is.Empty);
        });
    }

    [Test]
    public void CopyChannelId_copies_id_to_clipboard_and_sets_copied_feedback()
    {
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels-copy.json"));
        catalog.Save(new()
        {
            Channels = [new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_COPY_123", DisplayName = "@bob217", IsConfigured = true }],
        });

        var clipboard = new StubClipboardService();
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, clipboard: clipboard);
        editor.SelectedPlatform = StreamingPlatform.YouTube;
        editor.Load();

        var item = editor.VisibleChannels.Single();
        item.CopyChannelIdCommand.Execute(null);

        Assert.Multiple(() =>
        {
            Assert.That(clipboard.LastText, Is.EqualTo("UC_COPY_123"));
            Assert.That(item.IsIdCopied, Is.True);
        });
    }

    private sealed class StubDialogService : IDialogService
    {
        public bool ConfirmResult { get; set; }
        public int ConfirmCalls { get; private set; }
        public Task<bool> ShowAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public bool Confirm(string title, string message, bool defaultYes = false)
        {
            ConfirmCalls++;
            return ConfirmResult;
        }
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) =>
            Confirm(title, message, defaultYes);
        public void Info(string title, string message) { }
        public void Warning(string title, string message) { }
        public void Error(string title, string message) { }
    }

    private sealed class StubClipboardService : IClipboardService
    {
        public string? LastText { get; private set; }
        public bool TrySetText(string? text)
        {
            LastText = text;
            return true;
        }
    }
}
