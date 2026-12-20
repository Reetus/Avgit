using System.Text.Json;
using System.Text.Json.Serialization;

namespace Avgit.App.Services;

public sealed class AppSettings
{
    public string GitExecutable { get; set; } = "git";
    public string GitSshCommand { get; set; } = string.Empty;
    public string GitCredentialHelper { get; set; } = string.Empty;
    public string ExternalDiffCommand { get; set; } = string.Empty;
    public string ExternalMergeCommand { get; set; } = string.Empty;
    /// <summary>Shell for the Terminal button; empty uses PowerShell on Windows and the login shell elsewhere.</summary>
    public string TerminalShell { get; set; } = string.Empty;
    /// <summary>Git executable used on WSL and SSH hosts; empty or blank uses git on the host's PATH.</summary>
    public string RemoteGitExecutable { get; set; } = "git";
    /// <summary>Default source chosen in the Source menu ("local" or a connection id).</summary>
    public string SelectedSourceId { get; set; } = "local";
    public List<ConnectionSetting> Connections { get; set; } = [];
    public List<CustomActionSetting> CustomActions { get; set; } = [];
    public List<string> RecentRepositories { get; set; } = [];
    public List<string> OpenRepositories { get; set; } = [];
    /// <summary>Tab that was active when the app closed; re-selected on restore.</summary>
    public string? ActiveRepository { get; set; }
    public List<RemoteRepositorySetting> RecentRemoteRepositories { get; set; } = [];
    public List<RemoteRepositorySetting> OpenRemoteRepositories { get; set; } = [];
    public RemoteRepositorySetting? ActiveRemoteRepository { get; set; }
    /// <summary>List each file inside untracked folders (git status -uall) instead of one entry per folder.</summary>
    public bool ShowFilesInUntrackedFolders { get; set; } = true;
    /// <summary>Write a commit-graph for repositories without one, which makes history load much faster.</summary>
    public bool MaintainCommitGraph { get; set; } = true;
    public int DiffContext { get; set; } = 3;
    public bool IgnoreWhitespace { get; set; }
    public bool AutoRefresh { get; set; } = true;
    public bool CommitSignOff { get; set; }
    public bool CommitGpgSign { get; set; }
    public bool CommitPushAfter { get; set; }
    public bool ShowAllBranches { get; set; } = true;
    /// <summary>Download new releases from GitHub in the background; they install on restart.</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Trim branches: only list branches whose last commit is at least this many days old (0 = any age).</summary>
    public int TrimBranchesOlderThanDays { get; set; } = 7;
}

public sealed class CustomActionSetting
{
    public string Name { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Command : Name;
}

/// <summary>
/// A configured source: a WSL distribution or an SSH connection profile.
/// Passwords and passphrases are deliberately not stored here.
/// </summary>
public sealed class ConnectionSetting
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "ssh";
    public string Target { get; set; } = string.Empty;
    public string User { get; set; } = string.Empty;
    public int Port { get; set; }
    public string GitExecutable { get; set; } = string.Empty;
    public string DefaultDirectory { get; set; } = "~";
    /// <summary>"config", "key", "certificate", "password" or "agent".</summary>
    public string AuthMethod { get; set; } = "config";
    public string PrivateKeyPath { get; set; } = string.Empty;
    public string CertificatePath { get; set; } = string.Empty;
    public bool UseSshConfig { get; set; } = true;

