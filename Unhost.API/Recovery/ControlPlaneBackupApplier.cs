using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Unhost.API.Recovery;

/// <summary>
/// Crash-resumable startup applier for staged control-plane restores.
/// Uses a three-phase non-destructive durable copy protocol plus a durable rollback journal:
///   Phase A (BACKUP):   Durably copy current live artifacts into .pre-restore-backup, fsync
///                       files and directories, then durably write SAVED.
///   Phase B (APPLY):    Durably copy staged artifacts from .pending-restore into live locations
///                       via applier-owned .unhost-restore-tmp.* temps without mutating either
///                       .pending-restore or .pre-restore-backup, then fsync all restored files
///                       and directories before committing.
///   Phase C (COMMIT):   Delete .pending-restore/READY and fsync .pending-restore (durable commit
///                       point) before cleaning up temporary directories.
///   Rollback protocol:  If Phase B fails, durably write .pre-restore-backup/ROLLBACK, strictly
///                       restore all live artifacts with fsync, strictly remove/quarantine READY
///                       and fsync directories, and only then delete ROLLBACK and .pre-restore-backup.
/// </summary>
public static partial class ControlPlaneBackupApplier
{
    public const string PendingDirectoryName = ".pending-restore";
    public const string ReadyMarkerFileName = "READY";
    public const string PreRestoreDirectoryName = ".pre-restore-backup";
    public const string SavedMarkerFileName = "SAVED";
    public const string RollbackMarkerFileName = "ROLLBACK";
    private const string PendingTempPrefix = ".pending-restore.tmp.";
    private const string PreRestoreTempName = ".pre-restore-backup.tmp";
    private const string ApplierTempPrefix = ".unhost-restore-tmp.";

