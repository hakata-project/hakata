using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// The providers tab: the provider rows, their model listings and the reload / probe that fills them.
/// Slots and efforts stay with <see cref="SlotsViewModel"/>, speech and saving with <see cref="SettingsViewModel"/>; this class calls back
/// into it through the internal On* methods whenever the list changes what a slot would route to.
/// </summary>
public sealed partial class ProvidersViewModel : Observable
{
    static readonly TimeSpan TypeDebounce = TimeSpan.FromMilliseconds(400);
    // the shared client's own timeout is 5 minutes; a hanging endpoint must not pin the dialog that long
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    readonly SettingsViewModel owner;
    readonly HttpClient http;
    CancellationTokenSource? modelsCts;

    [ObservableProperty] private string modelStatus = "";
    [ObservableProperty] private bool modelsLoading;
    [ObservableProperty] private bool showKey;

    /// <summary>Every provider; the list is the only place one lives, and a slot that names none uses the first.</summary>
    public ObservableCollection<ProviderRow> Rows { get; } = [];

    public bool KeyRevealed => ShowKey;
    public string KeyToggleText => ShowKey ? Loc.T("SettingsVM_Providers_Hide") : Loc.T("SettingsVM_Providers_Show");
    public string KeyToggleAutomationName => ShowKey ? Loc.T("SettingsVM_Providers_HideKeys") : Loc.T("SettingsVM_Providers_ShowKeys");
    public MaterialIconKind KeyIcon => ShowKey ? MaterialIconKind.VisibilityOff : MaterialIconKind.Visibility;
    public bool HasMultipleProviders => Rows.Count > 1;
    public bool HasLoadedAnyCatalog => Rows.Any(r => r.Models.Count > 0 || r.SpeechCatalog.Count > 0 || r.SoundCatalog.Count > 0);
    public bool HasConfiguredUrl => Rows.Any(r => Url(r).Length > 0);
    public bool ShowLoadHint => HasConfiguredUrl && !HasLoadedAnyCatalog && !ModelsLoading;
    public bool NeedsCatalogLoad => HasConfiguredUrl && !ModelsLoading && Rows.Any(NeedsRefresh);

    bool NeedsRefresh(ProviderRow row)
    {
        var url = Url(row);
        if (url.Length == 0) return false;
        return owner.Service.GetCachedCatalogs(url, row.ApiKey ?? "") is not { } cached ||
               !cached.IsFresh(DateTimeOffset.UtcNow);
    }

    internal void NotifyCatalogState() => Notify(
        nameof(HasMultipleProviders), nameof(HasLoadedAnyCatalog),
        nameof(HasConfiguredUrl), nameof(ShowLoadHint), nameof(NeedsCatalogLoad));

    partial void OnModelsLoadingChanged(bool value) => NotifyCatalogState();

    internal ProvidersViewModel(SettingsViewModel owner, HttpClient http, AppSettings settings)
    {
        this.owner = owner;
        this.http = http;
        foreach (var provider in settings.Providers)
        {
            var row = new ProviderRow(this, provider);
            if (Url(row) is { Length: > 0 } url &&
                owner.Service.GetCachedCatalogs(url, row.ApiKey ?? "") is { } cached)
            {
                row.ChatCatalog = cached.Chat;
                Fill(row.Models, cached.Chat.Select(m => m.Id));
                row.SpeechCatalog = cached.Speech;
                row.SoundCatalog = cached.Sound;
            }
            Rows.Add(row);
        }
        // the dialog never opens on a bare list: a first row is always there to be typed into
        if (Rows.Count == 0) Rows.Add(new ProviderRow(this, new ProviderConfig { Name = NextProviderName() }));
        WeakLanguageSubscription.Subscribe(this, vm => vm.RefreshLocalized());
    }

    void RefreshLocalized()
    {
        Notify(nameof(KeyToggleText), nameof(KeyToggleAutomationName));
        foreach (var row in Rows) row.RefreshLocalized();
    }

    /// <summary>The provider a name refers to; a slot that names none, or a name that is gone, gets the first.</summary>
    internal ProviderRow? Row(string? providerName) =>
        ProviderConfig.FirstNamed(Rows, providerName, r => r.Label, null);

