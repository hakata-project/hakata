using System;
using Avalonia.Controls;
using Hakata.Views;

namespace Hakata.Infrastructure;

/// <summary>
/// Safe Wayland window-activation helper. Respects Wayland's same-connection constraint: never
/// attempts cross-connection <c>xdg_activation_v1</c> on a separate socket; propagates
/// <c>XDG_ACTIVATION_TOKEN</c> cleanly across <c>Show</c>/<c>Activate</c> when Avalonia's platform
/// handle does not expose matching <c>wl_display</c>+<c>wl_surface</c> pointers.
/// </summary>
internal static class WaylandActivationHelper
{
    const string ActivationTokenEnvVar = "XDG_ACTIVATION_TOKEN";

    public static void ActivateWindow(Window? window, string? activationToken = null)
    {
        if (window is null)
            return;

        ActivateWindow(window, activationToken, () =>
        {
            if (window is MainWindow main)
            {
                main.ShowFromTray();
                return;
            }

            if (!window.IsVisible)
                window.Show();
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
        });
    }

    public static void ActivateWindow(Window? window, string? activationToken, Action activateAction)
    {
        ArgumentNullException.ThrowIfNull(activateAction);
        if (window is null)
            return;

        try
        {
            // Avalonia's IPlatformHandle exposes at most a single handle; never attempt cross-connection
            // xdg_activation_v1 on a separate WaylandWireProtocol socket. Inspect the handle safely and
            // propagate XDG_ACTIVATION_TOKEN around Show/Activate.
            _ = window.TryGetPlatformHandle();
            WithActivationToken(activationToken, activateAction);
        }
        catch (Exception)
        {
            // Closed or closing window: activation is best-effort.
        }
    }

    public static void WithActivationToken(string? activationToken, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var normalizedToken = string.IsNullOrWhiteSpace(activationToken) ? null : activationToken.Trim();
        if (normalizedToken is null)
        {
            action();
            return;
        }

        var previous = Environment.GetEnvironmentVariable(ActivationTokenEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(ActivationTokenEnvVar, normalizedToken);
            action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(ActivationTokenEnvVar, previous);
        }
    }
}
