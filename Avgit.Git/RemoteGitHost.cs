using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tmds.Ssh;

namespace Avgit.Git;

/// <summary>Safe quoting for POSIX shells: every argument is wrapped in single quotes.</summary>
public static class PosixShell
{
    public static string Quote(string value)
        => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>Quotes a path while letting a leading <c>~</c> expand to the remote HOME.</summary>
    public static string QuotePath(string path)
    {
        if (path == "~")
        {
            return "\"$HOME\"";
        }

        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            return "\"$HOME\"/" + Quote(path[2..]);
        }

        return Quote(path);
    }
}

/// <summary>
/// A git host on a POSIX machine. Subclasses only provide the transport (SSH or WSL)
/// that runs a shell script and returns its output.
/// </summary>
public abstract class PosixGitHost : IGitHost
{
    protected PosixGitHost(string id, string displayName, string gitExecutable)
    {
        Id = id;
        DisplayName = displayName;
        GitExecutable = string.IsNullOrWhiteSpace(gitExecutable) ? "git" : gitExecutable.Trim();
    }

    public string Id { get; }
    public string DisplayName { get; }
    public string GitExecutable { get; }
    public abstract GitHostKind Kind { get; }
    public bool IsRemote => Kind != GitHostKind.Local;
    public bool IsWindows => false;
    public bool IsCaseSensitive => true;
    public string PathSeparator => "/";
    public StringComparison PathComparison => StringComparison.Ordinal;

    public string CombinePath(string root, string relativePath)
        => NormalizePosix(root, relativePath);

    public string NormalizePath(string path) => NormalizePosix(path);

    public bool IsPathRooted(string path)
        => path.StartsWith('/') || path == "~" || path.StartsWith("~/", StringComparison.Ordinal);

