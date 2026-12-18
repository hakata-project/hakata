using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Hakata.Infrastructure;

/// <summary>Base view model: raises several computed properties after the state they derive from changed.</summary>
public abstract class Observable : ObservableObject
{
    protected void Notify(params string[] names)
    {
        foreach (var name in names) OnPropertyChanged(name);
    }

    internal void NotifyArgs(PropertyChangedEventArgs args) => OnPropertyChanged(args);
}

/// <summary>In-place <see cref="ObservableCollection{T}"/> sync for lists bound to a selection.</summary>
public static class CollectionSync
{
    /// <summary>
    /// Updates <paramref name="collection"/> in place to match <paramref name="wanted"/>: Clear()+Add fires
    /// a Reset, and Avalonia nulls a bound ListBox/ComboBox SelectedItem on a Reset even when the same objects
    /// come back (#0049 class of bug). Item equality is the collection's own (records compare by value).
    /// </summary>
    public static void InPlace<T>(ObservableCollection<T> collection, IReadOnlyList<T> wanted, IEqualityComparer<T>? comparer = null)
    {
        var eq = comparer ?? EqualityComparer<T>.Default;
        for (var i = 0; i < wanted.Count; i++)
        {
            var item = wanted[i];
            if (i < collection.Count && eq.Equals(collection[i], item)) continue;
            var at = -1;
            for (var j = i + 1; j < collection.Count; j++)
            {
                if (eq.Equals(collection[j], item))
                {
                    at = j;
                    break;
                }
            }
            // Only search the remaining suffix (j > i): slots < i are already placed, so a duplicate
            // in wanted is inserted rather than moving an already-placed match.
            if (at < 0) collection.Insert(Math.Min(i, collection.Count), item);
            else collection.Move(at, i);
        }
        while (collection.Count > wanted.Count) collection.RemoveAt(collection.Count - 1);
    }

    /// <summary>Replaces <paramref name="target"/> only when its sequence differs from <paramref name="wanted"/>.</summary>
    public static void ReplaceIfChanged<T>(ObservableCollection<T> target, IReadOnlyList<T> wanted)
    {
        if (target.SequenceEqual(wanted)) return;
        if (target is BatchObservableCollection<T> batch)
        {
            batch.ReplaceAll(wanted);
            return;
        }
        target.Clear();
        foreach (var item in wanted) target.Add(item);
    }

    public static bool CanMove<T>(IList<T> items, T? item, int delta)
    {
        if (item is null) return false;
        var index = items.IndexOf(item);
        return index >= 0 && (uint)(index + delta) < (uint)items.Count;
    }

    /// <summary>Moves <paramref name="item"/> by <paramref name="delta"/> in both <paramref name="items"/> and <paramref name="backing"/>.</summary>
    public static bool MoveItem<T>(ObservableCollection<T> items, IList<T> backing, T? item, int delta)
    {
        if (item is null) return false;
        var index = items.IndexOf(item);
        var next = index + delta;
        if (index < 0 || next < 0 || next >= items.Count) return false;
        items.Move(index, next);
        if ((uint)index < (uint)backing.Count && (uint)next < (uint)backing.Count)
        {
            backing.RemoveAt(index);
            backing.Insert(next, item);
        }
        return true;
    }
}

/// <summary>
/// An <see cref="ObservableCollection{T}"/> that can replace all items with a single Reset
/// notification instead of firing N individual Add events for large model catalogs.
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> wanted)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in wanted) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