    internal static string Url(ProviderRow? row) => row?.BaseUrl?.Trim() ?? "";

    internal IReadOnlyList<string> ChatIds(ProviderRow row) => row.AllChatIds;

    /// <summary>Speech ids: the audio catalog when the provider publishes one, else its chat ids.</summary>
    internal IReadOnlyList<string> SpeechIds(ProviderRow row) =>
        row.SpeechCatalog.Count > 0 ? row.SpeechCatalog.Select(m => m.Id).ToList() : row.AllChatIds;

    internal IReadOnlyList<string> SoundIds(ProviderRow row) => row.SoundCatalog.Select(m => m.Id).ToList();

    internal int Holders(Func<ProviderRow, IReadOnlyList<string>> kind, string id) =>
        Rows.Count(r => kind(r).Contains(id, StringComparer.OrdinalIgnoreCase));

    /// <summary>Every provider's ids under one picker, prefixed only where an id is not unique.</summary>
    internal IEnumerable<string> Labels(Func<ProviderRow, IReadOnlyList<string>> kind)
    {
        // one lookup per call, not a Holders scan per id: the pickers rebuild on every keystroke in an
        // extra-model box, and the per-id scan was O(rows² · ids²) per rebuild (#0073)
        var holders = Rows.SelectMany(row => kind(row).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(id => (row.Label, Id: id)))
            .ToLookup(pair => pair.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows)
            foreach (var id in kind(row))
                yield return holders[id].Count() > 1 ? Label(row.Label, id) : id;
    }

    /// <summary>What a slot shows: the id alone when one provider offers it, "provider · id" when several do.</summary>
    internal static string Label(string? provider, string? model) => provider?.Trim() is { Length: > 0 } name
        ? model?.Trim() is { Length: > 0 } id ? name + " · " + id : name
        : model?.Trim() ?? "";

    internal static void Fill(ObservableCollection<string> target, IEnumerable<string> wanted) =>
        CollectionSync.ReplaceIfChanged(target, wanted as IReadOnlyList<string> ?? wanted.ToList());

    internal void AppendStatus(string text) => ModelStatus += text;

    [RelayCommand]
    void AddProvider()
    {
        var row = new ProviderRow(this, new ProviderConfig { Name = NextProviderName() });
        Rows.Add(row);
        NotifyCatalogState();
        owner.OnProvidersChanged();
    }

    string NextProviderName()
    {
        for (var i = Rows.Count + 1; ; i++)
        {
            var candidate = Loc.T("SettingsVM_Providers_DefaultName", i);
            if (!Rows.Any(r => ProviderConfig.SameName(r.Name, candidate))) return candidate;
        }
    }

    internal void RemoveProvider(ProviderRow row)
    {
        Rows.Remove(row);
        NotifyCatalogState();
        owner.OnProvidersChanged();
        QueueModelsReload();
    }

    internal void RenameProvider(ProviderRow row, string? oldName, string? newName)
    {
        // the slots store names, not rows: a rename has to carry them or they silently reroute
        owner.OnProviderRenamed(oldName, newName);
    }

    internal void ProviderConnectionChanged()
    {
        NotifyCatalogState();
        QueueModelsReload();
        owner.OnConnectionChanged();
    }

    internal void ProviderModelChanged() => owner.OnDefaultModelChanged();

    /// <summary>A row's extra-models line changed: the pickers widen, the slot labels follow.</summary>
    internal void OnExtraModelsChanged() => owner.OnExtraModelsChanged();

    [RelayCommand]
    void ToggleKey() => ShowKey = !ShowKey;

    partial void OnShowKeyChanged(bool value)
    {
        Notify(nameof(KeyRevealed), nameof(KeyToggleText), nameof(KeyToggleAutomationName), nameof(KeyIcon));
        foreach (var row in Rows) row.RaiseKeyVisibility();
    }

    // ---- the model lists -------------------------------------------------

    /// <summary>Fires a models reload on its own cancellation chain, so a newer request cancels the older.</summary>
    void Reload(TimeSpan delay, bool probe)
    {
        CancelCurrent();
        var cts = new CancellationTokenSource();
        modelsCts = cts;
        _ = ReloadModelsAsync(delay, probe, cts);
    }

