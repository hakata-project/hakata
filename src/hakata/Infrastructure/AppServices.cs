using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;

namespace Hakata.Infrastructure;

/// <summary>Composition root: the only place the object graph is registered.</summary>
public static class AppServices
{
    /// <summary>How long a provider may take to start answering.</summary>
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(5);

    public static IServiceCollection AddHakata(this IServiceCollection services, byte[]? profileDek = null)
    {
        var loadedLocalDek = profileDek is null;
        profileDek ??= HistoryCrypto.LoadKey(AppSettings.Dir);
        var settings = SettingsService.Load(profileDek);
        Log.Level = settings.LogLevel;
        Loc.Instance.Apply(settings.UiLanguage);
        var history = new History();
        if (profileDek is not null) history.AdoptKey(profileDek);
        history.Load();
        var settingsService = new SettingsService(settings, profileDek);
        if (loadedLocalDek && profileDek is not null)
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(profileDek);

        services.AddSingleton(settings);
        // Registered via factory so ServiceProvider.Dispose() disposes History/SettingsService
        // (closes SQLite in-memory anchor and zeroes their cloned DEK copies).
        services.AddSingleton(_ => history);
        // no redirects: a 302 must not silently re-POST the chat body somewhere else; EnsureOk reports it.
        // Registered via factory so the DI container disposes the client with the graph (hot profile swap).
        // The connect callback is the credential gate: a request carrying an
        // Authorization header only leaves for https to a public host - every route on this client
        // (chat, models, speech, update check) inherits that.
        // UseProxy=true with ConfiguredProxy: when ProxyUrl is empty, IsBypassed returns true for
        // every host, so ambient env vars (HTTPS_PROXY etc.) are still ignored and ConnectGuardedAsync
        // still judges every direct socket. When the user configures a proxy URL in settings,
        // traffic routes through it immediately without restarting the app.
        services.AddSingleton(_ => new HttpClient(new RequestLogHandler(new CredentialGuardedHandler(settings)))
        {
            Timeout = RequestTimeout,
        });
        services.AddSingleton(_ => settingsService);
        services.AddSingleton<IAudioRecorder, MicrophoneRecorder>();
        services.AddSingleton<ISpeechPlayer, SpeechPlayer>();
        services.AddSingleton(sp => new OpenAiCompatibleProvider(sp.GetRequiredService<HttpClient>(), settings));
        services.AddSingleton<ITranslationProvider>(sp => sp.GetRequiredService<OpenAiCompatibleProvider>());
        services.AddSingleton<ISpeechProvider>(sp => sp.GetRequiredService<OpenAiCompatibleProvider>());
        services.AddSingleton<IModelCatalog>(sp => sp.GetRequiredService<OpenAiCompatibleProvider>());
        services.AddSingleton<IThemeApplier, AvaloniaThemeApplier>();
        services.AddSingleton<ILanguageApplier, LocLanguageApplier>();
        services.AddSingleton<IProfileSwitcher>(_ =>
            Avalonia.Application.Current as IProfileSwitcher ?? NullProfileSwitcher.Instance);
        services.AddSingleton<PendingUsageLedger>();
        services.AddSingleton<MacOsSession>();
        services.AddSingleton<IMacOsPermissionProbe, MacOsPermissionProbe>();
        services.AddSingleton<IMacOsPermissionService, MacOsPermissionService>();
        services.AddSingleton<ILinuxDesktopIntegration>(
            _ => new LinuxDesktopIntegration(shellExtension: new GnomeShellExtension()));
        services.AddSingleton(sp => new TranslationCoordinator(
            sp.GetRequiredService<ITranslationProvider>(),
            settings,
            history,
            sp.GetRequiredService<PendingUsageLedger>()));
        services.AddSingleton(sp => new GlobalHotkeyService(
            sp.GetRequiredService<SettingsService>(),
            sp.GetService<IMacOsPermissionService>(),
            sp.GetService<ILinuxDesktopIntegration>()));

        services.AddTransient(sp => new TranslateViewModel(
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<History>(),
            sp.GetRequiredService<TranslationCoordinator>(),
            sp.GetRequiredService<ISpeechProvider>(),
            sp.GetRequiredService<IModelCatalog>(),
            sp.GetRequiredService<IAudioRecorder>(),
            sp.GetRequiredService<ISpeechPlayer>(),
            sp.GetRequiredService<IThemeApplier>(),
            sp.GetService<IMacOsPermissionService>()));
        // History stays the singleton above: resolving it must not build a second TranslateViewModel
        // graph (theme re-apply, auto-price probe, history.Changed leak) on every settings open
        static SettingsViewModel CreateSettingsViewModel(IServiceProvider sp) => new(
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<IThemeApplier>(),
            sp.GetRequiredService<IProfileSwitcher>(),
            sp.GetRequiredService<ILanguageApplier>(),
            sp.GetService<GlobalHotkeyService>(),
            getCapabilities: null,
            macOsPermissions: sp.GetService<IMacOsPermissionService>(),
            desktopIntegration: sp.GetService<ILinuxDesktopIntegration>());
        static OnboardingViewModel CreateOnboardingViewModel(IServiceProvider sp) => new(
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<IThemeApplier>(),
            sp.GetRequiredService<ILanguageApplier>(),
            getCapabilities: null,
            macOsPermissions: sp.GetService<IMacOsPermissionService>(),
            hotkeyService: sp.GetService<GlobalHotkeyService>(),
            desktopIntegration: sp.GetService<ILinuxDesktopIntegration>());

        services.AddTransient(CreateSettingsViewModel);
        services.AddTransient(CreateOnboardingViewModel);

        static QuickTranslateViewModel CreateQuickTranslateViewModel(IServiceProvider sp)
        {
            var settingsSvc = sp.GetRequiredService<SettingsService>();
            var hist = sp.GetRequiredService<History>();
            var qtCoordinator = new TranslationCoordinator(
                sp.GetRequiredService<ITranslationProvider>(),
                settingsSvc.Settings,
                hist,
                sp.GetRequiredService<PendingUsageLedger>());
            return new QuickTranslateViewModel(
                settingsSvc,
                qtCoordinator,
                hist,
                sp.GetService<ISpeechProvider>(),
                sp.GetService<ISpeechPlayer>(),
                ownsCoordinator: true,
                macOsPermissions: sp.GetService<IMacOsPermissionService>());
        }

        services.AddTransient<MainWindow>();
        services.AddTransient<SettingsWindow>();
        services.AddTransient<OnboardingWindow>();
        services.AddTransient(CreateQuickTranslateViewModel);
        services.AddTransient<QuickTranslateWindow>();
        // Construct transient dialog/popup windows and their IDisposable view models outside root
        // container tracking so closed popups are not retained in ServiceProvider._disposables forever;
        // each window/coordinator owns disposal of its own view model on close.
        services.AddSingleton<Func<SettingsWindow>>(sp => () => new SettingsWindow(
            CreateSettingsViewModel(sp),
            sp.GetRequiredService<History>(),
            sp.GetRequiredService<SettingsService>()));
        services.AddSingleton<Func<OnboardingWindow>>(sp => () => new OnboardingWindow(
            CreateOnboardingViewModel(sp)));
        services.AddSingleton<Func<QuickTranslateWindow>>(sp => () => new QuickTranslateWindow(
            CreateQuickTranslateViewModel(sp)));
        return services;
    }

