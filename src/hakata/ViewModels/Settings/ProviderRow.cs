using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// One provider, edited in place. A rename carries the slots that named the old name along, so a tier
/// never silently falls back to another provider.
/// </summary>
public sealed partial class ProviderRow : Observable
{
    readonly ProvidersViewModel owner;
    readonly Dictionary<string, ModelPrice> modelPrices;
    readonly HashSet<string> initialExplicitPriceKeys;
    readonly ProviderConfig original;
    string lastNonEmptyName;

    public ProviderRow(ProvidersViewModel owner, ProviderConfig config)
    {
        this.owner = owner;
        name = config.Name;
        lastNonEmptyName = config.Name?.Trim() ?? "";
        baseUrl = config.BaseUrl;
        apiKey = config.ApiKey;
        original = config;
        model = config.Model;
        modelPrices = ClonePrices(config.ModelPrices);
        initialExplicitPriceKeys = new HashSet<string>(modelPrices.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var id in config.ExtraModels ?? [])
            ExtraModels.Add(new ExtraModelRow(id, Models, RemoveExtraModel, OnExtraModelEdited));
        extraModelsExpanded = ExtraModels.Count > 0;
        // after the seeding loop, so construction itself fires nothing
        Models.CollectionChanged += (_, _) =>
        {
            allChatIds = null; // a refilled listing invalidates the cache
            Notify(nameof(ModelCountBadge), nameof(HasModelCountBadge));
        };
        ExtraModels.CollectionChanged += (_, _) =>
        {
            allChatIds = null;
            OnPropertyChanged(nameof(ExtraModelsHeader));
            owner.OnExtraModelsChanged();
        };
    }

    [ObservableProperty] private string? name;
    [ObservableProperty] private string? baseUrl;
    [ObservableProperty] private string? apiKey;

    /// <summary>This provider's default model: what a slot naming it and no model sends.</summary>
    [ObservableProperty] private string? model;
    [ObservableProperty] private bool extraModelsExpanded;
    [ObservableProperty] private bool isExpanded = true;
    [ObservableProperty] private bool isTesting;
    [ObservableProperty] private string rowStatus = "";
    [ObservableProperty] private string rowStatusDetail = "";
    [ObservableProperty] private bool keyRevealed;

    public MaterialIconKind ExpandIcon => IsExpanded ? MaterialIconKind.ChevronUp : MaterialIconKind.ChevronDown;
    public bool IsPrimary => owner.Rows.Count > 0 && ReferenceEquals(owner.Rows[0], this);
    public bool IsLocalEndpoint => SecretGuard.IsLocalEndpoint(BaseUrl);
    public bool HasModelCountBadge => Models.Count > 0;
    public string ModelCountBadge => Models.Count > 0 ? Loc.T("Settings_Providers_ModelsBadge", Models.Count) : "";
    public bool HasRowStatus => !string.IsNullOrEmpty(RowStatus);
    public bool RowStatusFailed => HasRowStatus && !RowStatusOk;

    public string KeyPlaceholder => IsLocalEndpoint
        ? Loc.T("Onboarding_Provider_KeyPlaceholderLocal")
        : Loc.T("Onboarding_Provider_KeyPlaceholderCloud");

    public MaterialIconKind ProviderIcon => ProviderPresetCatalog.IconFor(Name, BaseUrl);