    /// <summary>Cancels a pending reload - closing the dialog must not leave its probe running.</summary>
    internal void CancelPending() => CancelCurrent();

    void CancelCurrent() => Cts.SafeCancel(modelsCts);

    /// <summary>Reloads the listings when a connection field settles, so the user picks instead of typing ids.</summary>
    internal void QueueModelsReload() => Reload(TypeDebounce, probe: false);

    [RelayCommand]
    void RefreshModels() => Reload(TimeSpan.Zero, probe: false);

    /// <summary>Explicit probe: same request as the reload, but it reports the connection itself.</summary>
    [RelayCommand]
    void TestConnection() => Reload(TimeSpan.Zero, probe: true);

    /// <summary>One row's fetch outcome: null chat means the chat call failed and the row keeps its old list.</summary>
    readonly record struct RowCatalogs(ProviderRow Row, IReadOnlyList<ModelListing>? Chat,
        IReadOnlyList<ModelListing> Speech, IReadOnlyList<ModelListing> Sound, string? PickedDefault);

    /// <summary>Fetches and parses every configured row's catalogs, failures included; throws as the walk does.</summary>
    async Task<(List<string> failures, List<RowCatalogs> fetched)> FetchCatalogsAsync(CancellationToken ct)
    {
        var failures = new List<string>();
        var fetched = new List<RowCatalogs>();
        foreach (var row in Rows.ToList()) // a provider added mid-load must not break the walk
        {
            var url = Url(row);
            if (url.Length == 0)
            {
                fetched.Add(new RowCatalogs(row, Array.Empty<ModelListing>(),
                    Array.Empty<ModelListing>(), Array.Empty<ModelListing>(), null));
                continue;
            }
            var apiKey = row.ApiKey?.Trim() ?? "";
            using var rowCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rowCts.CancelAfter(RequestTimeout);
            IReadOnlyList<ModelListing>? chat = null;
            string? pickedDefault = null;
            try
            {
                var catalog = await CatalogApi.ListModelCatalogAsync(http, url, apiKey, rowCts.Token, owner.BuildCustomHeaders());
                chat = catalog;
                // a pasted link is enough: the provider's own first model fills an empty field
                if (string.IsNullOrWhiteSpace(row.Model) && catalog.Count > 0)
                    pickedDefault = catalog[0].Id;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { failures.Add(Loc.T("SettingsVM_Providers_TimedOutFailure", row.Label)); }
            catch (Exception ex) { failures.Add(Loc.T("SettingsVM_Providers_ErrorFailure", row.Label, ex.Message)); }
            IReadOnlyList<ModelListing> speech, sound;
            try
            {
                speech = await AudioCatalogAsync(url, apiKey, type: null, rowCts.Token);
                sound = await AudioCatalogAsync(url, apiKey, type: "tts", rowCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                // the row's own timeout fired after its chat catalog answered, so rowCts is already
                // expired: record the failure and keep walking instead of aborting the other providers
                var timeout = Loc.T("SettingsVM_Providers_TimedOutFailure", row.Label);
                if (!failures.Contains(timeout)) failures.Add(timeout); // the chat call may have recorded it already
                speech = sound = Array.Empty<ModelListing>();
            }
            fetched.Add(new RowCatalogs(row, chat, speech, sound, pickedDefault));
        }
        return (failures, fetched);
    }

    /// <summary>Puts the fetched catalogs on the rows; returns the labels of the defaults picked for empty model fields.</summary>
    List<string> ApplyCatalogs(List<RowCatalogs> fetched)
    {
        var picked = new List<string>();
        foreach (var f in fetched)
        {
            if (f.Chat is { } chat)
            {
                f.Row.ChatCatalog = chat;
                Fill(f.Row.Models, chat.Select(m => m.Id));
                if (Url(f.Row) is { Length: > 0 } url)
                    owner.Service.SetCachedCatalogs(url, f.Row.ApiKey?.Trim() ?? "",
                        new SettingsService.CachedCatalogs(chat, f.Speech, f.Sound, DateTimeOffset.UtcNow));
                if (f.PickedDefault is { Length: > 0 } id)
                {
                    f.Row.Model = id;
                    picked.Add(Label(f.Row.Label, f.Row.Model));
                }
            }
            f.Row.SpeechCatalog = f.Speech;
            f.Row.SoundCatalog = f.Sound;
        }
        return picked;
    }

    async Task ReloadModelsAsync(TimeSpan delay, bool probe, CancellationTokenSource myCts)
    {
        var ct = myCts.Token;
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct); // debounce typing in the URL/key fields
            var configured = Rows.Where(r => Url(r).Length > 0).ToList();
            if (configured.Count == 0)
            {
                // first run: an empty field is not a failed connection
                ModelStatus = probe ? Loc.T("SettingsVM_Providers_EnterApiLinkFirst") : "";
                return;
            }
            ModelsLoading = true;
            ModelStatus = probe ? Loc.T("SettingsVM_Providers_Connecting") : Loc.T("SettingsVM_Providers_LoadingModels");

            var (failures, fetched) = await FetchCatalogsAsync(ct);
            var picked = ApplyCatalogs(fetched);

            var first = configured[0];
            if (failures.Count == 0)
            {
                if (Rows.Count == 1)
                {
                    ModelStatus = first.Models.Count == 0
                        ? Loc.T(probe ? "SettingsVM_Providers_ConnectedNoModels" : "SettingsVM_Providers_LoadedNoModels")
                        : Loc.T(probe ? "SettingsVM_Providers_ConnectedCount" : "SettingsVM_Providers_LoadedCount", first.Models.Count);
                }
                else
                {
                    var counts = string.Join(", ", configured.Select(r => Loc.T("SettingsVM_Providers_ProviderModelCount", r.Label, r.Models.Count)));
                    ModelStatus = Loc.T(probe ? "SettingsVM_Providers_ConnectedMulti" : "SettingsVM_Providers_LoadedMulti", configured.Count, counts);
                }
            }
            else
            {
                ModelStatus = probe
                    ? Loc.T("SettingsVM_Providers_ConnectionFailed", string.Join(" ", failures))
                    : Loc.T("SettingsVM_Providers_ModelListUnavailable");
            }
            if (picked.Count > 0) ModelStatus += " " + Loc.T("SettingsVM_Providers_UsingPicked", string.Join(", ", picked));

            NotifyCatalogState();
            owner.OnCatalogsLoaded(); // rebuilds the slot pickers, prices and efforts from the fresh listings
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            ModelStatus = probe
                ? Loc.T("SettingsVM_Providers_ConnectionFailedTimedOut")
                : Loc.T("SettingsVM_Providers_ModelListUnavailable");
        }
        catch (Exception ex)
        {
            // the silent auto-load must not shout a raw provider error at a first-run user
            ModelStatus = probe
                ? Loc.T("SettingsVM_Providers_ConnectionFailed", ex.Message)
                : Loc.T("SettingsVM_Providers_ModelListUnavailable");
        }
        finally
        {
            // a superseded reload must not clear the spinner while the newer one still runs; each run
            // retires its own source here, so the token is never used after it is disposed
            if (ReferenceEquals(modelsCts, myCts))
            {
                ModelsLoading = false;
                modelsCts = null;
            }
            myCts.Dispose();
        }
    }

    /// <summary>An audio listing, or an empty one: a provider without those routes (OpenAI, Groq) answers 404.</summary>
    async Task<IReadOnlyList<ModelListing>> AudioCatalogAsync(string url, string apiKey, string? type, CancellationToken ct)
    {
        try
        {
            return await CatalogApi.ListAudioModelsAsync(http, url, apiKey, ct, type, owner.BuildCustomHeaders());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return Array.Empty<ModelListing>();
        }
    }
}

internal static class WeakLanguageSubscription
{
    /// <summary>Subscribes <paramref name="target"/> to <see cref="Loc.LanguageChanged"/> weakly so short-lived view models never leak.</summary>
    internal static void Subscribe<T>(T target, Action<T> onChanged) where T : class
    {
        var weak = new WeakReference<T>(target);
        Action? handler = null;
        handler = () =>
        {
            if (weak.TryGetTarget(out var live))
                onChanged(live);
            else
                Loc.Instance.LanguageChanged -= handler;
        };
        Loc.Instance.LanguageChanged += handler;
    }
}