    [JsonIgnore]
    public bool IsWsl => string.Equals(Kind, "wsl", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsSsh => string.Equals(Kind, "ssh", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? (IsWsl ? $"WSL ({Target})" : $"SSH ({Target})")
        : Name;

    [JsonIgnore]
    public string MenuLabel => IsWsl ? $"WSL: {DisplayName}" : $"SSH: {DisplayName}";

    public ConnectionSetting Clone() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        Target = Target,
        User = User,
        Port = Port,
        GitExecutable = GitExecutable,
        DefaultDirectory = DefaultDirectory,
        AuthMethod = AuthMethod,
        PrivateKeyPath = PrivateKeyPath,
        CertificatePath = CertificatePath,
        UseSshConfig = UseSshConfig
    };

    public override string ToString() => MenuLabel;
}

/// <summary>A repository on a WSL distribution or over SSH, persisted with its host identity.</summary>
public sealed class RemoteRepositorySetting
{
    /// <summary>Stable connection id when the repository was opened from a configured source.</summary>
    public string ConnectionId { get; set; } = string.Empty;
    /// <summary>"wsl" or "ssh".</summary>
    public string Kind { get; set; } = "ssh";
    /// <summary>WSL distribution name or SSH destination ([user@]host[:port]).</summary>
    public string Target { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string GitExecutable { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsWsl => string.Equals(Kind, "wsl", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsSsh => string.Equals(Kind, "ssh", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string HostLabel => IsWsl ? $"WSL ({Target})" : $"SSH ({Target})";

    public bool Matches(RemoteRepositorySetting other)
    {
        if (!string.IsNullOrEmpty(ConnectionId) || !string.IsNullOrEmpty(other.ConnectionId))
        {
            return string.Equals(ConnectionId, other.ConnectionId, StringComparison.Ordinal)
                   && string.Equals(Path, other.Path, StringComparison.Ordinal);
        }

        return string.Equals(Kind, other.Kind, StringComparison.OrdinalIgnoreCase)
               && string.Equals(Target, other.Target, StringComparison.OrdinalIgnoreCase)
               && string.Equals(Path, other.Path, StringComparison.Ordinal)
               && string.Equals(GitExecutable, other.GitExecutable, StringComparison.OrdinalIgnoreCase);
    }

    public override string ToString() => $"{HostLabel}  {Path}";
}

/// <summary>Source-generated serializer metadata; reflection-based JSON is unavailable under NativeAOT/trimming.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext
{
}

public sealed class AppSettingsService
{
    /// <summary>Repository paths are case-insensitive on Windows and (by default) macOS only.</summary>
    public static StringComparison PathComparison { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer PathComparer { get; } =
        PathComparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public AppSettingsService(string? settingsPath = null)
    {
        SettingsPath = settingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Avgit",
            "settings.json");
        Settings = Load();
    }

    public string SettingsPath { get; }
    public AppSettings Settings { get; private set; }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                AppSettings? loaded = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Corrupt settings should never prevent the app from starting.
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            // Write then move so a crash mid-write cannot truncate the settings file
            // (Load would then silently fall back to defaults and lose recents).
            var temp = SettingsPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Settings, AppSettingsJsonContext.Default.AppSettings));
            File.Move(temp, SettingsPath, overwrite: true);
        }
        catch
        {
            // Ignore settings write failures (read-only profile, etc.).
        }
    }

    public void AddRecent(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        Settings.RecentRepositories.RemoveAll(p => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)),
            path,
            PathComparison));
        Settings.RecentRepositories.Insert(0, path);
        if (Settings.RecentRepositories.Count > 12)
        {
            Settings.RecentRepositories.RemoveRange(12, Settings.RecentRepositories.Count - 12);
        }

        Save();
    }

    public void RemoveRecent(string path)
    {
        Settings.RecentRepositories.RemoveAll(p => string.Equals(p, path, PathComparison));
        Save();
    }

    public void AddRemoteRecent(RemoteRepositorySetting location)
    {
        Settings.RecentRemoteRepositories.RemoveAll(p => p.Matches(location));
        Settings.RecentRemoteRepositories.Insert(0, new RemoteRepositorySetting
        {
            ConnectionId = location.ConnectionId,
            Kind = location.Kind,
            Target = location.Target,
            Path = location.Path,
            GitExecutable = location.GitExecutable
        });
        if (Settings.RecentRemoteRepositories.Count > 12)
        {
            Settings.RecentRemoteRepositories.RemoveRange(12, Settings.RecentRemoteRepositories.Count - 12);
        }

        Save();
    }

    public void RemoveRemoteRecent(RemoteRepositorySetting location)
    {
        Settings.RecentRemoteRepositories.RemoveAll(p => p.Matches(location));
        Save();
    }

    public ConnectionSetting? FindConnection(string? id)
        => string.IsNullOrWhiteSpace(id)
            ? null
            : Settings.Connections.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
}

