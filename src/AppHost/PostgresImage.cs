namespace Portfolio.AppHost;

/// <summary>
/// slice-05.md (SRC-10, R2-TST-12): the PostgreSQL image, pinned by digest, in one place. The tag
/// is mutable, and the backup and restore scripts rely on tools the image carries only by accident
/// of its build (gpg, among them). The AppHost runs it; the Integration and E2E projects link this
/// file, so the tests' containers and the app model are the same image by construction.
/// </summary>
public static class PostgresImage
{
    public const string Repository = "postgres";
    public const string Tag = "18.3";

    /// <summary>The digest of postgres:18.3 as built 2026-05-08, the image the stack has run since slice 01.</summary>
    public const string Sha256 = "7e32e9833a6fb1c92c32552794cb6ed569d51b445a54907d35fc112ef39684db";

    /// <summary>The reference a container runtime pulls: the tag for the reader, the digest for the runtime.</summary>
    public const string Reference = Repository + ":" + Tag + "@sha256:" + Sha256;

    /// <summary>
    /// The server's authentication, as Aspire's AddPostgres sets it: scram on host and socket, where
    /// the image's default is trust (TST-10). Not set by this AppHost; written here so the drill's
    /// servers use the same values and an app-model test fails if Aspire's ever change.
    /// </summary>
    public const string HostAuthMethod = "scram-sha-256";

    public const string InitDbArgs = "--auth-host=scram-sha-256 --auth-local=scram-sha-256";
}
