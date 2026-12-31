using CommunityToolkit.Mvvm.ComponentModel;
using PoproshaykaBot.Core.Donations;
using PoproshaykaBot.Wpf.Infrastructure;
using System.Collections.ObjectModel;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed partial class DonateStreamLiveFeed : ObservableObject, IDisposable
{
    private readonly Func<string, Action<string?>, Action<DonateStreamHistoryEntry>, CancellationToken, Task> _listen;
    private CancellationTokenSource? _session;
    private Task _worker = Task.CompletedTask;
    private const int Capacity = 200;

    internal DonateStreamLiveFeed(Func<string, Action<string?>, Action<DonateStreamHistoryEntry>, CancellationToken, Task> listen) => _listen = listen;
    public ObservableCollection<DonateStreamHistoryEntry> Rows { get; } = [];
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private string _status = "Приём не подключён.";

    internal event Action<string, string>? AccountNamed;
    public string? Account { get; private set; }
    [ObservableProperty] private bool _needsLogin;

    internal void Start(string account)
    {
        if (_session is not null) return;
        Account = account;
        NeedsLogin = false;
        var session = new CancellationTokenSource();
        _session = session;
        Rows.Clear();
        IsActive = true;
        _worker = RunAsync(account, session);
    }

    public async Task StopAsync()
    {
        var worker = _worker;
        if (_session is { } session) await session.CancelAsync();
        await worker;
    }

    public void Dispose() => _session?.Cancel();

    private async Task RunAsync(string account, CancellationTokenSource session)
    {
        var ct = session.Token;
        var delay = 2;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var active = attempt.Token;
                Status = "Подключаемся к Donate.Stream…";
                IProgress<string?> ready = new Progress<string?>(name =>
                {
                    if (active.IsCancellationRequested) return;
                    if (name is not null) AccountNamed?.Invoke(account, name);
                    delay = 2;
                    Status = "Подключено. Принимаем новые донаты.";
                });
                IProgress<DonateStreamHistoryEntry> arrivals = new Progress<DonateStreamHistoryEntry>(row =>
                {
                    if (_session != session || ct.IsCancellationRequested || Rows.Any(x => x.Uid == row.Uid)) return;
                    Rows.Insert(0, row);
                    if (Rows.Count > Capacity) Rows.RemoveAt(Capacity);
                });
                try
                {
                    await _listen(account, ready.Report, arrivals.Report, active);
                }
                catch (Exception ex) when (ex is CabinetReadException or DonateStreamAccountMismatchException) { NeedsLogin = true; Status = ex.Message; break; }
                catch (Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException ex) { Status = DonateStreamCabinetReader.DescribeFailure(ex); break; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
                finally { await attempt.CancelAsync(); }
                ct.ThrowIfCancellationRequested();
                Status = $"Связь прервана. Повтор через {delay} с. Пропущенные донаты можно загрузить в истории.";
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                delay = Math.Min(delay * 2, 60);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (ct.IsCancellationRequested) Status = "Приём отключён.";
            _session = null;
            IsActive = false;
            session.Dispose();
        }
    }
}
