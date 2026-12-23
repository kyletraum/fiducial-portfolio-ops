namespace Portfolio.AppHost;

/// <summary>
/// slice-05.md, "Where the commands live": what the backup and restore scripts are told. The scripts
/// name nothing of this application's, so all of it is here. The AppHost gives it to both services,
/// and the Integration project links this file, so the drill runs the scripts on the same values.
/// </summary>
public static class BackupSettings
{
    /// <summary>The files both services are given, from deploy/backup/, and where.</summary>
    public const string ScriptsDirectory = "/ops";
    public static readonly string[] Scripts = ["backup.sh", "restore.sh", "lib.sh", "checksum.sql"];

    /// <summary>
    /// The tmpfs every plaintext is staged in. 64 MB while the data is invented. It must be at least
    /// twice the backup file, plus a margin: a restore holds the archive and its unpacked parts at once.
    /// </summary>
    public const string WorkDirectory = "/work";
    public const string WorkSize = "64m";

    /// <summary>Where the key ring's volume is mounted, whole: its root's owner is restored too (SRC-5).</summary>
    public const string FilesRoot = "/files";

    /// <summary>The key ring's volume and directory, as the Api has them, and the image's own user.</summary>
    public const string KeysVolume = "portfolio-dev-deployed-keys";
    public const string KeysDirectory = "keys";
    public const string KeysOwner = "1654:1654";

    /// <summary>
    /// Every setting but the connection (PGHOST, PGPORT, PGUSER, PGPASSWORD). The modes are what the
    /// Api's image and Data Protection leave (EXECUTED 2026-12-21, on the published stack's volume).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Environment = new Dictionary<string, string>
    {
        ["BACKUP_DATABASE"] = "portfolio_dev",
        ["BACKUP_ENVIRONMENT"] = "dev",
        ["BACKUP_OWNER_TABLE"] = "public.identity_user",
        ["BACKUP_VERSION_QUERY"] = "SELECT max(migration_id) FROM \"__EFMigrationsHistory\"",
        ["BACKUP_FILES_ROOT"] = FilesRoot,
        ["BACKUP_FILES_DIR"] = KeysDirectory,
        ["BACKUP_FILES_PATTERN"] = "*.xml",
        ["BACKUP_FILES_OWNER"] = KeysOwner,
        ["BACKUP_FILES_ROOT_MODE"] = "0750",
        ["BACKUP_FILES_DIR_MODE"] = "0755",
        ["BACKUP_FILES_MODE"] = "0600",
    };
}
