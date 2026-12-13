using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinFormsToAvalonia.Core.Scaffolding;

/// <summary>What <see cref="VirtualFileSystem.WriteToDisk"/> does about a file that is already there.</summary>
public enum ExistingFileStrategy
{
    /// <summary>
    /// Never destroy a file someone edited: identical content is skipped, a file still exactly as
    /// the previous run generated it (per the manifest) is updated, and anything else is kept -
    /// the generated content written beside it as <c>&lt;name&gt;.w2a-new</c> for the user to merge.
    /// </summary>
    PreserveExisting,

    /// <summary>Write every generated file, replacing whatever is on disk.</summary>
    Overwrite,
}

/// <param name="Written">
/// Files written to their real path: new, the strategy was Overwrite, or the file on disk was still
/// exactly what the previous run generated.
/// </param>
/// <param name="Unchanged">Files already on disk with byte-identical content - not rewritten.</param>
/// <param name="Preserved">
/// Files kept as the user has them because the generated content differed. The generated version
/// sits next to each one under the same path plus <see cref="VirtualFileSystem.GeneratedFileSuffix"/>.
/// </param>
/// <param name="Pruned">
/// Files an earlier run generated, this one no longer does, and nobody had edited - deleted
/// because pruning was asked for.
/// </param>
/// <param name="Orphaned">
/// Files an earlier run generated and this one no longer does, left on disk: either pruning was not
/// asked for, or the file was edited since it was generated.
/// </param>
/// <param name="Failed">
/// Files that could not be written (locked by an IDE, no permission), each with the reason. The
/// rest of the run still lands, and the manifest keeps what it knew about these.
/// </param>
public sealed record WriteToDiskResult(
    IReadOnlyList<string> Written,
    IReadOnlyList<string> Unchanged,
    IReadOnlyList<string> Preserved,
    IReadOnlyList<string>? Pruned = null,
    IReadOnlyList<string>? Orphaned = null,
    IReadOnlyList<(string Path, string Reason)>? Failed = null)
{
    public IReadOnlyList<string> Pruned { get; } = Pruned ?? [];

    public IReadOnlyList<string> Orphaned { get; } = Orphaned ?? [];

    public IReadOnlyList<(string Path, string Reason)> Failed { get; } = Failed ?? [];
}

/// <summary>
/// In-memory staging area for generated project files. Every emitter writes here first;
/// this is what makes --dry-run trivial (render without touching disk) and what tests
/// assert against without filesystem races.
/// </summary>
public sealed class VirtualFileSystem
{
    /// <summary>Appended to a generated file whose real path already holds different content.</summary>
    public const string GeneratedFileSuffix = ".w2a-new";

    /// <summary>
    /// What the last run generated, and the hash of each file as generated - written into the output
    /// root on every run, so the next one can tell its own stale files from a human's.
    /// </summary>
    public const string ManifestFileName = ".w2a-manifest.json";

    private readonly Dictionary<string, string> _textFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _binaryFiles = new(StringComparer.Ordinal);

    /// <summary>Relative paths always use '/' as the separator, regardless of host OS.</summary>
    /// <remarks>
    /// Line endings are normalized to <c>\n</c>: the scaffolder's raw-string templates take theirs
    /// from however the repo was checked out, and copied original code brings its own, so the same
    /// conversion produced different bytes - and mixed endings in one file - on different machines.
    /// </remarks>
    public void AddText(string relativePath, string content)
    {
        var normalized = Normalize(relativePath);
        _textFiles[normalized] = NormalizeNewlines(content);
    }

    /// <summary>
    /// Stages a copied binary asset (a NotifyIcon's .ico, ...). Kept in its own dictionary so
    /// <see cref="Files"/>/<see cref="TryGetText"/> stay text-only for every caller that
    /// asserts on generated source.
    /// </summary>
    public void AddBinary(string relativePath, byte[] content)
    {
        var normalized = Normalize(relativePath);
        _binaryFiles[normalized] = content;
    }

    public bool TryGetText(string relativePath, out string content)
        => _textFiles.TryGetValue(Normalize(relativePath), out content!);

    public IReadOnlyDictionary<string, string> Files => _textFiles;

    public IReadOnlyDictionary<string, byte[]> BinaryFiles => _binaryFiles;

    public IEnumerable<string> RelativePaths =>
        _textFiles.Keys.Concat(_binaryFiles.Keys).OrderBy(p => p, StringComparer.Ordinal);