    public string GetFileName(string path)
    {
        var trimmed = TrimTrailingSlashes(path);
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    public string? GetDirectoryName(string path)
    {
        var trimmed = TrimTrailingSlashes(path);
        var slash = trimmed.LastIndexOf('/');
        if (slash < 0)
        {
            return null;
        }

        return slash == 0 ? "/" : trimmed[..slash];
    }

    public bool PathEquals(string left, string right)
        => string.Equals(NormalizePosix(left), NormalizePosix(right), StringComparison.Ordinal);

    public Task<ProcessResult> RunAsync(string executable, string workingDirectory, IReadOnlyList<string> arguments,
        string? standardInput = null, IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
        => ExecuteScriptAsync(BuildExecScript(workingDirectory, executable, arguments, environment), standardInput,
            cancellationToken);

    public Task<BinaryProcessResult> RunBytesAsync(string executable, string workingDirectory,
        IReadOnlyList<string> arguments, long maxBytes,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default)
        => ExecuteScriptBytesAsync(BuildExecScript(workingDirectory, executable, arguments, environment),
            maxBytes, cancellationToken);

    protected abstract Task<ProcessResult> ExecuteScriptAsync(string script, string? standardInput,
        CancellationToken cancellationToken);

    protected abstract Task<BinaryProcessResult> ExecuteScriptBytesAsync(string script, long maxBytes,
        CancellationToken cancellationToken);

    private static string BuildExecScript(string workingDirectory, string executable,
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment)
    {
        var builder = new StringBuilder();
        builder.Append("cd -- ").Append(PosixShell.QuotePath(workingDirectory))
            .Append(" 2>/dev/null || exit 125\n");
        builder.Append("exec env");
        var merged = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GCM_INTERACTIVE"] = "never",
            ["GIT_EDITOR"] = "true",
            ["GIT_SEQUENCE_EDITOR"] = "true",
            ["GIT_MERGE_AUTOEDIT"] = "no",
            ["LANG"] = "en_US.UTF-8",
            ["LANGUAGE"] = "en"
        };
        if (environment is not null)
        {
            foreach (KeyValuePair<string, string> pair in environment)
            {
                merged[pair.Key] = pair.Value;
            }
        }

        foreach (KeyValuePair<string, string> pair in merged)
        {
            builder.Append(' ').Append(PosixShell.Quote(pair.Key + "=" + pair.Value));
        }

        builder.Append(' ').Append(PosixShell.Quote(executable));
        foreach (var argument in arguments)
        {
            builder.Append(' ').Append(PosixShell.Quote(argument));
        }

        builder.Append('\n');
        return builder.ToString();
    }

    public async Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
        => (await ExecuteScriptAsync("test -e " + PosixShell.QuotePath(path), null, cancellationToken).ConfigureAwait(false)).ExitCode == 0;

    public async Task<bool> DirectoryExistsAsync(string path, CancellationToken cancellationToken = default)
        => (await ExecuteScriptAsync("test -d " + PosixShell.QuotePath(path), null, cancellationToken).ConfigureAwait(false)).ExitCode == 0;

    public async Task<IReadOnlySet<string>> ExistingPathsAsync(IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        HashSet<string> existing = new(StringComparer.Ordinal);
        if (paths.Count == 0)
        {
            return existing;
        }

        // One remote round trip for several marker-file checks (operation detection, commit-graph).
        var builder = new StringBuilder();
        foreach (var path in paths)
        {
            builder.Append("if [ -e ").Append(PosixShell.QuotePath(path)).Append(" ]; then printf '%s\\0' ")
                .Append(PosixShell.Quote(path)).Append("; fi\n");
        }

        ProcessResult result = await ExecuteScriptAsync(builder.ToString(), null, cancellationToken).ConfigureAwait(false);
        if (result.Success)
        {
            foreach (var item in result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                existing.Add(item);
            }
        }

        return existing;
    }

    public async Task<HostFileResult> ReadFileAsync(string path, long maxBytes, CancellationToken cancellationToken = default)
    {
        long limit = Math.Max(maxBytes, 0);
        long readSize = limit >= int.MaxValue - 1 ? int.MaxValue - 1 : limit + 1;
        BinaryProcessResult result = await ExecuteScriptBytesAsync(
            "head -c " + readSize.ToString(CultureInfo.InvariantCulture) + " -- " + PosixShell.QuotePath(path),
            readSize, cancellationToken).ConfigureAwait(false);
        if (result.TooLarge)
        {
            // head -c should never exceed readSize, but treat an overshoot as a truncated result.
            return new HostFileResult([], null, true);
        }

        if (!result.Success)
        {
            var error = string.IsNullOrWhiteSpace(result.Error) ? $"exit {result.ExitCode}" : result.Error;
            return new HostFileResult(null, error, false);
        }

        if (result.Output.Length > limit)
        {
            var data = new byte[limit];
            Array.Copy(result.Output, data, limit);
            return new HostFileResult(data, null, true);
        }

        return new HostFileResult(result.Output, null, false);
    }

    public async Task<string?> ReadTextFileAsync(string path, CancellationToken cancellationToken = default)
    {
        HostFileResult result = await ReadFileAsync(path, LocalGitHost.TextFileLimit, cancellationToken).ConfigureAwait(false);
        return result.Data is null ? null : LocalGitHost.DecodeUtf8(result.Data);
    }

    public async Task<ProcessResult> WriteTextFileAsync(string path, string contents, bool makeExecutable = false,
        CancellationToken cancellationToken = default)
    {
        var script = "cat > " + PosixShell.QuotePath(path);
        if (makeExecutable)
        {
            script += " && chmod 755 -- " + PosixShell.QuotePath(path);
        }

        script += "\n";
        return await ExecuteScriptAsync(script, contents, cancellationToken).ConfigureAwait(false);
    }

    public Task<ProcessResult> DeleteAsync(string path, CancellationToken cancellationToken = default)
        => ExecuteScriptAsync("rm -rf -- " + PosixShell.QuotePath(path), null, cancellationToken);

    public Task<ProcessResult> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
        => ExecuteScriptAsync("mkdir -p -- " + PosixShell.QuotePath(path), null, cancellationToken);

    public async Task<int> CountFilesAsync(string directory, int cap, CancellationToken cancellationToken = default)
    {
        var count = Math.Max(cap, 0);
        ProcessResult result = await ExecuteScriptAsync(
            "find " + PosixShell.QuotePath(directory) + " -type f 2>/dev/null | head -n "
            + count.ToString(CultureInfo.InvariantCulture) + " | wc -l",
            null, cancellationToken).ConfigureAwait(false);
        return result.Success && int.TryParse(result.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
    }

    private static string TrimTrailingSlashes(string path)
    {
        if (path.Length == 0)
        {
            return path;
        }

        var end = path.Length;
        while (end > 1 && path[end - 1] == '/')
        {
            end--;
        }

        return path[..end];
    }

    private static string NormalizePosix(string path, string? append = null)
    {
        if (string.IsNullOrEmpty(path) && string.IsNullOrEmpty(append))
        {
            return string.Empty;
        }

        var combined = string.IsNullOrEmpty(append) ? path : CombineRaw(path, append);
        return CollapsePosix(combined);
    }

    private static string CombineRaw(string root, string relative)
    {
        var rel = relative.Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0)
        {
            return root;
        }

        if (root.Length == 0)
        {
            return rel;
        }

        return root.EndsWith('/') ? root + rel : root + "/" + rel;
    }

    private static string CollapsePosix(string path)
    {
        var home = path == "~" || path.StartsWith("~/", StringComparison.Ordinal);
        var rest = home ? path[1..] : path;
        var absolute = rest.StartsWith('/');
        var segments = new List<string>();
        foreach (var segment in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count > 0 && segments[^1] != "..")
                {
                    segments.RemoveAt(segments.Count - 1);
                }
                else if (!absolute)
                {
                    segments.Add(segment);
                }

                continue;
            }

            segments.Add(segment);
        }

