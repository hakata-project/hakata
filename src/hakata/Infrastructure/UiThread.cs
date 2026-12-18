using System;
using Avalonia;
using Avalonia.Threading;

namespace Hakata.Infrastructure;

/// <summary>Helpers for dispatching callbacks onto Avalonia's UI thread when an app is running.</summary>
internal static class UiThread
{
    public static void PostOrRun(Action action)
    {
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(action);
        else
            action();
    }
}
