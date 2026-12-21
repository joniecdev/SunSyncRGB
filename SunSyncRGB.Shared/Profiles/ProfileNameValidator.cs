namespace SunSyncRGB.Shared.Profiles;

/// <summary>
/// Syntactic guard for profile / theme names coming from untrusted sources (IPC, state.json, file system).
/// A name that passes this check still has to be resolved against the scanned whitelist
/// (<see cref="ProfileCatalog"/>) before it is ever sent to OpenRGB.
/// </summary>
public static class ProfileNameValidator
{
    /// <summary>Upper bound for a profile stem (NTFS limits a file name to 255 UTF-16 units incl. extension).</summary>
    public const int MaxProfileNameLength = 200;

    // Path separators, drive/stream separator and all other characters that are invalid in Windows file names.
    // Defined explicitly so the result does not depend on the host OS (Path.GetInvalidFileNameChars differs on Linux).
    private static readonly char[] ForbiddenChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    public static bool IsSafeProfileName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxProfileNameLength)
        {
            return false;
        }

        // Leading/trailing whitespace and trailing dots are silently stripped by Win32 path normalization,
        // which would make two different strings refer to the same file.
        if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]) || name[^1] == '.')
        {
            return false;
        }

        if (name is "." or "..")
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsControl(c) || Array.IndexOf(ForbiddenChars, c) >= 0)
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= name.Length || !char.IsLowSurrogate(name[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }

        return true;
    }
}
