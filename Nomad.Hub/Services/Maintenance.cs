using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Nomad.Hub.Data;

namespace Nomad.Hub.Services;

/// <summary>
/// Hourly: drops session versions beyond <see cref="HubOptions.KeepVersions"/>, versions of deleted sessions, ignored
/// Antigravity scratch/system files, unreferenced blobs (at least an hour old, so an upload waiting for its commit stays),
/// expired phone files, and compresses legacy uncompressed blobs. Nightly: a gzip-compressed <c>VACUUM INTO</c> snapshot in <c>backup/</c>.
/// </summary>
public sealed class Maintenance(IServiceScopeFactory scopes, HubOptions options, BlobStore blobs, PhoneFileStore phoneFiles, ILogger<Maintenance> log) : BackgroundService
{
    #region Constants

    /// <summary>
    /// Batch size used when deleting stale rows so SQLite parameter limits are never exceeded.
    /// </summary>
    private const int DeleteBatchSize = 500;

    /// <summary>
    /// Grace period kept on recent versions, deleted sessions and unreferenced blobs so in-flight syncs finish cleanly.
    /// </summary>
    private static readonly TimeSpan GracePeriod = TimeSpan.FromHours(1);

    /// <summary>
    /// LIKE pattern for Antigravity scratch build files stripped from stored sessions.
    /// </summary>
    private const string IgnoredScratchPattern = "brain/scratch/%";

    /// <summary>
    /// LIKE pattern for Antigravity system-generated log and step files stripped from stored sessions.
    /// </summary>
    private const string IgnoredSystemPattern = "brain/.system\\_generated/%";

    /// <summary>
    /// LIKE pattern for Antigravity temporary media cache files stripped from stored sessions.
    /// </summary>
    private const string IgnoredTempMediaPattern = "brain/.tempmediaStorage/%";

    #endregion

    #region Loop

    /// <summary>
    /// Runs hourly maintenance and daily backups until shutdown.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastBackup = DateOnly.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<HubDb>();
                    await SweepAsync(db, stoppingToken);

