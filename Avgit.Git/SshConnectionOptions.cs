namespace Avgit.Git;

public enum SshAuthMethod
{
    /// <summary>OpenSSH config, default keys, certificates, agent and Kerberos.</summary>
    OpenSshConfig,
    PrivateKey,
    Certificate,
    Password,
    Agent
}

/// <summary>Info shown when an SSH server host key is unknown or changed.</summary>
public sealed record SshHostKeyInfo(string HostName, int Port, string KeyType, string Fingerprint, bool Changed);

/// <summary>
/// Authentication and connection settings for an SSH host. Secrets are supplied
/// in memory or through prompt callbacks and are never persisted here.
/// </summary>
public sealed record SshConnectionOptions
{
    public string Target { get; init; } = string.Empty;
    public string User { get; init; } = string.Empty;
    public int Port { get; init; }
    public string GitExecutable { get; init; } = "git";
    public SshAuthMethod AuthMethod { get; init; } = SshAuthMethod.OpenSshConfig;
    public string PrivateKeyPath { get; init; } = string.Empty;
    public string CertificatePath { get; init; } = string.Empty;
    public bool UseOpenSshConfig { get; init; } = true;
    public string? Password { get; init; }
    public string? Passphrase { get; init; }

    /// <summary>Asks for a password/passphrase; <paramref name="label"/> describes what is required.</summary>
    public Func<string, CancellationToken, ValueTask<string?>>? SecretPrompt { get; init; }

    /// <summary>Asks whether to trust an unknown host key, or reports a changed one.</summary>
    public Func<SshHostKeyInfo, CancellationToken, ValueTask<bool>>? HostKeyPrompt { get; init; }
}
