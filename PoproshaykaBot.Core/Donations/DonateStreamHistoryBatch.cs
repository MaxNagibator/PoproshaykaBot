namespace PoproshaykaBot.Core.Donations;

public sealed class DonateStreamHistoryBatch
{
    private readonly Dictionary<string, DonateStreamHistoryEntry> _entries = new(StringComparer.Ordinal);
    private int? _total;
    private int? _last;

    public string? Owner { get; private set; }
    public int NextPage { get; private set; } = 1;
    public bool Complete { get; private set; }
    public IReadOnlyCollection<DonateStreamHistoryEntry> Entries => Complete ? _entries.Values : throw new InvalidOperationException("История загружена не полностью.");

    public void Add(string owner, DonateStreamHistoryPage page)
    {
        if (Complete || string.IsNullOrWhiteSpace(owner) || (Owner != null && !string.Equals(Owner, owner, StringComparison.Ordinal))
            || page.Number != NextPage || (_total.HasValue && _total != page.Total) || (_last.HasValue && _last != page.Last))
        {
            throw new InvalidDataException("Страница, аккаунт или размер истории изменились во время чтения.");
        }

        Owner = owner;
        _total = page.Total;
        _last = page.Last;
        foreach (var entry in page.Entries)
        {
            if (!_entries.TryAdd(entry.Uid, entry))
            {
                throw new InvalidDataException("Запись повторилась при обходе страниц. Обновите историю.");
            }
        }

        if (page.Number == page.Last && _entries.Count != page.Total)
        {
            throw new InvalidDataException("Количество прочитанных записей отличается от итога площадки.");
        }

        Complete = page.Number == page.Last;
        NextPage++;
    }
}
