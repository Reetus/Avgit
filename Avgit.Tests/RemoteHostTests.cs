using System.Text;
using Avgit.App.Services;
using Avgit.App.ViewModels;
using Avgit.Core.Diff;
using Avgit.Core.Model;
using Avgit.Git;

namespace Avgit.Tests;

/// <summary>Remote-host behavior, exercised against a real WSL distribution when one is available.</summary>
public class RemoteHostTests
{
    [Fact]
    public void Posix_quoting_and_paths_handle_special_characters()
    {
        Assert.Equal("'plain'", PosixShell.Quote("plain"));
        Assert.Equal("'it'\\''s here'", PosixShell.Quote("it's here"));
        Assert.Equal("'a\nb'", PosixShell.Quote("a\nb"));
        Assert.Equal("\"$HOME\"/'src'", PosixShell.QuotePath("~/src"));

        var host = new WslGitHost("Ubuntu");
        Assert.Equal("/home/u/repo/a b/it's.txt", host.CombinePath("/home/u/repo", "a b/it's.txt"));
        Assert.Equal("/home/u/repo", host.NormalizePath("/home//u/./x/../repo/"));
        Assert.Equal("~/repo", host.NormalizePath("~/a/../repo/"));
        Assert.Equal("/", host.NormalizePath("/"));
        Assert.Equal("repo", host.GetFileName("/home/u/repo/"));
        Assert.Equal("/home/u", host.GetDirectoryName("/home/u/repo/"));
        Assert.Equal("/", host.GetDirectoryName("/repo"));
        Assert.Null(host.GetDirectoryName("repo"));
        Assert.True(host.PathEquals("/home/u/repo", "/home/u/repo/"));
        Assert.False(host.PathEquals("/home/u/Repo", "/home/u/repo"));
        Assert.True(host.IsPathRooted("/home"));
        Assert.True(host.IsPathRooted("~/x"));
        Assert.False(host.IsPathRooted("relative/x"));
    }

    [Fact]
    public void Ssh_host_rejects_invalid_targets()
    {
        Assert.Throws<ArgumentException>(() => new SshGitHost(" "));
        Assert.Throws<ArgumentException>(() => new SshGitHost("-oProxyCommand=bad"));
        Assert.Throws<ArgumentException>(() => new SshGitHost("host name"));
        using var host = new SshGitHost("devbox");
        Assert.Equal("ssh:devbox", host.Id);
        Assert.Equal(GitHostKind.Ssh, host.Kind);
        Assert.True(host.IsRemote);

        Assert.Throws<ArgumentException>(() => new SshGitHost(new SshConnectionOptions
        {
            Target = "devbox",
            AuthMethod = SshAuthMethod.PrivateKey
        }));
        Assert.Throws<ArgumentException>(() => new SshGitHost(new SshConnectionOptions
        {
            Target = "devbox",
            AuthMethod = SshAuthMethod.Certificate,
            PrivateKeyPath = "~/.ssh/id_ed25519"
        }));
        using var passwordHost = new SshGitHost(new SshConnectionOptions
        {
            Target = "devbox",
            AuthMethod = SshAuthMethod.Password,
            User = "alice",
            Port = 2222
        });
        Assert.Equal(2222, passwordHost.Port);
        Assert.Equal("alice", passwordHost.User);
    }

