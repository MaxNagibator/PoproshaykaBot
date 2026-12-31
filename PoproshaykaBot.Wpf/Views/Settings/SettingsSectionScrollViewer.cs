using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace PoproshaykaBot.Wpf.Views.Settings;

public sealed class SettingsSectionScrollViewer : ScrollViewer
{
    protected override AutomationPeer OnCreateAutomationPeer() => new SectionPeer(this);

    private sealed class SectionPeer : ScrollViewerAutomationPeer
    {
        public SectionPeer(ScrollViewer section) : base(section)
        {
            section.IsVisibleChanged += (_, _) => ResetChildrenCache();
        }

        protected override List<AutomationPeer> GetChildrenCore() =>
            Owner.IsVisible ? base.GetChildrenCore() : [];
    }
}
