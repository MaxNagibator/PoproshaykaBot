using System.Text.Json;
using PoproshaykaBot.Core.Infrastructure.Persistence;

namespace PoproshaykaBot.Core.Donations;

public static class DonateStreamHistoryJournal
{
    public static List<DonateStreamHistoryEntry> Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var entries = JsonSerializer.Deserialize<List<DonateStreamHistoryEntry>>(stream)
            ?? throw new InvalidDataException("Журнал донатов повреждён.");
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (entries.Any(e => e is null || string.IsNullOrWhiteSpace(e.Uid) || !known.Add(e.Uid)))
            throw new InvalidDataException("В журнале донатов есть пустой или повторяющийся uid.");
        return entries;
    }

    public static int Merge(string path, IReadOnlyCollection<DonateStreamHistoryEntry> incoming)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var writer = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        List<DonateStreamHistoryEntry> entries;
        var isNew = false;
        try
        {
            entries = Read(path);
        }
        catch (FileNotFoundException)
        {
            entries = [];
            isNew = true;
        }

        var known = entries.Select(e => e.Uid).ToHashSet(StringComparer.Ordinal);
        var before = entries.Count;
        foreach (var entry in incoming)
        {
            if (string.IsNullOrWhiteSpace(entry.Uid)) throw new InvalidDataException("Входящая запись не содержит uid.");
            if (known.Add(entry.Uid)) entries.Add(entry);
        }
        if (isNew || entries.Count != before)
        {
            AtomicFile.Save(path, temp =>
            {
                using var output = File.Create(temp);
                JsonSerializer.Serialize(output, entries);
            }, keepBackup: false);
        }

        return entries.Count - before;
    }
}
