using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PoproshaykaBot.Core.Donations;
using PoproshaykaBot.Wpf.Infrastructure;
using System.IO;
using System.Text.Json;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed partial class DonationAccountOption(string key) : ObservableObject
{
    public string Key { get; } = key;
    [ObservableProperty] private string _label = "";
}

public sealed partial class DonationsPageViewModel : ObservableObject, IPageHeader, IDisposable
{
    private readonly DonateStreamArchive _archive;
    private readonly Func<DonateStreamImport?> _import;
    private readonly ShellPreferences _preferences;

    public DonationsPageViewModel(DonateStreamArchive archive, Func<DonateStreamImport?> import, ShellPreferences preferences, DonateStreamLiveFeed live)
    {
        _archive = archive;
        _import = import;
        _preferences = preferences;
        Live = live;
        Live.AccountNamed += RememberAccountName;
    }

    private CancellationTokenSource? _startupRead;
    private bool _startupChecked;
    private bool _manualRead;
    private int _revision;
    private bool _applyingAccounts;
    private DonationAccountOption? _selectedAccount;
    public DonateStreamLiveFeed Live { get; }
    public void Dispose()
    {
        Live.AccountNamed -= RememberAccountName;
        Live.Dispose();
    }

    private void RememberAccountName(string key, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || _preferences.GetDonateStreamAccountName(key) == name) return;
        _preferences.SetDonateStreamAccountName(key, name);
        RefreshAccountLabels(Accounts);
    }

    private void RefreshAccountLabels(IReadOnlyList<DonationAccountOption> accounts)
    {
        var groups = accounts.OrderBy(a => a.Key, StringComparer.Ordinal)
            .GroupBy(a => _preferences.GetDonateStreamAccountName(a.Key), StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            int index = 0;
            foreach (var account in group)
            {
                index++;
                account.Label = string.IsNullOrEmpty(group.Key)
                    ? (accounts.Count == 1 ? "Сохранённый кабинет" : $"Кабинет без имени №{index}")
                    : (group.Count() == 1 ? group.Key : $"{group.Key} (№{index})");
            }
        }
    }
    public string PageTitle => "Донаты";
    public string PageDescription => "Сообщения и суммы";

    [ObservableProperty] private IReadOnlyList<DonationAccountOption> _accounts = [];
    [ObservableProperty] private IReadOnlyList<DonateStreamHistoryEntry> _entries = [];
    [ObservableProperty] private string _placeholderHeading = "Читаем локальную историю…";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _startupStatus = "";

    public bool CanChooseStartupAccount => SelectedAccount is not null || StartupCatchUpEnabled;
    public bool StartupCatchUpEnabled
    {
        get => _preferences.DonateStreamStartupAccount is { Length: > 0 } key && (SelectedAccount is null || key == SelectedAccount.Key);
        set
        {
            if (value == StartupCatchUpEnabled || (value && SelectedAccount is null)) return;
            _preferences.DonateStreamStartupAccount = value ? SelectedAccount!.Key : null;
            _startupRead?.Cancel();
            StartupStatus = value ? "Догрузка включена со следующего запуска приложения." : "Догрузка при запуске выключена.";
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanChooseStartupAccount));
        }
    }

    public DonationAccountOption? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            if (!_applyingAccounts && value is not null && SetProperty(ref _selectedAccount, value))
            {
                OnPropertyChanged(nameof(StartupCatchUpEnabled));
                OnPropertyChanged(nameof(CanChooseStartupAccount));
                Entries = [];
                PlaceholderHeading = "Читаем локальную историю…";
                Status = "";
                _ = LoadAsync(value.Key);
            }
        }
    }

    private const string LiveOff = "off";
    private int _liveChoice;

    internal async Task RestoreLiveAsync(CancellationToken stopping)
    {
        var revision = _liveChoice;
        var key = _preferences.DonateStreamLiveAccount;
        if (string.IsNullOrEmpty(key))
        {
            try
            {
                var accounts = await Task.Run(_archive.Accounts, stopping);
                key = accounts.Length == 1 ? accounts[0] : null;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        }
        if (!stopping.IsCancellationRequested && revision == _liveChoice && key is { Length: 64 } && key.All(char.IsAsciiHexDigitUpper))
            StartLive(key);
    }

    private void StartLive(string account)
    {
        _preferences.DonateStreamLiveAccount = account;
        Live.Start(account);
    }

    [RelayCommand(CanExecute = nameof(CanSynchronize))]
    private async Task ConnectLiveAsync()
    {
        if (Live.IsActive || _manualRead) return;
        _liveChoice++;
        if (!Live.NeedsLogin && SelectedAccount is { } account) StartLive(account.Key);
        else await ImportAsync(enableLive: true);
    }

    [RelayCommand]
    private async Task DisconnectLiveAsync()
    {
        _liveChoice++;
        _preferences.DonateStreamLiveAccount = LiveOff;
        await Live.StopAsync();
    }

    internal async Task CatchUpOnStartupAsync(Func<string, CancellationToken, Task<DonateStreamImport>> read, CancellationToken stopping)
    {
        if (_startupChecked) return;
        _startupChecked = true;
        var account = _preferences.DonateStreamStartupAccount;
        if (stopping.IsCancellationRequested || string.IsNullOrEmpty(account) || _manualRead) return;

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _startupRead = attempt;
        SynchronizeCommand.NotifyCanExecuteChanged();
        ConnectLiveCommand.NotifyCanExecuteChanged();
        StartupStatus = "Догружается история Donate.Stream…";
        try
        {
            var result = await read(account, attempt.Token);
            if (stopping.IsCancellationRequested) return;
            if (!attempt.IsCancellationRequested)
            {
                RememberAccountName(result.Account, result.DisplayName);
                StartupStatus = $"Догрузка завершена. Новых записей: {result.Added}.";
            }
            await LoadAsync(SelectedAccount?.Key ?? result.Account);
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!attempt.IsCancellationRequested) StartupStatus = DonateStreamCabinetReader.DescribeFailure(ex);
        }
        finally
        {
            _startupRead = null;
            SynchronizeCommand.NotifyCanExecuteChanged();
            ConnectLiveCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanSynchronize() => _startupRead is null;

    [RelayCommand(CanExecute = nameof(CanSynchronize))]
    private Task SynchronizeAsync() => ImportAsync(enableLive: false);

    private async Task ImportAsync(bool enableLive)
    {
        if (!CanSynchronize() || _manualRead) return;
        _manualRead = true;
        try
        {
            var result = _import();
            if (result is not null)
            {
                RememberAccountName(result.Account, result.DisplayName);
                _liveChoice++;
                if (enableLive || _preferences.DonateStreamLiveAccount != LiveOff)
                {
                    if (Live.IsActive && Live.Account != result.Account) await Live.StopAsync();
                    if (!Live.IsActive) StartLive(result.Account);
                }
                StartupStatus = "";
                await LoadAsync(result.Account, $"Прочитано: {result.Total}. Новых: {result.Added}.");
            }
        }
        finally
        {
            _manualRead = false;
        }
    }

    public async Task LoadAsync(string? account = null, string? summary = null)
    {
        var revision = ++_revision;
        var preferred = account ?? SelectedAccount?.Key;
        try
        {
            var (accounts, key, entries) = await Task.Run(() =>
            {
                var keys = _archive.Accounts();
                var selected = keys.Contains(preferred, StringComparer.Ordinal) ? preferred : keys.FirstOrDefault();
                var rows = selected is null ? [] : _archive.Read(selected).OrderByDescending(e => e.Date, StringComparer.Ordinal).ToArray();
                return (keys.Select(k => new DonationAccountOption(k)).ToArray(), selected, rows);
            }, CancellationToken.None);
            if (revision != _revision) return;
            _applyingAccounts = true;
            try
            {
                RefreshAccountLabels(accounts);
                Accounts = accounts;
                _selectedAccount = accounts.FirstOrDefault(a => a.Key == key);
                OnPropertyChanged(nameof(SelectedAccount));
                OnPropertyChanged(nameof(StartupCatchUpEnabled));
                OnPropertyChanged(nameof(CanChooseStartupAccount));
            }
            finally
            {
                _applyingAccounts = false;
            }
            Entries = entries;
            PlaceholderHeading = key is null ? "История ещё не загружена" : "Сохранённых донатов нет";
            Status = summary ?? (key is null ? "Нажмите «Загрузить из кабинета» и войдите в Donate.Stream. Затем историю можно будет читать без интернета." : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            if (revision != _revision) return;
            Entries = [];
            PlaceholderHeading = "Не удалось прочитать локальный журнал";
            Status = "Проверьте доступ к файлу истории.";
        }
    }
}
