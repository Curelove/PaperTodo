using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace PaperTodo;

/// <summary>
/// Maintains up to four rolling ZIP snapshots in <c>PaperTodo-backups/</c> across four time
/// tiers (10 minutes, 6 hours, 3 days, 30 days). All archive writes run off the UI thread via
/// temp-file atomic replacement so a crash can never corrupt an existing backup archive.
/// </summary>
public sealed class TieredBackupManager
{
    public const string BackupFolderName = "PaperTodo-backups";

    internal readonly record struct BackupTier(string FileName, TimeSpan MinAge);

    internal static readonly BackupTier[] DefaultTiers =
    [
        new("backup-10m.zip", TimeSpan.FromMinutes(10)),
        new("backup-6h.zip", TimeSpan.FromHours(6)),
        new("backup-3d.zip", TimeSpan.FromDays(3)),
        new("backup-30d.zip", TimeSpan.FromDays(30))
    ];

    private readonly string _dataDirectory;
    private readonly string _backupDirectory;
    private readonly NoteImageStore? _imageStore;
    private readonly BackupTier[] _tiers;
    private int _running;

    public TieredBackupManager(string dataDirectory, NoteImageStore? imageStore = null)
        : this(dataDirectory, imageStore, DefaultTiers)
    {
    }

    internal TieredBackupManager(string dataDirectory, NoteImageStore? imageStore, BackupTier[] tiers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _backupDirectory = Path.Combine(_dataDirectory, BackupFolderName);
        _imageStore = imageStore;
        _tiers = tiers;
    }

    public string BackupDirectory => _backupDirectory;

    public bool TryRunScheduledCheck(DateTimeOffset? nowUtc = null)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            return false;
        }

        try
        {
            return RunCheckCore(nowUtc ?? DateTimeOffset.UtcNow);
        }
        catch
        {
            return false;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    public Task<bool> RunScheduledCheckAsync(DateTimeOffset? nowUtc = null)
    {
        return Task.Run(() => TryRunScheduledCheck(nowUtc));
    }

    private bool RunCheckCore(DateTimeOffset nowUtc)
    {
        var primaryPath = Path.Combine(_dataDirectory, "data.json");
        if (!File.Exists(primaryPath))
        {
            return false;
        }

        var primaryInfo = new FileInfo(primaryPath);
        if (primaryInfo.Length < 2)
        {
            return false;
        }

        var dueTiers = new List<BackupTier>();
        foreach (var tier in _tiers)
        {
            var archivePath = Path.Combine(_backupDirectory, tier.FileName);
            if (!File.Exists(archivePath))
            {
                dueTiers.Add(tier);
                continue;
            }

            var archiveLastWrite = new DateTimeOffset(File.GetLastWriteTimeUtc(archivePath), TimeSpan.Zero);
            if (nowUtc - archiveLastWrite >= tier.MinAge)
            {
                dueTiers.Add(tier);
            }
        }

        if (dueTiers.Count == 0)
        {
            return false;
        }

        Directory.CreateDirectory(_backupDirectory);

        byte[]? primaryBytes = TryReadFileShared(primaryPath);
        if (primaryBytes == null || primaryBytes.Length < 2)
        {
            return false;
        }

        // Verify the snapshot is valid JSON before rotating any tier archive.
        int paperCount;
        try
        {
            using var doc = JsonDocument.Parse(primaryBytes);
            paperCount = doc.RootElement.TryGetProperty("papers", out var papersEl) &&
                         papersEl.ValueKind == JsonValueKind.Array
                ? papersEl.GetArrayLength()
                : 0;
        }
        catch
        {
            return false;
        }

        var backupJsonPath = Path.Combine(_dataDirectory, "data.backup.json");
        var backupJsonBytes = File.Exists(backupJsonPath) ? TryReadFileShared(backupJsonPath) : null;

        string? tempLmdbCopy = null;
        var lmdbPath = Path.Combine(_dataDirectory, "note-assets.lmdb");
        if (File.Exists(lmdbPath))
        {
            var candidate = Path.Combine(_backupDirectory, $".lmdb-snap-{Guid.NewGuid():N}.tmp");
            var copied = _imageStore != null
                ? _imageStore.TryCopySnapshotTo(candidate)
                : TryCopyFileShared(lmdbPath, candidate);
            if (copied)
            {
                tempLmdbCopy = candidate;
            }
            else
            {
                TryDeleteQuietly(candidate);
            }
        }

        try
        {
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                createdAtUtc = nowUtc.ToString("O"),
                paperCount,
                primaryBytes = primaryBytes.Length,
                includesBackupJson = backupJsonBytes != null,
                includesNoteAssets = tempLmdbCopy != null
            }, new JsonSerializerOptions { WriteIndented = true });

            var writtenAny = false;
            foreach (var tier in dueTiers)
            {
                var targetPath = Path.Combine(_backupDirectory, tier.FileName);
                var tempZipPath = Path.Combine(_backupDirectory, $".{tier.FileName}.{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var fs = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
                    {
                        WriteBytesEntry(zip, "data.json", primaryBytes);
                        if (backupJsonBytes != null)
                        {
                            WriteBytesEntry(zip, "data.backup.json", backupJsonBytes);
                        }

                        if (tempLmdbCopy != null && File.Exists(tempLmdbCopy))
                        {
                            zip.CreateEntryFromFile(tempLmdbCopy, "note-assets.lmdb", CompressionLevel.Fastest);
                        }

                        WriteBytesEntry(zip, "backup-manifest.json", manifestBytes);
                    }

                    File.SetLastWriteTimeUtc(tempZipPath, nowUtc.UtcDateTime);
                    File.Move(tempZipPath, targetPath, overwrite: true);
                    writtenAny = true;
                }
                catch
                {
                    TryDeleteQuietly(tempZipPath);
                }
            }

            return writtenAny;
        }
        finally
        {
            if (tempLmdbCopy != null)
            {
                TryDeleteQuietly(tempLmdbCopy);
            }
        }
    }

    private static void WriteBytesEntry(ZipArchive zip, string entryName, byte[] payload)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(payload, 0, payload.Length);
    }

    private static byte[]? TryReadFileShared(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream((int)Math.Min(fs.Length, int.MaxValue));
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool TryCopyFileShared(string sourcePath, string destPath)
    {
        try
        {
            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            src.CopyTo(dst);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
