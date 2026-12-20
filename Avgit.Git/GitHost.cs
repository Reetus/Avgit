using System.Text;

namespace Avgit.Git;

public enum GitHostKind
{
    Local,
    Wsl,
    Ssh
}

/// <summary>A file read from a host. Data holds at most the requested prefix; TooLarge means more bytes exist.</summary>
public sealed record HostFileResult(byte[]? Data, string? Error, bool TooLarge)
{
    public bool Success => Data is not null;
}

/// <summary>
/// Where git and repository files live. The local host uses the current machine;
/// WSL and SSH hosts run commands and file operations on a POSIX machine.
/// </summary>
public interface IGitHost
{
    string Id { get; }
    string DisplayName { get; }
    GitHostKind Kind { get; }
    bool IsRemote => Kind != GitHostKind.Local;
    bool IsWindows { get; }
    bool IsCaseSensitive { get; }
    string PathSeparator { get; }
    StringComparison PathComparison { get; }

    string CombinePath(string root, string relativePath);
    string NormalizePath(string path);
    bool IsPathRooted(string path);
    string GetFileName(string path);
    string? GetDirectoryName(string path);
    bool PathEquals(string left, string right);

    Task<ProcessResult> RunAsync(string executable, string workingDirectory, IReadOnlyList<string> arguments,
        string? standardInput = null, IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default);

    Task<BinaryProcessResult> RunBytesAsync(string executable, string workingDirectory,
        IReadOnlyList<string> arguments, long maxBytes,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default);

    Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default);
    Task<bool> DirectoryExistsAsync(string path, CancellationToken cancellationToken = default);
    Task<IReadOnlySet<string>> ExistingPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default);
    Task<HostFileResult> ReadFileAsync(string path, long maxBytes, CancellationToken cancellationToken = default);
    Task<string?> ReadTextFileAsync(string path, CancellationToken cancellationToken = default);
    Task<ProcessResult> WriteTextFileAsync(string path, string contents, bool makeExecutable = false,
        CancellationToken cancellationToken = default);
    Task<ProcessResult> DeleteAsync(string path, CancellationToken cancellationToken = default);
    Task<ProcessResult> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default);
    Task<int> CountFilesAsync(string directory, int cap, CancellationToken cancellationToken = default);
}

/// <summary>Runs git and reads files on the machine Avgit itself is running on.</summary>
public sealed class LocalGitHost : IGitHost
{
    public const int TextFileLimit = 4 * 1024 * 1024;

    public string Id => "local";
    public string DisplayName => "Local";
    public GitHostKind Kind => GitHostKind.Local;
    public bool IsRemote => false;
    public bool IsWindows => OperatingSystem.IsWindows();
    public bool IsCaseSensitive => !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS();
    public string PathSeparator => Path.DirectorySeparatorChar.ToString();
    public StringComparison PathComparison => IsCaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public string CombinePath(string root, string relativePath)
        => Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public string NormalizePath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public bool IsPathRooted(string path) => Path.IsPathRooted(path);

    public string GetFileName(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetFileName(trimmed.Length == 0 ? path : trimmed);
    }

    public string? GetDirectoryName(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetDirectoryName(trimmed.Length == 0 ? path : trimmed);
    }

    public bool PathEquals(string left, string right)
        => string.Equals(NormalizePath(left), NormalizePath(right), PathComparison);

    public Task<ProcessResult> RunAsync(string executable, string workingDirectory, IReadOnlyList<string> arguments,
        string? standardInput = null, IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
        => ProcessRunner.RunAsync(executable, workingDirectory, arguments, standardInput, environment, cancellationToken);

    public Task<BinaryProcessResult> RunBytesAsync(string executable, string workingDirectory,
        IReadOnlyList<string> arguments, long maxBytes,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default)
        => ProcessRunner.RunBytesAsync(executable, workingDirectory, arguments, maxBytes, environment, cancellationToken);

    public Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(File.Exists(path));
    }

    public Task<bool> DirectoryExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Directory.Exists(path));
    }

    public Task<IReadOnlySet<string>> ExistingPathsAsync(IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        HashSet<string> existing = new(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                existing.Add(path);
            }
        }

        return Task.FromResult<IReadOnlySet<string>>(existing);
    }

    public Task<HostFileResult> ReadFileAsync(string path, long maxBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long limit = Math.Max(maxBytes, 0);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            var tooLarge = false;
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (buffer.Length + read > limit)
                {
                    var keep = (int)Math.Max(0, limit - buffer.Length);
                    if (keep > 0)
                    {
                        buffer.Write(chunk, 0, keep);
                    }

                    tooLarge = true;
                    break;
                }

                buffer.Write(chunk, 0, read);
            }

            return Task.FromResult(new HostFileResult(buffer.ToArray(), null, tooLarge));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Task.FromResult(new HostFileResult(null, ex.Message, false));
        }
    }

    public async Task<string?> ReadTextFileAsync(string path, CancellationToken cancellationToken = default)
    {
        HostFileResult result = await ReadFileAsync(path, TextFileLimit, cancellationToken).ConfigureAwait(false);
        return result.Data is null ? null : DecodeUtf8(result.Data);
    }

    public Task<ProcessResult> WriteTextFileAsync(string path, string contents, bool makeExecutable = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            File.WriteAllText(path, contents, new UTF8Encoding(false));
            if (makeExecutable && !OperatingSystem.IsWindows())
            {
                UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
                File.SetUnixFileMode(path, mode);
            }

            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Task.FromResult(new ProcessResult(-1, string.Empty, ex.Message));
        }
    }

    public Task<ProcessResult> DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Task.FromResult(new ProcessResult(-1, string.Empty, ex.Message));
        }
    }

    public Task<ProcessResult> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            Directory.CreateDirectory(path);
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Task.FromResult(new ProcessResult(-1, string.Empty, ex.Message));
        }
    }

    public Task<int> CountFilesAsync(string directory, int cap, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return Task.FromResult(Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Take(Math.Max(cap, 0)).Count());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Task.FromResult(0);
        }
    }

    internal static string DecodeUtf8(byte[] data)
    {
        var offset = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(data, offset, data.Length - offset);
    }
}