    [Fact]
    public void Ssh_key_files_are_validated_with_clear_errors()
    {
        string directory = Path.Combine(Path.GetTempPath(), "avgit-key-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string missing = Path.Combine(directory, "missing");
            ArgumentException missingError = Assert.Throws<ArgumentException>(() => new SshGitHost(new SshConnectionOptions
            {
                Target = "devbox",
                AuthMethod = SshAuthMethod.PrivateKey,
                PrivateKeyPath = missing
            }));
            Assert.Contains("not found", missingError.Message, StringComparison.OrdinalIgnoreCase);

            string publicKey = Path.Combine(directory, "id_rsa.pub");
            File.WriteAllText(publicKey, "ssh-rsa AAAAB3NzaC1yc2EAAAADAQABAAABAQ test\n");
            NotSupportedException publicKeyError = Assert.Throws<NotSupportedException>(() => new SshGitHost(new SshConnectionOptions
            {
                Target = "devbox",
                AuthMethod = SshAuthMethod.PrivateKey,
                PrivateKeyPath = publicKey
            }));
            Assert.Contains("Unsupported private key format", publicKeyError.Message, StringComparison.OrdinalIgnoreCase);

            string pemKey = Path.Combine(directory, "id_rsa");
            using (var rsa = System.Security.Cryptography.RSA.Create(2048))
            {
                File.WriteAllText(pemKey, rsa.ExportRSAPrivateKeyPem());
            }

            using var pemHost = new SshGitHost(new SshConnectionOptions
            {
                Target = "devbox",
                AuthMethod = SshAuthMethod.PrivateKey,
                PrivateKeyPath = pemKey
            });
            Assert.Equal("ssh:devbox", pemHost.Id);

            string ppk = Path.Combine(directory, "id_rsa.ppk");
            File.WriteAllText(ppk, "PuTTY-User-Key-File-2: ssh-rsa\r\n");
            Assert.Throws<NotSupportedException>(() => new SshGitHost(new SshConnectionOptions
            {
                Target = "devbox",
                AuthMethod = SshAuthMethod.PrivateKey,
                PrivateKeyPath = ppk
            }));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Connection_profiles_do_not_contain_secret_fields()
    {
        string[] propertyNames = typeof(ConnectionSetting).GetProperties().Select(p => p.Name).ToArray();
        Assert.DoesNotContain(propertyNames, name =>
            name.Contains("Password", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Passphrase", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Secret", StringComparison.OrdinalIgnoreCase));
        ConnectionSetting clone = new ConnectionSetting
        {
            Id = "abc",
            Name = "Box",
            Kind = "ssh",
            Target = "box",
            AuthMethod = "key",
            PrivateKeyPath = "~/.ssh/id_ed25519"
        }.Clone();
        Assert.Equal("abc", clone.Id);
        Assert.Equal("key", clone.AuthMethod);
        Assert.Equal("~/.ssh/id_ed25519", clone.PrivateKeyPath);
    }

    [Fact]
    public void Synthetic_diffs_from_remote_bytes_match_text_binary_and_truncation_rules()
    {
        var env = new DiffSetup { Subject = DiffSubject.PendingFiles };
        var text = Encoding.UTF8.GetBytes("one\ntwo\n");
        var diff = SyntheticDiff.ForUntrackedFileContent("new.txt", text, truncated: false);
        Assert.Contains("new file mode 100644", diff);
        Assert.Contains("\n+one\n+two\n", diff);

        var truncated = SyntheticDiff.ForUntrackedFileContent("big.txt", Encoding.UTF8.GetBytes("a\nb\nc"), truncated: true);
        Assert.Contains("@@ -0,0 +1,3 @@", truncated);

        var binary = SyntheticDiff.ForUntrackedFileContent("blob.bin", [0x00, 0x01, 0x02], truncated: false);
        Assert.Contains("Binary files /dev/null and b/blob.bin differ", binary);

        FileDiff content = SyntheticDiff.CreateContentFile("new.txt", text, env);
        Assert.False(content.Binary);
        Assert.Single(content.Hunks);
        Assert.Equal(2, content.Hunks[0].LineItems.Count);

        FileDiff binaryContent = SyntheticDiff.CreateContentFile("blob.bin", [0x00, 0x01], env);
        Assert.True(binaryContent.Binary);

        var bom = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i', (byte)'\n' };
        FileDiff bomContent = SyntheticDiff.CreateContentFile("bom.txt", bom, env);
        Assert.Equal("hi", bomContent.Hunks[0].LineItems[0].RawText);

        FileDiff missing = SyntheticDiff.CreateContentFile("missing.txt", (byte[]?)null, env);
        Assert.Empty(missing.Hunks);
    }

    [Fact]
    public async Task Wsl_remote_repository_supports_git_operations()
    {
        WslGitHost? host = await TryGetWslAsync();
        if (host is null)
        {
            return;
        }

        var root = "/tmp/avgit remote " + Guid.NewGuid().ToString("N");
        var worktree = "/tmp/avgit remote " + Guid.NewGuid().ToString("N") + " wt";
        try
        {
            Assert.True((await host.CreateDirectoryAsync(root)).Success);
            var git = new GitRepoHandler(host);
            ProcessResult init = await git.InitAsync(root);
            Assert.True(init.Success, init.Combined);
            await git.RunAsync(root, ["config", "user.name", "Remote Tester"]);
            await git.RunAsync(root, ["config", "user.email", "remote@example.com"]);
            await git.RunAsync(root, ["config", "commit.gpgsign", "false"]);

            var manager = new GitManager(host);
            GitRepository? opened = await manager.OpenAsync(root + "/");
            Assert.NotNull(opened);
            Assert.Equal(host.NormalizePath(root), opened!.Root);

            var fileName = "it's here.txt";
            var filePath = host.CombinePath(root, fileName);
            Assert.True((await host.WriteTextFileAsync(filePath, "line one\nline two\n")).Success);

            StatusSnapshot status = await git.GetStatusSnapshotAsync(root);
            Assert.Null(status.Error);
            ChangedFile untracked = Assert.Single(status.Unstaged);
            Assert.Equal(fileName, untracked.RelativePath);
            Assert.Equal(filePath, untracked.FullPath);

            var diffSpec = new DiffSpec
            {
                Kind = DiffRequestKind.WorkingCopy,
                Files = [fileName],
                Context = 3
            };
            var untrackedDiff = await git.GetDiffAsync(root, diffSpec);
            Assert.Contains("+line one", untrackedDiff);
            Assert.Contains("+line two", untrackedDiff);

            HostFileResult partial = await host.ReadFileAsync(filePath, 4);
            Assert.True(partial.TooLarge);
            Assert.Equal("line", Encoding.UTF8.GetString(partial.Data!));
            HostFileResult fullRead = await host.ReadFileAsync(filePath, 4096);
            Assert.False(fullRead.TooLarge);
            Assert.Equal("line one\nline two\n", Encoding.UTF8.GetString(fullRead.Data!));
            Assert.Equal("line one\nline two\n", await host.ReadTextFileAsync(filePath));

            Assert.True((await git.StageAsync(root, status.Unstaged)).Success);
            Assert.True((await git.CommitAsync(root, "first commit")).Success);
            StatusSnapshot clean = await git.GetStatusSnapshotAsync(root);
            Assert.Null(clean.Error);
            Assert.True(clean.Summary.IsClean);

            Assert.True((await host.WriteTextFileAsync(filePath, "line one\nline two changed\nline three\n")).Success);
            StatusSnapshot modified = await git.GetStatusSnapshotAsync(root);
            Assert.Single(modified.Unstaged);
            var changedDiff = await git.GetDiffAsync(root,
                new DiffSpec { Kind = DiffRequestKind.WorkingCopy, Files = [fileName], Context = 3 });
            Assert.Contains("+line two changed", changedDiff);
            Assert.True((await git.StageAsync(root, modified.Unstaged)).Success);
            Assert.True((await git.CommitAsync(root, "second commit")).Success);

            // Interactive rebase scripts must be written on the remote host with POSIX paths.
            IReadOnlyList<HistoryRow> log = await git.GetLogAsync(root, new HistoryFilter { Count = 10 });
            Assert.NotEmpty(log);
            var head = log[0].CommitId;
            ProcessResult rebase = await git.InteractiveRebaseAsync(root, "HEAD~1", $"reword {head}\n",
                new Dictionary<string, string> { [head] = "second reworded" });
            Assert.True(rebase.Success, rebase.Combined);
            log = await git.GetLogAsync(root, new HistoryFilter { Count = 10 });
            Assert.Equal("second reworded", log[0].Title);
            var gitDir = await git.GetGitDirPathAsync(root);
            Assert.False(await host.DirectoryExistsAsync(host.CombinePath(gitDir, "avgit-rebase")));

            // A discarded tracked change is restored from the index.
            Assert.True((await host.WriteTextFileAsync(filePath, "local edit\n")).Success);
            StatusSnapshot dirty = await git.GetStatusSnapshotAsync(root);
            Assert.Single(dirty.Unstaged);
            Assert.True((await git.DiscardAsync(root, dirty.Unstaged)).Success);
            Assert.True((await git.GetStatusSnapshotAsync(root)).Summary.IsClean);

            // Untracked files and folders are deleted on the remote host.
            var extraDir = host.CombinePath(root, "new folder");
            var extraFile = host.CombinePath(extraDir, "extra.txt");
            Assert.True((await host.CreateDirectoryAsync(extraDir)).Success);
            Assert.True((await host.WriteTextFileAsync(extraFile, "x")).Success);
            ChangedFile extraRecord = new()
            {
                RelativePath = "new folder",
                FullPath = extraDir,
                Status = PathState.Untracked
            };
            Assert.True((await git.DiscardAsync(root, [extraRecord])).Success);
            Assert.False(await host.DirectoryExistsAsync(extraDir));

            // Template reading, empty-commit-graph detection and worktrees use host paths.
            var templatePath = host.CombinePath(root, "template.txt");
            Assert.True((await host.WriteTextFileAsync(templatePath, "Template body\n")).Success);
            Assert.True((await git.RunAsync(root, ["config", "commit.template", "template.txt"])).Success);
            Assert.Equal("Template body\n", await git.GetCommitTemplateAsync(root));
            Assert.True(await git.EnsureCommitGraphAsync(root));
            Assert.False(await git.EnsureCommitGraphAsync(root));

            ProcessResult addWorktree = await git.AddWorktreeAsync(root, worktree, "remote-branch", true, null);
            Assert.True(addWorktree.Success, addWorktree.Combined);
            RefsSnapshot refs = await git.GetRefsSnapshotAsync(root);
            Assert.Contains(refs.Worktrees, w => host.PathEquals(w.Path, worktree));
            StatusSnapshot worktreeStatus = await git.GetStatusSnapshotAsync(worktree);
            Assert.Null(worktreeStatus.Error);
            Assert.True((await git.RemoveWorktreeAsync(root, worktree, force: true)).Success);

            // Cloning on the remote host into a remote destination.
            var cloneParent = "/tmp/avgit clone " + Guid.NewGuid().ToString("N");
            Assert.True((await host.CreateDirectoryAsync(cloneParent)).Success);
            try
            {
                var cloneDestination = host.CombinePath(cloneParent, "cloned repo");
                ProcessResult clone = await git.CloneAsync(root, cloneDestination, partial: false);
                Assert.True(clone.Success, clone.Combined);
                StatusSnapshot cloned = await git.GetStatusSnapshotAsync(cloneDestination);
                Assert.Null(cloned.Error);
                Assert.True(cloned.Summary.IsClean);
                Assert.True(await host.FileExistsAsync(host.CombinePath(host.CombinePath(cloneDestination, ".git"), "HEAD")));
            }
            finally
            {
                await host.DeleteAsync(cloneParent);
            }

            // Hook text can be read and written with an executable mode on the remote.
            var hooks = host.CombinePath(gitDir, "hooks");
            await host.CreateDirectoryAsync(hooks);
            var hookPath = host.CombinePath(hooks, "pre-commit");
            Assert.True((await host.WriteTextFileAsync(hookPath, "#!/bin/sh\nexit 0\n", makeExecutable: true)).Success);
            Assert.Contains("exit 0", await host.ReadTextFileAsync(hookPath) ?? string.Empty);
            Assert.Equal(0, (await host.RunAsync("/bin/sh", root, ["-c", "test -x " + PosixShell.QuotePath(hookPath)])).ExitCode);
        }
        finally
        {
            await host.DeleteAsync(root);
            await host.DeleteAsync(worktree);
        }
    }

    [Fact]
    public async Task View_model_opens_and_restores_a_remote_repository()
    {
        WslGitHost? host = await TryGetWslAsync();
        if (host is null)
        {
            return;
        }

        var root = "/tmp/avgit vm " + Guid.NewGuid().ToString("N");
        var settingsPath = Path.Combine(Path.GetTempPath(), "avgit-remote-vm-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Assert.True((await host.CreateDirectoryAsync(root)).Success);
            var git = new GitRepoHandler(host);
            Assert.True((await git.InitAsync(root)).Success);
            await git.RunAsync(root, ["config", "user.name", "Remote Tester"]);
            await git.RunAsync(root, ["config", "user.email", "remote@example.com"]);
            await git.RunAsync(root, ["config", "commit.gpgsign", "false"]);
            Assert.True((await host.WriteTextFileAsync(host.CombinePath(root, "readme.txt"), "first\n")).Success);
            StatusSnapshot initial = await git.GetStatusSnapshotAsync(root);
            Assert.True((await git.StageAsync(root, initial.Unstaged)).Success);
            Assert.True((await git.CommitAsync(root, "initial commit")).Success);
            Assert.True((await host.WriteTextFileAsync(host.CombinePath(root, "readme.txt"), "changed\n")).Success);

            var settings = new AppSettingsService(settingsPath);
            settings.Settings.AutoRefresh = false;
            var connection = new ConnectionSetting
            {
                Id = "wsl-test-connection",
                Name = "Test WSL",
                Kind = "wsl",
                Target = host.Distribution,
                DefaultDirectory = root,
                GitExecutable = "git"
            };
            settings.Settings.Connections.Add(connection);
            settings.Settings.SelectedSourceId = connection.Id;
            settings.Save();
            var dialogs = new FakeDialogService();
            var vm = new MainWindowViewModel(settings, dialogs);
            await WaitForAsync(() => vm.Sources.Count > 0);
            Assert.Equal(connection.Id, vm.SelectedSource.Id);
            Assert.Contains(vm.Sources, s => s.Id == connection.Id && s.Name == "Test WSL" && s.IsRemote);
            Assert.Contains(vm.Sources, s => !s.IsRemote);
            Assert.DoesNotContain(vm.Sources, s => s.Id == "wsl-distro:" + host.Distribution);
            (bool sourceOk, string sourceMessage) = await vm.TestConnectionAsync(connection);
            Assert.True(sourceOk, sourceMessage);

            var location = new RemoteRepositorySetting
            {
                ConnectionId = connection.Id,
                Kind = "wsl",
                Target = host.Distribution,
                Path = root,
                GitExecutable = "git"
            };
            await vm.OpenOnHostAsync(host, location, root);

            Assert.Empty(dialogs.Messages);
            RepositoryViewModel repository = Assert.IsType<RepositoryViewModel>(vm.Repository);
            Assert.True(repository.Host.IsRemote);
            Assert.Equal(host.NormalizePath(root), repository.Path);
            Assert.Equal(host.GetFileName(root), repository.Name);
            Assert.NotNull(repository.RemoteLocation);
            Assert.Equal(connection.Id, repository.RemoteLocation!.ConnectionId);
            Assert.NotEmpty(repository.LogRows);
            Assert.Single(repository.UnstagedFiles);
            Assert.Equal(host.CombinePath(root, "readme.txt"), repository.UnstagedFiles[0].FullPath);
            Assert.Contains(settings.Settings.RecentRemoteRepositories,
                r => r.IsWsl && r.ConnectionId == connection.Id && r.Target == host.Distribution && r.Path == root);
            Assert.Contains(settings.Settings.OpenRemoteRepositories,
                r => r.IsWsl && r.ConnectionId == connection.Id && r.Target == host.Distribution && r.Path == root);

            // Reopening from persisted settings restores the remote tab lazily and loads it.
            var restoredSettings = new AppSettingsService(settingsPath);
            var restored = new MainWindowViewModel(restoredSettings, new FakeDialogService());
            await restored.RestoreOpenTabsAsync();
            RepositoryViewModel restoredRepo = Assert.Single(restored.Repositories);
            Assert.Equal(repository.Path, restoredRepo.Path);
            Assert.True(restoredRepo.Host.IsRemote);
            Assert.NotEmpty(restoredRepo.LogRows);
            Assert.Single(restoredRepo.UnstagedFiles);

            // Selecting the local source is persisted for the Source menu.
            SourceOption localSource = vm.Sources.First(s => !s.IsRemote);
            vm.SelectSource(localSource);
            Assert.Equal("local", settings.Settings.SelectedSourceId);

            repository.Dispose();
            restoredRepo.Dispose();
        }
        finally
        {
            await host.DeleteAsync(root);
            try
            {
                File.Delete(settingsPath);
            }
            catch (IOException)
            {
                // Best-effort test cleanup.
            }
        }
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        long started = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - started > timeoutMs)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            await Task.Delay(25);
        }
    }

    private static async Task<WslGitHost?> TryGetWslAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            IReadOnlyList<string> distributions = await WslGitHost.ListDistributionsAsync();
            foreach (var distribution in distributions)
            {
                var host = new WslGitHost(distribution);
                ProcessResult result = await host.RunAsync("git", "/", ["--version"]);
                if (result.Success)
                {
                    return host;
                }
            }
        }
        catch
        {
            // WSL is optional; tests skip when it is not usable.
        }

        return null;
    }
}
