using PoproshaykaBot.Wpf.ViewModels.Tiles;

namespace PoproshaykaBot.Wpf.Views.Tiles;

internal static class YouTubeChatModeScript
{
    private const string Template = """
        (() => {
            if (location.origin !== 'https://www.youtube.com' || location.pathname !== '/live_chat') return;

            window.poproshaykaStopChatMode?.();
            const desiredIndex = __MODE_INDEX__;
            if (desiredIndex === null) return;

            let menu;
            let attempted;
            const applyMode = () => {
                const items = menu.querySelectorAll('tp-yt-paper-listbox > a.yt-simple-endpoint');
                if (items.length !== 2) return;

                const selected = Array.from(items).filter(item => item.getAttribute('aria-selected') === 'true'
                    || item.classList.contains('iron-selected'));
                if (selected.length !== 1) return;

                const desired = items[desiredIndex];
                if (selected[0] === desired) {
                    attempted = null;
                } else if (attempted !== desired) {
                    attempted = desired;
                    desired.click();
                }
            };

            const selectionObserver = new MutationObserver(applyMode);
            const connectMenu = () => {
                if (menu?.isConnected) return;

                selectionObserver.disconnect();
                menu = document.getElementById('live-chat-view-selector-sub-menu');
                attempted = null;
                if (!menu) return;

                selectionObserver.observe(menu, {
                    subtree: true, childList: true, attributes: true, attributeFilter: ['aria-selected', 'class']
                });
                applyMode();
            };

            const documentObserver = new MutationObserver(connectMenu);
            documentObserver.observe(document, { subtree: true, childList: true });
            window.poproshaykaStopChatMode = () => {
                documentObserver.disconnect();
                selectionObserver.disconnect();
                delete window.poproshaykaStopChatMode;
            };
            connectMenu();
        })();
        """;

    internal static string Build(YouTubeChatMode mode) => Template.Replace("__MODE_INDEX__", mode switch
    {
        YouTubeChatMode.AllMessages => "1",
        YouTubeChatMode.TopMessages => "0",
        _ => "null",
    }, StringComparison.Ordinal);
}
