using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// Token usage of the last run and the per-million prices that turn it into a cost.
/// Prices live in the main window, next to the cost they produce, not in the settings dialog.
/// </summary>
public sealed partial class UsageViewModel : Observable, IDisposable
{
    readonly SettingsService settingsService;
    readonly IModelCatalog provider;
    readonly AppSettings settings;
    readonly Func<ProviderRoute>? activeRoute;
    /// <summary>The run on screen, when new prices may change its cost, and the route and prices it was counted by.</summary>
    TokenUsage? lastUsage;
    ProviderRoute lastRoute = new("", "", "", "", "");
    (double Input, double Output) lastPrices;
    CancellationTokenSource? autoPriceCts;
    bool disposed;

    ProviderRoute CurrentRoute => activeRoute?.Invoke() ?? settings.Route(settings.Tier);

    public UsageViewModel(SettingsService settingsService, IModelCatalog provider, Func<ProviderRoute>? activeRoute = null)
    {
        this.settingsService = settingsService;
        this.provider = provider;
        this.activeRoute = activeRoute;
        settings = settingsService.Settings;
        // the three price writers can no longer each forget to notify
        settingsService.PricesChanged += OnPricesChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;

        // OpenRouter-style providers publish per-model prices on /models; fill an untouched pair once, quietly.
        TryAutoPriceCurrentRoute();
    }

    // the settings service outlives a profile swap's view model; an undisposed subscription would leak it
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Cts.CancelAndDispose(ref autoPriceCts);
        settingsService.PricesChanged -= OnPricesChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    void OnLanguageChanged() => OnPropertyChanged(nameof(PricingLinkText));

    [ObservableProperty] private string usageLabel = "";

    public bool HasUsage => UsageLabel.Length > 0;
    public bool NoUsage => !HasUsage;

    partial void OnUsageLabelChanged(string value)
    {
        OnPropertyChanged(nameof(HasUsage));
        OnPropertyChanged(nameof(NoUsage));
    }

    public decimal? InputPrice
    {
        get => (decimal)settings.PricesFor(CurrentRoute).Input;
        set
        {
            var route = CurrentRoute;
            var (_, output) = settings.PricesFor(route);
            var sanitized = SettingsNormalizer.SanitizePrice((double)(value ?? 0m));
            settingsService.TrySetPrices(route, sanitized, output);
            if (value is null || value < 0m || (double)value.Value != sanitized)
                OnPropertyChanged();
        }
    }

    public decimal? OutputPrice
    {
        get => (decimal)settings.PricesFor(CurrentRoute).Output;
        set
        {
            var route = CurrentRoute;
            var (input, _) = settings.PricesFor(route);
            var sanitized = SettingsNormalizer.SanitizePrice((double)(value ?? 0m));
            settingsService.TrySetPrices(route, input, sanitized);
            if (value is null || value < 0m || (double)value.Value != sanitized)
                OnPropertyChanged();
        }
    }

    public void SetUsage(TokenUsage usage, ProviderRoute? route = null)
    {
        RememberRun(usage, route);
        UsageLabel = usage.Label(lastRoute);
    }

    /// <summary>A live translation completion: keeps the token usage so editing prices in the flyout reprices it immediately.</summary>
    public void SetUsage(HistoryEntry entry, TokenUsage liveUsage, ProviderRoute? route = null)
    {
        RememberRun(liveUsage.ReportedCost is null ? entry.Usage : null, route); // no price list changes the provider's own bill
        UsageLabel = entry.UsageLabel;
    }

    void RememberRun(TokenUsage? usage, ProviderRoute? route)
    {
        lastUsage = usage;
        lastRoute = route ?? CurrentRoute;
        lastPrices = (lastRoute.InputPricePerMTok, lastRoute.OutputPricePerMTok);
    }

    /// <summary>A restored entry renders with the prices frozen on it, not the live ones.</summary>
    public void SetUsage(HistoryEntry entry)
    {
        lastUsage = null;
        UsageLabel = entry.UsageLabel;
    }

