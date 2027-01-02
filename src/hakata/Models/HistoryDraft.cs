using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations.Schema;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Hakata.Infrastructure;
using Hakata.Services;

namespace Hakata.Models;

/// <summary>An untranslated source draft saved when switching away from the workspace or closing the app.</summary>
public sealed record HistoryDraft : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    static readonly ConditionalWeakTable<HistoryDraft, RouteCache> routeCaches = new();

    sealed class RouteCache
    {
        public string? Route;
    }

    string from = "auto";
    string to = "en";
    string source = "";
    string lineageEntryId = "";
    DateTime at = DateTime.UtcNow;

    public string Id { get; init; } = Guid.NewGuid().ToString("n");

    public string From
    {
        get => from;
        set
        {
            if (Set(ref from, value))
            {
                if (routeCaches.TryGetValue(this, out var cache))
                    cache.Route = null;
                Notify(nameof(Route), nameof(RouteShort), nameof(RowToolTip));
            }
        }
    }

    public string To
    {
        get => to;
        set
        {
            if (Set(ref to, value))
            {
                if (routeCaches.TryGetValue(this, out var cache))
                    cache.Route = null;
                Notify(nameof(Route), nameof(RouteShort), nameof(RowToolTip));
            }
        }
    }

    public string Source
    {
        get => source;
        set
        {
            if (Set(ref source, value))
                Notify(nameof(Preview), nameof(RowToolTip));
        }
    }

    public string LineageEntryId
    {
        get => lineageEntryId;
        set => Set(ref lineageEntryId, value);
    }

    public DateTime At
    {
        get => at;
        set
        {
            if (Set(ref at, value))
                Notify(nameof(Ago), nameof(AgoShort), nameof(RowToolTip));
        }
    }

    [NotMapped, JsonIgnore] internal string CachedRoute => routeCaches.GetOrCreateValue(this).Route ??= Route;
    [NotMapped, JsonIgnore] public string Preview => HistoryEntry.SingleLinePreview(Source);
    [NotMapped, JsonIgnore] public string Route => $"{LanguageNames.Label(From)} → {LanguageNames.Label(To)}";
    [NotMapped, JsonIgnore] public string RouteShort => $"{HistoryEntry.ShortLang(From)} → {HistoryEntry.ShortLang(To)}";
    [NotMapped, JsonIgnore] public string Ago => HistoryEntry.FormatAgo(At);
    [NotMapped, JsonIgnore] public string AgoShort => HistoryEntry.FormatAgoShort(At);

    [NotMapped, JsonIgnore]
    public string RowToolTip
    {
        get
        {
            var badge = Loc.T("Models_Draft_Badge");
            var sourceClip = HistoryEntry.ClipToolTipText(Source, 180);
            var timeLine = HistoryEntry.FormatToolTipTimeLine(At);
            return $"{badge} · {Route}\n{sourceClip}\n{timeLine}";
        }
    }

    /// <summary>Bumps the relative timestamp so an open sidebar keeps ages current.</summary>
    public void RaiseAgoChanged() => Notify(nameof(Ago), nameof(AgoShort), nameof(RowToolTip));

    /// <summary>Refreshes locale-dependent display fields and clears cached route text when the UI language switches.</summary>
    public void RaiseLocalizationChanged()
    {
        if (routeCaches.TryGetValue(this, out var cache))
            cache.Route = null;
        Notify(nameof(Ago), nameof(AgoShort), nameof(Route), nameof(RouteShort), nameof(RowToolTip));
    }

    bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null) =>
        ModelNotify.Set(this, PropertyChanged, ref field, value, name);

    void Notify(params string[] names) => ModelNotify.Notify(this, PropertyChanged, names);
}