    /// <summary>
    /// The one and only place bytes hit disk.
    /// </summary>
    /// <remarks>
    /// Defaults to <see cref="ExistingFileStrategy.PreserveExisting"/> because this converter's
    /// whole premise is that a human migrates the output method by method: a re-run after that
    /// work has started must not silently delete it. A first conversion into an empty directory
    /// is unaffected either way - every file is new.
    /// </remarks>
    /// <param name="prune">
    /// Delete what an earlier run generated and this one no longer does (a Form removed or renamed
    /// in the source) - but only a file still exactly as it was generated. An edited one is a
    /// human's work and is only reported, in <see cref="WriteToDiskResult.Orphaned"/>.
    /// </param>
    public WriteToDiskResult WriteToDisk(
        string rootDirectory,
        ExistingFileStrategy existingFiles = ExistingFileStrategy.PreserveExisting,
        bool prune = false)
    {
        Directory.CreateDirectory(rootDirectory);
        var previous = ReadManifest(rootDirectory);

        var written = new List<string>();
        var unchanged = new List<string>();
        var preserved = new List<string>();
        var failed = new List<(string Path, string Reason)>();

        // Text is compared and hashed with line endings normalized: a generated project committed
        // through git with autocrlf comes back as CRLF, and a byte comparison then called every
        // single file "edited" - a *.w2a-new beside each one on the next run.
        foreach (var (relativePath, content) in _textFiles)
        {
            WriteOne(
                rootDirectory, relativePath, existingFiles, previous.GetValueOrDefault(relativePath),
                written, unchanged, preserved, failed,
                matchesDisk: path => NormalizeNewlines(File.ReadAllText(path)) == content,
                diskHash: path => TextHash(File.ReadAllText(path)),
                write: path => File.WriteAllText(path, content));
        }

        foreach (var (relativePath, content) in _binaryFiles)
        {
            WriteOne(
                rootDirectory, relativePath, existingFiles, previous.GetValueOrDefault(relativePath),
                written, unchanged, preserved, failed,
                matchesDisk: path => File.ReadAllBytes(path).AsSpan().SequenceEqual(content),
                diskHash: path => Hash(File.ReadAllBytes(path)),
                write: path => File.WriteAllBytes(path, content));
        }

        var current = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (relativePath, content) in _textFiles)
        {
            current[relativePath] = TextHash(content);
        }

        foreach (var (relativePath, content) in _binaryFiles)
        {
            current[relativePath] = Hash(content);
        }

        // A file that could not be written is not what this run generated: the manifest keeps
        // what the previous one recorded for it, or nothing.
        foreach (var (relativePath, _) in failed)
        {
            if (previous.TryGetValue(relativePath, out var before))
            {
                current[relativePath] = before;
            }
            else
            {
                current.Remove(relativePath);
            }
        }

        var pruned = new List<string>();
        var orphaned = new List<string>();
        foreach (var (relativePath, generatedHash) in previous.Where(e => !current.ContainsKey(e.Key)))
        {
            var fullPath = Path.Combine(rootDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));

            // The manifest is a file on disk like any other. An entry that leads outside the output
            // directory (`../x`, an absolute path) was never written by this tool, so it is neither
            // deleted nor carried forward.
            if (!IsUnder(rootDirectory, fullPath) || !File.Exists(fullPath))
            {
                continue;
            }

