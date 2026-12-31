using KeepShell.Services.Platform;
using KeepShell.Updates;
using KeepShell.Updates.Wpf;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Diagnostics;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed class UpdateBannerViewModel : UpdateBannerViewModelBase
{
    private readonly IUpdateEnvironment _environment;
    private readonly IDialogService _dialogService;
    private readonly ILogger<UpdateBannerViewModel> _logger;
    private readonly IShellLauncher _launcher;
    private readonly IMainWindowController _mainWindow;
    private readonly UpdateAttemptJournal? _attempts;

    private bool _skipNextConfirm;

    public UpdateBannerViewModel(
        IUpdateCoordinator coordinator,
        IUpdateEnvironment environment,
        IDialogService dialogService,
        ILogger<UpdateBannerViewModel> logger,
        IUiDispatcher uiDispatcher,
        IShellLauncher launcher,
        IMainWindowController mainWindow,
        UpdateAttemptJournal? attempts = null)
        : base(coordinator, uiDispatcher, launcher)
    {
        _environment = environment;
        _dialogService = dialogService;
        _logger = logger;
        _launcher = launcher;
        _mainWindow = mainWindow;
        _attempts = attempts;
    }

    protected override bool SupportsApplyNow => true;

    public async Task CancelInstallAsync()
    {
        CancelDownload();
        await Coordinator.CancelPendingDownloadsAsync();

        if (DownloadCommand.ExecutionTask is { } downloadTask)
        {
            await downloadTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    protected override async Task ShowNotesAsync(UpdateCandidate candidate, CancellationToken cancellationToken)
    {
        var isReady = Coordinator.PreparedUpdate is not null;
        var dialog = UpdateDetailsDialogViewModel.ForCandidate(
            candidate,
            _environment.CurrentVersion,
            UpdateDeliveryMode.SingleFileSwap,
            isReady);

        if (!await ShowUpdateDialogAsync(dialog, candidate).ConfigureAwait(true))
        {
            return;
        }

        if (dialog.ChosenAction == UpdateDetailsAction.OpenReleasePage)
        {
            _launcher.Open(candidate.NotesUrl);
            return;
        }

        if (dialog.ChosenAction != UpdateDetailsAction.Install)
        {
            return;
        }

        _skipNextConfirm = true;

        try
        {
            if (isReady)
            {
                await ApplyCommand.ExecuteAsync(null).ConfigureAwait(true);
            }
            else
            {
                await DownloadCommand.ExecuteAsync(null).ConfigureAwait(true);
            }
        }
        finally
        {
            _skipNextConfirm = false;
        }
    }

    protected override async Task<bool> ConfirmDownloadAsync(UpdateCandidate candidate, CancellationToken cancellationToken)
    {
        if (_skipNextConfirm)
        {
            return true;
        }

        var dialog = UpdateDetailsDialogViewModel.ForCandidate(
            candidate,
            _environment.CurrentVersion,
            UpdateDeliveryMode.SingleFileSwap);

        if (!await ShowUpdateDialogAsync(dialog, candidate).ConfigureAwait(true))
        {
            return false;
        }

        if (dialog.ChosenAction == UpdateDetailsAction.OpenReleasePage)
        {
            _launcher.Open(candidate.NotesUrl);
            return false;
        }

        return dialog.ChosenAction == UpdateDetailsAction.Install;
    }

    private async Task<bool> ShowUpdateDialogAsync(UpdateDetailsDialogViewModel dialog, UpdateCandidate candidate)
    {
        var pending = Coordinator.PreparedUpdate;
        _attempts?.OpenDialog(candidate, pending);
        var shown = await _dialogService.ShowAsync(dialog).ConfigureAwait(true);
        _attempts?.CloseDialog(candidate, pending, shown ? dialog.ChosenAction : UpdateDetailsAction.None);
        return shown;
    }

    protected override Task<bool> ConfirmApplyAsync(PendingUpdate pending, CancellationToken cancellationToken)
    {
        if (_skipNextConfirm)
        {
            return Task.FromResult(true);
        }

        _attempts?.OpenDialog(null, pending);
        var confirmed = _dialogService.Confirm(
            "Установка обновления",
            $"Установить загруженную версию {UpdateVersioning.FormatForDisplay(pending.Version)} сейчас?\n\nПриложение перезапустится автоматически.");
        _attempts?.CloseDialog(null, pending, confirmed ? UpdateDetailsAction.Install : UpdateDetailsAction.None);
        return Task.FromResult(confirmed);
    }

    protected override void OnDownloadReady(PendingUpdate pending)
    {
        if (Version.TryParse(pending.Version, out var version))
        {
            _logger.UpdateDownloaded(version);
        }

        _mainWindow.RequestClose();
    }

    protected override string DescribeAvailable(UpdateCandidate candidate)
    {
        return _environment is { } environment
            ? $"Доступна новая версия {UpdateVersioning.FormatForDisplay(candidate.Version)} (установлена {UpdateVersioning.FormatForDisplay(environment.CurrentVersion)})."
            : base.DescribeAvailable(candidate);
    }

    protected override string DescribeReady(PendingUpdate pending)
    {
        return _environment is { } environment
            ? $"Версия {UpdateVersioning.FormatForDisplay(pending.Version)} загружена и установится при выходе из приложения (установлена {UpdateVersioning.FormatForDisplay(environment.CurrentVersion)})."
            : base.DescribeReady(pending);
    }
}
