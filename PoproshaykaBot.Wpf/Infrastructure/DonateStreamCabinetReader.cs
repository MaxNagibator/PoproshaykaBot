using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using PoproshaykaBot.Core.Donations;
using PoproshaykaBot.Core.Infrastructure;

namespace PoproshaykaBot.Wpf.Infrastructure;

internal sealed class DonateStreamCabinetReader(CoreWebView2 browser)
{
    internal const string Feed = "https://lk.donate.stream/donate-alerts";
    private readonly string _run = Guid.NewGuid().ToString("N");

    internal static bool IsFeedPage(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && string.Equals(uri.GetLeftPart(UriPartial.Path), Feed, StringComparison.Ordinal);

    internal static string UserDataFolder => AppPaths.Combine("WebView2", "DonateStream");

    internal static async Task InstallAsync(CoreWebView2 browser)
    {
        using var source = typeof(DonateStreamCabinetReader).Assembly.GetManifestResourceStream("DonateStream.History.js")!;
        using var reader = new StreamReader(source);
        await browser.AddScriptToExecuteOnDocumentCreatedAsync(await reader.ReadToEndAsync());
    }

    internal static string LiveUrl(string run) => $"{Feed}?pb_live={run}";

    internal static string DescribeFailure(Exception error) => error switch
    {
        CabinetReadException or DonateStreamAccountMismatchException => error.Message,
        TimeoutException => "Кабинет не ответил вовремя. Повторите чтение позже.",
        WebView2RuntimeNotFoundException => "Для чтения кабинета установите Microsoft Edge WebView2 Runtime.",
        InvalidDataException => "Не удалось подтвердить целостность истории. Журнал не изменён.",
        IOException or UnauthorizedAccessException or JsonException => "Не удалось сохранить историю. Проверьте локальный журнал и права доступа.",
        _ => "Не удалось обновить историю Donate.Stream. Повторите чтение."
    };

    private string? DisplayName { get; set; }

    internal static string? ReadDisplayName(JsonElement root) => root.TryGetProperty("ownerName", out var name)
        && name.ValueKind == JsonValueKind.String && name.GetString()?.Trim() is { Length: > 0 and <= 128 } text
        && !text.Any(char.IsControl) ? text : null;

    internal async Task<DonateStreamImport> ImportAsync(DonateStreamArchive archive, string? expectedAccount,
        Action<int>? progress, CancellationToken cancellationToken)
    {
        var result = await DonateStreamHistorySync.RunAsync(archive, (page, token) =>
        {
            progress?.Invoke(page);
            return ReadPageAsync(page, token);
        }, expectedAccount, cancellationToken);
        return result with { DisplayName = DisplayName };
    }

    public async Task<(string Owner, DonateStreamHistoryPage Page)> ReadPageAsync(int page, CancellationToken cancellationToken)
    {
        var url = string.Create(CultureInfo.InvariantCulture, $"{Feed}?pb_history={_run}&pb_page={page}");
        var reply = new TaskCompletionSource<(string, DonateStreamHistoryPage)>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (!string.Equals(e.Uri, url, StringComparison.Ordinal))
                reply.TrySetException(new CabinetReadException("Кабинет перешёл на другую страницу. Для продолжения проверьте вход вручную."));
        }
        void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (!string.Equals(e.Source, url, StringComparison.Ordinal)) return;
            try
            {
                using var json = JsonDocument.Parse(e.WebMessageAsJson);
                var root = json.RootElement;
                if (root.GetProperty("run").GetString() != _run || root.GetProperty("page").GetInt32() != page) return;
                if (root.TryGetProperty("error", out var error))
                {
                    reply.TrySetException(new CabinetReadException(ErrorMessage(error.GetString())));
                    return;
                }
                var owner = root.GetProperty("owner").GetString();
                if (string.IsNullOrWhiteSpace(owner)) throw new InvalidDataException();
                DisplayName = ReadDisplayName(root) ?? DisplayName;
                reply.TrySetResult((owner, DonateStreamHistoryPage.Parse(root)));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or InvalidDataException)
            {
                reply.TrySetException(new CabinetReadException(ErrorMessage("schema")));
            }
        }

        browser.NavigationStarting += OnNavigationStarting;
        browser.WebMessageReceived += OnMessage;
        try
        {
            browser.Navigate(url);
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
        finally
        {
            browser.NavigationStarting -= OnNavigationStarting;
            browser.WebMessageReceived -= OnMessage;
        }
    }

    internal static string ErrorMessage(string? error) => error switch
    {
        "access" => "Кабинет не разрешил чтение. Проверьте вход и доступ к истории.",
        "rate" => "Donate.Stream ограничил частоту запросов. Повторите чтение позже.",
        "server" => "Donate.Stream временно недоступен. Повторите чтение позже.",
        "network" => "Не удалось получить ответ Donate.Stream. Проверьте соединение и повторите чтение.",
        "request" => "Donate.Stream отклонил запрос истории. Журнал не изменён.",
        _ => "Не удалось распознать формат ответа Donate.Stream. Журнал не изменён."
    };
}

internal sealed class CabinetReadException(string message) : Exception(message);
