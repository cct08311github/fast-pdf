namespace FastPdf.App;

/// <summary>Finds files that no longer exist, without mistaking a server that cannot be reached for deleted files.</summary>
internal static class MissingFiles
{
    /// <summary>
    /// Looks in the background, on every drive or server at the same time. Gives the answer of each as soon as it is
    /// there, because a server that cannot be reached takes long.
    /// </summary>
    public static IAsyncEnumerable<Task<List<string>>> FindAsync(IEnumerable<string> paths) =>
        Task.WhenEach(paths.GroupBy(p => Path.GetPathRoot(p) ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(place => Task.Run(() => Find(place.Key, [.. place]))));

    private static List<string> Find(string root, string[] paths)
    {
        var missing = new List<string>();
        try
        {
            foreach (var path in paths)
                if (IsMissing(root, path)) missing.Add(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not reachable. Asking for the other files there would only wait for the same answer again.
        }
        return missing;
    }

    private static bool IsMissing(string root, string path)
    {
        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (UnauthorizedAccessException) { return false; }
        // A disconnected drive gives the same errors as a deleted folder, but then its root is missing too.
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Directory.Exists(root); }
    }
}
