using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Threading;
using Avgit.App.Services;
using Avgit.Git;

namespace Avgit.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private static IReadOnlyList<string>? s_cachedWslDistributions;
    private readonly IDialogService _dialogs;
    private readonly LocalGitHost _localHost = new();
    private readonly Dictionary<string, IGitHost> _hosts = new(StringComparer.Ordinal);
    private GitManager _gitManager;
    private string _statusMessage = Strings.Main_OpenRepositoryToGetStarted;
    private readonly Stack<string> _recentlyClosed = new();
    private SourceOption _selectedSource = new();

    public MainWindowViewModel(AppSettingsService settings, IDialogService dialogs)
    {
        SettingsService = settings;
        _dialogs = dialogs;
        _gitManager = new GitManager(_localHost, settings.Settings.GitExecutable);
        _gitManager.Git.SshCommand = settings.Settings.GitSshCommand;
        _gitManager.Git.CredentialHelper = settings.Settings.GitCredentialHelper;

        foreach (var recent in settings.Settings.RecentRepositories)
        {
            RecentRepositories.Add(recent);
        }

        foreach (var recent in settings.Settings.RecentRemoteRepositories)
        {
            RecentRemoteRepositories.Add(recent);
        }

        OpenRepositoryCommand = new AsyncRelayCommand(OpenRepositoryAsync);
        OpenRemoteRecentCommand = new AsyncRelayCommand(p => OpenRemoteRecentAsync(p as RemoteRepositorySetting));
        RemoveRemoteRecentCommand = new RelayCommand(p =>
        {
            if (p is RemoteRepositorySetting location)
            {
                SettingsService.RemoveRemoteRecent(location);
                RecentRemoteRepositories.Remove(location);
            }
        });
        ShowHomeCommand = new RelayCommand(ShowHome);
        NextRepositoryCommand = new RelayCommand(() => CycleRepository(1));
        PreviousRepositoryCommand = new RelayCommand(() => CycleRepository(-1));
        ReopenClosedRepositoryCommand = new AsyncRelayCommand(ReopenClosedAsync);
        CloseOtherRepositoriesCommand = new RelayCommand(p => CloseOtherRepositories(p as RepositoryViewModel));
        CloseAllRepositoriesCommand = new RelayCommand(CloseAllRepositories);
        CopyRepositoryPathCommand = new RelayCommand(p =>
        {
            if (p is RepositoryViewModel repository)
            {
                CopyText?.Invoke(repository.Path);
                _statusMessage = Strings.Main_RepositoryPathCopied;
                OnPropertyChanged(nameof(HomeStatusMessage));
            }
        });
        CloneRepositoryCommand = new AsyncRelayCommand(CloneRepositoryAsync);
        InitRepositoryCommand = new AsyncRelayCommand(InitRepositoryAsync);
        OpenRecentCommand = new AsyncRelayCommand(p => OpenPathAsync(p as string));
        RemoveRecentCommand = new RelayCommand(p =>
        {
            if (p is string path)
            {
                SettingsService.RemoveRecent(path);
                RecentRepositories.Remove(path);
            }
        });
        CloseRepositoryCommand = new RelayCommand(p => CloseRepository(p as RepositoryViewModel ?? Repository));
        RefreshCommand = new AsyncRelayCommand(() => Repository?.RefreshAsync() ?? Task.CompletedTask);
        SettingsCommand = new AsyncRelayCommand(async () =>
        {
            if (ShowSettingsAction is not null)
            {
                await ShowSettingsAction();
            }
        });
        AboutCommand = new AsyncRelayCommand(() => _dialogs.ShowMessageAsync("Avgit",
            string.Format(Strings.Main_AboutText, typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3))));
        ExitCommand = new RelayCommand(() => ExitAction?.Invoke());
        CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync);
        RestartToUpdateCommand = new RelayCommand(() => Updates?.ApplyAndRestart());
        _ = RefreshSourcesAsync();
    }

    public ObservableCollection<string> RecentRepositories { get; } = [];
    public ObservableCollection<RemoteRepositorySetting> RecentRemoteRepositories { get; } = [];
    public ObservableCollection<RepositoryViewModel> Repositories { get; } = [];
    public ObservableCollection<SourceOption> Sources { get; } = [];
    public AppSettingsService SettingsService { get; }

    public SourceOption SelectedSource
    {
        get => _selectedSource;
        private set
        {
            if (SetProperty(ref _selectedSource, value))
            {
                SettingsService.Settings.SelectedSourceId = value.Id;
                SettingsService.Save();
                OnPropertyChanged(nameof(SelectedSourceLabel));
                OnPropertyChanged(nameof(IsRemoteSourceSelected));
                SourcesChanged?.Invoke();
            }
        }
    }

    public string SelectedSourceLabel => string.Format(Strings.Main_SelectedSource, SelectedSource.Name);
    public bool IsRemoteSourceSelected => SelectedSource.IsRemote;
    public event Action? SourcesChanged;

    public RepositoryViewModel? Repository
    {
        get;
        set
        {
            RepositoryViewModel? previous = field;
            if (SetProperty(ref field, value))
            {
                // Hidden tabs stop refreshing; they catch up when shown again.
                previous?.SetActive(false);
                if (value is not null)
                {
                    IsHomeVisible = false;
                    value.CopyText = text => CopyText?.Invoke(text);
                    value.SetActive(true);
                    // Tabs restored at startup load the first time they are shown.
                    _ = value.LoadAsync();
                    if (value.RemoteLocation is { } remote)
                    {
                        var saved = CloneLocation(remote, value.Path);
                        if (SettingsService.Settings.ActiveRemoteRepository is null
                            || !SettingsService.Settings.ActiveRemoteRepository.Matches(saved)
                            || !string.Equals(SettingsService.Settings.ActiveRemoteRepository.Path, value.Path, StringComparison.Ordinal))
                        {
                            SettingsService.Settings.ActiveRemoteRepository = saved;
                            SettingsService.Settings.ActiveRepository = null;
                            SettingsService.Save();
                        }
                    }
                    else if (!string.Equals(SettingsService.Settings.ActiveRepository, value.Path, StringComparison.Ordinal)
                             || SettingsService.Settings.ActiveRemoteRepository is not null)
                    {
                        SettingsService.Settings.ActiveRepository = value.Path;
                        SettingsService.Settings.ActiveRemoteRepository = null;
                        SettingsService.Save();
                    }
                }
                else if (Repositories.Count > 0)
                {
                    IsHomeVisible = true;
                }

                OnPropertyChanged(nameof(HasRepository));
                OnPropertyChanged(nameof(ShowRepositoryContent));
                OnPropertyChanged(nameof(Title));
            }
        }
    }

    public bool HasRepository => Repositories.Count > 0;
    public bool WelcomeVisible => IsHomeVisible;
    public bool ShowRepositoryContent => HasRepository && Repository is not null && !IsHomeVisible;

    public bool IsHomeVisible
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(WelcomeVisible));
                OnPropertyChanged(nameof(ShowRepositoryContent));
                OnPropertyChanged(nameof(Title));
            }
        }
    } = true;

    public string Title => IsHomeVisible || Repository is null
        ? "Avgit"
        : string.Format(Strings.Main_WindowTitle, Repository.Name);

    public string StatusMessage
    {
        get => Repository?.StatusMessage ?? _statusMessage;
        set
        {
            if (Repository is not null)
            {
                Repository.StatusMessage = value;
            }
            else
            {
                SetProperty(ref _statusMessage, value);
            }
        }
    }

    public bool IsBusy
    {
        get => Repository?.IsBusy ?? field;
        set
        {
            if (Repository is not null)
            {
                Repository.IsBusy = value;
            }
            else
            {
                SetProperty(ref field, value);
            }
        }
    }

    public Action? ExitAction { get; set; }
    public Action<string>? CopyText { get; set; }
    public Func<Task>? ShowSettingsAction { get; set; }
    public Func<Task>? ShowSourcesAction { get; set; }

    public ICommand OpenRepositoryCommand { get; }
    public ICommand OpenRemoteRecentCommand { get; }
    public ICommand RemoveRemoteRecentCommand { get; }
    public ICommand ShowHomeCommand { get; }
    public ICommand NextRepositoryCommand { get; }
    public ICommand PreviousRepositoryCommand { get; }
    public ICommand ReopenClosedRepositoryCommand { get; }
    public ICommand CloseOtherRepositoriesCommand { get; }
    public ICommand CloseAllRepositoriesCommand { get; }
    public ICommand CopyRepositoryPathCommand { get; }
    public ICommand CloneRepositoryCommand { get; }
    public ICommand InitRepositoryCommand { get; }
    public ICommand OpenRecentCommand { get; }
    public ICommand RemoveRecentCommand { get; }
    public ICommand CloseRepositoryCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand SettingsCommand { get; }
    public ICommand AboutCommand { get; }
    public ICommand ExitCommand { get; }
    public ICommand CheckForUpdatesCommand { get; }
    public ICommand RestartToUpdateCommand { get; }

    /// <summary>Set by the app at startup; null in tests and design-time use.</summary>
    public UpdateService? Updates { get; set; }

    /// <summary>Version downloaded and waiting for a restart; null when there is none.</summary>
    public string? UpdateReadyVersion
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsUpdateReady));
                OnPropertyChanged(nameof(UpdateReadyText));
            }
        }
    }

    public bool IsUpdateReady => UpdateReadyVersion is not null;
    public string UpdateReadyText => string.Format(Strings.Main_UpdateReadyToInstall, UpdateReadyVersion);

    /// <summary>
    /// Startup check: downloads a newer release quietly when automatic updates are
    /// on. Failures (offline, rate limits) are ignored; the next start tries again.
    /// </summary>
    public async Task CheckForUpdatesInBackgroundAsync()
    {
        if (Updates is null || !SettingsService.Settings.CheckForUpdates)
        {
            return;
        }

        try
        {
            UpdateReadyVersion = await Updates.DownloadLatestAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Best effort only.
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        if (Updates is null || !Updates.IsInstalled)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_CheckForUpdatesTitle,
                string.Format(Strings.Main_UpdatesUnavailable, UpdateService.RepositoryUrl)).ConfigureAwait(true);
            return;
        }

        try
        {
            UpdateReadyVersion = await Updates.DownloadLatestAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_CheckForUpdatesTitle, string.Format(Strings.Main_CouldNotCheckForUpdates, ex.Message)).ConfigureAwait(true);
            return;
        }

        if (UpdateReadyVersion is null)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_CheckForUpdatesTitle, string.Format(Strings.Main_UpToDate, Updates.CurrentVersion)).ConfigureAwait(true);
        }
        else if (await _dialogs.ConfirmAsync(Strings.Main_UpdateReadyTitle,
                     string.Format(Strings.Main_UpdateDownloadedRestart, UpdateReadyVersion)).ConfigureAwait(true))
        {
            Updates.ApplyAndRestart();
        }
    }

    private void CycleRepository(int delta)
    {
        if (Repositories.Count == 0)
        {
            return;
        }

        var index = Repository is null ? -1 : Repositories.IndexOf(Repository);
        if (index < 0)
        {
            index = 0;
        }
        else
        {
            index = (index + delta + Repositories.Count) % Repositories.Count;
        }

        Repository = Repositories[index];
        HideHome();
    }

    private void ShowHome()
    {
        // Keep the last repository selected so its tab stays highlighted; the
        // content pane switches to the home/recent screen instead.
        IsHomeVisible = true;
        _statusMessage = Strings.Main_SelectRecentOrOpen;
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(HomeStatusMessage));
        OnPropertyChanged(nameof(ShowRepositoryContent));
        OnPropertyChanged(nameof(Title));
    }

    public void HideHome()
    {
        if (!IsHomeVisible)
        {
            return;
        }

        IsHomeVisible = false;
        OnPropertyChanged(nameof(ShowRepositoryContent));
        OnPropertyChanged(nameof(Title));
    }

    public string HomeStatusMessage => _statusMessage;

    [ObservableProperty]
    public partial bool IsHomeBusy { get; private set; }

    private void SaveOpenTabs()
    {
        SettingsService.Settings.OpenRepositories = [.. Repositories.Where(r => r.RemoteLocation is null).Select(r => r.Path)];
        SettingsService.Settings.OpenRemoteRepositories = [.. Repositories
            .Where(r => r.RemoteLocation is not null)
            .Select(r => CloneLocation(r.RemoteLocation!, r.Path))];
        SettingsService.Save();
    }

    private async Task ReopenClosedAsync()
    {
        while (_recentlyClosed.Count > 0)
        {
            var path = _recentlyClosed.Pop();
            if (Directory.Exists(path))
            {
                await OpenPathAsync(path);
                return;
            }
        }
        _statusMessage = Strings.Main_NoRecentlyClosed;
        OnPropertyChanged(nameof(HomeStatusMessage));
    }

    /// <summary>
    /// Re-creates the tabs open at the last exit. All tabs appear immediately; the
    /// tab that was active is selected and loads, the others load when first shown
    /// (previously each tab loaded fully before the next one even appeared).
    /// </summary>
    public async Task RestoreOpenTabsAsync()
    {
        if (Repositories.Count > 0)
        {
            return;
        }

        foreach (var path in SettingsService.Settings.OpenRepositories.ToList())
        {
            if (!Directory.Exists(path) || !GitManager.IsRepositoryRoot(path))
            {
                continue;
            }

            var root = CanonicalPath(path);
            if (Repositories.Any(r => string.Equals(CanonicalPath(r.Path), root, AppSettingsService.PathComparison)))
            {
                continue;
            }

            Repositories.Add(CreateRepository(root));
        }

        foreach (RemoteRepositorySetting location in SettingsService.Settings.OpenRemoteRepositories.ToList())
        {
            if (string.IsNullOrWhiteSpace(location.Target) || string.IsNullOrWhiteSpace(location.Path))
            {
                continue;
            }

            IGitHost host;
            try
            {
                host = GetOrCreateHost(location);
            }
            catch
            {
                continue;
            }

            var normalized = host.NormalizePath(location.Path);
            if (Repositories.Any(r => string.Equals(r.Host.Id, host.Id, StringComparison.Ordinal)
                                      && r.Host.PathEquals(r.Path, normalized)))
            {
                continue;
            }

            GitRepoHandler engine = CreateEngine(host, location);
            Repositories.Add(CreateRepository(host, engine, normalized, CloneLocation(location)));
        }

        if (Repositories.Count == 0)
        {
            return;
        }

        OnPropertyChanged(nameof(HasRepository));
        OnPropertyChanged(nameof(WelcomeVisible));
        var saved = SettingsService.Settings.ActiveRepository;
        var savedRemote = SettingsService.Settings.ActiveRemoteRepository;
        RepositoryViewModel active = Repositories.FirstOrDefault(r =>
                                         savedRemote is not null && r.RemoteLocation is not null
                                         && r.RemoteLocation.Matches(savedRemote)
                                         && string.Equals(r.Path, savedRemote.Path, StringComparison.Ordinal))
                                     ?? Repositories.FirstOrDefault(r => saved is not null && r.RemoteLocation is null
                                                                         && string.Equals(CanonicalPath(r.Path), CanonicalPath(saved), AppSettingsService.PathComparison))
                                     ?? Repositories[0];
        Repository = active;
        await active.LoadAsync();
    }

    private static RemoteRepositorySetting CloneLocation(RemoteRepositorySetting source, string? path = null) => new()
    {
        ConnectionId = source.ConnectionId,
        Kind = source.IsWsl ? "wsl" : "ssh",
        Target = source.Target,
        Path = path ?? source.Path,
        GitExecutable = source.GitExecutable
    };

    private string DefaultRemoteGitExecutable
        => string.IsNullOrWhiteSpace(SettingsService.Settings.RemoteGitExecutable)
            ? "git"
            : SettingsService.Settings.RemoteGitExecutable.Trim();

    private string RemoteGitExecutableFor(ConnectionSetting? connection)
        => string.IsNullOrWhiteSpace(connection?.GitExecutable) ? DefaultRemoteGitExecutable : connection!.GitExecutable.Trim();

    private string RemoteGitExecutableFor(RemoteRepositorySetting? location)
        => string.IsNullOrWhiteSpace(location?.GitExecutable) ? DefaultRemoteGitExecutable : location!.GitExecutable.Trim();

    private ConnectionSetting? ResolveConnection(RemoteRepositorySetting location)
    {
        if (!string.IsNullOrEmpty(location.ConnectionId) && SettingsService.FindConnection(location.ConnectionId) is { } byId)
        {
            return byId;
        }

        return SettingsService.Settings.Connections.FirstOrDefault(c =>
            string.Equals(c.Kind, location.Kind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Target, location.Target, StringComparison.OrdinalIgnoreCase));
    }

    private IGitHost GetOrCreateHost(RemoteRepositorySetting location)
    {
        ConnectionSetting? connection = ResolveConnection(location);
        var kind = connection?.Kind ?? location.Kind;
        if (!string.Equals(kind, "wsl", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(kind, "ssh", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Unknown host kind: " + kind);
        }

        var gitExecutable = connection is not null ? RemoteGitExecutableFor(connection) : RemoteGitExecutableFor(location);
        var key = (connection is not null
                      ? "conn:" + connection.Id
                      : (kind == "wsl" ? "wsl:" : "ssh:") + location.Target.Trim().ToLowerInvariant())
                  + "|" + gitExecutable;
        if (_hosts.TryGetValue(key, out IGitHost? existing))
        {
            return existing;
        }

        IGitHost host = string.Equals(kind, "wsl", StringComparison.OrdinalIgnoreCase)
            ? GitHostFactory.CreateWsl(connection?.Target ?? location.Target, gitExecutable)
            : GitHostFactory.CreateSsh(BuildSshOptions(connection, location, gitExecutable));
        _hosts[key] = host;
        return host;
    }

    private SshConnectionOptions BuildSshOptions(ConnectionSetting? connection, RemoteRepositorySetting location,
        string gitExecutable)
    {
        string target = connection?.Target ?? location.Target;
        return new SshConnectionOptions
        {
            Target = target,
            User = connection?.User ?? string.Empty,
            Port = connection?.Port ?? 0,
            GitExecutable = gitExecutable,
            AuthMethod = ParseSshAuthMethod(connection?.AuthMethod),
            PrivateKeyPath = ExpandLocalPath(connection?.PrivateKeyPath ?? string.Empty),
            CertificatePath = ExpandLocalPath(connection?.CertificatePath ?? string.Empty),
            UseOpenSshConfig = connection?.UseSshConfig ?? true,
            SecretPrompt = PromptSecretAsync,
            HostKeyPrompt = PromptHostKeyAsync
        };
    }

    private static SshAuthMethod ParseSshAuthMethod(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "key" => SshAuthMethod.PrivateKey,
        "certificate" => SshAuthMethod.Certificate,
        "password" => SshAuthMethod.Password,
        "agent" => SshAuthMethod.Agent,
        _ => SshAuthMethod.OpenSshConfig
    };

    private static string ExpandLocalPath(string path)
    {
        path = path.Trim();
        if (path.Length == 0)
        {
            return path;
        }

        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.GetFullPath(Path.Combine(home, path.Length == 1 ? string.Empty : path[2..]));
        }

        return path;
    }

    private async ValueTask<string?> PromptSecretAsync(string label, CancellationToken cancellationToken)
    {
        return await Dispatcher.UIThread.InvokeAsync(() => _dialogs.PromptSecretAsync(Strings.Sources_AuthenticationTitle, label));
    }

    private async ValueTask<bool> PromptHostKeyAsync(SshHostKeyInfo info, CancellationToken cancellationToken)
    {
        if (info.Changed)
        {
            await Dispatcher.UIThread.InvokeAsync(() => _dialogs.ShowMessageAsync(
                Strings.Sources_HostKeyChangedTitle,
                string.Format(Strings.Sources_HostKeyChangedMessage, info.HostName, info.Port, info.KeyType, info.Fingerprint)));
            return false;
        }

        var trust = Strings.Sources_TrustHostKey;
        var cancel = Strings.Common_Cancel;
        string? choice = await Dispatcher.UIThread.InvokeAsync(() => _dialogs.ChooseAsync(
            Strings.Sources_UnknownHostKeyTitle,
            string.Format(Strings.Sources_UnknownHostKeyMessage, info.HostName, info.Port, info.KeyType, info.Fingerprint),
            [trust, cancel]));
        return string.Equals(choice, trust, StringComparison.Ordinal);
    }

    /// <summary>Reloads Local, WSL and configured SSH sources and restores the selected default.</summary>
    public async Task RefreshSourcesAsync(bool discoverWsl = true)
    {
        var previousId = SettingsService.Settings.SelectedSourceId;
        var options = new List<SourceOption>
        {
            new() { Id = "local", Name = Strings.Main_SourceLocal, Kind = "local" }
        };
        foreach (ConnectionSetting connection in SettingsService.Settings.Connections)
        {
            if (!connection.IsWsl && !connection.IsSsh)
            {
                continue;
            }

            options.Add(FromConnection(connection));
        }

        if (OperatingSystem.IsWindows() && discoverWsl)
        {
            IReadOnlyList<string> distributions = s_cachedWslDistributions ?? [];
            if (s_cachedWslDistributions is null)
            {
                try
                {
                    distributions = await WslGitHost.ListDistributionsAsync().ConfigureAwait(true);
                }
                catch
                {
                    distributions = [];
                }

                s_cachedWslDistributions = distributions;
            }

            foreach (var distribution in distributions)
            {
                if (options.Any(o => string.Equals(o.Kind, "wsl", StringComparison.OrdinalIgnoreCase)
                                     && string.Equals(o.Target, distribution, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                options.Add(new SourceOption
                {
                    Id = "wsl-distro:" + distribution,
                    Name = $"WSL: {distribution}",
                    Kind = "wsl",
                    Target = distribution
                });
            }
        }

        Sources.Clear();
        foreach (SourceOption option in options)
        {
            Sources.Add(option);
        }

        SourceOption selected = Sources.FirstOrDefault(s => string.Equals(s.Id, previousId, StringComparison.Ordinal))
                                ?? Sources[0];
        if (!string.Equals(SelectedSource.Id, selected.Id, StringComparison.Ordinal))
        {
            SelectedSource = selected;
        }
        else
        {
            _selectedSource = selected;
            OnPropertyChanged(nameof(SelectedSource));
            OnPropertyChanged(nameof(SelectedSourceLabel));
            OnPropertyChanged(nameof(IsRemoteSourceSelected));
            SourcesChanged?.Invoke();
        }
    }

    private static SourceOption FromConnection(ConnectionSetting connection) => new()
    {
        Id = connection.Id,
        Name = connection.DisplayName,
        Kind = connection.IsWsl ? "wsl" : "ssh",
        Target = connection.Target,
        Connection = connection
    };

    public void SelectSource(SourceOption source) => SelectedSource = source;

    /// <summary>Called after the sources dialog saves so new connections and edits take effect.</summary>
    public void ReloadSourcesFromSettings()
    {
        // Existing tabs keep their host instances; new connections get fresh hosts.
        _hosts.Clear();
        _ = RefreshSourcesAsync();
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(ConnectionSetting connection)
    {
        IGitHost? host = null;
        try
        {
            var gitExecutable = string.IsNullOrWhiteSpace(connection.GitExecutable)
                ? DefaultRemoteGitExecutable
                : connection.GitExecutable.Trim();
            if (connection.IsWsl)
            {
                if (string.IsNullOrWhiteSpace(connection.Target))
                {
                    return (false, Strings.Sources_TargetRequired);
                }

                host = GitHostFactory.CreateWsl(connection.Target, gitExecutable);
            }
            else if (connection.IsSsh)
            {
                if (string.IsNullOrWhiteSpace(connection.Target))
                {
                    return (false, Strings.Sources_TargetRequired);
                }

                var location = new RemoteRepositorySetting
                {
                    ConnectionId = connection.Id,
                    Kind = connection.Kind,
                    Target = connection.Target,
                    GitExecutable = connection.GitExecutable
                };
                host = GitHostFactory.CreateSsh(BuildSshOptions(connection, location, gitExecutable));
            }
            else
            {
                return (false, Strings.Sources_TargetRequired);
            }

            ProcessResult result = await host.RunAsync(gitExecutable, "/", ["--version"]).ConfigureAwait(true);
            return result.Success
                ? (true, string.Format(Strings.Sources_TestOk, connection.DisplayName, result.Output.Trim()))
                : (false, result.Combined);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            (host as IDisposable)?.Dispose();
        }
    }

    public async Task TestSelectedSourceAsync()
    {
        try
        {
            if (!SelectedSource.IsRemote)
            {
                ProcessResult local = await _localHost.RunAsync(_gitManager.ExecutablePath,
                    Path.GetTempPath(), ["--version"]).ConfigureAwait(true);
                await _dialogs.ShowMessageAsync(Strings.Main_TestSourceTitle,
                    local.Success
                        ? string.Format(Strings.Sources_TestOk, SelectedSource.Name, local.Output.Trim())
                        : local.Combined).ConfigureAwait(true);
                return;
            }

            ConnectionSetting connection = SelectedSource.Connection?.Clone() ?? new ConnectionSetting
            {
                Kind = SelectedSource.Kind,
                Target = SelectedSource.Target,
                Name = SelectedSource.Name
            };
            (bool success, string message) = await TestConnectionAsync(connection).ConfigureAwait(true);
            await _dialogs.ShowMessageAsync(Strings.Main_TestSourceTitle, message).ConfigureAwait(true);
            _ = success;
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_TestSourceTitle, ex.Message).ConfigureAwait(true);
        }
    }

    private string GitExecutableFor(IGitHost host, RemoteRepositorySetting? location)
    {
        if (host.IsRemote)
        {
            ConnectionSetting? connection = location is null ? null : ResolveConnection(location);
            return connection is not null ? RemoteGitExecutableFor(connection) : RemoteGitExecutableFor(location);
        }

        var configured = SettingsService.Settings.GitExecutable;
        return string.IsNullOrWhiteSpace(configured) ? "git" : configured.Trim();
    }

    private GitRepoHandler CreateEngine(IGitHost host, RemoteRepositorySetting? location)
        => new(host, GitExecutableFor(host, location));

    private RepositoryViewModel CreateRepository(string root)
        => CreateRepository(_localHost, _gitManager.CreateEngine(), root, null);

    private RepositoryViewModel CreateRepository(IGitHost host, GitRepoHandler engine, string root,
        RemoteRepositorySetting? location)
    {
        var repo = new RepositoryViewModel(engine, root, SettingsService, _dialogs)
        {
            CopyText = text => CopyText?.Invoke(text),
            WorktreeRemoved = folder => CloseRemovedWorktree(host, folder),
            RemoteLocation = location
        };
        repo.OpenRepositoryAction = async path =>
        {
            RemoteRepositorySetting? next = location is null ? null : CloneLocation(location, path);
            await OpenOnHostAsync(host, next, path);
        };
        return repo;
    }

    /// <summary>Closes the tab of a worktree that was just removed; its folder is gone.</summary>
    private void CloseRemovedWorktree(IGitHost host, string folder)
    {
        RepositoryViewModel? tab = Repositories.FirstOrDefault(r =>
            string.Equals(r.Host.Id, host.Id, StringComparison.Ordinal) && r.Host.PathEquals(r.Path, folder));
        if (tab is not null)
        {
            CloseRepository(tab);
        }
    }

    private void CloseOtherRepositories(RepositoryViewModel? keep)
    {
        if (keep is null)
        {
            return;
        }

        foreach (RepositoryViewModel? repository in Repositories.Where(r => !ReferenceEquals(r, keep)).ToList())
        {
            _recentlyClosed.Push(repository.Path);
            Repositories.Remove(repository);
            repository.Dispose();
        }
        Repository = keep;
        SaveOpenTabs();
        OnPropertyChanged(nameof(HasRepository));
        OnPropertyChanged(nameof(ShowRepositoryContent));
    }

    private void CloseAllRepositories()
    {
        foreach (RepositoryViewModel repository in Repositories)
        {
            _recentlyClosed.Push(repository.Path);
            repository.Dispose();
        }
        Repositories.Clear();
        SaveOpenTabs();
        Repository = null;
        IsHomeVisible = true;
        _statusMessage = Strings.Main_OpenRepositoryToGetStarted;
        OnPropertyChanged(nameof(HasRepository));
        OnPropertyChanged(nameof(WelcomeVisible));
        OnPropertyChanged(nameof(ShowRepositoryContent));
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(HomeStatusMessage));
        OnPropertyChanged(nameof(Title));
    }

    private void CloseRepository(RepositoryViewModel? repository)
    {
        if (repository is null)
        {
            return;
        }

        var index = Repositories.IndexOf(repository);
        if (index < 0)
        {
            return;
        }

        var wasActive = ReferenceEquals(Repository, repository);
        var wasHome = IsHomeVisible;
        Repositories.RemoveAt(index);
        repository.Dispose();
        if (Repositories.Count == 0)
        {
            Repository = null;
            IsHomeVisible = true;
            _statusMessage = Strings.Main_OpenRepositoryToGetStarted;
            OnPropertyChanged(nameof(StatusMessage));
            OnPropertyChanged(nameof(HomeStatusMessage));
        }
        else if (wasActive)
        {
            Repository = Repositories[Math.Min(index, Repositories.Count - 1)];
        }

        _recentlyClosed.Push(repository.Path);
        SaveOpenTabs();
        if (wasHome && Repositories.Count > 0)
        {
            IsHomeVisible = true;
        }

        OnPropertyChanged(nameof(HasRepository));
        OnPropertyChanged(nameof(WelcomeVisible));
        OnPropertyChanged(nameof(ShowRepositoryContent));
        OnPropertyChanged(nameof(Title));
    }

    private async Task<SourceOption?> PickSourceAsync(string title)
    {
        if (Sources.Count == 0)
        {
            await RefreshSourcesAsync().ConfigureAwait(true);
        }

        var manage = Strings.Main_ManageSourcesOption;
        while (true)
        {
            List<string> items = [.. Sources.Select(s => s.Name), manage];
            string? selected = Sources.FirstOrDefault(s => string.Equals(s.Id, SelectedSource.Id, StringComparison.Ordinal))?.Name
                               ?? Sources.FirstOrDefault()?.Name;
            string? choice = await _dialogs.PickAsync(title, Strings.Main_PickSourcePrompt, items, selected).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(choice))
            {
                return null;
            }

            if (string.Equals(choice, manage, StringComparison.Ordinal))
            {
                if (ShowSourcesAction is null)
                {
                    return null;
                }

                await ShowSourcesAction().ConfigureAwait(true);
                await RefreshSourcesAsync().ConfigureAwait(true);
                continue;
            }

            SourceOption? option = Sources.FirstOrDefault(s => string.Equals(s.Name, choice, StringComparison.Ordinal));
            if (option is null)
            {
                return null;
            }

            if (!string.Equals(SelectedSource.Id, option.Id, StringComparison.Ordinal))
            {
                SelectedSource = option;
            }

            return option;
        }
    }

    private static RemoteRepositorySetting CreateLocationForSource(SourceOption source, string path)
    {
        if (source.Connection is { } connection)
        {
            return new RemoteRepositorySetting
            {
                ConnectionId = connection.Id,
                Kind = connection.IsWsl ? "wsl" : "ssh",
                Target = connection.Target,
                Path = path,
                GitExecutable = connection.GitExecutable
            };
        }

        return new RemoteRepositorySetting
        {
            Kind = source.Kind,
            Target = source.Target,
            Path = path,
            GitExecutable = string.Empty
        };
    }

    private async Task OpenRepositoryAsync()
    {
        SourceOption? source = await PickSourceAsync(Strings.Main_OpenRepositoryPickerTitle).ConfigureAwait(true);
        if (source is null)
        {
            return;
        }

        if (!source.IsRemote)
        {
            var folder = await _dialogs.PickFolderAsync(Strings.Main_OpenRepositoryPickerTitle).ConfigureAwait(true);
            if (folder is not null)
            {
                await OpenPathAsync(folder).ConfigureAwait(true);
            }

            return;
        }

        string? path = await _dialogs.PromptAsync(Strings.Main_OpenRepositoryPickerTitle,
            string.Format(Strings.Main_RemotePathPrompt, source.Name), source.DefaultDirectory).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var location = CreateLocationForSource(source, path.Trim());
        try
        {
            IGitHost host = GetOrCreateHost(location);
            await OpenOnHostAsync(host, location, location.Path).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_OpenRepositoryPickerTitle, ex.Message).ConfigureAwait(true);
        }
    }

    public Task OpenPathAsync(string? path) => OpenOnHostAsync(_localHost, null, path);

    private async Task CloneRepositoryAsync()
    {
        SourceOption? source = await PickSourceAsync(Strings.Main_CloneRepositoryTitle).ConfigureAwait(true);
        if (source is null)
        {
            return;
        }

        var url = await _dialogs.PromptAsync(Strings.Main_CloneRepositoryTitle, Strings.Main_CloneRepositoryUrlLabel, string.Empty)
            .ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        (string? Value, bool Flag)? options = await _dialogs.PromptWithCheckBoxAsync(Strings.Main_CloneRepositoryTitle,
            Strings.Main_CloneOptionsLabel, string.Empty, Strings.Main_ClonePartialCheckBox, false).ConfigureAwait(true);
        if (options is null)
        {
            return;
        }

        string? parent;
        if (source.IsRemote)
        {
            parent = await _dialogs.PromptAsync(Strings.Main_CloneRepositoryTitle,
                string.Format(Strings.Main_RemoteParentPathPrompt, source.Name), source.DefaultDirectory).ConfigureAwait(true);
        }
        else
        {
            parent = await _dialogs.PickFolderAsync(Strings.Main_CloneParentPickerTitle).ConfigureAwait(true);
        }

        if (string.IsNullOrWhiteSpace(parent))
        {
            return;
        }

        var name = await _dialogs.PromptAsync(Strings.Main_CloneRepositoryTitle, Strings.Main_CloneFolderNameLabel,
            GuessNameFromUrl(url)).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        RepositoryViewModel? previous = Repository;
        IsHomeBusy = true;
        _statusMessage = Strings.Main_Cloning;
        OnPropertyChanged(nameof(HomeStatusMessage));
        previous?.StatusMessage = Strings.Main_Cloning;

        try
        {
            IReadOnlyList<string> extraOptions = SplitCommandLine(options.Value.Value ?? string.Empty);
            if (!source.IsRemote)
            {
                var destination = System.IO.Path.Combine(parent, name.Trim());
                if (System.IO.Directory.Exists(destination) && System.IO.Directory.EnumerateFileSystemEntries(destination).Any())
                {
                    await _dialogs.ShowMessageAsync(Strings.Main_CloneFailedTitle, Strings.Main_CloneDestinationNotEmpty)
                        .ConfigureAwait(true);
                    return;
                }

                ProcessResult result = await _gitManager.Git.CloneAsync(url, destination, options.Value.Flag, extraOptions)
                    .ConfigureAwait(true);
                if (!result.Success)
                {
                    await _dialogs.ShowMessageAsync(Strings.Main_CloneFailedTitle, result.Combined).ConfigureAwait(true);
                    _statusMessage = Strings.Main_CloneFailedStatus;
                    OnPropertyChanged(nameof(HomeStatusMessage));
                    return;
                }

                await OpenPathAsync(destination).ConfigureAwait(true);
            }
            else
            {
                var location = CreateLocationForSource(source, string.Empty);
                IGitHost host = GetOrCreateHost(location);
                var destination = host.CombinePath(host.NormalizePath(parent.Trim()), name.Trim());
                GitRepoHandler engine = CreateEngine(host, location);
                ProcessResult result = await engine.CloneAsync(url, destination, options.Value.Flag, extraOptions)
                    .ConfigureAwait(true);
                if (!result.Success)
                {
                    await _dialogs.ShowMessageAsync(Strings.Main_CloneFailedTitle, result.Combined).ConfigureAwait(true);
                    _statusMessage = Strings.Main_CloneFailedStatus;
                    OnPropertyChanged(nameof(HomeStatusMessage));
                    return;
                }

                await OpenOnHostAsync(host, location, destination).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_CloneFailedTitle, ex.Message).ConfigureAwait(true);
        }
        finally
        {
            IsHomeBusy = false;
            if (previous is not null && !ReferenceEquals(previous, Repository))
            {
                previous.StatusMessage = previous.SummaryText;
            }
        }
    }

    private async Task InitRepositoryAsync()
    {
        SourceOption? source = await PickSourceAsync(Strings.Main_InitTitle).ConfigureAwait(true);
        if (source is null)
        {
            return;
        }

        string? folder;
        if (source.IsRemote)
        {
            folder = await _dialogs.PromptAsync(Strings.Main_InitTitle,
                string.Format(Strings.Main_RemoteFolderPathPrompt, source.Name), source.DefaultDirectory).ConfigureAwait(true);
        }
        else
        {
            folder = await _dialogs.PickFolderAsync(Strings.Main_InitPickerTitle).ConfigureAwait(true);
        }

        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        folder = folder.Trim();
        if (!await _dialogs.ConfirmAsync(Strings.Main_InitTitle, string.Format(Strings.Main_InitConfirm, folder)).ConfigureAwait(true))
        {
            return;
        }

        RepositoryViewModel? previous = Repository;
        IsHomeBusy = true;
        _statusMessage = Strings.Main_CreatingRepository;
        OnPropertyChanged(nameof(HomeStatusMessage));
        previous?.StatusMessage = Strings.Main_CreatingRepository;

        try
        {
            if (!source.IsRemote)
            {
                ProcessResult result = await _gitManager.Git.InitAsync(folder).ConfigureAwait(true);
                if (!result.Success)
                {
                    await _dialogs.ShowMessageAsync(Strings.Main_InitFailedTitle, result.Combined).ConfigureAwait(true);
                    _statusMessage = Strings.Main_InitFailedStatus;
                    OnPropertyChanged(nameof(HomeStatusMessage));
                    return;
                }

                await OpenPathAsync(folder).ConfigureAwait(true);
            }
            else
            {
                var location = CreateLocationForSource(source, folder);
                IGitHost host = GetOrCreateHost(location);
                var normalized = host.NormalizePath(folder);
                if (!await host.DirectoryExistsAsync(normalized).ConfigureAwait(true))
                {
                    await _dialogs.ShowMessageAsync(Strings.Main_InitFailedTitle,
                        string.Format(Strings.Main_RemoteFolderMissing, normalized, host.DisplayName)).ConfigureAwait(true);
                    _statusMessage = Strings.Main_InitFailedStatus;
                    OnPropertyChanged(nameof(HomeStatusMessage));
                    return;
                }

                GitRepoHandler engine = CreateEngine(host, location);
                ProcessResult result = await engine.InitAsync(normalized).ConfigureAwait(true);
                if (!result.Success)
                {
                    await _dialogs.ShowMessageAsync(Strings.Main_InitFailedTitle, result.Combined).ConfigureAwait(true);
                    _statusMessage = Strings.Main_InitFailedStatus;
                    OnPropertyChanged(nameof(HomeStatusMessage));
                    return;
                }

                await OpenOnHostAsync(host, location, normalized).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_InitFailedTitle, ex.Message).ConfigureAwait(true);
        }
        finally
        {
            IsHomeBusy = false;
            if (previous is not null && !ReferenceEquals(previous, Repository))
            {
                previous.StatusMessage = previous.SummaryText;
            }
        }
    }

    private async Task OpenRemoteRecentAsync(RemoteRepositorySetting? location)
    {
        if (location is null || string.IsNullOrWhiteSpace(location.Target) || string.IsNullOrWhiteSpace(location.Path))
        {
            return;
        }

        try
        {
            IGitHost host = GetOrCreateHost(location);
            await OpenOnHostAsync(host, CloneLocation(location), location.Path).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_CouldNotOpenRepository, ex.Message).ConfigureAwait(true);
        }
    }

    /// <summary>Opens a repository on any host (local, WSL or SSH).</summary>
    public async Task OpenOnHostAsync(IGitHost host, RemoteRepositorySetting? location, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var normalized = host.NormalizePath(path);
        RepositoryViewModel? existing = Repositories.FirstOrDefault(r =>
            string.Equals(r.Host.Id, host.Id, StringComparison.Ordinal) && r.Host.PathEquals(r.Path, normalized));
        if (existing is not null)
        {
            Repository = existing;
            IsHomeVisible = false;
            await existing.LoadAsync().ConfigureAwait(true);
            return;
        }

        GitRepository? opened;
        try
        {
            if (host.IsRemote)
            {
                var manager = new GitManager(host, GitExecutableFor(host, location));
                opened = await manager.OpenAsync(normalized).ConfigureAwait(true);
            }
            else
            {
                opened = await _gitManager.OpenAsync(normalized).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_CouldNotOpenRepository, ex.Message).ConfigureAwait(true);
            return;
        }

        if (opened is null)
        {
            if (host.IsRemote)
            {
                await _dialogs.ShowMessageAsync(Strings.Main_RemoteNotARepositoryTitle,
                    string.Format(Strings.Main_RemoteNotARepositoryMessage, normalized, host.DisplayName)).ConfigureAwait(true);
            }
            else
            {
                var rootCandidate = CanonicalPath(GitManager.FindRepositoryRoot(normalized) ?? normalized);
                await _dialogs.ShowMessageAsync(Strings.Main_NotARepositoryTitle,
                    string.Format(Strings.Main_NotARepositoryMessage, rootCandidate)).ConfigureAwait(true);
            }

            return;
        }

        var root = opened.Root;
        existing = Repositories.FirstOrDefault(r =>
            string.Equals(r.Host.Id, host.Id, StringComparison.Ordinal) && r.Host.PathEquals(r.Path, root));
        if (existing is not null)
        {
            Repository = existing;
            IsHomeVisible = false;
            await existing.LoadAsync().ConfigureAwait(true);
            return;
        }

        RemoteRepositorySetting? actualLocation = location is null ? null : CloneLocation(location, root);
        RepositoryViewModel repo = CreateRepository(host, opened.Engine, root, actualLocation);
        repo.IsBusy = true;
        repo.StatusMessage = string.Format(Strings.Main_OpeningRepository, root);
        try
        {
            Repositories.Add(repo);
            Repository = repo;
            SaveOpenTabs();
            OnPropertyChanged(nameof(HasRepository));
            OnPropertyChanged(nameof(WelcomeVisible));
            if (actualLocation is null)
            {
                SettingsService.AddRecent(root);
                if (!RecentRepositories.Contains(root, AppSettingsService.PathComparer))
                {
                    RecentRepositories.Insert(0, root);
                }
            }
            else
            {
                var saved = CloneLocation(actualLocation);
                SettingsService.AddRemoteRecent(saved);
                RecentRemoteRepositories.Remove(RecentRemoteRepositories.FirstOrDefault(r => r.Matches(saved))!);
                RecentRemoteRepositories.Insert(0, saved);
            }

            await repo.LoadAsync().ConfigureAwait(true);
            repo.StatusMessage = repo.SummaryText;
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(Strings.Main_CouldNotOpenRepository, ex.ToString()).ConfigureAwait(true);
            repo.StatusMessage = ex.Message;
        }
        finally
        {
            repo.IsBusy = false;
        }
    }

    public void ReloadGit()
    {
        _gitManager = new GitManager(_localHost, SettingsService.Settings.GitExecutable);
        _gitManager.Git.SshCommand = SettingsService.Settings.GitSshCommand;
        _gitManager.Git.CredentialHelper = SettingsService.Settings.GitCredentialHelper;
        foreach (RepositoryViewModel repository in Repositories)
        {
            if (repository.Host.IsRemote)
            {
                if (repository.Handler is GitRepoHandler remoteHandler)
                {
                    remoteHandler.ExecutablePath = GitExecutableFor(repository.Host, repository.RemoteLocation);
                }
            }
            else
            {
                repository.SetGitExecutable(SettingsService.Settings.GitExecutable);
            }

            repository.SetGitEnvironment();
            repository.SetAutoRefresh(SettingsService.Settings.AutoRefresh);
            // Settings such as the untracked-files mode change what status shows.
            if (repository.IsLoaded)
            {
                _ = repository.RefreshAsync();
            }
        }

        _ = RefreshSourcesAsync();
    }

    private static string CanonicalPath(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string GuessNameFromUrl(string url)
    {
        var trimmed = url.Trim().TrimEnd('/', '\\');
        // ':' also separates host and path in scp-style addresses (git@host:repo.git).
        var slash = Math.Max(Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\')), trimmed.LastIndexOf(':'));
        var name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        return name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    /// <summary>Splits extra clone options on whitespace, honouring double quotes.</summary>
    internal static IReadOnlyList<string> SplitCommandLine(string text)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var hasToken = false;
        foreach (var ch in text)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                }

                current.Clear();
                hasToken = false;
            }
            else
            {
                current.Append(ch);
                hasToken = true;
            }
        }

        if (hasToken)
        {
            result.Add(current.ToString());
        }

        return result;
    }
}





