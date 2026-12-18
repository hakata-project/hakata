using System;
using Avalonia.Data;
using Avalonia.Markup.Xaml;

namespace Hakata.Infrastructure;

/// <summary>
/// XAML markup extension that binds a text property to <see cref="Loc.Instance"/> by key,
/// updating live when the active UI language changes (compatible with <c>x:CompileBindings="True"</c>).
/// </summary>
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }

    public TrExtension(string key)
    {
        Key = key;
    }

    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding($"[{Key}]")
        {
            Source = Loc.Instance,
            Mode = BindingMode.OneWay,
        };
}
