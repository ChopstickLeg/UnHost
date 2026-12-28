using Microsoft.Data.Sqlite;

namespace Unhost.API.Recovery;

/// <summary>
/// Crash-resumable startup applier for staged control-plane restores.
/// Uses a three-phase non-destructive copy protocol plus a durable rollback journal:
///   Phase A (BACKUP):   Copy current live artifacts into .pre-restore-backup and write SAVED.
///   Phase B (APPLY):    Copy staged artifacts from .pending-restore into live locations via
///                       applier-owned .unhost-restore-tmp.* temps without mutating either
///                       .pending-restore or .pre-restore-backup.
///   Phase C (COMMIT):   Delete .pending-restore/READY (commit point), then clean up temporary dirs.
///   Rollback protocol:  If Phase B fails, write .pre-restore-backup/ROLLBACK, quarantine
///                       .pending-restore (removing READY), and strictly restore all live artifacts
///                       from .pre-restore-backup. .pre-restore-backup is ONLY deleted after rollback
///                       succeeds completely; if rollback fails or crashes, startup halts and the
///                       next boot resumes rollback from .pre-restore-backup/ROLLBACK before booting.
/// </summary>
public static class ControlPlaneBackupApplier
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
            File.Delete(rollbackMarker);
            TryDeleteDirectory(preRestoreDir);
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
                Directory.CreateDirectory(preRestoreTemp);

                CopyFileIfExists(Path.Combine(dataDirectory, "unhost.db"), Path.Combine(preRestoreTemp, "unhost.db"));
                CopyFileIfExists(Path.Combine(dataDirectory, "unhost.db-wal"), Path.Combine(preRestoreTemp, "unhost.db-wal"));
                CopyFileIfExists(Path.Combine(dataDirectory, "unhost.db-shm"), Path.Combine(preRestoreTemp, "unhost.db-shm"));
                CopyDirectoryIfExists(Path.Combine(dataDirectory, "DataProtection-Keys"), Path.Combine(preRestoreTemp, "DataProtection-Keys"));
                CopyDirectoryIfExists(Path.Combine(dataDirectory, "agent-pki"), Path.Combine(preRestoreTemp, "agent-pki"));

                Directory.Move(preRestoreTemp, preRestoreDir);
                File.WriteAllText(savedMarker, DateTimeOffset.UtcNow.ToString("O"));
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

        // Phase B: Copy staged artifacts into place without mutating .pending-restore or .pre-restore-backup.
        try
        {
            var stagedDb = Path.Combine(pendingDir, "unhost.db");
            if (!File.Exists(stagedDb))
                throw new InvalidOperationException("Staged restore is missing unhost.db.");

            ReplaceFileFromSource(dataDirectory, stagedDb, Path.Combine(dataDirectory, "unhost.db"), "db", restrictMode: true);
            TryDeleteFile(Path.Combine(dataDirectory, "unhost.db-wal"));
            TryDeleteFile(Path.Combine(dataDirectory, "unhost.db-shm"));

            onPhase?.Invoke("after-db");

            var stagedKeys = Path.Combine(pendingDir, "DataProtection-Keys");
            var liveKeys = Path.Combine(dataDirectory, "DataProtection-Keys");
            if (Directory.Exists(stagedKeys))
            {
                ReplaceDirectoryFromSource(dataDirectory, stagedKeys, liveKeys, "keys");
                RestrictDirectoryAndContents(liveKeys, restrictAllFiles: true);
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

            ReplaceDirectoryFromSource(dataDirectory, stagedPki, livePki, "pki");
            RestrictDirectoryAndContents(livePki, restrictAllFiles: false);
            RestrictFileMode(Path.Combine(livePki, "ca.key"));
            RestrictFileMode(Path.Combine(livePki, "server.pem"));

            onPhase?.Invoke("after-pki");
        }
        catch (Exception ex)
        {
            // Persist ROLLBACK marker FIRST so any crash or failure during rollback preserves
            // .pre-restore-backup and resumes rollback on next startup instead of losing data.
            File.WriteAllText(rollbackMarker, ex.Message);

            // Strictly roll back every artifact and require READY to be cleared/quarantined BEFORE
            // deleting ROLLBACK or .pre-restore-backup so a rejected restore can never re-run.
            RollbackFromPreRestoreBackupStrict(dataDirectory, preRestoreDir, onPhase);
            QuarantineFailedRestoreStrict(dataDirectory, pendingDir, readyMarker, ex);

            File.Delete(rollbackMarker);
            TryDeleteDirectory(preRestoreDir);
            return false;
        }

        // Phase C: Atomic commit point — remove READY before deleting temporary directories.
        File.Delete(readyMarker);
        onPhase?.Invoke("after-commit");

        TryDeleteDirectory(pendingDir);
        TryDeleteDirectory(preRestoreDir);
        return true;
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
            ReplaceDirectoryFromSource(dataDirectory, backupKeys, liveKeys, "rb-keys");
            RestrictDirectoryAndContents(liveKeys, restrictAllFiles: true);
        }
        else if (Directory.Exists(liveKeys))
        {
            RemoveDirectorySafely(dataDirectory, liveKeys, "rb-keys-remove");
        }

        var backupPki = Path.Combine(preRestoreDir, "agent-pki");
        var livePki = Path.Combine(dataDirectory, "agent-pki");
        if (Directory.Exists(backupPki))
        {
            ReplaceDirectoryFromSource(dataDirectory, backupPki, livePki, "rb-pki");
            RestrictDirectoryAndContents(livePki, restrictAllFiles: false);
            RestrictFileMode(Path.Combine(livePki, "ca.key"));
            RestrictFileMode(Path.Combine(livePki, "server.pem"));
        }
        else if (Directory.Exists(livePki))
        {
            RemoveDirectorySafely(dataDirectory, livePki, "rb-pki-remove");
        }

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
            pendingConfirmedQuarantined = true;
            TryDeleteFile(Path.Combine(failedDir, ReadyMarkerFileName));
            try { File.WriteAllText(Path.Combine(failedDir, "ERROR.txt"), ex.ToString()); }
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

    private static void ReplaceFileFromSource(
        string dataDirectory,
        string sourcePath,
        string destinationPath,
        string tag,
        bool restrictMode)
    {
        var tempPath = Path.Combine(dataDirectory, $"{ApplierTempPrefix}{tag}.{Guid.NewGuid():N}");
        try
        {
            File.Copy(sourcePath, tempPath, overwrite: true);
            if (restrictMode)
                RestrictFileMode(tempPath);
            File.Move(tempPath, destinationPath, overwrite: true);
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
            ReplaceFileFromSource(dataDirectory, backupPath, livePath, tag, restrictMode);
        }
        else if (File.Exists(livePath))
        {
            File.Delete(livePath);
        }
    }

    private static void ReplaceDirectoryFromSource(
        string dataDirectory,
        string sourceDir,
        string destinationDir,
        string tag)
    {
        var tempDir = Path.Combine(dataDirectory, $"{ApplierTempPrefix}{tag}.new.{Guid.NewGuid():N}");
        var displacedDir = Path.Combine(dataDirectory, $"{ApplierTempPrefix}{tag}.old.{Guid.NewGuid():N}");
        CopyDirectoryRecursive(sourceDir, tempDir);

        try
        {
            if (Directory.Exists(destinationDir))
                Directory.Move(destinationDir, displacedDir);

            Directory.Move(tempDir, destinationDir);
            TryDeleteDirectory(displacedDir);
        }
        catch
        {
            TryDeleteDirectory(tempDir);
            if (!Directory.Exists(destinationDir) && Directory.Exists(displacedDir))
            {
                try { Directory.Move(displacedDir, destinationDir); }
                catch { /* Best effort restore of displaced directory. */ }
            }
            throw;
        }
    }

    private static void RemoveDirectorySafely(string dataDirectory, string targetDir, string tag)
    {
        var displacedDir = Path.Combine(dataDirectory, $"{ApplierTempPrefix}{tag}.old.{Guid.NewGuid():N}");
        Directory.Move(targetDir, displacedDir);
        Directory.Delete(displacedDir, recursive: true);
    }

    private static void CopyFileIfExists(string sourcePath, string destinationPath)
    {
        if (File.Exists(sourcePath))
            File.Copy(sourcePath, destinationPath, overwrite: true);
    }

    private static void CopyDirectoryIfExists(string sourceDir, string destinationDir)
    {
        if (Directory.Exists(sourceDir))
            CopyDirectoryRecursive(sourceDir, destinationDir);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(destinationDir, name), overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var name = Path.GetFileName(subDir);
            CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, name));
        }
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

    private static void RestrictFileMode(string filePath)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(filePath))
            return;

        File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
}
