using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Platforms;

namespace PoproshaykaBot.Core.Infrastructure.Events.Chat;

public sealed record PlatformChatStatusChanged(
    StreamingPlatform Platform,
    ConnectionState State,
    ChatReadIssue Issue) : EventBase, IPlatformEvent;
