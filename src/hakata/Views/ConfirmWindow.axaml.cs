using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.Infrastructure;

namespace Hakata.Views;

/// <summary>A yes/no modal: resolves true only when the confirm button is clicked; Cancel, Esc
/// and the window X resolve false.</summary>
public partial class ConfirmWindow : Window
{
    internal readonly TaskCompletionSource<bool?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConfirmWindow() : this("", "", Loc.T("Common_Confirm"), isDanger: false) { }

    ConfirmWindow(string title, string message, string okText, bool isDanger)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        OkButton.Content = okText;
        if (isDanger)
        {
            OkButton.Classes.Remove("dialogPrimary");
            OkButton.Classes.Add("dialogDanger");
            OkButton.IsDefault = false;
            CancelButton.IsDefault = true;
            Opened += (_, _) => CancelButton.Focus();
        }
    }

    void OnOk(object? sender, RoutedEventArgs e)
    {
        completion.TrySetResult(true);
        Close();
    }

    void OnCancel(object? sender, RoutedEventArgs e) => ModalUi.Cancel(this, completion);

    /// <summary>Asks a yes/no question; true only when the user confirms.</summary>
    public static async Task<bool> AskAsync(Window? owner, string title, string message, string? okText = null, bool isDanger = false)
    {
        var window = new ConfirmWindow(title, message, okText ?? Loc.T("Common_Confirm"), isDanger)
        {
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        return await ModalUi.ShowModal(window, window.completion, owner) == true;
    }
}
