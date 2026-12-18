using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hakata.ViewModels;

/// <summary>One hand-entered optional model id, edited in its own box on a provider card or onboarding step.</summary>
public sealed partial class ExtraModelRow : ObservableObject
{
    readonly Action? onEdited;
    readonly Action<ExtraModelRow> onRemove;

    public ExtraModelRow(
        string? id,
        ObservableCollection<string> models,
        Action<ExtraModelRow> onRemove,
        Action? onEdited = null)
    {
        this.id = id;
        Models = models;
        this.onRemove = onRemove;
        this.onEdited = onEdited;
    }

    [ObservableProperty] private string? id;

    /// <summary>The catalog the box completes against: the provider's /models ids.</summary>
    public ObservableCollection<string> Models { get; }

    partial void OnIdChanged(string? value) => onEdited?.Invoke();

    [RelayCommand]
    void Remove() => onRemove(this);
}
