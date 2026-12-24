using System.Text.RegularExpressions;
using Commonage.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Commonage.Web.Media;

/// <summary>A stored file that no photo row, in the bin or not, owns.</summary>
public record UnclaimedFile(string Key, long Bytes, bool IsOriginal);

/// <summary>
/// Finds files on the disk that belong to no photo: what a crash or a failed deletion leaves behind. They are only reported;
/// an admin deletes them after a confirmation, because after a restore from an older backup good originals can look the same.
/// </summary>
public static partial class UnclaimedFiles
{
    /// <summary>A file younger than this may belong to an upload that is still being saved.</summary>
    public static readonly TimeSpan MinimumAge = TimeSpan.FromDays(7);

    private static readonly string[] Folders = ["originals", "audio", "previews", "thumbnails", "cards", "large", "pages"];

    [GeneratedRegex(@"^(?<folder>[a-z]+)/(?<id>[0-9a-f]{32})(-[0-9]+)?(\.jpg)?\z")]
    private static partial Regex KeyPattern();

    public static async Task<IReadOnlyList<UnclaimedFile>> FindAsync(
        CommonageDbContext db, IFileStorage storage, DateTime nowUtc, CancellationToken cancellationToken)
    {
        // The bin counts: a binned photo still owns its files for 30 days.
        var owned = (await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Select(f => f.StorageId).ToListAsync(cancellationToken))
            .Select(id => id.ToString("N")).ToHashSet();
        var found = new List<UnclaimedFile>();
        foreach (var folder in Folders)
            foreach (var file in storage.ListFiles(folder))
            {
                if (nowUtc - file.ModifiedUtc < MinimumAge)
                    continue;
                // Anything that does not look like a key the app made is left alone.
                if (KeyPattern().Match(file.Key) is not { Success: true } match || match.Groups["folder"].Value != folder)
                    continue;
                if (!owned.Contains(match.Groups["id"].Value))
                    found.Add(new UnclaimedFile(file.Key, file.Bytes, folder is "originals" or "audio"));
            }
        return found;
    }
}
