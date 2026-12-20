using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>The header model switcher: temporarily override the provider and model for the current Main Window
/// session without mutating tier settings in Settings. Clicking any quality tier clears the override.</summary>
public sealed partial class ModelMenuViewModel : Observable
{
    readonly SettingsService settingsService;
    readonly Func<QualityTier> tier;
    readonly Action<string> setStatus;
    readonly Action refreshHeaderLabel;
    ProviderRoute? sessionOverride;

    public ModelMenuViewModel(SettingsService settingsService, Func<QualityTier> tier,
        Action<string> setStatus, Action refreshHeaderLabel)
    {
        this.settingsService = settingsService;
        this.tier = tier;
        this.setStatus = setStatus;
        this.refreshHeaderLabel = refreshHeaderLabel;

        Loc.SubscribeWeak(this, static vm =>
        {
            if (vm.ModelMenuTitle.Length > 0)
                _ = vm.LoadModelMenuAsync();
        });
    }

    public bool HasOverride => sessionOverride is not null;

    /// <summary>The active translation route for the main window: the session override if picked, else the active tier route.</summary>
    public ProviderRoute ActiveRoute => sessionOverride ?? settingsService.Settings.Route(tier());

    /// <summary>One row of the header model menu across all configured providers.</summary>
    public ObservableCollection<ModelChoice> ModelChoices { get; } = [];

    [ObservableProperty] private string modelMenuTitle = "";
    [ObservableProperty] private string modelMenuStatus = "";
    public bool HasModelMenuStatus => ModelMenuStatus.Length > 0;
    partial void OnModelMenuStatusChanged(string value) => OnPropertyChanged(nameof(HasModelMenuStatus));

    /// <summary>Rebuilds the model menu from all configured providers and their models without network calls.</summary>
    public Task LoadModelMenuAsync()
    {
        if (!settingsService.Settings.HasProvider)
        {
            // the menu then offers only its Settings row
            ModelMenuTitle = Loc.T("VM_ModelMenu_TitleEmpty");
            ModelMenuStatus = Loc.T("VM_ModelMenu_NoProvider");
            ModelChoices.Clear();
            return Task.CompletedTask;
        }
        ModelMenuTitle = Loc.T("Quick_ModelMenuTitle");
        ModelMenuStatus = "";
        FillModelChoices();
        return Task.CompletedTask;
    }

    void FillModelChoices()
    {
        var settings = settingsService.Settings;
        var active = ActiveRoute;
        var multipleProviders = settings.Providers.Count > 1;
        var seen = new HashSet<(string Provider, string Model)>(
            EqualityComparer<(string, string)>.Create(
                (a, b) => ProviderConfig.SameName(a.Item1, b.Item1) && ProviderConfig.SameName(a.Item2, b.Item2),
                x => HashCode.Combine(
                    StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item1 ?? ""),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item2 ?? ""))));

        ModelChoices.Clear();

        void AddIfValid(string? providerName, string? modelId)
        {
            var provider = providerName?.Trim() ?? "";
            var model = modelId?.Trim() ?? "";
            if (model.Length == 0) return;
            if (!seen.Add((provider, model))) return;
            var label = multipleProviders && provider.Length > 0 ? $"{provider} · {model}" : model;
            var isCurrent = ProviderConfig.SameName(provider, active.Provider) &&
                            ProviderConfig.SameName(model, active.Model);
            ModelChoices.Add(new ModelChoice(provider, model, label, isCurrent));
        }

        foreach (var p in settings.Providers)
        {
            if (string.IsNullOrWhiteSpace(p.BaseUrl)) continue;
            var name = p.Name?.Trim() ?? "";
            AddIfValid(name, p.Model);
            foreach (var extra in ProviderRow.ParseIds(p.ExtraModels))
                AddIfValid(name, extra);
        }

        // Also include any configured tier or active models not listed in ExtraModels.
        void AddRouteIfConfigured(ProviderRoute route)
        {
            if (!string.IsNullOrWhiteSpace(route.BaseUrl))
                AddIfValid(route.Provider, route.Model);
        }

        AddRouteIfConfigured(settings.Route(QualityTier.Basic));
        AddRouteIfConfigured(settings.Route(QualityTier.Standard));
        AddRouteIfConfigured(settings.Route(QualityTier.Best));
        AddRouteIfConfigured(active);
    }

    /// <summary>Temporarily overrides the provider and model for the current session without modifying saved tier settings.</summary>
    public void PickModel(ModelChoice? choice)
    {
        if (choice is null) return;
        var active = ActiveRoute;
        var sameModel = ProviderConfig.SameName(choice.Provider, active.Provider) &&
            string.Equals(choice.Id, active.Model, StringComparison.OrdinalIgnoreCase);
        sessionOverride = settingsService.Settings.RouteFor(choice.Provider, choice.Id, sameModel ? active.Effort : null);
        setStatus(choice.Label);
        refreshHeaderLabel();
        FillModelChoices();
    }

    /// <summary>Convenience overload picking a model id on the active route's provider (empty = provider default).</summary>
    public void PickModel(string? id)
    {
        var active = ActiveRoute;
        var provider = active.Provider;
        var picked = id?.Trim() ?? "";
        var resolvedModel = picked.Length > 0 ? picked : (settingsService.Settings.Connection(provider).Model?.Trim() ?? "");
        if (resolvedModel.Length == 0) return;
        var label = settingsService.Settings.Providers.Count > 1 && provider.Length > 0
            ? $"{provider} · {resolvedModel}"
            : resolvedModel;
        PickModel(new ModelChoice(provider, resolvedModel, label, false));
    }

    /// <summary>Clears any active session model override (e.g. when the user clicks a quality tier pill).</summary>
    public bool ClearOverride()
    {
        if (sessionOverride is null) return false;
        sessionOverride = null;
        FillModelChoices();
        return true;
    }

    /// <summary>Refreshes a session override and model choices after Settings are saved, dropping overrides whose provider was removed or has no BaseUrl.</summary>
    public void ReconcileAfterSettingsSaved()
    {
        var settings = settingsService.Settings;
        if (sessionOverride is { } current)
        {
            var stillExists = settings.Providers.Any(p =>
                ProviderConfig.SameName(p.Name, current.Provider) &&
                !string.IsNullOrWhiteSpace(p.BaseUrl));
            sessionOverride = stillExists
                ? settings.RouteFor(current.Provider, current.Model, current.Effort)
                : null;
        }
        if (ModelMenuTitle.Length > 0)
            _ = LoadModelMenuAsync();
    }
}
