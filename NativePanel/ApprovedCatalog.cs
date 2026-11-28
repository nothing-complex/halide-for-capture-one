using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

internal static class ApprovedCatalog
{
    private static readonly string[] LaunchPaths = ParseLaunchPaths(Environment.GetEnvironmentVariable("SPEKTRAFILM_CATALOG"),
        Environment.GetEnvironmentVariable("SPEKTRAFILM_ADDITIONAL_CATALOGS"));

    internal static bool HasSelection => LaunchPaths.Length > 0;

    internal static string? Match(string? activePath, string? documentPath) => Match(activePath, documentPath, LaunchPaths);

    internal static bool IsApproved(string? activePath, string? documentPath) =>
        Match(activePath, documentPath) is not null;

    internal static string? Match(string? activePath, string? documentPath, IReadOnlyList<string> launchPaths)
    {
        foreach (var path in launchPaths)
            if (PathMatches(documentPath, path)
                && (PathMatches(activePath, path) || PathMatches(activePath, Path.GetDirectoryName(path))))
                return path;
        return null;
    }

    internal static string[] ParseLaunchPaths(string? primary, string? additional)
    {
        if (ParseSelection(primary) is not { } first) return Array.Empty<string>();
        if (string.IsNullOrEmpty(additional) || additional.Length > 16384) return [first];
        try
        {
            var paths = JsonSerializer.Deserialize<string[]>(additional);
            if (paths is null) return [first];
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first };
            var approved = new List<string> { first };
            foreach (var path in paths)
            {
                if (ParseSelection(path) is not { } catalog || !known.Add(catalog)) return [first];
                approved.Add(catalog);
            }
            return approved.ToArray();
        }
        catch (JsonException) { return [first]; }
    }

    internal static bool IsLooseSaveFixture(string? requested, string catalog, string dataRoot)
    {
        if (requested != "1" || !Matches(Path.GetFileName(catalog), "Host Smoke.cocatalogdb")
            || !PathMatches(Path.GetDirectoryName(catalog), Path.TrimEndingDirectorySeparator(dataRoot)))
            return false;
        try
        {
            var marker = new FileInfo(Path.Combine(dataRoot, "disposable-catalog.marker"));
            var directory = new DirectoryInfo(dataRoot);
            if ((marker.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || (directory.Attributes & FileAttributes.ReparsePoint) != 0 || marker.Length != 64)
                return false;
            var hash = File.ReadAllText(marker.FullName);
            return hash.Length == 64 && Array.TrueForAll(hash.ToCharArray(), Uri.IsHexDigit);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool PathMatches(string? value, string? expected)
    {
        if (expected is null || string.IsNullOrWhiteSpace(value))
            return false;
        if (Matches(value, expected))
            return true;
        if (!Path.IsPathFullyQualified(value))
            return false;
        try { return Matches(Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)), expected); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    // The launcher validates and backs up the database before starting Capture One.
    // The hook authorizes it only after the actual native document and manager agree.
    // Resolve the requested path lexically here to avoid I/O during native startup.
    internal static string? ParseSelection(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured))
            return null;
        try
        {
            var path = Path.GetFullPath(configured);
            return IsCatalogDatabase(path) ? path : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsCatalogDatabase(string path) => Matches(Path.GetExtension(path), ".cocatalogdb");
    private static bool Matches(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
