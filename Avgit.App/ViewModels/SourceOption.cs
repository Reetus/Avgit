using Avgit.App.Services;

namespace Avgit.App.ViewModels;

/// <summary>One entry in the Source menu and source picker: Local, a WSL distro or an SSH connection.</summary>
public sealed class SourceOption
{
    public string Id { get; init; } = "local";
    public string Name { get; init; } = "Local";
    public string Kind { get; init; } = "local";
    public string Target { get; init; } = string.Empty;
    public ConnectionSetting? Connection { get; init; }
    public bool IsRemote => Kind != "local";

    public string DefaultDirectory
        => string.IsNullOrWhiteSpace(Connection?.DefaultDirectory) ? "~" : Connection!.DefaultDirectory.Trim();

    public override string ToString() => Name;
}
