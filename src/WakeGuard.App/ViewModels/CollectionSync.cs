using System.Collections.ObjectModel;

namespace WakeGuard.App.ViewModels;

/// <summary>
/// Brings a bound collection in line with fresh data without rebuilding it: rows are matched by key and
/// updated in place, and only rows that appeared or disappeared are added or removed. Rebuilding a list
/// (Clear + Add) on every refresh recreates each row's controls, which closes any tooltip the pointer is
/// over every few seconds.
/// </summary>
internal static class CollectionSync
{
    public static void Sync<TItem, TSource>(
        ObservableCollection<TItem> target,
        IReadOnlyList<TSource> source,
        Func<TSource, string> sourceKey,
        Func<TItem, string> itemKey,
        Func<TSource, TItem> create,
        Action<TItem, TSource> update)
    {
        var desiredKeys = new HashSet<string>(source.Select(sourceKey), StringComparer.Ordinal);

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredKeys.Contains(itemKey(target[i])))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < source.Count; i++)
        {
            var key = sourceKey(source[i]);
            var existingIndex = -1;
            for (var j = i; j < target.Count; j++)
            {
                if (string.Equals(itemKey(target[j]), key, StringComparison.Ordinal))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                target.Insert(i, create(source[i]));
                continue;
            }

            if (existingIndex != i)
            {
                target.Move(existingIndex, i);
            }

            update(target[i], source[i]);
        }

        while (target.Count > source.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }
}
