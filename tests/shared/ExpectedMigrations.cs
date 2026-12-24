namespace BeeMemoryBank.Tests.Shared;

/// <summary>
/// Single literal list of the embedded vault migrations in order (the baseline 040 and every
/// additive migration after it). Adding a migration requires one line here and one line in
/// <c>docs/migrations.golden.txt</c>; every migration-chain test derives counts, highest version,
/// filenames, resource names, and ledger rows from this list.
///
/// Kept as a literal (never read from the Migrations directory) so tests still catch a missing,
/// extra, renamed, or reordered migration file.
/// </summary>
internal static class ExpectedMigrations
{
    public const string ResourcePrefix = "BeeMemoryBank.Storage.Migrations.";

    public const int BaselineVersion = 40;
    public const string BaselineFileName = "040_baseline.sql";
    public const string BaselineResourceName = ResourcePrefix + BaselineFileName;

    public static readonly (int Version, string FileName)[] All =
    [
        (40, "040_baseline.sql"),
        (41, "041_blind_invite.sql"),
        (42, "042_blind_invite_server.sql"),
        (43, "043_password_hint.sql"),
        (44, "044_peer_channels.sql"),
        (45, "045_whitelist_concern_versions.sql"),
        (46, "046_sealed_doors.sql"),
        (47, "047_ownership_and_node_state.sql"),
        (49, "049_node_key_history.sql"),
        (50, "050_shared_doors.sql"),
        (51, "051_offboarding.sql"),
        (52, "052_search_state.sql"),
        (53, "053_access_mode.sql"),
        (54, "054_replaced_versions.sql"),
        (55, "055_event_indexes.sql"),
        (57, "057_removal_checks.sql"),
        (58, "058_media_received.sql"),
        (59, "059_name_operation_versions.sql"),
    ];

    public static int Count => All.Length;
    public static int LatestVersion => All[^1].Version;

    public static IReadOnlyList<int> Versions { get; } =
        All.Select(m => m.Version).ToArray();

    public static IReadOnlyList<int> PostBaselineVersions { get; } =
        All.Where(m => m.Version > BaselineVersion).Select(m => m.Version).ToArray();

    public static IReadOnlyList<string> FileNames { get; } =
        All.Select(m => m.FileName).ToArray();

    public static IReadOnlyList<string> ResourceNames { get; } =
        All.Select(m => ResourcePrefix + m.FileName).ToArray();

    public static IReadOnlyList<(int Version, string ResourceName)> LedgerRows { get; } =
        All.Select(m => (m.Version, ResourcePrefix + m.FileName)).ToArray();

    public static IReadOnlyList<(int Version, string ResourceName)> UpTo(int maxVersion) =>
        LedgerRows.Where(m => m.Version <= maxVersion).ToArray();

    public static IReadOnlyList<int> VersionsAfter(int maxVersion) =>
        Versions.Where(v => v > maxVersion).ToArray();
}