    public static bool ApplyPendingRestoreIfPresent(
        string dataDirectory,
        Action<string>? onPhase = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        Directory.CreateDirectory(dataDirectory);

        CleanupOwnedTempArtifacts(dataDirectory);

        var pendingDir = Path.Combine(dataDirectory, PendingDirectoryName);
        var readyMarker = Path.Combine(pendingDir, ReadyMarkerFileName);
        var preRestoreDir = Path.Combine(dataDirectory, PreRestoreDirectoryName);
        var savedMarker = Path.Combine(preRestoreDir, SavedMarkerFileName);
        var rollbackMarker = Path.Combine(preRestoreDir, RollbackMarkerFileName);

        // Resume any previously interrupted or failed rollback before touching anything else.
        // If rollback or READY removal fails (e.g. disk full or read-only filesystem),
        // preserve .pre-restore-backup/ROLLBACK and halt startup safely.
        if (File.Exists(rollbackMarker))
        {
            Console.Error.WriteLine("UnHost: Resuming interrupted control-plane restore rollback.");
            SqliteConnection.ClearAllPools();
            RollbackFromPreRestoreBackupStrict(dataDirectory, preRestoreDir, onPhase);
            var rollbackReason = File.ReadAllText(rollbackMarker);
            QuarantineFailedRestoreStrict(
                dataDirectory,
                pendingDir,
                readyMarker,
                new InvalidOperationException(string.IsNullOrWhiteSpace(rollbackReason) ? "Resumed failed restore rollback." : rollbackReason));
            SyncDirectory(dataDirectory);
            File.Delete(rollbackMarker);
            SyncDirectory(preRestoreDir);
            TryDeleteDirectory(preRestoreDir);
            SyncDirectory(dataDirectory);
            return false;
        }

        if (!File.Exists(readyMarker))
        {
            // Restore already committed (or never reached READY). Clean up any leftover directories safely.
            if (Directory.Exists(pendingDir))
                TryDeleteDirectory(pendingDir);
            if (Directory.Exists(preRestoreDir))
                TryDeleteDirectory(preRestoreDir);
            return false;
        }

        SqliteConnection.ClearAllPools();

        // Phase A: Preserve current live state in .pre-restore-backup (skip if already saved by an interrupted earlier run).
        if (!File.Exists(savedMarker))
        {
            try
            {
                if (Directory.Exists(preRestoreDir))
                    Directory.Delete(preRestoreDir, recursive: true);

                var preRestoreTemp = Path.Combine(dataDirectory, PreRestoreTempName);
                if (Directory.Exists(preRestoreTemp))
                    Directory.Delete(preRestoreTemp, recursive: true);
                CreateRestrictedDirectory(preRestoreTemp);

                CopyFileIfExistsDurable(Path.Combine(dataDirectory, "unhost.db"), Path.Combine(preRestoreTemp, "unhost.db"));
                CopyFileIfExistsDurable(Path.Combine(dataDirectory, "unhost.db-wal"), Path.Combine(preRestoreTemp, "unhost.db-wal"));
                CopyFileIfExistsDurable(Path.Combine(dataDirectory, "unhost.db-shm"), Path.Combine(preRestoreTemp, "unhost.db-shm"));
                CopyDirectoryIfExistsDurable(Path.Combine(dataDirectory, "DataProtection-Keys"), Path.Combine(preRestoreTemp, "DataProtection-Keys"));
                CopyDirectoryIfExistsDurable(Path.Combine(dataDirectory, "agent-pki"), Path.Combine(preRestoreTemp, "agent-pki"));
                SyncDirectory(preRestoreTemp);

                Directory.Move(preRestoreTemp, preRestoreDir);
                SyncDirectory(dataDirectory);
                WriteTextDurable(savedMarker, DateTimeOffset.UtcNow.ToString("O"));
            }
            catch (Exception ex)
            {
                // Phase A never mutated live files; quarantine the failed restore so startup proceeds safely.
                TryDeleteDirectory(Path.Combine(dataDirectory, PreRestoreTempName));
                QuarantineFailedRestoreStrict(dataDirectory, pendingDir, readyMarker, ex);
                return false;
            }
        }

        onPhase?.Invoke("after-backup");

        // Phase B: Durably copy staged artifacts into place without mutating .pending-restore or .pre-restore-backup.
        try
        {
            var stagedDb = Path.Combine(pendingDir, "unhost.db");
            if (!File.Exists(stagedDb))
                throw new InvalidOperationException("Staged restore is missing unhost.db.");

            ReplaceFileFromSourceDurable(dataDirectory, stagedDb, Path.Combine(dataDirectory, "unhost.db"), "db", restrictMode: true);
            TryDeleteFile(Path.Combine(dataDirectory, "unhost.db-wal"));
            TryDeleteFile(Path.Combine(dataDirectory, "unhost.db-shm"));

            onPhase?.Invoke("after-db");

            var stagedKeys = Path.Combine(pendingDir, "DataProtection-Keys");
            var liveKeys = Path.Combine(dataDirectory, "DataProtection-Keys");
            if (Directory.Exists(stagedKeys))
            {
                ReplaceDirectoryFromSourceDurable(dataDirectory, stagedKeys, liveKeys, "keys");
                RestrictDirectoryAndContents(liveKeys, restrictAllFiles: true);
                SyncDirectory(liveKeys);
            }
            else if (Directory.Exists(liveKeys))
            {
                RemoveDirectorySafely(dataDirectory, liveKeys, "keys-remove");
            }

            onPhase?.Invoke("after-keys");

            var stagedPki = Path.Combine(pendingDir, "agent-pki");
            var livePki = Path.Combine(dataDirectory, "agent-pki");
            if (!Directory.Exists(stagedPki))
                throw new InvalidOperationException("Staged restore is missing agent-pki.");

            ReplaceDirectoryFromSourceDurable(dataDirectory, stagedPki, livePki, "pki");
            RestrictDirectoryAndContents(livePki, restrictAllFiles: false);
            RestrictFileMode(Path.Combine(livePki, "ca.key"));
            RestrictFileMode(Path.Combine(livePki, "ca-next.key"));
            RestrictFileMode(Path.Combine(livePki, "server.pem"));
            SyncDirectory(livePki);

            // Flush dataDirectory metadata so every restored rename and WAL deletion is durable
            // on disk BEFORE deleting the READY commit marker.
            SyncDirectory(dataDirectory);
            onPhase?.Invoke("after-pki");
        }
        catch (Exception ex)
        {
            // Durably persist ROLLBACK marker FIRST so any crash or failure during rollback
            // preserves .pre-restore-backup and resumes rollback on next startup.
            WriteTextDurable(rollbackMarker, ex.Message);

            // Strictly roll back every artifact with fsync and require READY to be cleared/quarantined
            // BEFORE deleting ROLLBACK or .pre-restore-backup so a rejected restore can never re-run.
            RollbackFromPreRestoreBackupStrict(dataDirectory, preRestoreDir, onPhase);
            QuarantineFailedRestoreStrict(dataDirectory, pendingDir, readyMarker, ex);
            SyncDirectory(dataDirectory);

            File.Delete(rollbackMarker);
            SyncDirectory(preRestoreDir);
            TryDeleteDirectory(preRestoreDir);
            SyncDirectory(dataDirectory);
            return false;
        }

        // Phase C: Durable commit point — delete READY and fsync .pending-restore BEFORE deleting recovery material.
        File.Delete(readyMarker);
        SyncDirectory(pendingDir);
        onPhase?.Invoke("after-commit");

        TryDeleteDirectory(pendingDir);
        TryDeleteDirectory(preRestoreDir);
        SyncDirectory(dataDirectory);
        return true;
    }