            if (prune && (Hash(File.ReadAllBytes(fullPath)) == generatedHash || TextHash(File.ReadAllText(fullPath)) == generatedHash))
            {
                File.Delete(fullPath);

                // A merge copy beside it is this tool's own output for a file that no longer exists.
                File.Delete(fullPath + GeneratedFileSuffix);
                RemoveEmptyDirectories(rootDirectory, Path.GetDirectoryName(fullPath));
                pruned.Add(relativePath);
            }
            else
            {
                orphaned.Add(relativePath);
            }
        }

        // An orphan left in place stays in the manifest with the hash it was generated with: the
        // usual sequence is a run that reports it, then a run with --prune - which has to still
        // know the file is this tool's, and whether it has been touched since.
        foreach (var relativePath in orphaned)
        {
            current[relativePath] = previous[relativePath];
        }

        WriteManifest(rootDirectory, current);

        return new WriteToDiskResult(
            Ordered(written), Ordered(unchanged), Ordered(preserved), Ordered(pruned), Ordered(orphaned),
            [.. failed.OrderBy(f => f.Path, StringComparer.Ordinal)]);
    }

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    /// <summary>
    /// The hash of a text file as this tool would have generated it: UTF-8 without a BOM
    /// (<see cref="File.ReadAllText(string)"/> already dropped one), <c>\n</c> line endings.
    /// </summary>
    private static string TextHash(string text) => Hash(Encoding.UTF8.GetBytes(NormalizeNewlines(text)));

    private static string NormalizeNewlines(string text) =>
        text.Contains('\r') ? text.Replace("\r\n", "\n").Replace('\r', '\n') : text;

    private static bool IsUnder(string rootDirectory, string fullPath)
    {
        var root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(fullPath).StartsWith(root, StringComparison.Ordinal);
    }

    private static Dictionary<string, string> ReadManifest(string rootDirectory)
    {
        var path = Path.Combine(rootDirectory, ManifestFileName);
        try
        {
            if (File.Exists(path)
                && JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>?>>(File.ReadAllText(path)) is { } manifest
                && manifest.TryGetValue("files", out var files)
                && files is not null)
            {
                return new Dictionary<string, string>(
                    files.Where(e => e.Value is not null), StringComparer.Ordinal);
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            // A damaged or unreadable manifest only means nothing is known to be stale - never a
            // reason to fail.
        }

        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static void WriteManifest(string rootDirectory, SortedDictionary<string, string> files)
    {
        var manifest = new Dictionary<string, SortedDictionary<string, string>> { ["files"] = files };
        File.WriteAllText(
            Path.Combine(rootDirectory, ManifestFileName),
            JsonSerializer.Serialize(manifest, IndentedJson) + "\n");
    }

    /// <summary>Removes <paramref name="directory"/> and its parents while they are empty, stopping at the root.</summary>
    private static void RemoveEmptyDirectories(string rootDirectory, string? directory)
    {
        var root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar);
        while (directory is not null
               && !string.Equals(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar), root, StringComparison.Ordinal)
               && Directory.Exists(directory)
               && !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory);
            directory = Path.GetDirectoryName(directory);
        }
    }

    /// <param name="generatedBefore">The hash the previous run's manifest recorded for this path, if any.</param>
    private static void WriteOne(
        string rootDirectory,
        string relativePath,
        ExistingFileStrategy existingFiles,
        string? generatedBefore,
        List<string> written,
        List<string> unchanged,
        List<string> preserved,
        List<(string Path, string Reason)> failed,
        Func<string, bool> matchesDisk,
        Func<string, string> diskHash,
        Action<string> write)
    {
        // One locked file (an IDE holding it open) used to abort the whole write, leaving the
        // output half-written and the manifest unsaved. It is reported and the rest still lands.
        try
        {
            WriteOneCore(rootDirectory, relativePath, existingFiles, generatedBefore, written, unchanged, preserved, matchesDisk, diskHash, write);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            failed.Add((relativePath, e.Message));
        }
    }

    private static void WriteOneCore(
        string rootDirectory,
        string relativePath,
        ExistingFileStrategy existingFiles,
        string? generatedBefore,
        List<string> written,
        List<string> unchanged,
        List<string> preserved,
        Func<string, bool> matchesDisk,
        Func<string, string> diskHash,
        Action<string> write)
    {
        var fullPath = EnsureDirectoryFor(rootDirectory, relativePath);

        // Still byte for byte what the previous run generated: nobody has touched it, so it is this
        // tool's to update. Without this, every regenerated file got a *.w2a-new beside it after a
        // source change or an upgrade - edited or not.
        if (existingFiles == ExistingFileStrategy.Overwrite
            || !File.Exists(fullPath)
            || (generatedBefore is not null && !matchesDisk(fullPath) && diskHash(fullPath) == generatedBefore))
        {
            write(fullPath);
            written.Add(relativePath);
            DeleteStaleMergeCopy(fullPath);
            return;
        }

        if (matchesDisk(fullPath))
        {
            unchanged.Add(relativePath);
            DeleteStaleMergeCopy(fullPath);
            return;
        }

        write(fullPath + GeneratedFileSuffix);
        preserved.Add(relativePath);
    }

    /// <summary>
    /// A merge copy an earlier run left beside a file that now holds exactly this run's output -
    /// merged by hand, or updated above. It describes nothing any more, and it is this tool's own file.
    /// </summary>
    private static void DeleteStaleMergeCopy(string fullPath)
    {
        if (File.Exists(fullPath + GeneratedFileSuffix))
        {
            File.Delete(fullPath + GeneratedFileSuffix);
        }
    }

    private static List<string> Ordered(List<string> paths)
    {
        paths.Sort(StringComparer.Ordinal);
        return paths;
    }

    private static string EnsureDirectoryFor(string rootDirectory, string relativePath)
    {
        var fullPath = Path.Combine(rootDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!IsUnder(rootDirectory, fullPath))
        {
            throw new InvalidOperationException($"Generated path '{relativePath}' leads outside the output directory.");
        }
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        return fullPath;
    }

    /// <summary>
    /// Every generated path is relative and stays inside the output root; a <c>..</c> segment can
    /// only be a bug upstream, and is refused here rather than written wherever it leads.
    /// </summary>
    private static string Normalize(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (normalized.Split('/').Contains(".."))
        {
            throw new ArgumentException($"Generated path '{relativePath}' may not contain a '..' segment.", nameof(relativePath));
        }

        return normalized;
    }
}
