namespace PoproshaykaBot.Core.Donations;

public static class DonateStreamHistorySync
{
    public static async Task<DonateStreamImport> RunAsync(DonateStreamArchive archive,
        Func<int, CancellationToken, Task<(string Owner, DonateStreamHistoryPage Page)>> readPage,
        string? expectedAccount, CancellationToken cancellationToken)
    {
        var batch = new DonateStreamHistoryBatch();
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (owner, page) = await readPage(batch.NextPage, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (batch.Owner is null && expectedAccount is not null &&
                !string.Equals(expectedAccount, DonateStreamArchive.AccountKey(owner), StringComparison.Ordinal))
                throw new DonateStreamAccountMismatchException();
            batch.Add(owner, page);
        } while (!batch.Complete);

        return await Task.Run(() => archive.Save(batch), cancellationToken);
    }
}

public sealed class DonateStreamAccountMismatchException() : Exception("В кабинете открыт другой аккаунт Donate.Stream.");
