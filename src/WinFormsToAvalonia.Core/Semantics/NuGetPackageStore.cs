using System.IO.Compression;
using System.Text.RegularExpressions;
using WinFormsToAvalonia.Core.Pipeline;

namespace WinFormsToAvalonia.Core.Semantics;

/// <summary>
/// Where the contents of a NuGet package are found on this machine: the global packages folder a
/// <c>dotnet restore</c> fills, a legacy solution's <c>packages/</c> folder, and - unless the run is
/// offline - a cache of this tool's own that a package is downloaded into from nuget.org.
/// </summary>
/// <remarks>
/// The conversion only ever <em>reads</em> a package: its assemblies join the semantic compilation,
/// so code calling into it can be proven to compile in the generated project. Nothing is written
/// into NuGet's own folders - a half-written entry there would break the user's next restore.
/// </remarks>
public sealed partial class NuGetPackageStore
{
    private const string FlatContainer = "https://api.nuget.org/v3-flatcontainer";

    /// <summary>
    /// One client for the process, as HttpClient is meant to be used - a new one per package left
    /// a socket in TIME_WAIT for each, which is what a solution with dozens of packages hits.
    /// </summary>
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    private const int DownloadAttempts = 3;

    private readonly IReadOnlyList<string> _globalFolders;
    private readonly string? _downloadCache;
    private readonly ConversionLog _log;
    private readonly CancellationToken _cancellationToken;
    private readonly Dictionary<string, string?> _located = new(StringComparer.OrdinalIgnoreCase);

    private NuGetPackageStore(
        IReadOnlyList<string> globalFolders, string? downloadCache, ConversionLog? log = null, CancellationToken cancellationToken = default)
    {
        _globalFolders = globalFolders;
        _downloadCache = downloadCache;
        _log = log ?? ConversionLog.None;
        _cancellationToken = cancellationToken;
    }

    /// <summary>Never finds anything: the conversion behaves as if the project had no packages.</summary>
    public static NuGetPackageStore None { get; } = new([], null);

    /// <summary>The machine's NuGet folders, plus downloading when <paramref name="allowDownload"/>.</summary>
    /// <param name="log">Told where each package was found - and, above all, about every download.</param>
    /// <param name="cancellationToken">
    /// Ctrl+C: a download is the one step that can take minutes, so it is the one that listens.
    /// A cancelled download is not a failed one - it propagates instead of leaving the package out.
    /// </param>
    public static NuGetPackageStore Default(bool allowDownload, ConversionLog? log = null, CancellationToken cancellationToken = default)
    {
        var global = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

        var cache = allowDownload
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinFormsToAvalonia", "packages")
            : null;

        return new NuGetPackageStore([global], cache, log, cancellationToken);
    }

    /// <summary>Only the given folders, laid out like the global packages folder (<c>id/version/</c>, lower case).</summary>
    public static NuGetPackageStore FromFolders(params string[] folders) => new(folders, null);

    /// <summary>
    /// The folder holding the extracted package, or null when it is nowhere to be found. Only an exact
    /// version is ever looked up - a range or a floating version is a question for NuGet's resolver.
    /// </summary>
    internal string? Locate(string id, string version, string projectDirectory)
    {
        if (NormalizeVersion(version) is not { } normalized)
        {
            return null;
        }

        // The id comes from the project file and goes into a folder path and a URL below; one that
        // is not a NuGet id (`..\..\x`) would extract outside the cache.
        if (!ValidId().IsMatch(id))
        {
            _log.Detail($"NuGet '{id}': not a valid package id, not looked up");
            return null;
        }

        var key = $"{id}/{normalized}";
        if (_located.TryGetValue(key, out var known))
        {
            return known;
        }

        var found = FindInGlobalFolders(id, normalized)
            ?? FindInSolutionPackagesFolder(id, version, normalized, projectDirectory);
        if (found is not null)
        {
            _log.Trace($"NuGet {id} {normalized}: found at {found}");
        }
        else
        {
            found = Download(id, normalized);
            if (found is null)
            {
                _log.Detail(_downloadCache is null
                    ? $"NuGet {id} {normalized}: not in the local NuGet folders (offline, not downloaded)"
                    : $"NuGet {id} {normalized}: not found locally, and the download failed");
            }
        }

        _located[key] = found;
        return found;
    }