    internal static void CreateRestrictedDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, dirMode);
        File.SetUnixFileMode(path, dirMode);
    }

    internal static FileStream OpenRestrictedWriteStream(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var stream = new FileStream(path, options);
        RestrictFileMode(path);
        return stream;
    }

    internal static void WriteTextDurable(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        using (var stream = OpenRestrictedWriteStream(path))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }

        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            SyncDirectory(parent);
    }

    internal static void SyncDirectory(string directoryPath)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath))
            return;

        // O_RDONLY is 0 on all POSIX platforms and architectures; opening a directory read-only and
        // calling fsync() flushes directory entry creations, renames, and unlinks to durable storage.
        var fd = PosixOpen(directoryPath, 0);
        if (fd < 0)
        {
            var openErrno = Marshal.GetLastPInvokeError();
            if (openErrno is 5 or 28 or 122) // EIO, ENOSPC, EDQUOT
                throw new IOException($"Failed to open directory '{directoryPath}' for durability sync (errno={openErrno}).");
            return;
        }

        try
        {
            if (PosixFsync(fd) < 0)
            {
                var syncErrno = Marshal.GetLastPInvokeError();
                // Tolerate EINVAL (22) / EROFS (30) / ENOTSUP (95) on pseudo-filesystems that do not support
                // directory fsync, while surfacing real storage errors (EIO, ENOSPC, EDQUOT).
                if (syncErrno is not (22 or 30 or 95))
                    throw new IOException($"Failed to fsync directory '{directoryPath}' (errno={syncErrno}).");
            }
        }
        finally
        {
            _ = PosixClose(fd);
        }
    }

    private static void RollbackFromPreRestoreBackupStrict(
        string dataDirectory,
        string preRestoreDir,
        Action<string>? onPhase)
    {
        if (!Directory.Exists(preRestoreDir))
        {
            throw new InvalidOperationException(
                "Pre-restore backup directory is missing; cannot safely roll back failed control-plane restore.");
        }

        onPhase?.Invoke("before-rollback");

        RestoreOrDeleteFileStrict(dataDirectory, Path.Combine(preRestoreDir, "unhost.db"), Path.Combine(dataDirectory, "unhost.db"), "rb-db", restrictMode: true);
        RestoreOrDeleteFileStrict(dataDirectory, Path.Combine(preRestoreDir, "unhost.db-wal"), Path.Combine(dataDirectory, "unhost.db-wal"), "rb-wal", restrictMode: false);
        RestoreOrDeleteFileStrict(dataDirectory, Path.Combine(preRestoreDir, "unhost.db-shm"), Path.Combine(dataDirectory, "unhost.db-shm"), "rb-shm", restrictMode: false);

        var backupKeys = Path.Combine(preRestoreDir, "DataProtection-Keys");
        var liveKeys = Path.Combine(dataDirectory, "DataProtection-Keys");
        if (Directory.Exists(backupKeys))
        {
            ReplaceDirectoryFromSourceDurable(dataDirectory, backupKeys, liveKeys, "rb-keys");
            RestrictDirectoryAndContents(liveKeys, restrictAllFiles: true);
            SyncDirectory(liveKeys);
        }
        else if (Directory.Exists(liveKeys))
        {
            RemoveDirectorySafely(dataDirectory, liveKeys, "rb-keys-remove");
        }

        var backupPki = Path.Combine(preRestoreDir, "agent-pki");
        var livePki = Path.Combine(dataDirectory, "agent-pki");
        if (Directory.Exists(backupPki))
        {
            ReplaceDirectoryFromSourceDurable(dataDirectory, backupPki, livePki, "rb-pki");
            RestrictDirectoryAndContents(livePki, restrictAllFiles: false);
            RestrictFileMode(Path.Combine(livePki, "ca.key"));
            RestrictFileMode(Path.Combine(livePki, "ca-next.key"));
            RestrictFileMode(Path.Combine(livePki, "server.pem"));
            SyncDirectory(livePki);
        }
        else if (Directory.Exists(livePki))
        {
            RemoveDirectorySafely(dataDirectory, livePki, "rb-pki-remove");
        }

        SyncDirectory(dataDirectory);
        onPhase?.Invoke("after-rollback");
    }

    private static void QuarantineFailedRestoreStrict(string dataDirectory, string pendingDir, string readyMarker, Exception ex)
    {
        var readyConfirmedCleared = false;
        Exception? deleteError = null;
        try
        {
            // Do not gate on File.Exists(): on Unix, lacking traverse (+x) permission on .pending-restore
            // makes File.Exists() return false even when READY still exists. Calling File.Delete() directly
            // raises UnauthorizedAccessException on EACCES and only succeeds when READY is truly absent/deleted.
            File.Delete(readyMarker);
            SyncDirectory(pendingDir);
            readyConfirmedCleared = true;
        }
        catch (DirectoryNotFoundException)
        {
            readyConfirmedCleared = true;
        }
        catch (Exception err)
        {
            deleteError = err;
        }

        var pendingConfirmedQuarantined = false;
        Exception? moveError = null;
        var failedDir = Path.Combine(
            dataDirectory,
            $".pending-restore.failed.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}");
        try
        {
            if (Directory.Exists(failedDir))
                Directory.Delete(failedDir, recursive: true);
            Directory.Move(pendingDir, failedDir);
            RestrictDirectoryTreeBestEffort(failedDir);
            SyncDirectory(dataDirectory);
            pendingConfirmedQuarantined = true;
            TryDeleteFile(Path.Combine(failedDir, ReadyMarkerFileName));
            try { WriteTextDurable(Path.Combine(failedDir, "ERROR.txt"), ex.ToString()); }
            catch { /* Best effort diagnostic note inside quarantined directory. */ }
        }
        catch (DirectoryNotFoundException)
        {
            pendingConfirmedQuarantined = true;
        }
        catch (Exception err)
        {
            moveError = err;
        }

        // Require positive confirmation that READY was deleted/absent OR .pending-restore was quarantined.
        if (!readyConfirmedCleared && !pendingConfirmedQuarantined)
        {
            throw new IOException(
                $"Failed to confirm removal or quarantine of staged restore marker '{readyMarker}'; halting startup to prevent re-applying the rejected restore.",
                deleteError ?? moveError ?? ex);
        }

        Console.Error.WriteLine($"UnHost: Failed to apply staged control-plane restore; rolled back to previous state. {ex.Message}");
    }

    private static void ReplaceFileFromSourceDurable(
        string dataDirectory,
        string sourcePath,
        string destinationPath,
        string tag,
        bool restrictMode)
    {
        var tempPath = Path.Combine(dataDirectory, $"{ApplierTempPrefix}{tag}.{Guid.NewGuid():N}");
        try
        {
            CopyFileDurable(sourcePath, tempPath);
            if (restrictMode)
                RestrictFileMode(tempPath);
            File.Move(tempPath, destinationPath, overwrite: true);
            SyncDirectory(dataDirectory);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private static void RestoreOrDeleteFileStrict(
        string dataDirectory,
        string backupPath,
        string livePath,
        string tag,
        bool restrictMode)
    {
        if (File.Exists(backupPath))
        {
            ReplaceFileFromSourceDurable(dataDirectory, backupPath, livePath, tag, restrictMode);
        }
        else if (File.Exists(livePath))
        {
            File.Delete(livePath);
        }
    }

    private static void ReplaceDirectoryFromSourceDurable(
        string dataDirectory,
        string sourceDir,
        string destinationDir,
        string tag)
    {
        var tempDir = Path.Combine(dataDirectory, $"{ApplierTempPrefix}{tag}.new.{Guid.NewGuid():N}");
        var displacedDir = Path.Combine(dataDirectory, $"{ApplierTempPrefix}{tag}.old.{Guid.NewGuid():N}");
        CopyDirectoryRecursiveDurable(sourceDir, tempDir);

        try
        {
            if (Directory.Exists(destinationDir))
                Directory.Move(destinationDir, displacedDir);

            Directory.Move(tempDir, destinationDir);
            SyncDirectory(dataDirectory);
            TryDeleteDirectory(displacedDir);
        }
        catch
        {
            TryDeleteDirectory(tempDir);
            if (!Directory.Exists(destinationDir) && Directory.Exists(displacedDir))
            {
                try
                {
                    Directory.Move(displacedDir, destinationDir);
                    SyncDirectory(dataDirectory);
                }
                catch { /* Best effort restore of displaced directory. */ }
            }
            throw;
        }
    }

    private static void RemoveDirectorySafely(string dataDirectory, string targetDir, string tag)
    {
        var displacedDir = Path.Combine(dataDirectory, $"{ApplierTempPrefix}{tag}.old.{Guid.NewGuid():N}");
        Directory.Move(targetDir, displacedDir);
        SyncDirectory(dataDirectory);
        Directory.Delete(displacedDir, recursive: true);
    }

    private static void CopyFileIfExistsDurable(string sourcePath, string destinationPath)
    {
        if (File.Exists(sourcePath))
            CopyFileDurable(sourcePath, destinationPath);
    }

    internal static void CopyFileDurable(string sourcePath, string destinationPath)
    {
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var destination = OpenRestrictedWriteStream(destinationPath);
        source.CopyTo(destination);
        destination.Flush(flushToDisk: true);
    }

    private static void CopyDirectoryIfExistsDurable(string sourceDir, string destinationDir)
    {
        if (Directory.Exists(sourceDir))
            CopyDirectoryRecursiveDurable(sourceDir, destinationDir);
    }

    private static void CopyDirectoryRecursiveDurable(string sourceDir, string destinationDir)
    {
        CreateRestrictedDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            CopyFileDurable(file, Path.Combine(destinationDir, name));
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var name = Path.GetFileName(subDir);
            CopyDirectoryRecursiveDurable(subDir, Path.Combine(destinationDir, name));
        }

        SyncDirectory(destinationDir);
    }

    private static void CleanupOwnedTempArtifacts(string dataDirectory)
    {
        foreach (var dir in Directory.EnumerateDirectories(dataDirectory, PendingTempPrefix + "*"))
            TryDeleteDirectory(dir);
        foreach (var dir in Directory.EnumerateDirectories(dataDirectory, ApplierTempPrefix + "*"))
            TryDeleteDirectory(dir);
        foreach (var file in Directory.EnumerateFiles(dataDirectory, ApplierTempPrefix + "*"))
            TryDeleteFile(file);
        TryDeleteDirectory(Path.Combine(dataDirectory, PreRestoreTempName));
    }

    private static void RestrictDirectoryAndContents(string directoryPath, bool restrictAllFiles)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(directoryPath))
            return;

        File.SetUnixFileMode(directoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (!restrictAllFiles)
            return;

        foreach (var file in Directory.EnumerateFiles(directoryPath))
        {
            RestrictFileMode(file);
        }
    }

    internal static void RestrictFileMode(string filePath)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(filePath))
            return;

        File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static void RestrictDirectoryTreeBestEffort(string directoryPath)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(directoryPath))
            return;

        try
        {
            File.SetUnixFileMode(directoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var file in Directory.EnumerateFiles(directoryPath))
                RestrictFileMode(file);
            foreach (var subDir in Directory.EnumerateDirectories(directoryPath))
                RestrictDirectoryTreeBestEffort(subDir);
        }
        catch
        {
            // Best effort tightening of quarantined artifacts.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int PosixOpen(string pathname, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int PosixFsync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int PosixClose(int fd);
}