        var joined = string.Join('/', segments);
        var result = absolute ? "/" + joined : joined;
        if (home)
        {
            result = result.Length == 0 ? "~" : "~" + (result.StartsWith('/') ? result : "/" + result);
        }

        return result.Length == 0 && !absolute ? (home ? "~" : string.Empty) : result;
    }
}

/// <summary>
/// Runs git on a remote machine through a single managed SSH connection. All
/// commands, file reads and writes are multiplexed as channels over that one
/// connection, using the user's OpenSSH config, keys, agent and known_hosts.
/// </summary>
public sealed class SshGitHost : PosixGitHost, IDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(10);
    private readonly SshClient _client;
    private readonly SshConnectionOptions _options;

    public SshGitHost(string target, string gitExecutable = "git", int port = 0, string? identityFile = null)
        : this(new SshConnectionOptions
        {
            Target = target,
            GitExecutable = gitExecutable,
            Port = port,
            AuthMethod = string.IsNullOrWhiteSpace(identityFile) ? SshAuthMethod.OpenSshConfig : SshAuthMethod.PrivateKey,
            PrivateKeyPath = identityFile ?? string.Empty
        })
    {
    }

    public SshGitHost(SshConnectionOptions options)
        : base("ssh:" + ValidateTarget(options.Target), "SSH " + options.Target.Trim(),
            string.IsNullOrWhiteSpace(options.GitExecutable) ? "git" : options.GitExecutable.Trim())
    {
        _options = options with
        {
            Target = options.Target.Trim(),
            User = options.User.Trim(),
            PrivateKeyPath = ExpandLocalPath(options.PrivateKeyPath),
            CertificatePath = ExpandLocalPath(options.CertificatePath)
        };
        Target = _options.Target;
        Port = _options.Port;
        User = _options.User;
        IdentityFile = string.IsNullOrWhiteSpace(_options.PrivateKeyPath) ? null : _options.PrivateKeyPath;
        if (_options.AuthMethod is SshAuthMethod.PrivateKey or SshAuthMethod.Certificate
            && string.IsNullOrWhiteSpace(_options.PrivateKeyPath))
        {
            throw new ArgumentException("A private key file is required for key authentication.", nameof(options));
        }

        if (_options.AuthMethod == SshAuthMethod.Certificate
            && string.IsNullOrWhiteSpace(_options.CertificatePath))
        {
            throw new ArgumentException("A certificate file is required for certificate authentication.", nameof(options));
        }

        if (_options.AuthMethod is SshAuthMethod.PrivateKey or SshAuthMethod.Certificate)
        {
            ValidateKeyFile(_options.PrivateKeyPath);
        }

        if (_options.AuthMethod == SshAuthMethod.Certificate && !File.Exists(_options.CertificatePath))
        {
            throw new ArgumentException(string.Format(GitStrings.Ssh_CertificateFileMissing, _options.CertificatePath));
        }

        SshClientSettings? configuredSettings = null;
        var config = new SshConfigSettings
        {
            AutoReconnect = true,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        if (!_options.UseOpenSshConfig)
        {
            config.ConfigFilePaths = [];
        }

        if (!string.IsNullOrWhiteSpace(_options.User))
        {
            config.Options[SshConfigOption.User] = new SshConfigOptionValue(_options.User);
        }

        if (_options.Port > 0)
        {
            config.Options[SshConfigOption.Port] = new SshConfigOptionValue(
                _options.Port.ToString(CultureInfo.InvariantCulture));
        }

        if (_options.AuthMethod == SshAuthMethod.OpenSshConfig && IdentityFile is not null && !_options.UseOpenSshConfig)
        {
            config.Options[SshConfigOption.IdentityFile] = new SshConfigOptionValue(IdentityFile);
        }

        config.PasswordPrompt = async (context, cancellationToken) =>
        {
            if (_options.SecretPrompt is null)
            {
                return string.Empty;
            }

            var label = $"Password for {context.ConnectionInfo.UserName}@{context.ConnectionInfo.HostName}";
            return await PromptSecretAsync(label, cancellationToken).ConfigureAwait(false) ?? string.Empty;
        };

        config.PostConfigure = context =>
        {
            SshClientSettings settings = context.Settings;
            settings.NonInteractive = _options.SecretPrompt is null && _options.HostKeyPrompt is null;
            settings.AutoReconnect = true;
            settings.ConnectTimeout = TimeSpan.FromSeconds(15);
            settings.KeepAliveInterval = TimeSpan.FromSeconds(30);
            settings.KeepAliveCountMax = 3;
            settings.UpdateKnownHostsFileAfterAuthentication = false;
            if (!context.IsProxy)
            {
                configuredSettings = settings;
            }

            settings.HostAuthentication = async (hostContext, cancellationToken) =>
            {
                var key = hostContext.ConnectionInfo.ServerKey.Key;
                var info = new SshHostKeyInfo(
                    hostContext.ConnectionInfo.HostName,
                    hostContext.ConnectionInfo.Port,
                    key.Type,
                    key.SHA256FingerPrint,
                    hostContext.KnownHostResult == KnownHostResult.Changed);
                if (_options.HostKeyPrompt is null)
                {
                    return false;
                }

                bool trusted = await _options.HostKeyPrompt(info, cancellationToken).ConfigureAwait(false);
                if (trusted && !info.Changed && !hostContext.ConnectionInfo.IsProxy && configuredSettings is not null)
                {
                    configuredSettings.UpdateKnownHostsFileAfterAuthentication = true;
                }

                return trusted;
            };

            if (context.IsProxy)
            {
                return;
            }

            switch (_options.AuthMethod)
            {
                case SshAuthMethod.PrivateKey:
                    settings.Credentials = [CreatePrivateKeyCredential(_options.PrivateKeyPath)];
                    break;
                case SshAuthMethod.Certificate:
                    settings.Credentials =
                    [
                        new CertificateCredential(_options.CertificatePath,
                            CreatePrivateKeyCredential(_options.PrivateKeyPath))
                    ];
                    break;
                case SshAuthMethod.Password:
                    settings.Credentials = [CreatePasswordCredential()];
                    break;
                case SshAuthMethod.Agent:
                    settings.Credentials = [new SshAgentCredentials()];
                    break;
                case SshAuthMethod.OpenSshConfig:
                default:
                    // Keep the credentials derived from OpenSSH config/defaults.
                    break;
            }
        };
        _client = new SshClient(Target, config);
    }

    public string Target { get; }
    public int Port { get; }
    public string User { get; }
    public string? IdentityFile { get; }
    public override GitHostKind Kind => GitHostKind.Ssh;

    private static string ValidateTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            throw new ArgumentException("An SSH host is required.", nameof(target));
        }

        var trimmed = target.Trim();
        if (trimmed.StartsWith('-') || trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new ArgumentException("The SSH host is not valid.", nameof(target));
        }

        return trimmed;
    }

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

    private static void ValidateKeyFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new ArgumentException(string.Format(GitStrings.Ssh_KeyFileMissing, path));
        }

        string text = File.ReadAllText(path);
        if (text.Contains("PuTTY-User-Key-File", StringComparison.Ordinal))
        {
            throw new NotSupportedException(string.Format(GitStrings.Ssh_KeyFormatUnsupported, "PuTTY PPK", path));
        }

        if (text.Contains("Proc-Type: 4,ENCRYPTED", StringComparison.Ordinal))
        {
            throw new NotSupportedException(string.Format(GitStrings.Ssh_PemEncryptedUnsupported, path));
        }

        bool supported = text.Contains("BEGIN OPENSSH PRIVATE KEY", StringComparison.Ordinal)
                         || text.Contains("BEGIN RSA PRIVATE KEY", StringComparison.Ordinal)
                         || text.Contains("BEGIN EC PRIVATE KEY", StringComparison.Ordinal)
                         || text.Contains("BEGIN PRIVATE KEY", StringComparison.Ordinal)
                         || text.Contains("BEGIN ENCRYPTED PRIVATE KEY", StringComparison.Ordinal);
        if (!supported)
        {
            var firstLine = text.Split('\n').FirstOrDefault()?.Trim() ?? string.Empty;
            throw new NotSupportedException(string.Format(GitStrings.Ssh_KeyFormatUnsupported,
                firstLine.Length > 0 ? firstLine : Path.GetFileName(path), path));
        }
    }

    private async ValueTask<string?> PromptSecretAsync(string label, CancellationToken cancellationToken)
    {
        if (_options.SecretPrompt is null)
        {
            return null;
        }

        return await _options.SecretPrompt(label, cancellationToken).ConfigureAwait(false);
    }

    private PrivateKeyCredential CreatePrivateKeyCredential(string keyPath)
    {
        string text = File.ReadAllText(keyPath);
        if (text.Contains("BEGIN OPENSSH PRIVATE KEY", StringComparison.Ordinal))
        {
            return new PrivateKeyCredential(keyPath, GetPassphrase, queryKey: true);
        }

        return new PemPrivateKeyCredential(keyPath, GetPassphrase);
    }

    private string GetPassphrase()
    {
        if (_options.Passphrase is not null)
        {
            return _options.Passphrase;
        }

        if (_options.SecretPrompt is not null)
        {
            // Don't cache a prompted passphrase: a wrong value must be re-prompted on the next attempt.
            return Task.Run(() => _options.SecretPrompt(
                $"Passphrase for {Path.GetFileName(_options.PrivateKeyPath)}", CancellationToken.None).AsTask())
                .GetAwaiter().GetResult() ?? string.Empty;
        }

        return string.Empty;
    }

    private string DescribeSshError(Exception exception)
    {
        var message = exception.Message;
        if (message.Contains("skipped: publickey", StringComparison.OrdinalIgnoreCase)
            || message.Contains("No methods failed", StringComparison.OrdinalIgnoreCase))
        {
            message = message + " " + GitStrings.Ssh_PublicKeySkippedHint;
        }

        return message;
    }

    private PasswordCredential CreatePasswordCredential()
    {
        if (!string.IsNullOrEmpty(_options.Password))
        {
            return new PasswordCredential(_options.Password);
        }

        return new PasswordCredential(async (context, cancellationToken) =>
        {
            var label = $"Password for {context.ConnectionInfo.UserName}@{context.ConnectionInfo.HostName}";
            return await PromptSecretAsync(label, cancellationToken).ConfigureAwait(false) ?? string.Empty;
        });
    }

    private static string CommandFor(string script) => "sh -c " + PosixShell.Quote(script);

    protected override async Task<ProcessResult> ExecuteScriptAsync(string script, string? standardInput,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        RemoteProcess? process = null;
        try
        {
            process = await _client.ExecuteAsync(CommandFor(script), timeout.Token).ConfigureAwait(false);
            Task<(string StandardOutput, string StandardError)> readTask =
                process.ReadToEndAsStringAsync(timeout.Token).AsTask();
            if (standardInput is not null)
            {
                try
                {
                    await process.WriteAsync(standardInput, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SshConnectionClosedException)
                {
                    // The remote command exited before reading all input; its output
                    // and exit code still describe what happened.
                }
            }

            TryWriteEof(process);
            (string stdout, string stderr) = await readTask.ConfigureAwait(false);
            int exitCode = await process.GetExitCodeAsync(timeout.Token).ConfigureAwait(false);
            return new ProcessResult(exitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            TryTerminate(process);
            return new ProcessResult(-1, string.Empty,
                string.Format(GitStrings.Process_CancelledOrTimedOut, "ssh"))
            {
                Cancelled = cancellationToken.IsCancellationRequested
            };
        }
        catch (Exception ex)
        {
            TryTerminate(process);
            return new ProcessResult(-1, string.Empty, DescribeSshError(ex));
        }
        finally
        {
            process?.Dispose();
        }
    }

    protected override async Task<BinaryProcessResult> ExecuteScriptBytesAsync(string script, long maxBytes,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        RemoteProcess? process = null;
        try
        {
            process = await _client.ExecuteAsync(CommandFor(script), timeout.Token).ConfigureAwait(false);
            TryWriteEof(process);
            using var stderr = new MemoryStream();
            using Stream stdout = process.ReadAsStream(new StderrHandler(stderr));
            using var output = new MemoryStream();
            var chunk = new byte[81920];
            var tooLarge = false;
            int read;
            while ((read = await stdout.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > maxBytes)
                {
                    tooLarge = true;
                    TrySignalTerminate(process);
                    break;
                }

                output.Write(chunk, 0, read);
            }

            int exitCode = -1;
            if (!tooLarge)
            {
                exitCode = await process.GetExitCodeAsync(timeout.Token).ConfigureAwait(false);
            }

            var error = stderr.Length == 0 ? string.Empty : LocalGitHost.DecodeUtf8(stderr.ToArray());
            return new BinaryProcessResult(exitCode, tooLarge ? [] : output.ToArray(), error)
            {
                TooLarge = tooLarge
            };
        }
        catch (OperationCanceledException)
        {
            TryTerminate(process);
            return new BinaryProcessResult(-1, [], string.Format(GitStrings.Process_CancelledOrTimedOut, "ssh"))
            {
                Cancelled = cancellationToken.IsCancellationRequested
            };
        }
        catch (Exception ex)
        {
            TryTerminate(process);
            return new BinaryProcessResult(-1, [], DescribeSshError(ex));
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void TryWriteEof(RemoteProcess process)
    {
        try
        {
            process.WriteEof();
        }
        catch (Exception ex) when (ex is IOException or SshConnectionClosedException)
        {
            // The process exited before input was closed.
        }
    }

    private static void TryTerminate(RemoteProcess? process)
    {
        if (process is null)
        {
            return;
        }

        TrySignalTerminate(process);
    }

    private static void TrySignalTerminate(RemoteProcess process)
    {
        try
        {
            process.SendSignal("TERM");
        }
        catch
        {
            // The process may already have exited or the connection may be gone.
        }
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// Loads legacy PEM/PKCS private keys (RSA and ECDSA) that Tmds.Ssh does not
/// parse itself. OpenSSH-format keys still use Tmds.Ssh's built-in loader.
/// </summary>
internal sealed class PemPrivateKeyCredential : PrivateKeyCredential
{
    public PemPrivateKeyCredential(string path, Func<string> passphraseProvider)
        : base(token => LoadKeyAsync(path, passphraseProvider), Path.GetFileName(path))
    {
    }

    private static ValueTask<Key> LoadKeyAsync(string path, Func<string> passphraseProvider)
    {
        try
        {
            string text = File.ReadAllText(path);
            bool encrypted = text.Contains("BEGIN ENCRYPTED PRIVATE KEY", StringComparison.Ordinal);
            string password = encrypted ? passphraseProvider() : string.Empty;

            if (encrypted)
            {
                RSA rsa = RSA.Create();
                try
                {
                    rsa.ImportFromEncryptedPem(text, password);
                    return ValueTask.FromResult(new Key(rsa));
                }
                catch (Exception ex) when (ex is CryptographicException or ArgumentException)
                {
                    rsa.Dispose();
                }

                ECDsa ecdsa = ECDsa.Create();
                try
                {
                    ecdsa.ImportFromEncryptedPem(text, password);
                    return ValueTask.FromResult(new Key(ecdsa));
                }
                catch (Exception ex) when (ex is CryptographicException or ArgumentException)
                {
                    ecdsa.Dispose();
                    throw;
                }
            }

            RSA plainRsa = RSA.Create();
            try
            {
                plainRsa.ImportFromPem(text);
                return ValueTask.FromResult(new Key(plainRsa));
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                plainRsa.Dispose();
            }

            ECDsa plainEcdsa = ECDsa.Create();
            try
            {
                plainEcdsa.ImportFromPem(text);
                return ValueTask.FromResult(new Key(plainEcdsa));
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                plainEcdsa.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            throw new NotSupportedException(string.Format(GitStrings.Ssh_KeyLoadFailed, path, ex.Message), ex);
        }
    }
}

/// <summary>Runs git inside a Windows Subsystem for Linux distribution through wsl.exe.</summary>
public sealed class WslGitHost : PosixGitHost
{
    private static readonly string LocalWorkingDirectory = Path.GetTempPath();
    private static readonly Dictionary<string, string> WslEnvironment = new(StringComparer.Ordinal)
    {
        ["WSL_UTF8"] = "1"
    };

    public WslGitHost(string distribution, string gitExecutable = "git", string wslExecutable = "wsl.exe")
        : base("wsl:" + ValidateDistribution(distribution), "WSL " + distribution.Trim(), gitExecutable)
    {
        Distribution = distribution.Trim();
        WslExecutable = string.IsNullOrWhiteSpace(wslExecutable) ? "wsl.exe" : wslExecutable.Trim();
    }

    public string Distribution { get; }
    public string WslExecutable { get; }
    public override GitHostKind Kind => GitHostKind.Wsl;

    private static string ValidateDistribution(string distribution)
    {
        if (string.IsNullOrWhiteSpace(distribution))
        {
            throw new ArgumentException("A WSL distribution is required.", nameof(distribution));
        }

        var trimmed = distribution.Trim();
        if (trimmed.StartsWith('-') || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("The WSL distribution name is not valid.", nameof(distribution));
        }

        return trimmed;
    }

    private IReadOnlyList<string> BuildArgs(string script)
        => ["-d", Distribution, "--", "sh", "-c", script];

    protected override Task<ProcessResult> ExecuteScriptAsync(string script, string? standardInput,
        CancellationToken cancellationToken)
        => ProcessRunner.RunAsync(WslExecutable, LocalWorkingDirectory, BuildArgs(script), standardInput,
            WslEnvironment, cancellationToken);

    protected override Task<BinaryProcessResult> ExecuteScriptBytesAsync(string script, long maxBytes,
        CancellationToken cancellationToken)
        => ProcessRunner.RunBytesAsync(WslExecutable, LocalWorkingDirectory, BuildArgs(script), maxBytes,
            WslEnvironment, cancellationToken);

    /// <summary>Installed WSL distribution names, in wsl.exe's order; empty when WSL is unavailable.</summary>
    public static async Task<IReadOnlyList<string>> ListDistributionsAsync(string wslExecutable = "wsl.exe",
        CancellationToken cancellationToken = default)
    {
        ProcessResult result = await ProcessRunner.RunAsync(wslExecutable, LocalWorkingDirectory, ["-l", "-q"], null,
            WslEnvironment, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            return [];
        }

        return [.. result.Output
            .Replace("\0", string.Empty, StringComparison.Ordinal)
            .Split('\n')
            .Select(line => line.Trim().Trim('\uFEFF'))
            .Where(line => line.Length > 0)
            .Distinct(StringComparer.Ordinal)];
    }
}

public static class GitHostFactory
{
    public static IGitHost CreateLocal() => new LocalGitHost();

    public static IGitHost CreateWsl(string distribution, string gitExecutable = "git")
        => new WslGitHost(distribution, gitExecutable);

    public static IGitHost CreateSsh(string target, string gitExecutable = "git", int port = 0,
        string? identityFile = null)
        => new SshGitHost(target, gitExecutable, port, identityFile);

    public static IGitHost CreateSsh(SshConnectionOptions options) => new SshGitHost(options);
}