    /// <summary>
    /// NuGet's normalized form - <c>1.0</c> is <c>1.0.0</c>, <c>1.2.3.0</c> is <c>1.2.3</c>, a pinned
    /// <c>[1.2.3]</c> is <c>1.2.3</c> - or null for anything that is not one exact version.
    /// </summary>
    internal static string? NormalizeVersion(string version)
    {
        var text = version.Trim();
        if (text.StartsWith('[') && text.EndsWith(']') && !text.Contains(','))
        {
            text = text[1..^1].Trim();
        }

        var match = ExactVersion().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var numbers = new List<long>();
        foreach (var part in match.Groups["numbers"].Value.Split('.'))
        {
            // A component too large for a long is not a version anything could resolve.
            if (!long.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
            {
                return null;
            }

            numbers.Add(number);
        }
        while (numbers.Count < 3)
        {
            numbers.Add(0);
        }

        if (numbers.Count == 4 && numbers[3] == 0)
        {
            numbers.RemoveAt(3);
        }

        var release = match.Groups["release"].Value;
        return string.Join('.', numbers) + (release.Length > 0 ? "-" + release : "");
    }

    private string? FindInGlobalFolders(string id, string normalized)
    {
        foreach (var folder in _globalFolders.Append(_downloadCache).OfType<string>())
        {
            var candidate = Path.Combine(folder, id.ToLowerInvariant(), normalized.ToLowerInvariant());
            if (IsComplete(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>A packages.config project's <c>..\packages\Id.Version\</c>, searched upwards from the project.</summary>
    private static string? FindInSolutionPackagesFolder(string id, string version, string normalized, string projectDirectory)
    {
        var directory = new DirectoryInfo(projectDirectory);
        for (var level = 0; directory is not null && level < 4; level++, directory = directory.Parent)
        {
            var packages = Path.Combine(directory.FullName, "packages");
            if (!Directory.Exists(packages))
            {
                continue;
            }

            foreach (var name in new[] { $"{id}.{version}", $"{id}.{normalized}" })
            {
                var match = Directory.EnumerateDirectories(packages)
                    .FirstOrDefault(d => string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase));
                if (match is not null && IsComplete(match))
                {
                    return match;
                }
            }
        }

        return null;
    }

    private string? Download(string id, string normalized)
    {
        if (_downloadCache is null)
        {
            return null;
        }

        var lowerId = id.ToLowerInvariant();
        var lowerVersion = normalized.ToLowerInvariant();
        var target = Path.Combine(_downloadCache, lowerId, lowerVersion);
        var staging = target + ".w2a-" + Guid.NewGuid().ToString("N");

        // The one network request the tool makes - always said, at a level --verbose shows.
        _log.Detail($"NuGet {id} {normalized}: not found locally, downloading from nuget.org");

        try
        {
            using var package = Fetch($"{FlatContainer}/{lowerId}/{lowerVersion}/{lowerId}.{lowerVersion}.nupkg", _cancellationToken);
            using (var archive = new ZipArchive(package, ZipArchiveMode.Read))
            {
                ExtractCompileAssets(archive, staging);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!Directory.Exists(target))
            {
                try
                {
                    Directory.Move(staging, target);
                }
                catch (IOException) when (IsComplete(target))
                {
                    // Another run downloaded the same package in the meantime - its copy is as good.
                }
            }

            return IsComplete(target) ? target : null;
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or IOException
            or InvalidDataException or UnauthorizedAccessException) && !_cancellationToken.IsCancellationRequested)
        {
            _log.Detail($"NuGet {id} {normalized}: download failed ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    /// The package, read whole into memory - a zip needs a seekable stream. A throttled (429) or
    /// failing (5xx) answer, or a dropped connection, is retried a couple of times before giving up.
    /// Synchronous on purpose: the pipeline is, and <see cref="HttpClient.Send(HttpRequestMessage)"/>
    /// avoids blocking on a task.
    /// </summary>
    private static MemoryStream Fetch(string url, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = Http.Send(new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
                var status = (int)response.StatusCode;
                if ((status == 429 || status >= 500) && attempt < DownloadAttempts)
                {
                    cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(attempt));
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }

                response.EnsureSuccessStatusCode();
                var buffer = new MemoryStream();
                // Send has already read the body (ResponseContentRead), so this copy is from memory.
                using (var content = response.Content.ReadAsStream(cancellationToken))
                {
                    content.CopyTo(buffer);
                }

                buffer.Position = 0;
                return buffer;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null && attempt < DownloadAttempts)
            {
                cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(attempt));
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>
    /// Only what the semantic compilation reads - the .nuspec and the <c>lib/</c> and <c>ref/</c>
    /// assemblies. A package's tools, content, native runtimes and docs can be hundreds of
    /// megabytes nothing here ever opens. An entry whose path leads outside the folder is refused.
    /// </summary>
    private static void ExtractCompileAssets(ZipArchive archive, string destination)
    {
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            var wanted = (!name.Contains('/') && name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
                || name.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ref/", StringComparison.OrdinalIgnoreCase);
            if (!wanted || name.EndsWith('/'))
            {
                continue;
            }

            var path = Path.GetFullPath(Path.Combine(destination, name));
            if (!path.StartsWith(root, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Package entry '{entry.FullName}' leads outside the package folder.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, overwrite: false);
        }
    }

    /// <summary>An extracted package always carries its .nuspec at the root.</summary>
    private static bool IsComplete(string folder) =>
        Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.nuspec").Any();

    // [0-9], not \d: \d also matches non-ASCII digits, which no version contains and long.Parse rejects.
    [GeneratedRegex(@"^(?<numbers>[0-9]+(\.[0-9]+){0,3})(-(?<release>[0-9A-Za-z.-]+))?(\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex ExactVersion();

    // NuGet's own id rule: letters, digits and underscores, separated by single dots or dashes.
    [GeneratedRegex(@"^[A-Za-z0-9_]+([.-][A-Za-z0-9_]+)*$")]
    private static partial Regex ValidId();
}
