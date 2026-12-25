namespace Commonage.Web.Import;

/// <summary>
/// Where a spreadsheet and a ZIP file wait between the dry run and the import, and where an admin can put a folder of scans
/// instead of sending them over the web. Both are inside the media volume, which nothing serves by path: the app only ever
/// hands out a stored file by its id. Names of folders come from a listing and are never joined from what a browser sent.
/// </summary>
public sealed class ImportStaging(string storageRoot)
{
    public const long MaxCsvBytes = 20L * 1024 * 1024;
    public const long MaxZipBytes = 4L * 1024 * 1024 * 1024;

    private string Waiting => Path.Combine(storageRoot, "import-staging");

    /// <summary>The folders in here are offered as places to import from.</summary>
    public string FoldersRoot => Path.Combine(storageRoot, "import");

    public Guid Create()
    {
        var id = Guid.NewGuid();
        // Owner-only where the system has such permissions: what waits here may hold what the archive does not publish.
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(DirectoryOf(id));
        else
            Directory.CreateDirectory(DirectoryOf(id), OwnerOnlyDirectory);
        return id;
    }

    internal const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>A new file that only the account running the app can read, for what visitors and other curators must not get at.</summary>
    public static FileStream CreateOwnerOnlyFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerOnlyFile;
        return new FileStream(path, options);
    }

    public string DirectoryOf(Guid id) => Path.Combine(Waiting, id.ToString("N"));

    public string CsvPath(Guid id) => Path.Combine(DirectoryOf(id), "sheet.csv");

    public string ZipPath(Guid id) => Path.Combine(DirectoryOf(id), "scans.zip");

    /// <summary>Where the ZIP file of an export waits while it is read into the archive.</summary>
    public string ExportPath(Guid id) => Path.Combine(DirectoryOf(id), "export.zip");

    /// <summary>The ZIP files that lie directly in the import folder, by name: an export too large to send over the web.</summary>
    public IReadOnlyList<string> ExportZips()
    {
        if (!Directory.Exists(FoldersRoot))
            return [];
        try
        {
            return new DirectoryInfo(FoldersRoot).EnumerateFiles("*.zip")
                .Where(f => f.LinkTarget is null && !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(f => f.Name)
                .Order(StringComparer.CurrentCulture)
                .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An optional way in must never take the ordinary upload form down with it.
            return [];
        }
    }

    /// <summary>The ZIP file with this name, if the listing has it. Never built from what a browser sent.</summary>
    public string? ExportZipPath(string? name) =>
        name is not null && ExportZips().Contains(name, StringComparer.Ordinal) ? Path.Combine(FoldersRoot, name) : null;

    private string ChosenZipPath(Guid id) => Path.Combine(DirectoryOf(id), "chosen.txt");

    /// <summary>Remembers that this run reads the ZIP file in the import folder, which is read in place and never deleted by the app.</summary>
    public void ChooseZip(Guid id, string name) => File.WriteAllText(ChosenZipPath(id), name);

    /// <summary>Where the ZIP file of this run is: the one in the import folder that was chosen, else the copy that was sent.</summary>
    public string SourceZipPath(Guid id) =>
        File.Exists(ChosenZipPath(id)) ? ExportZipPath(File.ReadAllText(ChosenZipPath(id))) ?? ExportPath(id) : ExportPath(id);

    public bool ExportExists(Guid id) => File.Exists(SourceZipPath(id));

    public string WorkDirectory(Guid id) => Path.Combine(DirectoryOf(id), "work");

    public bool Exists(Guid id) => File.Exists(CsvPath(id));

    public void Delete(Guid id)
    {
        try
        {
            if (Directory.Exists(DirectoryOf(id)))
                Directory.Delete(DirectoryOf(id), recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Left over, and removed with the next old one.
        }
    }

    /// <summary>What nobody went on with is a copy of private material and a lot of disk, so a day is all it gets.</summary>
    public void DeleteOld(TimeSpan age, DateTime now)
    {
        if (!Directory.Exists(Waiting))
            return;
        foreach (var directory in Directory.EnumerateDirectories(Waiting))
        {
            try
            {
                if (now - Directory.GetLastWriteTimeUtc(directory) > age)
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // In use or not ours to remove, so it stays, and one such folder must not stop the page or the others from being cleared.
            }
        }
    }

    public IReadOnlyList<string> Folders() =>
        !Directory.Exists(FoldersRoot)
            ? []
            : Directory.EnumerateDirectories(FoldersRoot)
                .Where(d => !new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(d => Path.GetFileName(d))
                .Order(StringComparer.CurrentCulture)
                .ToList();

    /// <summary>The folder with this name, if the listing has it.</summary>
    public string? FolderPath(string? name) =>
        name is not null && Folders().Contains(name, StringComparer.Ordinal) ? Path.Combine(FoldersRoot, name) : null;
}
