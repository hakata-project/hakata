using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Hakata.Views.Settings;

public partial class ProvidersPage : UserControl
{
    public ProvidersPage()
    {
        InitializeComponent();
    }

    /// <summary>The Base URL field of the first provider row, through the item container the list built for it.</summary>
    public TextBox? FirstProviderField() =>
        ProviderList.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Name == "BaseUrlBox")
        ?? ProviderList.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
}
