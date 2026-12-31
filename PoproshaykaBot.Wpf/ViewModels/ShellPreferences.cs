using CommunityToolkit.Mvvm.ComponentModel;
using PoproshaykaBot.Wpf.Bootstrap;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed partial class ShellPreferences : ShellPreferencesBase
{
    [ObservableProperty]
    private bool _navCollapsed;

    public ShellPreferences(ISettingsStore settings)
        : base(settings, new(SettingsKeys.ShowPageHeader, SettingsKeys.EnableToastNotifications, SettingsKeys.FontScale))
    {
        SuppressPersist = true;
        NavCollapsed = Settings.GetBool(SettingsKeys.NavCollapsed);
        SuppressPersist = false;
    }

    internal string? GetDonateStreamAccountName(string key) => Settings.GetStringValue(SettingsKeys.DonateStreamAccountNamePrefix + key);
    internal void SetDonateStreamAccountName(string key, string name) => Settings.SetValue(SettingsKeys.DonateStreamAccountNamePrefix + key, name);

    internal string? DonateStreamLiveAccount
    {
        get => Settings.GetStringValue(SettingsKeys.DonateStreamLiveAccount);
        set => Settings.SetValue(SettingsKeys.DonateStreamLiveAccount, value ?? string.Empty);
    }

    internal string? DonateStreamStartupAccount
    {
        get => Settings.GetStringValue(SettingsKeys.DonateStreamStartupAccount);
        set => Settings.SetValue(SettingsKeys.DonateStreamStartupAccount, value ?? string.Empty);
    }

    public string? LastPage
    {
        get => Settings.GetStringValue(SettingsKeys.LastPage);
        set => Settings.SetValue(SettingsKeys.LastPage, value ?? string.Empty);
    }

    internal void PreviewAppearanceFlags(bool showPageHeader, bool enableToastNotifications)
    {
        var wasSuppressed = SuppressPersist;
        SuppressPersist = true;
        try
        {
            ShowPageHeader = showPageHeader;
            EnableToastNotifications = enableToastNotifications;
        }
        finally
        {
            SuppressPersist = wasSuppressed;
        }
    }

    internal void SaveAppearanceFlags(bool savePageHeader, bool saveNotifications)
    {
        if (savePageHeader)
        {
            PersistBool(SettingsKeys.ShowPageHeader, ShowPageHeader);
        }

        if (saveNotifications)
        {
            PersistBool(SettingsKeys.EnableToastNotifications, EnableToastNotifications);
        }
    }

    partial void OnNavCollapsedChanged(bool value)
    {
        PersistBool(SettingsKeys.NavCollapsed, value);
    }
}
