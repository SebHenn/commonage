using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Commonage.Web.Domain;

namespace Commonage.Web.Data;

/// <summary>What happened to something that must not come back by itself.</summary>
public enum LedgerEvent
{
    /// <summary>Deleted for good.</summary>
    Gone,
    /// <summary>Moved to the bin.</summary>
    Binned,
    /// <summary>Taken out of the bin again.</summary>
    Back,
    /// <summary>A contribution withdrawn by the contributor.</summary>
    Withdrawn,
}

/// <summary>One line of the ledger: what, which one (a hash, never a name), what happened, and when.</summary>
public readonly record struct LedgerEntry(string Kind, string Ref, LedgerEvent Event, DateTime At);

/// <summary>
/// What an archive has had removed, kept in a file outside the database and outside the folder of the uploaded files, so that
/// restoring an older backup (which replaces both) does not bring it back by itself. After a restore the app reads the ledger and
/// hides, bins or deletes again what it says was removed (<see cref="ErasureReplay"/>). The ledger holds no names, titles or text: only
/// a hash of an item's number and creation time (numbers are reused after a restore, the time makes the pair almost never repeat),
/// the random storage name of a photo, and the day it happened. Every backup carries a copy (scripts/backup.sh), and
/// scripts/restore.sh adds the backup's lines to the ledger the archive already has. See docs/operations.md.
/// </summary>
public sealed class ErasureLedger(string folder)
{
    public const string Item = "item", Photo = "photo", Story = "story", Person = "person";

    private static readonly object Gate = new();

    public string FilePath => Path.Combine(folder, "erasures.jsonl");

    /// <summary>
    /// The same for a row read from the database and for one just made in memory: a time without a kind is taken as UTC (as the database
    /// stores it) and cut to the microseconds PostgreSQL keeps.
    /// </summary>
    public static string RefOf(int id, DateTime createdAt)
    {
        var utc = createdAt.Kind == DateTimeKind.Local ? createdAt.ToUniversalTime() : createdAt;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}|{utc.Ticks / 10}"))).ToLowerInvariant();
    }

    public static string RefOf(Guid storageId) => storageId.ToString("N");

    public void Append(IReadOnlyCollection<LedgerEntry> entries)
    {
        if (entries.Count == 0)
            return;
        lock (Gate)
        {
            Directory.CreateDirectory(folder);
            var existed = File.Exists(FilePath);
            File.AppendAllLines(FilePath, entries.Select(Format));
            if (!existed && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>The last word about everything in the file, by the time of each line. A line that cannot be read is skipped.</summary>
    public Dictionary<(string Kind, string Ref), LedgerState> Read()
    {
        var states = new Dictionary<(string, string), LedgerState>();
        string[] lines;
        lock (Gate)
            lines = File.Exists(FilePath) ? File.ReadAllLines(FilePath) : [];
        foreach (var line in lines.Select(Parse).OfType<LedgerEntry>().OrderBy(e => e.At))
        {
            states.TryGetValue((line.Kind, line.Ref), out var state);
            states[(line.Kind, line.Ref)] = line.Event switch
            {
                LedgerEvent.Gone => state with { Gone = true },
                LedgerEvent.Withdrawn => state with { Withdrawn = true },
                LedgerEvent.Binned => state with { BinnedAt = line.At },
                LedgerEvent.Back => state with { BinnedAt = null },
                _ => state,
            };
        }

        return states;
    }

    private static string Format(LedgerEntry e) => string.Join('\t', e.Kind, e.Ref, e.Event.ToString().ToLowerInvariant(), e.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

    private static LedgerEntry? Parse(string line)
    {
        var parts = line.Split('\t');
        if (parts.Length != 4 || !Enum.TryParse<LedgerEvent>(parts[2], ignoreCase: true, out var kind)
            || !DateTime.TryParse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
            return null;
        return new LedgerEntry(parts[0], parts[1], kind, at);
    }
}

/// <param name="Gone">Deleted for good.</param>
/// <param name="Withdrawn">Withdrawn by the contributor, which cannot be undone.</param>
/// <param name="BinnedAt">When it was last moved to the bin, or null if it is out again (or never went).</param>
public readonly record struct LedgerState(bool Gone = false, bool Withdrawn = false, DateTime? BinnedAt = null);
