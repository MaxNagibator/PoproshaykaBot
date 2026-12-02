using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using PoproshaykaBot.Wpf.Views.Dialogs;
using System.IO;

namespace PoproshaykaBot.Wpf.Infrastructure;

public sealed class EmbeddedYouTubeAuthDialog(
    IServiceScopeFactory scopeFactory,
    YouTubeAccountsStore accountsStore,
    ILogger<EmbeddedYouTubeAuthDialog> logger) : IEmbeddedYouTubeAuthDialog
{
    public Task<EmbeddedYouTubeAuthResult> AuthorizeAsync(
        EmbeddedYouTubeAuthRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (App.IsHeadless)
        {
            logger.EmbeddedAuthSuppressedHeadless(request.Role);

            return Task.FromResult(EmbeddedYouTubeAuthResult.Unavailable(
                "Встроенный вход недоступен в автоматическом режиме."));
        }

        using var scope = scopeFactory.CreateScope();
        var viewModel = scope.ServiceProvider.GetRequiredService<EmbeddedYouTubeAuthDialogViewModel>();
        IReadOnlyList<EmbeddedYouTubeAuthDialogViewModel.BrowserProfileChoice> profiles =
            Guid.TryParseExact(request.BrowserProfileName, "N", out _)
                ? []
                : FindBrowserProfiles(viewModel.UserDataFolder, accountsStore.ListAccounts(), request.AccountId, logger);
        viewModel.Configure(request, profiles);

        var window = new EmbeddedTwitchAuthWindow(viewModel)
        {
            Owner = DialogOwner.Resolve(),
        };

        using var registration = cancellationToken.Register(() =>
        {
            _ = window.Dispatcher.BeginInvoke(() =>
            {
                if (window.IsLoaded)
                {
                    window.Close();
                }
            });
        });

        window.ShowDialog();
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(viewModel.Result);
    }

    internal static IReadOnlyList<EmbeddedYouTubeAuthDialogViewModel.BrowserProfileChoice> FindBrowserProfiles(
        string userDataFolder,
        IReadOnlyList<PlatformAccount> accounts,
        string? accountId,
        ILogger logger)
    {
        const string profilePrefix = "WV2Profile_";
        var browserData = new DirectoryInfo(Path.Combine(userDataFolder, "EBWebView"));
        if (!browserData.Exists)
        {
            return [];
        }

        var linkedProfiles = accounts.SelectMany(account => account.Authorizations
                .Where(static grant => grant.ChatBrowserProfile is not null)
                .Select(grant => (grant.ChatBrowserProfile!.ProfileName, Account: account)))
            .ToLookup(static item => item.ProfileName, static item => item.Account, StringComparer.OrdinalIgnoreCase);
        try
        {
            List<(EmbeddedYouTubeAuthDialogViewModel.BrowserProfileChoice Choice, DateTime Created)> profiles = [];
            foreach (var directory in browserData.EnumerateDirectories(profilePrefix + "*"))
            {
                if (!directory.Name.StartsWith(profilePrefix, StringComparison.OrdinalIgnoreCase)
                    || !Guid.TryParseExact(directory.Name.AsSpan(profilePrefix.Length), "N", out var profileId)
                    || (directory.Attributes & FileAttributes.ReparsePoint) != 0
                    || !File.Exists(Path.Combine(directory.FullName, "Preferences")))
                {
                    continue;
                }

                var name = profileId.ToString("N");
                var owners = linkedProfiles[name].DistinctBy(static account => account.Key.AccountId).ToArray();
                if (owners.Length > 1)
                {
                    continue;
                }

                var owner = owners.FirstOrDefault();
                if (owner is not null && !string.IsNullOrWhiteSpace(accountId)
                    && !string.Equals(owner.Key.AccountId, accountId, StringComparison.Ordinal))
                {
                    continue;
                }

                var created = directory.CreationTime;
                var date = created.ToString("dd.MM.yyyy HH:mm:ss", UiCulture.Russian);
                var label = owner is null ? $"Профиль от {date}" : $"{owner.DisplayName} – {date}";
                profiles.Add((new(name, label, owner?.Key.AccountId), created));
            }

            return profiles.OrderByDescending(static profile => profile.Created)
                .Select(static profile => profile.Choice)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Не удалось получить список сохранённых профилей браузера YouTube");
            return [];
        }
    }
}
