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

    public ProviderRow(ProvidersViewModel owner, ProviderConfig config)
    {
        this.owner = owner;
        name = config.Name;
        baseUrl = config.BaseUrl;
        apiKey = config.ApiKey;
        model = config.Model;
        modelPrices = ClonePrices(config.ModelPrices);
        foreach (var id in config.ExtraModels ?? []) ExtraModels.Add(new ExtraModelRow(this, id));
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
    [ObservableProperty] private bool rowStatusOk;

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

    public MaterialIconKind ProviderIcon
    {
        get
        {
            var url = BaseUrl?.Trim() ?? "";
            var n = Name?.Trim() ?? "";
            if (url.Contains("openai.com", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("openai", StringComparison.OrdinalIgnoreCase))
                return MaterialIconKind.CreationOutline;
            if (url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("openrouter", StringComparison.OrdinalIgnoreCase))
                return MaterialIconKind.Routes;
            if (url.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                return MaterialIconKind.AutoAwesome;
            if (url.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
                return MaterialIconKind.CompassOutline;
            if (IsLocalEndpoint || n.Contains("ollama", StringComparison.OrdinalIgnoreCase))
                return MaterialIconKind.Laptop;
            return MaterialIconKind.CloudOutline;
        }
    }

    public string HostSummary
    {
        get
        {
            var url = BaseUrl?.Trim() ?? "";
            if (url.Length == 0) return Loc.T("Settings_Providers_NotConfigured");
            var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : url;
            var m = Model?.Trim() ?? "";
            return m.Length > 0 ? $"{host} · {m}" : host;
        }
    }

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandIcon));
    partial void OnRowStatusChanged(string value) => Notify(nameof(HasRowStatus), nameof(RowStatusFailed));
    partial void OnRowStatusOkChanged(bool value) => OnPropertyChanged(nameof(RowStatusFailed));

    internal void RefreshPrimary() => OnPropertyChanged(nameof(IsPrimary));

    /// <summary>What this provider's /models listing answered; the pickers offer these ids.</summary>
    public BatchObservableCollection<string> Models { get; } = [];

    /// <summary>One hand-entered optional model id, edited in its own box on the provider card.</summary>
    public sealed partial class ExtraModelRow : Observable
    {
        readonly ProviderRow owner;

        public ExtraModelRow(ProviderRow owner, string? id)
        {
            this.owner = owner;
            this.id = id;
        }

        [ObservableProperty] private string? id;

        /// <summary>The catalog the box completes against: this provider's /models ids.</summary>
        public BatchObservableCollection<string> Models => owner.Models;

        partial void OnIdChanged(string? value) => owner.OnExtraModelEdited();

        [RelayCommand]
        void Remove() => owner.RemoveExtraModel(this);
    }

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

    // the mask is one switch for the whole list, but a row can only see its own data context
    public bool KeyRevealed => owner.KeyRevealed;
    public string KeyToggleText => owner.KeyToggleText;
    public MaterialIconKind KeyIcon => owner.KeyIcon;
    public IRelayCommand ToggleKeyCommand => owner.ToggleKeyCommand;

    /// <summary>Called by the list when the reveal switch flips, so every row's mask follows it.</summary>
    internal void RaiseKeyVisibility() =>
        Notify(nameof(KeyRevealed), nameof(KeyToggleText), nameof(KeyIcon));

    /// <summary>Refreshes localized display labels when the active UI language changes.</summary>
    internal void RefreshLocalized() =>
        Notify(nameof(ExtraModelsHeader), nameof(Label), nameof(KeyToggleText), nameof(HttpWarn),
            nameof(HostSummary), nameof(ModelCountBadge), nameof(KeyPlaceholder));

    /// <summary>A key travels as a bearer header, so an http endpoint sends it unencrypted.</summary>
    public string HttpWarn =>
        BaseUrl?.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true
            ? Loc.T("SettingsVM_ProviderRow_HttpWarn") : "";

    public ProviderConfig ToConfig() => new()
    {
        Name = Name?.Trim() ?? "",
        BaseUrl = BaseUrl?.Trim() ?? "",
        ApiKey = ApiKey?.Trim() ?? "",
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
        owner.RenameProvider(this, oldValue, newValue);
        Notify(nameof(Label), nameof(ProviderIcon));
    }

    partial void OnBaseUrlChanged(string? value)
    {
        owner.ProviderConnectionChanged();
        RowStatus = "";
        RowStatusDetail = "";
        Notify(nameof(HttpWarn), nameof(IsLocalEndpoint), nameof(ProviderIcon), nameof(HostSummary), nameof(KeyPlaceholder));
    }

    partial void OnApiKeyChanged(string? value)
    {
        owner.ProviderConnectionChanged();
        RowStatus = "";
        RowStatusDetail = "";
    }

    partial void OnModelChanged(string? value)
    {
        owner.ProviderModelChanged();
        OnPropertyChanged(nameof(HostSummary));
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
    void AddExtraModel() => ExtraModels.Add(new ExtraModelRow(this, ""));

    [RelayCommand]
    void Remove() => owner.RemoveProvider(this);
}
