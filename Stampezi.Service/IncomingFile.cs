namespace Stampezi.Service;

public static class IncomingFile
{
    /// <summary>
    /// The portal stores whatever name the customer's phone reported, so it is
    /// untrusted: strip any directory part and characters Windows rejects.
    /// </summary>
    public static string SafeName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('/', '\\'));
        foreach (var invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');

        name = name.Trim().TrimEnd('.');
        return string.IsNullOrEmpty(name) ? "download" : name;
    }

    /// <summary>
    /// Creates the file, appending " (1)", " (2)", … before the extension until a free
    /// name is found. Uses CreateNew so the winner is decided by the filesystem, not by
    /// a File.Exists check that another writer could slip past.
    /// </summary>
    public static FileStream CreateUnique(string folder, string fileName)
    {
        var safe = SafeName(fileName);
        var stem = Path.GetFileNameWithoutExtension(safe);
        var extension = Path.GetExtension(safe);

        for (var attempt = 0; ; attempt++)
        {
            var candidate = attempt == 0 ? safe : $"{stem} ({attempt}){extension}";
            try
            {
                return new FileStream(
                    Path.Combine(folder, candidate),
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None);
            }
            catch (IOException) when (File.Exists(Path.Combine(folder, candidate)))
            {
                // Taken — try the next suffix.
            }
        }
    }
}