    public static ServiceProvider Create(byte[]? profileDek = null) =>
        new ServiceCollection().AddHakata(profileDek).BuildServiceProvider();

    /// <summary>Creates a temporary guarded client honoring an unsaved draft proxy URL for Settings provider probing.</summary>
    internal static HttpClient CreateHttpClientForProxy(string proxyUrl) =>
        new(new RequestLogHandler(new CredentialGuardedHandler(new AppSettings { ProxyUrl = proxyUrl })))
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

    /// <summary>Splits credentialed and keyless traffic into two separate connection pools and
    /// validates destination scheme/host on every request before connection pooling.</summary>
    sealed class CredentialGuardedHandler : DelegatingHandler
    {
        readonly AppSettings settings;
        readonly HttpMessageInvoker keylessInvoker;

        internal CredentialGuardedHandler(AppSettings settings)
            : base(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = true,
                Proxy = new ConfiguredProxy(settings),
                ConnectCallback = (context, ct) => ConnectCredentialedAsync(context, settings, ct),
            })
        {
            this.settings = settings;
            keylessInvoker = new HttpMessageInvoker(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = true,
                Proxy = new ConfiguredProxy(settings),
                ConnectCallback = ConnectKeylessAsync,
            }, disposeHandler: true);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (LinkGuard.HasCredentials(request))
            {
                if (!LinkGuard.IsValidCredentialProxyDestination(request.RequestUri))
                    throw new HttpRequestException(
                        $"refusing to send credentials to {ProviderUrls.SanitizeForDisplay(request.RequestUri)}: the destination must be https and not a local target");
                return base.SendAsync(request, cancellationToken);
            }
            return keylessInvoker.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) keylessInvoker.Dispose();
            base.Dispose(disposing);
        }
    }

    static async ValueTask<Stream> ConnectCredentialedAsync(SocketsHttpConnectionContext context, AppSettings settings, CancellationToken ct)
    {
        var request = context.InitialRequestMessage;
        var host = context.DnsEndPoint.Host;
        var isProxy = IsConfiguredProxyEndPoint(context.DnsEndPoint, settings.ProxyUrl);
        if (isProxy && !LinkGuard.IsValidCredentialProxyDestination(request.RequestUri))
            throw new HttpRequestException(
                $"refusing to send credentials to {ProviderUrls.SanitizeForDisplay(request.RequestUri)}: the destination must be https and not a local target");

        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        if (!isProxy && !LinkGuard.IsValidCredentialDestination(request.RequestUri, addresses))
            throw new HttpRequestException(
                $"refusing to send credentials to {ProviderUrls.SanitizeForDisplay(request.RequestUri)}: the destination must be https and resolve to public addresses only");
        return await ConnectToAddressesAsync(host, context.DnsEndPoint.Port, addresses, ct);
    }

    static async ValueTask<Stream> ConnectKeylessAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var request = context.InitialRequestMessage;
        if (LinkGuard.HasCredentials(request))
            throw new HttpRequestException(
                $"refusing to send credentials to {ProviderUrls.SanitizeForDisplay(request.RequestUri)} through the keyless pool");
        var host = context.DnsEndPoint.Host;
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        return await ConnectToAddressesAsync(host, context.DnsEndPoint.Port, addresses, ct);
    }

    static async ValueTask<Stream> ConnectToAddressesAsync(string host, int port, IPAddress[] addresses, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var address in addresses)
        {
            var mapped = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            var socket = new Socket(mapped.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(mapped, port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { socket.Dispose(); throw; }
            catch (Exception e) { last = e; socket.Dispose(); }
        }
        throw last ?? new HttpRequestException($"no address resolved for {host}");
    }

    internal static bool IsConfiguredProxyEndPoint(DnsEndPoint endPoint, string? proxyUrl)
    {
        if (!ProviderHttp.TryParseProxyUri(proxyUrl, out var proxyUri) || proxyUri is null)
            return false;
        var proxyHost = proxyUri.Host.Trim('[', ']');
        var endPointHost = endPoint.Host.Trim('[', ']');
        if (!string.Equals(endPointHost, proxyHost, StringComparison.OrdinalIgnoreCase))
            return false;
        var proxyPort = proxyUri.Port > 0
            ? proxyUri.Port
            : proxyUri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? 1080 : -1;
        return proxyPort <= 0 || endPoint.Port == proxyPort;
    }
}