    public string HostSummary
    {
        get
        {
            var url = BaseUrl?.Trim() ?? "";
            if (url.Length == 0) return Loc.T("Settings_Providers_NotConfigured");
            var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : url;
            return ProviderPresetCatalog.FormatLabel(host, Model);
        }
    }

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandIcon));
    partial void OnRowStatusChanged(string value) => Notify(nameof(HasRowStatus), nameof(RowStatusFailed));
    partial void OnRowStatusOkChanged(bool value) => OnPropertyChanged(nameof(RowStatusFailed));

    internal void RefreshPrimary() => OnPropertyChanged(nameof(IsPrimary));

    /// <summary>What this provider's /models listing answered; the pickers offer these ids.</summary>
    public BatchObservableCollection<string> Models { get; } = [];

    /// <summary>The hand-entered optional models: the pickers offer them even when /models doesn't list them.</summary>
    public ObservableCollection<ExtraModelRow> ExtraModels { get; } = [];

    public bool HasExtraModels => ExtraModels.Count > 0;
    public string ExtraModelsHeader => ExtraModels.Count == 0
        ? Loc.T("SettingsVM_ProviderRow_AdditionalModels")
        : Loc.T("SettingsVM_ProviderRow_AdditionalModelsCount", ExtraModels.Count);

    IReadOnlyList<string>? allChatIds;

    /// <summary>Every id the pickers may offer for this provider: the /models listing first, then the extras.
    /// Cached: the pickers read this per id while rebuilding on every keystroke in an extra-model box,
    /// so recomputing it per access made typing lag on large catalogs.</summary>
    public IReadOnlyList<string> AllChatIds => allChatIds ??= BuildAllChatIds();

    IReadOnlyList<string> BuildAllChatIds() =>
        ParseIds(Models.Concat(ExtraModels.Select(r => r.Id)));

    /// <summary>Trims, drops empties and dedupes the given ids, keeping order.</summary>
    internal static List<string> ParseIds(IEnumerable<string?>? ids)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var raw in ids ?? [])
        {
            var id = raw?.Trim() ?? "";
            if (id.Length > 0 && seen.Add(id)) list.Add(id);
        }
        return list;
    }

    // the listings behind the pickers: the ids come from Models, the efforts and prices from here.
    // They stay per provider on purpose: two providers can publish the same model id and disagree.
    public IReadOnlyList<ModelListing> ChatCatalog { get; set; } = [];
    public IReadOnlyList<ModelListing> SpeechCatalog { get; set; } = [];
    public IReadOnlyList<ModelListing> SoundCatalog { get; set; } = [];

    /// <summary>The name as the dialog and the stored slots spell it.</summary>
    public string Label => (Name?.Trim() ?? "") is { Length: > 0 } name ? name : Loc.T("SettingsVM_ProviderRow_UnnamedProvider");

    [ObservableProperty] private bool rowStatusOk;
    public string KeyToggleText => KeyRevealed ? Loc.T("SettingsVM_Providers_Hide") : Loc.T("SettingsVM_Providers_Show");
    public MaterialIconKind KeyIcon => KeyRevealed ? MaterialIconKind.VisibilityOff : MaterialIconKind.Visibility;

    [RelayCommand]
    void ToggleKey() => KeyRevealed = !KeyRevealed;

    partial void OnKeyRevealedChanged(bool value) =>
        Notify(nameof(KeyToggleText), nameof(KeyIcon));

    string ModelKey => Model?.Trim() ?? "";

    internal bool CatalogPublishesPrices =>
        ChatCatalog.Any(m => m.PromptPerMTok is > 0 && m.CompletionPerMTok is > 0);

    internal bool HasManualPriceFor(string? modelId) =>
        modelPrices.TryGetValue(modelId?.Trim() ?? "", out var price) && (price.Input > 0 || price.Output > 0);

    bool HasManualPrice => HasManualPriceFor(ModelKey);

    internal IReadOnlyList<(string ModelKey, double Input, double Output)> PriceSnapshot() =>
        modelPrices
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (kv.Key.ToLowerInvariant(), kv.Value.Input, kv.Value.Output))
            .ToList();

    internal void CommitPriceBaseline()
    {
        initialExplicitPriceKeys.Clear();
        foreach (var key in modelPrices.Keys)
            initialExplicitPriceKeys.Add(key);
    }

    (double Input, double Output) CurrentPrice()
    {
        if (modelPrices.TryGetValue(ModelKey, out var manual))
            return (manual.Input, manual.Output);
        if (CatalogApi.PublishedPriceFor(ChatCatalog, ModelKey) is { } published)
            return published;
        return (0, 0);
    }

    void ApplyManualPrice(double nextInput, double nextOutput, string changedProperty)
    {
        var key = ModelKey;
        var published = CatalogApi.PublishedPriceFor(ChatCatalog, key);
        var matchesUnoverriddenDefault = published is { } pub
            ? Math.Abs(nextInput - pub.Input) < 1e-9 && Math.Abs(nextOutput - pub.Output) < 1e-9
            : nextInput == 0 && nextOutput == 0;

        if (!initialExplicitPriceKeys.Contains(key) && matchesUnoverriddenDefault)
            modelPrices.Remove(key);
        else
            modelPrices[key] = new ModelPrice { Input = nextInput, Output = nextOutput };

        Notify(changedProperty, nameof(PriceHint), nameof(HasPriceHint));
        owner.OnPriceChanged();
    }

    public decimal? InputPrice
    {
        get => (decimal)CurrentPrice().Input;
        set
        {
            var next = Math.Max(0, (double)(value ?? 0m));
            var (currentInput, currentOutput) = CurrentPrice();
            if (Math.Abs(next - currentInput) < 1e-9) return;
            ApplyManualPrice(next, currentOutput, nameof(InputPrice));
        }
    }

    public decimal? OutputPrice
    {
        get => (decimal)CurrentPrice().Output;
        set
        {
            var next = Math.Max(0, (double)(value ?? 0m));
            var (currentInput, currentOutput) = CurrentPrice();
            if (Math.Abs(next - currentOutput) < 1e-9) return;
            ApplyManualPrice(currentInput, next, nameof(OutputPrice));
        }
    }

    /// <summary>Explains why cost stays hidden when a cloud provider's /models response carries no prices.</summary>
    public string PriceHint
    {
        get
        {
            if (IsLocalEndpoint || ChatCatalog.Count == 0 || HasManualPrice || CatalogPublishesPrices) return "";
            return Loc.T("SettingsVM_Slots_NoPublishedPrices", Label);
        }
    }

    public bool HasPriceHint => PriceHint.Length > 0;
    public string? PricingUrl => IsLocalEndpoint ? null : ProviderPresetCatalog.FindByBaseUrl(BaseUrl)?.PricingUrl;
    public bool HasPricingUrl => !string.IsNullOrEmpty(PricingUrl);
    public string PricingLinkText => Loc.T("Settings_Providers_PricingLink");

    internal void RefreshPriceHint() =>
        Notify(nameof(InputPrice), nameof(OutputPrice), nameof(PriceHint), nameof(HasPriceHint),
            nameof(PricingUrl), nameof(HasPricingUrl));

    /// <summary>Refreshes localized display labels when the active UI language changes.</summary>
    internal void RefreshLocalized() =>
        Notify(nameof(ExtraModelsHeader), nameof(Label), nameof(KeyToggleText), nameof(HttpWarn),
            nameof(HostSummary), nameof(ModelCountBadge), nameof(KeyPlaceholder),
            nameof(PriceHint), nameof(HasPriceHint), nameof(PricingUrl), nameof(HasPricingUrl),
            nameof(PricingLinkText));

    /// <summary>A key travels as a bearer header, so an http endpoint sends it unencrypted (except loopback).</summary>
    public string HttpWarn =>
        BaseUrl?.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true &&
        !SecretGuard.IsLocalEndpoint(BaseUrl)
            ? Loc.T("SettingsVM_ProviderRow_HttpWarn") : "";

    public ProviderConfig ToConfig() => new()
    {
        Name = Name?.Trim() ?? "",
        BaseUrl = BaseUrl?.Trim() ?? "",
        ApiKey = ApiKey?.Trim() ?? "",
        UnreadableKey = original.UnreadableKeyFor(BaseUrl ?? ""),
        Model = Model?.Trim() ?? "",
        ExtraModels = ParseIds(ExtraModels.Select(r => r.Id)),
        ModelPrices = ClonePrices(modelPrices),
    };

    static Dictionary<string, ModelPrice> ClonePrices(Dictionary<string, ModelPrice>? source)
    {
        var copy = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        if (source is null) return copy;
        foreach (var (key, value) in source)
        {
            if (value is null) continue;
            copy[key?.Trim() ?? ""] = new ModelPrice { Input = value.Input, Output = value.Output };
        }
        return copy;
    }

    partial void OnNameChanged(string? oldValue, string? newValue)
    {
        var trimmedNew = newValue?.Trim() ?? "";
        // Remember the last non-empty unique name across edits so select-all + Backspace or
        // transiently passing through another provider's name never hijacks its slots.
        var from = !string.IsNullOrWhiteSpace(lastNonEmptyName)
            ? lastNonEmptyName
            : (oldValue?.Trim() ?? "");
        if (trimmedNew.Length > 0 && !owner.HasOtherRowWithName(this, trimmedNew))
        {
            lastNonEmptyName = trimmedNew;
            owner.RenameProvider(this, from, trimmedNew);
        }
        else
        {
            owner.RenameProvider(this, from, "");
        }
        Notify(nameof(Label), nameof(ProviderIcon), nameof(PriceHint), nameof(HasPriceHint), nameof(PricingUrl), nameof(HasPricingUrl));
    }

    partial void OnBaseUrlChanged(string? value)
    {
        owner.CancelRowTest(this);
        owner.ProviderConnectionChanged();
        RowStatus = "";
        RowStatusDetail = "";
        Notify(nameof(HttpWarn), nameof(IsLocalEndpoint), nameof(ProviderIcon), nameof(HostSummary),
            nameof(KeyPlaceholder), nameof(PriceHint), nameof(HasPriceHint), nameof(PricingUrl), nameof(HasPricingUrl));
    }

    partial void OnApiKeyChanged(string? value)
    {
        owner.CancelRowTest(this);
        owner.ProviderConnectionChanged();
        RowStatus = "";
        RowStatusDetail = "";
    }

    partial void OnModelChanged(string? value)
    {
        owner.ProviderModelChanged();
        Notify(nameof(HostSummary), nameof(InputPrice), nameof(OutputPrice), nameof(PriceHint), nameof(HasPriceHint));
    }

    // extras only widen the pickers: not a connection change, so no reload of the listings.
    // An Id edit is not a collection change, so it invalidates and notifies here; add/remove of a
    // row is covered by the ExtraModels.CollectionChanged subscription in the ctor.
    internal void OnExtraModelEdited()
    {
        allChatIds = null;
        owner.OnExtraModelsChanged();
    }

    internal void RemoveExtraModel(ExtraModelRow row) => ExtraModels.Remove(row);

    [RelayCommand]
    void ToggleExpanded() => IsExpanded = !IsExpanded;

    [RelayCommand]
    void TestRow() => owner.TestSingleRow(this);

    [RelayCommand]
    void AddExtraModel() => ExtraModels.Add(new ExtraModelRow("", Models, RemoveExtraModel, OnExtraModelEdited));

    [RelayCommand]
    void OpenPricingPage() => LinkGuard.OpenExternal(PricingUrl);

    [RelayCommand]
    void Remove() => owner.RemoveProvider(this);
}