    /// <summary>Updates the footer after background tokens or speech costs land on the active entry,
    /// preserving live repricing when the entry belongs to a live run.</summary>
    public void UpdateEntryUsage(HistoryEntry entry)
    {
        if (lastUsage is not null)
            lastUsage = entry.Usage;
        UsageLabel = entry.UsageLabel;
    }

    public string ActiveRouteLabel
    {
        get
        {
            if (!settings.HasProvider) return "";
            var route = CurrentRoute;
            if (string.IsNullOrWhiteSpace(route.Model)) return route.Provider ?? "";
            return string.IsNullOrWhiteSpace(route.Provider)
                ? route.Model
                : $"{route.Provider} · {route.Model}";
        }
    }

    public bool HasActiveRouteLabel => ActiveRouteLabel.Length > 0;

    public string? PricingUrl
    {
        get
        {
            var route = CurrentRoute;
            if (SecretGuard.IsLocalEndpoint(route.BaseUrl)) return null;
            return ProviderPresetCatalog.FindByBaseUrl(route.BaseUrl)?.PricingUrl;
        }
    }

    public bool HasPricingUrl => !string.IsNullOrEmpty(PricingUrl);
    public string PricingLinkText => Loc.T("Settings_Providers_PricingLink");

    [RelayCommand]
    void OpenPricingPage() => LinkGuard.OpenExternal(PricingUrl);

    /// <summary>Refreshes footer price bindings after the active tier or model changes, and auto-prices
    /// an unconfigured non-local route when the provider publishes a catalog price.</summary>
    public void RefreshForRoute()
    {
        OnPropertyChanged(nameof(InputPrice));
        OnPropertyChanged(nameof(OutputPrice));
        OnPropertyChanged(nameof(ActiveRouteLabel));
        OnPropertyChanged(nameof(HasActiveRouteLabel));
        OnPropertyChanged(nameof(PricingUrl));
        OnPropertyChanged(nameof(HasPricingUrl));
        OnPropertyChanged(nameof(PricingLinkText));
        RepriceLastRun();
        TryAutoPriceCurrentRoute();
    }

    void OnPricesChanged()
    {
        OnPropertyChanged(nameof(InputPrice));
        OnPropertyChanged(nameof(OutputPrice));
        RepriceLastRun();
    }

    /// <summary>A new run (or a cleared window) owns no usage yet.</summary>
    public void Reset()
    {
        lastUsage = null;
        UsageLabel = "";
    }

    /// <summary>Follows only the prices of the model that made the run, not the choice of another model.</summary>
    void RepriceLastRun()
    {
        if (lastUsage is not { } usage) return;
        var prices = settings.PricesFor(lastRoute);
        if (prices == lastPrices) return;
        lastPrices = prices;
        UsageLabel = usage.Label(prices.Input, prices.Output);
    }

    void TryAutoPriceCurrentRoute()
    {
        if (disposed || !settings.HasProvider) return;
        var route = CurrentRoute;
        if (SecretGuard.IsLocalEndpoint(route.BaseUrl)) return;
        var (input, output) = settings.PricesFor(route);
        if (settings.HasExplicitPrice(route) || input > 0 || output > 0) return;
        Cts.CancelAndDispose(ref autoPriceCts);
        var cts = new CancellationTokenSource();
        autoPriceCts = cts;
        _ = AutoPriceAsync(route, cts.Token);
    }

    async Task AutoPriceAsync(ProviderRoute route, CancellationToken ct)
    {
        try
        {
            var catalog = await provider.ListModelCatalogAsync(route, ct);
            if (disposed || ct.IsCancellationRequested) return;
            if (CatalogApi.PublishedPriceFor(catalog, route.Model) is not { } price) return;
            settingsService.SetPrices(route, price.Input, price.Output, onlyIfUntouched: true); // the user typed meanwhile wins
        }
        catch
        {
            // pricing is cosmetic; a failed fetch just leaves it manual
        }
    }
}
