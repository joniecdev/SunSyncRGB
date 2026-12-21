namespace SunSyncRGB.Shared.Security;

/// <summary>
/// Path validation helpers used before handing paths to the shell (Tray) or to file-system APIs (Service).
/// </summary>
public static class PathGuards
{
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Returns true only for fully-qualified local paths: <c>X:\...</c> (or <c>X:/...</c>) on Windows.
    /// UNC shares (<c>\\server\share</c>), device paths (<c>\\?\</c>, <c>\\.\</c>), drive-relative paths (<c>C:foo</c>),
    /// alternate data streams (<c>file:stream</c>) and control characters are rejected, so a user-editable config
    /// cannot redirect the service or Explorer to a remote SMB share (NTLM credential leak).
    /// On non-Windows hosts (development / unit tests only) rooted Unix paths are accepted as well.
    /// </summary>
    public static bool IsLocalAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        foreach (var c in path)
        {
            if (char.IsControl(c) || c is '*' or '?' or '"' or '<' or '>' or '|')
            {
                return false;
            }
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith(@"\/", StringComparison.Ordinal) ||
            path.StartsWith(@"/\", StringComparison.Ordinal))
        {
            return false;
        }

        if (path.Length >= 3 &&
            char.IsAsciiLetter(path[0]) &&
            path[1] == ':' &&
            path[2] is '\\' or '/')
        {
            // A second ':' would address an NTFS alternate data stream.
            return path.IndexOf(':', 2) < 0;
        }

        return !OperatingSystem.IsWindows() && path[0] == '/';
    }

    /// <summary>
    /// Verifies that <paramref name="candidatePath"/> resolves (via <see cref="Path.GetFullPath(string)"/>) to exactly
    /// <c>&lt;trustedDataDirectory&gt;\config.json</c>, that the file exists and that it is a regular file (no directory,
    /// no reparse point / symlink).
    /// </summary>
    public static bool TryValidateConfigFile(string? candidatePath, string trustedDataDirectory, out string fullPath)
    {
        fullPath = string.Empty;

        if (!IsLocalAbsolutePath(candidatePath) || !IsLocalAbsolutePath(trustedDataDirectory))
        {
            return false;
        }

        string resolvedCandidate;
        string expected;
        try
        {
            resolvedCandidate = Path.GetFullPath(candidatePath!);
            expected = Path.GetFullPath(Path.Combine(trustedDataDirectory, AmbientPaths.ConfigFileName));
        }
        catch
        {
            return false;
        }

        if (!string.Equals(resolvedCandidate, expected, PathComparison))
        {
            return false;
        }

        try
        {
            if (!File.Exists(resolvedCandidate))
            {
                return false;
            }

            var attributes = File.GetAttributes(resolvedCandidate);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        fullPath = resolvedCandidate;
        return true;
    }

    /// <summary>
    /// Verifies that <paramref name="candidateDirectory"/> is a fully-qualified local path to an existing directory and
    /// returns its normalized full path.
    /// </summary>
    public static bool TryValidateLocalDirectory(string? candidateDirectory, out string fullPath)
    {
        fullPath = string.Empty;

        if (!IsLocalAbsolutePath(candidateDirectory))
        {
            return false;
        }

        try
        {
            var resolved = Path.GetFullPath(candidateDirectory!);
            if (!IsLocalAbsolutePath(resolved) || !Directory.Exists(resolved))
            {
                return false;
            }

            fullPath = resolved;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
