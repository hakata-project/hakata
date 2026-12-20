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

    readonly SettingsViewModel owner;
    readonly HttpClient http;
    CancellationTokenSource? modelsCts;
    readonly Dictionary<ProviderRow, CancellationTokenSource> rowTestCts = new();

    /// <summary>One quick-add preset chip shown on the Providers page.</summary>
    public sealed class QuickPreset : Observable
    {
        readonly ProviderPreset preset;

        internal QuickPreset(ProviderPreset preset) => this.preset = preset;

        public string Id => preset.Id;
        public string DefaultName => preset.Name;
        public string BaseUrl => preset.BaseUrl;
        public string SuggestedModel => preset.SuggestedModel;
        public MaterialIconKind Icon => preset.Icon;
        public string Label => preset.Label;

        internal void RefreshLocalized()
        {
            if (preset.LabelKey is not null) OnPropertyChanged(nameof(Label));
        }
    }

    public IReadOnlyList<QuickPreset> QuickPresets { get; } =
        ProviderPresetCatalog.All.Select(p => new QuickPreset(p)).ToList();

    [ObservableProperty] private string modelStatus = "";
    [ObservableProperty] private bool modelStatusIsError;
    [ObservableProperty] private bool modelsLoading;

    /// <summary>Every provider; the list is the only place one lives, and a slot that names none uses the first.</summary>
    public ObservableCollection<ProviderRow> Rows { get; } = [];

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
               !cached.HasAudio ||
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
        Loc.SubscribeWeak(this, static vm => vm.RefreshLocalized());
    }

    void RefreshLocalized()
    {
        foreach (var preset in QuickPresets) preset.RefreshLocalized();
        foreach (var row in Rows) row.RefreshLocalized();
    }

    /// <summary>The provider a name refers to; a slot that names none, or a name that is gone, gets the first.</summary>
    internal ProviderRow? Row(string? providerName) =>
        ProviderConfig.FirstNamed(Rows, providerName, r => r.Label, null);

    /// <summary>Exact provider match by name without falling back to the first row; null when empty or missing.</summary>
    internal ProviderRow? RowExact(string? providerName)
    {
        var name = providerName?.Trim() ?? "";
        if (name.Length == 0) return null;
        return Rows.FirstOrDefault(r => ProviderConfig.SameName(r.Label, name));
    }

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
    internal static string Label(string? provider, string? model) =>
        ProviderPresetCatalog.FormatLabel(provider, model);

    internal static void Fill(ObservableCollection<string> target, IEnumerable<string> wanted) =>
        CollectionSync.ReplaceIfChanged(target, wanted as IReadOnlyList<string> ?? wanted.ToList());

    internal void AppendStatus(string text) => ModelStatus += text;

    [RelayCommand]
    void AddProvider()
    {
        var row = new ProviderRow(this, new ProviderConfig { Name = NextProviderName() });
        Rows.Add(row);
        RefreshPrimaryBadges();
        NotifyCatalogState();
        owner.OnProvidersChanged();
    }

    [RelayCommand]
    void AddFromPreset(QuickPreset? preset)
    {
        if (preset is null) return;
        if (preset.Id == "custom")
        {
            AddProvider();
            return;
        }

        var name = UniqueProviderName(preset.DefaultName);
        ProviderRow target;
        // If there is only a single untouched empty row, fill it instead of leaving a blank row above
        if (Rows.Count == 1 &&
            string.IsNullOrWhiteSpace(Rows[0].BaseUrl) &&
            string.IsNullOrWhiteSpace(Rows[0].ApiKey) &&
            string.IsNullOrWhiteSpace(Rows[0].Model))
        {
            target = Rows[0];
            target.Name = name;
            target.BaseUrl = preset.BaseUrl;
            target.Model = "";
            target.IsExpanded = true;
        }
        else
        {
            target = new ProviderRow(this, new ProviderConfig
            {
                Name = name,
                BaseUrl = preset.BaseUrl,
                Model = "",
            });
            Rows.Add(target);
        }

        RefreshPrimaryBadges();
        NotifyCatalogState();
        owner.OnProvidersChanged();
        if (SecretGuard.IsLocalEndpoint(preset.BaseUrl))
        {
            CancelCurrent();
            TestSingleRow(target);
        }
    }

    static string? PickDefaultModel(string url, IReadOnlyList<ModelListing> catalog) =>
        ProviderPresetCatalog.PickDefaultModel(catalog, ProviderPresetCatalog.FindByBaseUrl(url)?.SuggestedModel);

    string UniqueProviderName(string baseName)
    {
        if (!Rows.Any(r => ProviderConfig.SameName(r.Name, baseName))) return baseName;
        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName} {i}";
            if (!Rows.Any(r => ProviderConfig.SameName(r.Name, candidate))) return candidate;
        }
    }

    void RefreshPrimaryBadges()
    {
        foreach (var row in Rows) row.RefreshPrimary();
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
        var wasPrimary = Rows.Count > 0 && ReferenceEquals(Rows[0], row);
        var removedName = row.Label;
        CancelRowTest(row);
        Rows.Remove(row);
        RefreshPrimaryBadges();
        NotifyCatalogState();
        owner.OnProviderRemoved(removedName, wasPrimary);
        owner.OnProvidersChanged();
        QueueModelsReload();
    }

    internal bool HasOtherRowWithName(ProviderRow row, string name) =>
        name.Length > 0 && Rows.Any(r => !ReferenceEquals(r, row) && ProviderConfig.SameName(r.Name, name));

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
    internal void OnPriceChanged() => owner.OnPriceChanged();

    /// <summary>A row's extra-models line changed: the pickers widen, the slot labels follow.</summary>
    internal void OnExtraModelsChanged() => owner.OnExtraModelsChanged();

    // ---- the model lists -------------------------------------------------

    /// <summary>Fires a models reload on its own cancellation chain, so a newer request cancels the older.</summary>
    void Reload(TimeSpan delay, bool probe)
    {
        CancelCurrent();
        var cts = new CancellationTokenSource();
        modelsCts = cts;
        _ = ReloadModelsAsync(delay, probe, cts);
    }

    /// <summary>Cancels a pending reload and any in-flight per-card probes - closing the dialog must not leave probes running.</summary>
    internal void CancelPending()
    {
        CancelCurrent();
        CancelAllRowTests();
    }

    internal void CancelRowTest(ProviderRow row)
    {
        if (rowTestCts.Remove(row, out var existing))
        {
            Cts.SafeCancel(existing);
            row.IsTesting = false;
        }
    }

    void CancelAllRowTests()
    {
        foreach (var (row, cts) in rowTestCts.ToList())
        {
            Cts.SafeCancel(cts);
            row.IsTesting = false;
        }
        rowTestCts.Clear();
    }

    void CancelCurrent() => Cts.SafeCancel(modelsCts);

    /// <summary>Reloads the listings when a connection field settles, so the user picks instead of typing ids.</summary>
    internal void QueueModelsReload() => Reload(TypeDebounce, probe: false);

    [RelayCommand]
    void RefreshModels() => Reload(TimeSpan.Zero, probe: false);

    /// <summary>Explicit probe: same request as the reload, but it reports the connection itself.</summary>
    [RelayCommand]
    void TestConnection() => Reload(TimeSpan.Zero, probe: true);

    /// <summary>Probes a single provider card and reports the result inline on that card.</summary>
    internal void TestSingleRow(ProviderRow row)
    {
        _ = TestSingleRowAsync(row);
    }

    async Task TestSingleRowAsync(ProviderRow row)
    {
        if (!ProviderProbeService.ValidateBaseUrl(row.BaseUrl, row.Label, out var url, out var error,
                Loc.T("SettingsVM_Providers_EnterApiLinkFirst")))
        {
            row.RowStatusOk = false;
            row.RowStatusDetail = "";
            row.RowStatus = error!;
            return;
        }

        CancelRowTest(row);
        var cts = new CancellationTokenSource();
        rowTestCts[row] = cts;

        row.IsTesting = true;
        row.RowStatusOk = false;
        row.RowStatusDetail = "";
        row.RowStatus = Loc.T("SettingsVM_Providers_Connecting");

        var apiKey = row.ApiKey?.Trim() ?? "";
        using var proxyHttp = owner.CreateProxyOverrideHttpClient(out var proxyError);
        if (proxyError is not null)
        {
            row.IsTesting = false;
            row.RowStatusOk = false;
            row.RowStatus = proxyError;
            rowTestCts.Remove(row);
            cts.Dispose();
            return;
        }
        var probeHttp = proxyHttp ?? http;
        try
        {
            var result = await ProviderProbeService.ProbeAsync(
                probeHttp, owner.Service, url, apiKey, owner.BuildCustomHeaders(), includeAudio: true, cts.Token);

            // Ignore stale results if the probe was cancelled, the row was removed, or URL/key changed mid-flight.
            if (cts.IsCancellationRequested || !Rows.Contains(row) ||
                !string.Equals(Url(row), url, StringComparison.Ordinal) ||
                !string.Equals(row.ApiKey?.Trim() ?? "", apiKey, StringComparison.Ordinal))
                return;

            if (!result.Succeeded)
            {
                row.RowStatusOk = false;
                row.RowStatus = result.TimedOut
                    ? Loc.T("SettingsVM_Providers_ConnectionFailedTimedOut")
                    : result.ErrorStatus ?? "";
                row.RowStatusDetail = result.ErrorDetail ?? "";
                return;
            }

            var chat = result.Chat!;
            row.ChatCatalog = chat;
            row.RefreshPriceHint();
            Fill(row.Models, chat.Select(m => m.Id));
            if (result.Speech is not null) row.SpeechCatalog = result.Speech;
            if (result.Sound is not null) row.SoundCatalog = result.Sound;

            if (string.IsNullOrWhiteSpace(row.Model) && chat.Count > 0)
                row.Model = PickDefaultModel(url, chat) ?? chat[0].Id;

            row.RowStatusOk = true;
            row.RowStatus = chat.Count == 0
                ? Loc.T("SettingsVM_Providers_ConnectedNoModels")
                : Loc.T("SettingsVM_Providers_ConnectedCount", chat.Count);

            NotifyCatalogState();
            owner.OnCatalogsLoaded(reportPriceStatus: false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by close, row removal, or a newer probe on the same row.
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && Rows.Contains(row))
            {
                row.RowStatusOk = false;
                row.RowStatus = ProviderErrors.StatusMessage(ex, row.Label, url);
                row.RowStatusDetail = ex.Message;
            }
        }
        finally
        {
            if (rowTestCts.TryGetValue(row, out var active) && ReferenceEquals(active, cts))
            {
                rowTestCts.Remove(row);
                row.IsTesting = false;
            }
            cts.Dispose();
        }
    }

    /// <summary>One row's fetch outcome: null chat means the chat call failed and the row keeps its old list.</summary>
    internal readonly record struct RowCatalogs(ProviderRow Row, string RequestUrl, string RequestApiKey,
        IReadOnlyList<ModelListing>? Chat, IReadOnlyList<ModelListing>? Speech, IReadOnlyList<ModelListing>? Sound,
        string? PickedDefault);

    readonly record struct RowFailure(ProviderRow? Row, string RequestUrl, string RequestApiKey, string Message);

    bool IsMatchingRow(ProviderRow row, string requestUrl, string requestApiKey) =>
        Rows.Contains(row) &&
        string.Equals(Url(row), requestUrl, StringComparison.Ordinal) &&
        string.Equals(row.ApiKey?.Trim() ?? "", requestApiKey, StringComparison.Ordinal);

    /// <summary>Fetches and parses every configured row's catalogs, failures included; throws as the walk does.</summary>
    async Task<(List<RowFailure> failures, List<RowCatalogs> fetched)> FetchCatalogsAsync(CancellationToken ct)
    {
        var failures = new List<RowFailure>();
        var fetched = new List<RowCatalogs>();
        using var proxyHttp = owner.CreateProxyOverrideHttpClient(out var proxyError);
        if (proxyError is not null)
        {
            failures.Add(new RowFailure(null, "", "", proxyError));
            return (failures, fetched);
        }
        var probeHttp = proxyHttp ?? http;
        foreach (var row in Rows.ToList()) // a provider added mid-load must not break the walk
        {
            ct.ThrowIfCancellationRequested();
            if (!Rows.Contains(row)) continue;
            var url = Url(row);
            var apiKey = row.ApiKey?.Trim() ?? "";
            if (url.Length == 0)
            {
                fetched.Add(new RowCatalogs(row, url, apiKey, Array.Empty<ModelListing>(),
                    Array.Empty<ModelListing>(), Array.Empty<ModelListing>(), null));
                continue;
            }
            var result = await ProviderProbeService.ProbeAsync(
                probeHttp, owner.Service, url, apiKey, owner.BuildCustomHeaders(), includeAudio: true, ct);

            if (!IsMatchingRow(row, url, apiKey))
                continue;

            if (result.TimedOut)
                failures.Add(new RowFailure(row, url, apiKey, Loc.T("SettingsVM_Providers_TimedOutFailure", row.Label)));
            else if (!result.Succeeded && (result.ErrorStatus ?? result.ErrorDetail) is { } reason)
                failures.Add(new RowFailure(row, url, apiKey, Loc.T("SettingsVM_Providers_ErrorFailure", row.Label, reason)));

            string? pickedDefault = null;
            // a pasted link is enough: pick the preset's suggested model if present, else the first listed
            if (result.Chat is { Count: > 0 } catalog && string.IsNullOrWhiteSpace(row.Model))
                pickedDefault = PickDefaultModel(url, catalog);

            fetched.Add(new RowCatalogs(row, url, apiKey, result.Chat, result.Speech, result.Sound, pickedDefault));
        }
        return (failures, fetched);
    }

    /// <summary>Puts the fetched catalogs on the rows; returns the labels of the defaults picked for empty model fields.</summary>
    internal List<string> ApplyCatalogs(List<RowCatalogs> fetched)
    {
        var picked = new List<string>();
        foreach (var f in fetched)
        {
            if (!IsMatchingRow(f.Row, f.RequestUrl, f.RequestApiKey))
                continue;
            if (f.Chat is { } chat)
            {
                f.Row.ChatCatalog = chat;
                f.Row.RefreshPriceHint();
                Fill(f.Row.Models, chat.Select(m => m.Id));
                if (f.Speech is not null) f.Row.SpeechCatalog = f.Speech;
                if (f.Sound is not null) f.Row.SoundCatalog = f.Sound;
                if (f.PickedDefault is { Length: > 0 } id && string.IsNullOrWhiteSpace(f.Row.Model))
                {
                    f.Row.Model = id;
                    picked.Add(Label(f.Row.Label, f.Row.Model));
                }
            }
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
                CancelAllRowTests();
                // first run: an empty field is not a failed connection
                ModelStatusIsError = probe;
                ModelStatus = probe ? Loc.T("SettingsVM_Providers_EnterApiLinkFirst") : "";
                return;
            }
            CancelAllRowTests();
            ModelsLoading = true;
            ModelStatusIsError = false;
            ModelStatus = probe ? Loc.T("SettingsVM_Providers_Connecting") : Loc.T("SettingsVM_Providers_LoadingModels");
            foreach (var r in Rows)
            {
                r.RowStatus = "";
                r.RowStatusDetail = "";
            }

            var (failures, fetched) = await FetchCatalogsAsync(ct);
            var wasDirtyBeforeApply = owner.IsDirty;
            var picked = ApplyCatalogs(fetched);
            var activeFailures = failures
                .Where(f => f.Row is null || IsMatchingRow(f.Row, f.RequestUrl, f.RequestApiKey))
                .Select(f => f.Message)
                .ToList();
            var activeConfigured = Rows.Where(r => Url(r).Length > 0).ToList();

            if (activeConfigured.Count == 0 && activeFailures.Count == 0)
            {
                ModelStatusIsError = probe;
                ModelStatus = probe ? Loc.T("SettingsVM_Providers_EnterApiLinkFirst") : "";
            }
            else if (activeFailures.Count == 0)
            {
                ModelStatusIsError = false;
                if (activeConfigured.Count == 1 && Rows.Count == 1)
                {
                    var first = activeConfigured[0];
                    ModelStatus = first.Models.Count == 0
                        ? Loc.T(probe ? "SettingsVM_Providers_ConnectedNoModels" : "SettingsVM_Providers_LoadedNoModels")
                        : Loc.T(probe ? "SettingsVM_Providers_ConnectedCount" : "SettingsVM_Providers_LoadedCount", first.Models.Count);
                }
                else
                {
                    var counts = string.Join(", ", activeConfigured.Select(r => Loc.T("SettingsVM_Providers_ProviderModelCount", r.Label, r.Models.Count)));
                    ModelStatus = Loc.T(probe ? "SettingsVM_Providers_ConnectedMulti" : "SettingsVM_Providers_LoadedMulti", activeConfigured.Count, counts);
                }
            }
            else
            {
                ModelStatusIsError = true;
                ModelStatus = probe
                    ? Loc.T("SettingsVM_Providers_ConnectionFailed", string.Join(" ", activeFailures))
                    : Loc.T("SettingsVM_Providers_ModelListUnavailable");
            }
            if (picked.Count > 0) ModelStatus += " " + Loc.T("SettingsVM_Providers_UsingPicked", string.Join(", ", picked));

            NotifyCatalogState();
            owner.OnCatalogsLoaded(preserveCleanBaseline: !probe && !wasDirtyBeforeApply); // rebuilds the slot pickers, prices and efforts from the fresh listings
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            ModelStatusIsError = true;
            ModelStatus = probe
                ? Loc.T("SettingsVM_Providers_ConnectionFailedTimedOut")
                : Loc.T("SettingsVM_Providers_ModelListUnavailable");
        }
        catch (Exception ex)
        {
            // the silent auto-load must not shout a raw provider error at a first-run user
            ModelStatusIsError = true;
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
}
