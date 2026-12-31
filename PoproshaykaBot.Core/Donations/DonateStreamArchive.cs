using System.Security.Cryptography;
using System.Text;

namespace PoproshaykaBot.Core.Donations;

public sealed record DonateStreamImport(string Account, int Added, int Total, string? DisplayName = null);

public sealed class DonateStreamArchive(string directory)
{
    public string[] Accounts()
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateDirectories()
                .Where(d => IsAccountKey(d.Name))
                .Select(d => new FileInfo(Path.Combine(d.FullName, "history.json")))
                .Where(f => f.Exists).OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.Directory!.Name).ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    public IReadOnlyList<DonateStreamHistoryEntry> Read(string account) => DonateStreamHistoryJournal.Read(FileFor(account));

    public DonateStreamImport Save(DonateStreamHistoryBatch batch)
    {
        var entries = batch.Entries;
        var key = AccountKey(batch.Owner!);
        return new(key, DonateStreamHistoryJournal.Merge(FileFor(key), entries), entries.Count);
    }

    public static string AccountKey(string owner) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)));

    private string FileFor(string key) => IsAccountKey(key) ? Path.Combine(directory, key, "history.json")
        : throw new ArgumentException("Неизвестный ключ аккаунта Donate.Stream.", nameof(key));

    private static bool IsAccountKey(string key) => key.Length == 64 && key.All(char.IsAsciiHexDigitUpper);
}