                    var today = DateOnly.FromDateTime(DateTime.UtcNow);
                    if (today != lastBackup)
                    {
                        await BackupAsync(db, stoppingToken);
                        lastBackup = today;
                    }
                }

                // Compress legacy raw blobs outside the DB scope so the SQLite connection is never held open.
                var (compressed, saved) = await blobs.CompressExistingAsync(stoppingToken);
                if (compressed > 0)
                {
                    log.LogInformation("Compressed {Count} legacy blobs, saving {MB:F1} MB", compressed, saved / (1024.0 * 1024.0));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Maintenance failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    #endregion

    #region Sweep

    /// <summary>
    /// Prunes stale versions, deleted sessions' files, ignored Antigravity brain files, expired phone files and unreferenced blobs.
    /// </summary>
    public async Task SweepAsync(HubDb db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - GracePeriod;

        await PruneVersionsAsync(db, cutoff, ct);
        await PruneIgnoredAntigravityFilesAsync(db, ct);
        phoneFiles.Sweep(now);
        await SweepUnreferencedBlobsAsync(db, cutoff, ct);
    }

    /// <summary>
    /// Removes versions older than <see cref="HubOptions.KeepVersions"/> and all versions of deleted sessions past the grace period.
    /// </summary>
    private async Task PruneVersionsAsync(HubDb db, DateTime cutoff, CancellationToken ct)
    {
        var keep = Math.Max(1, options.KeepVersions);
        var old = await db.SessionVersions
            .Join(db.Sessions, v => v.SessionPk, s => s.Id, (v, s) => new { v.Id, v.Version, Current = s.Version, s.Deleted, s.UpdatedUtc })
            .Where(x => (x.Deleted && x.UpdatedUtc < cutoff)
                || (!x.Deleted && x.Version <= x.Current - keep && (x.Version < x.Current - 1 || x.UpdatedUtc < cutoff)))
            .Select(x => x.Id)
            .ToListAsync(ct);

        foreach (var batch in old.Chunk(DeleteBatchSize))
        {
            await db.SessionFiles.Where(f => batch.Contains(f.VersionId)).ExecuteDeleteAsync(ct);
            await db.SessionVersions.Where(v => batch.Contains(v.Id)).ExecuteDeleteAsync(ct);
        }
    }

    /// <summary>
    /// Strips scratch and system-generated brain file entries from stored Antigravity sessions so their blobs can be reclaimed.
    /// </summary>
    private static async Task PruneIgnoredAntigravityFilesAsync(HubDb db, CancellationToken ct)
    {
        var ignored = await (
            from f in db.SessionFiles
            join v in db.SessionVersions on f.VersionId equals v.Id
            join s in db.Sessions on v.SessionPk equals s.Id
            where s.Backend == "antigravity"
                && (EF.Functions.Like(f.Path, IgnoredScratchPattern, "\\")
                    || EF.Functions.Like(f.Path, IgnoredSystemPattern, "\\")
                    || EF.Functions.Like(f.Path, IgnoredTempMediaPattern, "\\"))
            select new { f.Id, v.SessionPk }
        ).ToListAsync(ct);

        if (ignored.Count == 0) return;

        var fileIds = ignored.Select(x => x.Id).ToList();
        foreach (var batch in fileIds.Chunk(DeleteBatchSize))
        {
            await db.SessionFiles.Where(f => batch.Contains(f.Id)).ExecuteDeleteAsync(ct);
        }

        // Recalculate stored session sizes for affected sessions from their remaining current-version files.
        var sessionIds = ignored.Select(x => x.SessionPk).Distinct().ToList();
        foreach (var batch in sessionIds.Chunk(DeleteBatchSize))
        {
            var remaining = await (
                from f in db.SessionFiles.AsNoTracking()
                join v in db.SessionVersions.AsNoTracking() on f.VersionId equals v.Id
                join s in db.Sessions.AsNoTracking() on v.SessionPk equals s.Id
                where batch.Contains(s.Id) && v.Version == s.Version
                group f.Length by s.Id into g
                select new { SessionPk = g.Key, Size = g.Sum() }
            ).ToDictionaryAsync(x => x.SessionPk, x => x.Size, ct);

            var sessions = await db.Sessions.Where(s => batch.Contains(s.Id)).ToListAsync(ct);
            foreach (var session in sessions)
            {
                session.Size = remaining.GetValueOrDefault(session.Id);
            }

            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Deletes blobs on disk that no remaining <see cref="SessionFile"/> references and are older than <paramref name="cutoff"/>.
    /// </summary>
    private async Task SweepUnreferencedBlobsAsync(HubDb db, DateTime cutoff, CancellationToken ct)
    {
        var used = (await db.SessionFiles.Select(f => f.Hash).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var (hash, written) in blobs.All().ToList())
        {
            if (!used.Contains(hash) && written < cutoff)
            {
                blobs.Delete(hash);
            }
        }
    }

    #endregion

    #region Backups

    /// <summary>
    /// Creates today's gzip-compressed SQLite backup, migrates any legacy uncompressed backups, and prunes old snapshots.
    /// </summary>
    private async Task BackupAsync(HubDb db, CancellationToken ct)
    {
        var dir = Path.Combine(options.DataPath, "backup");
        Directory.CreateDirectory(dir);

        await CompressLegacyBackupsAsync(dir, ct);

        var target = Path.Combine(dir, $"hub-{DateTime.UtcNow:yyyyMMdd}.db.gz");
        if (!File.Exists(target))
        {
            await WriteCompressedBackupAsync(db, dir, target, ct);
        }

        PruneOldBackups(dir);
    }

    /// <summary>
    /// Compresses legacy uncompressed <c>hub-*.db</c> backup files in place into <c>.db.gz</c>.
    /// </summary>
    private static async Task CompressLegacyBackupsAsync(string dir, CancellationToken ct)
    {
        foreach (var raw in Directory.GetFiles(dir, "hub-*.db"))
        {
            var gz = raw + ".gz";
            if (!File.Exists(gz))
            {
                await CompressFileAsync(raw, gz, ct);
            }

            File.Delete(raw);
        }
    }

    /// <summary>
    /// Runs <c>VACUUM INTO</c> to a temporary file and saves it gzip-compressed at <paramref name="target"/>.
    /// </summary>
    private static async Task WriteCompressedBackupAsync(HubDb db, string dir, string target, CancellationToken ct)
    {
        var tempDb = Path.Combine(dir, $".vacuum-{Guid.NewGuid():N}.db");
        try
        {
            await db.Database.ExecuteSqlRawAsync("VACUUM INTO {0}", [tempDb], ct);
            await CompressFileAsync(tempDb, target, ct);
        }
        finally
        {
            if (File.Exists(tempDb)) File.Delete(tempDb);
        }
    }

    /// <summary>
    /// Gzip-compresses <paramref name="sourcePath"/> atomically into <paramref name="targetPath"/>.
    /// </summary>
    private static async Task CompressFileAsync(string sourcePath, string targetPath, CancellationToken ct)
    {
        var tempGz = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            await using (var target = new FileStream(tempGz, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await using (var gzip = new GZipStream(target, CompressionLevel.Optimal, leaveOpen: false))
            {
                await source.CopyToAsync(gzip, ct);
            }

            File.Move(tempGz, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempGz)) File.Delete(tempGz);
        }
    }

    /// <summary>
    /// Keeps the newest <see cref="HubOptions.KeepBackups"/> backup archives and deletes older ones.
    /// </summary>
    private void PruneOldBackups(string dir)
    {
        var snapshots = Directory.GetFiles(dir, "hub-*.db.gz")
            .Concat(Directory.GetFiles(dir, "hub-*.db"))
            .OrderDescending()
            .Skip(Math.Max(1, options.KeepBackups));

        foreach (var stale in snapshots)
        {
            File.Delete(stale);
        }
    }

    #endregion
}
