namespace Hakata.ViewModels;

/// <summary>One row of the header model switcher: the id to send, its label, and whether it is the active pick.
/// Rebuilt on every open and pick, so the rows need no change notification of their own.</summary>
public sealed record ModelChoice(string Id, string Label, bool IsCurrent);