/// <summary>Dynamic proxy backed by <see cref="AppSettings.ProxyUrl"/>. Bypasses everything when
/// empty so direct connections always go through <see cref="AppServices.ConnectGuardedAsync"/> and
/// ambient OS/env proxies never hijack credentialed requests.</summary>
internal sealed class ConfiguredProxy(AppSettings settings) : IWebProxy
{
    public ICredentials? Credentials
    {
        get
        {
            if (!ProviderHttp.TryParseProxyUri(settings.ProxyUrl, out var uri) ||
                string.IsNullOrEmpty(uri?.UserInfo))
                return null;
            var colon = uri.UserInfo.IndexOf(':');
            if (colon < 0) return new NetworkCredential(Uri.UnescapeDataString(uri.UserInfo), "");
            return new NetworkCredential(
                Uri.UnescapeDataString(uri.UserInfo[..colon]),
                Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]));
        }
        set { }
    }

    public Uri? GetProxy(Uri destination) =>
        ProviderHttp.TryParseProxyUri(settings.ProxyUrl, out var uri) ? uri : destination;

    public bool IsBypassed(Uri host) =>
        !ProviderHttp.TryParseProxyUri(settings.ProxyUrl, out _) || IsLoopbackHost(host);

    static bool IsLoopbackHost(Uri? host)
    {
        if (host is null) return false;
        if (host.IsLoopback) return true;
        var name = host.Host.TrimEnd('.');
        return string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }
}

sealed class NullProfileSwitcher : IProfileSwitcher
{
    public static readonly NullProfileSwitcher Instance = new();
    public bool IsSwitching => false;
    public Task<ProfileSwitchResult> SwitchProfileAsync(string name) => Task.FromResult(ProfileSwitchResult.Failed);
}
