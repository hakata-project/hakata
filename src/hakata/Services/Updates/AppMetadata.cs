using System;
using System.Reflection;
using Hakata.Models;
using Velopack;

namespace Hakata.Services;

/// <summary>
/// What the About page and the update check need to know about this build. Ported from mpvmux: the
/// links, the owner and the version all come from the project file and the assembly, so a release
/// bumps one number there.
/// </summary>
internal sealed class AppMetadata
{
    /// <summary>GitHub API host; the release feed is derived from it.</summary>
    const string APIHost = "https://api.github.com";
    /// <summary>Display name of the program: the assembly's Product, so the project file names it once.</summary>
    public string Title { get; init; }

    /// <summary>GitHub account that owns the repository, which is not the copyright holder.</summary>
    public string Owner { get; init; }

    /// <summary>Name of the repository, which is not the display name: the update feed is keyed by it.</summary>
    public string RepositoryName { get; init; }

    /// <summary>Copyright holder: the assembly company, so the project file is the one place it lives.</summary>
    public string Author { get; init; }

    /// <summary>Version of the program with its pre-release suffix, if any: "1.5.0" or "1.5.0-beta.1".</summary>
    public SemanticVersion Version { get; init; }

    /// <summary>True for a Hakata Midnight (beta) build.</summary>
    public bool IsBeta => Version.IsPrerelease;

    /// <summary>True when the running build is Hakata Midnight (a pre-release version).</summary>
    public static bool IsCurrentBeta { get; } = new AppMetadata().IsBeta;

    /// <summary>Repository home page; empty disables the link on the About page.</summary>
    public string RepositoryLink { get; init; }

    /// <summary>GitHub "latest release" API the check reads; empty disables the check.</summary>
    public string APILink { get; init; }

    public AppMetadata()
    {
        Owner = "hakata-project";
        var assembly = Assembly.GetExecutingAssembly();

        // the display name and the repository name are allowed to differ: renaming the app must not
        // silently repoint the release feed, and the assembly name is what the data dir hangs off
        RepositoryName = assembly.GetName().Name ?? "Hakata";
        Title = assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product is { Length: > 0 } product
            ? product
            : RepositoryName;
        Author = assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? "regularentropy";
        Version = ReadVersion(assembly);
        RepositoryLink = $"https://github.com/{Owner}/{RepositoryName}";
        APILink = $"{APIHost}/repos/{Owner}/{RepositoryName}/releases/latest";
    }

    /// <summary>The assembly version has no pre-release suffix; the informational one has it, followed by "+commit".</summary>
    static SemanticVersion ReadVersion(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (informational is not null && SemanticVersion.TryParse(informational.Split('+')[0], out var version))
            return version;
        return new SemanticVersion(assembly.GetName().Version ?? new Version(1, 0, 0));
    }

    /// <summary>True for the tag of a beta release, "v1.6.0-beta.1".</summary>
    public static bool IsBetaTag(string tag) =>
        SemanticVersion.TryParse(tag.TrimStart('v', 'V'), out var version) && version.IsPrerelease;

    /// <summary>Whether this build should be offered betas under the user's update setting.</summary>
    public bool WantsBetas(AppSettings? settings) => (settings?.UpdateChannel ?? UpdateChannel.Default) switch
    {
        UpdateChannel.Beta => true,
        UpdateChannel.Stable => false,
        _ => IsBeta,
    };

    /// <summary>GitHub releases API, derived from <see cref="APILink"/>.</summary>
    string ReleasesApiLink
    {
        get
        {
            const string latest = "/latest";
            return APILink.EndsWith(latest, StringComparison.OrdinalIgnoreCase)
                ? APILink[..^latest.Length]
                : APILink.TrimEnd('/');
        }
    }

    /// <summary>GitHub API endpoint for a specific release tag.</summary>
    public string ReleaseApiLink(string tag) => $"{ReleasesApiLink}/tags/{tag}";

    /// <summary>GitHub API endpoint for the newest releases, betas included.</summary>
    public string RecentReleasesApiLink => $"{ReleasesApiLink}?per_page=10";

    public string RepoUrl => $"https://github.com/{Owner}/{RepositoryName}";

    /// <summary>Web page URL for a specific release tag.</summary>
    public string ReleaseByTagLink(string tag) => $"{RepoUrl}/releases/tag/{tag}";
}
