using System.Collections.Concurrent;

namespace Commonage.Web.Operations;

/// <summary>
/// How the last round of each background job went, kept in memory. A restart starts clean, and the jobs run at once on start,
/// so a job that keeps failing shows again within moments.
/// </summary>
public class BackgroundJobs
{
    public const string Retention = "retention";
    public const string BinPurge = "bin-purge";
    public const string OriginalsCheck = "originals-check";

    private readonly ConcurrentDictionary<string, bool> _failed = new();

    public void Succeeded(string job) => _failed[job] = false;

    public void Failed(string job) => _failed[job] = true;

    public bool HasFailed(string job) => _failed.TryGetValue(job, out var failed) && failed;
}
