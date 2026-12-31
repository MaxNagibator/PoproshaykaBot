using KeepShell.ViewModels;
using System.Collections.ObjectModel;

namespace PoproshaykaBot.Wpf.Infrastructure;

public static class CollectionSync
{
    public static void SyncTo<T>(this ObservableCollection<T> collection, IReadOnlyList<T> items)
        where T : class
    {
        // Если один из наборов пуст, сохранять контейнеры строк между ними не требуется.
        if ((collection.Count == 0 || items.Count == 0) && collection is RangeObservableCollection<T> range)
        {
            if (collection.Count != items.Count)
            {
                range.ReplaceAll(items);
            }

            return;
        }

        var common = Math.Min(collection.Count, items.Count);

        // Одна вставка или удаление сдвигает неизменные строки целиком.
        if (items.Count == collection.Count + 1)
        {
            common = FindChangeIndex(collection, items);
            collection.Insert(common, items[common]);
        }
        else if (collection.Count == items.Count + 1)
        {
            common = FindChangeIndex(items, collection);
            collection.RemoveAt(common);
        }

        for (var index = 0; index < common; index++)
        {
            if (!ReferenceEquals(collection[index], items[index]))
            {
                collection[index] = items[index];
            }
        }

        while (collection.Count > items.Count)
        {
            collection.RemoveAt(collection.Count - 1);
        }

        for (var index = collection.Count; index < items.Count; index++)
        {
            collection.Add(items[index]);
        }
    }

    private static int FindChangeIndex<T>(IReadOnlyList<T> shorter, IReadOnlyList<T> longer)
        where T : class
    {
        var index = shorter.Count;
        while (index > 0 && ReferenceEquals(shorter[index - 1], longer[index]))
        {
            index--;
        }

        return index;
    }
}
