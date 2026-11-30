using System;
using System.Collections;
using System.Net;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Corfedo.Data.Migrations
{
    /// <inheritdoc />
    public partial class Baseline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "identity");

            migrationBuilder.EnsureSchema(
                name: "ai");

            migrationBuilder.EnsureSchema(
                name: "intelligence");

            migrationBuilder.EnsureSchema(
                name: "oauth");

            migrationBuilder.EnsureSchema(
                name: "indexing");

            migrationBuilder.EnsureSchema(
                name: "system");

            migrationBuilder.EnsureSchema(
                name: "weaknesses");

            migrationBuilder.EnsureSchema(
                name: "catalog");

            migrationBuilder.EnsureSchema(
                name: "serving");

            migrationBuilder.EnsureSchema(
                name: "audit");

            migrationBuilder.EnsureSchema(
                name: "secrets");

            migrationBuilder.EnsureSchema(
                name: "channels");

            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:btree_gist", ",,")
                .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,");

            migrationBuilder.CreateSequence(
                name: "advisory_group_ids",
                schema: "intelligence");

            migrationBuilder.CreateSequence(
                name: "advisory_group_revisions",
                schema: "intelligence");

            migrationBuilder.CreateTable(
                name: "actors",
                schema: "identity",
                columns: table => new
                {
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    SecurityRevision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_actors", x => x.ActorId);
                    table.CheckConstraint("actor_security_revision_positive", "\"SecurityRevision\" > 0");
                });

            migrationBuilder.CreateTable(
                name: "advisory_feeds",
                schema: "intelligence",
                columns: table => new
                {
                    Feed = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    ListingETag = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ListingGeneration = table.Column<long>(type: "bigint", nullable: true),
                    AppliedThroughNanos = table.Column<long>(type: "bigint", nullable: true),
                    AppliedThrough = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ListedCount = table.Column<int>(type: "integer", nullable: false),
                    AppliedCount = table.Column<int>(type: "integer", nullable: false),
                    PendingCount = table.Column<int>(type: "integer", nullable: false),
                    ExcludedCount = table.Column<int>(type: "integer", nullable: false),
                    RejectedCount = table.Column<int>(type: "integer", nullable: false),
                    LastRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastCompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ParserVersion = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_feeds", x => x.Feed);
                    table.CheckConstraint("advisory_feed_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"ListedCount\" >= 0 AND \"AppliedCount\" >= 0 AND \"PendingCount\" >= 0 AND \"ExcludedCount\" >= 0 AND \"RejectedCount\" >= 0 AND (\"AppliedThroughNanos\" IS NULL) = (\"AppliedThrough\" IS NULL)");
                });

            migrationBuilder.CreateTable(
                name: "advisory_groups",
                schema: "intelligence",
                columns: table => new
                {
                    GroupId = table.Column<long>(type: "bigint", nullable: false, defaultValueSql: "nextval('intelligence.advisory_group_ids')"),
                    DisplayId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    State = table.Column<short>(type: "smallint", nullable: false),
                    MergedIntoGroupId = table.Column<long>(type: "bigint", nullable: true),
                    SplitFromGroupId = table.Column<long>(type: "bigint", nullable: true),
                    Classification = table.Column<short>(type: "smallint", nullable: false),
                    Withdrawn = table.Column<bool>(type: "boolean", nullable: false),
                    Severity = table.Column<short>(type: "smallint", nullable: false),
                    SeverityBasis = table.Column<short>(type: "smallint", nullable: false),
                    CvssV3Score = table.Column<decimal>(type: "numeric(3,1)", precision: 3, scale: 1, nullable: true),
                    CvssRating = table.Column<short>(type: "smallint", nullable: true),
                    DatabaseSeverity = table.Column<short>(type: "smallint", nullable: true),
                    SeverityOsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_groups", x => x.GroupId);
                    table.CheckConstraint("advisory_group_values", "\"State\" BETWEEN 0 AND 1 AND \"Classification\" BETWEEN 0 AND 1 AND (\"MergedIntoGroupId\" IS NOT NULL) = (\"State\" = 1) AND \"Severity\" BETWEEN 0 AND 6 AND \"SeverityBasis\" BETWEEN 0 AND 3 AND (\"DatabaseSeverity\" IS NULL OR \"DatabaseSeverity\" BETWEEN 0 AND 4) AND \"DatabaseSeverity\" IS DISTINCT FROM 0 AND (\"CvssV3Score\" IS NULL) = (\"CvssRating\" IS NULL) AND (\"CvssV3Score\" IS NULL) = (\"SeverityBasis\" <> 0) AND (\"CvssV3Score\" IS NULL OR (\"CvssV3Score\" BETWEEN 0 AND 10 AND \"CvssRating\" = CASE WHEN \"CvssV3Score\" = 0 THEN 0 WHEN \"CvssV3Score\" < 4 THEN 1 WHEN \"CvssV3Score\" < 7 THEN 2 WHEN \"CvssV3Score\" < 9 THEN 3 ELSE 4 END AND \"Severity\" = \"CvssRating\")) AND (\"SeverityBasis\" <> 1 OR (\"DatabaseSeverity\" IS NOT NULL AND \"Severity\" = \"DatabaseSeverity\")) AND (\"SeverityBasis\" <> 2 OR (\"DatabaseSeverity\" IS NULL AND \"Severity\" = 5)) AND (\"SeverityBasis\" <> 3 OR (\"DatabaseSeverity\" IS NULL AND \"Severity\" = 6)) AND (\"SeverityOsvId\" IS NULL) = (\"SeverityBasis\" = 3)");
                    table.ForeignKey(
                        name: "FK_advisory_groups_advisory_groups_MergedIntoGroupId",
                        column: x => x.MergedIntoGroupId,
                        principalSchema: "intelligence",
                        principalTable: "advisory_groups",
                        principalColumn: "GroupId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_advisory_groups_advisory_groups_SplitFromGroupId",
                        column: x => x.SplitFromGroupId,
                        principalSchema: "intelligence",
                        principalTable: "advisory_groups",
                        principalColumn: "GroupId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "advisory_records",
                schema: "intelligence",
                columns: table => new
                {
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Source = table.Column<short>(type: "smallint", nullable: false),
                    SchemaVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ModifiedNanos = table.Column<long>(type: "bigint", nullable: false),
                    Modified = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Published = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Withdrawn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UnlistedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Summary = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    Details = table.Column<string>(type: "text", nullable: true),
                    Classification = table.Column<short>(type: "smallint", nullable: false),
                    Severity = table.Column<short>(type: "smallint", nullable: false),
                    SeverityBasis = table.Column<short>(type: "smallint", nullable: false),
                    CvssV3Score = table.Column<decimal>(type: "numeric(3,1)", precision: 3, scale: 1, nullable: true),
                    CvssV3Vector = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    CvssRating = table.Column<short>(type: "smallint", nullable: true),
                    DatabaseSeverity = table.Column<short>(type: "smallint", nullable: true),
                    ParserVersion = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_records", x => x.OsvId);
                    table.CheckConstraint("advisory_record_values", "\"Source\" BETWEEN 0 AND 9 AND \"Classification\" BETWEEN 0 AND 1 AND \"Severity\" BETWEEN 0 AND 6 AND \"SeverityBasis\" BETWEEN 0 AND 3 AND (\"DatabaseSeverity\" IS NULL OR \"DatabaseSeverity\" BETWEEN 0 AND 4) AND \"DatabaseSeverity\" IS DISTINCT FROM 0 AND (\"CvssV3Score\" IS NULL) = (\"CvssRating\" IS NULL) AND (\"CvssV3Score\" IS NULL) = (\"SeverityBasis\" <> 0) AND (\"CvssV3Score\" IS NULL OR (\"CvssV3Score\" BETWEEN 0 AND 10 AND \"CvssRating\" = CASE WHEN \"CvssV3Score\" = 0 THEN 0 WHEN \"CvssV3Score\" < 4 THEN 1 WHEN \"CvssV3Score\" < 7 THEN 2 WHEN \"CvssV3Score\" < 9 THEN 3 ELSE 4 END AND \"Severity\" = \"CvssRating\")) AND (\"SeverityBasis\" <> 1 OR (\"DatabaseSeverity\" IS NOT NULL AND \"Severity\" = \"DatabaseSeverity\")) AND (\"SeverityBasis\" <> 2 OR (\"DatabaseSeverity\" IS NULL AND \"Severity\" = 5)) AND (\"SeverityBasis\" <> 3 OR (\"DatabaseSeverity\" IS NULL AND \"Severity\" = 6)) AND (\"CvssV3Vector\" IS NULL) = (\"SeverityBasis\" <> 0)");
                });

            migrationBuilder.CreateTable(
                name: "applications",
                schema: "oauth",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicationType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    ClientId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ClientSecret = table.Column<string>(type: "text", nullable: true),
                    ClientType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    ConsentType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    DisplayName = table.Column<string>(type: "text", nullable: true),
                    DisplayNames = table.Column<string>(type: "text", nullable: true),
                    JsonWebKeySet = table.Column<string>(type: "text", nullable: true),
                    Permissions = table.Column<string>(type: "text", nullable: true),
                    PostLogoutRedirectUris = table.Column<string>(type: "text", nullable: true),
                    Properties = table.Column<string>(type: "text", nullable: true),
                    RedirectUris = table.Column<string>(type: "text", nullable: true),
                    Requirements = table.Column<string>(type: "text", nullable: true),
                    Settings = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_applications", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "authorization_interaction_uses",
                schema: "oauth",
                columns: table => new
                {
                    InteractionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_authorization_interaction_uses", x => x.InteractionId);
                });

            migrationBuilder.CreateTable(
                name: "cache_purges",
                schema: "indexing",
                columns: table => new
                {
                    Sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cache_purges", x => x.Sequence);
                    table.CheckConstraint("cache_purge_repository", "\"RepositoryId\" IS NULL OR \"RepositoryId\" > 0");
                });

            migrationBuilder.CreateTable(
                name: "catalogues",
                schema: "weaknesses",
                columns: table => new
                {
                    Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ReleaseDate = table.Column<DateOnly>(type: "date", nullable: true),
                    LastModified = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    EntryCount = table.Column<int>(type: "integer", nullable: false),
                    LastRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastCompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_catalogues", x => x.Source);
                    table.CheckConstraint("weakness_catalogue_values", "\"EntryCount\" >= 0 AND (\"Version\" IS NULL) = (\"EntryCount\" = 0)");
                });

            migrationBuilder.CreateTable(
                name: "change_feed",
                schema: "system",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    TransactionId = table.Column<ulong>(type: "xid8", nullable: false, defaultValueSql: "pg_current_xact_id()"),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_change_feed", x => x.Id);
                    table.CheckConstraint("change_feed_bounds", "\"Kind\" BETWEEN 1 AND 20 AND \"Revision\" >= 0 AND (\"Key\" IS NULL OR octet_length(\"Key\") BETWEEN 1 AND 128)");
                });

            migrationBuilder.CreateTable(
                name: "client_assertion_uses",
                schema: "oauth",
                columns: table => new
                {
                    ClientId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Jti = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_assertion_uses", x => new { x.ClientId, x.Jti });
                });

            migrationBuilder.CreateTable(
                name: "client_registration_windows",
                schema: "oauth",
                columns: table => new
                {
                    WindowStart = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_registration_windows", x => x.WindowStart);
                    table.CheckConstraint("client_registration_window_count", "\"Count\" > 0");
                });

            migrationBuilder.CreateTable(
                name: "completion_capacity",
                schema: "indexing",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    MaximumOutstanding = table.Column<int>(type: "integer", nullable: false),
                    MaximumOutstandingPerTenant = table.Column<int>(type: "integer", nullable: false),
                    BudgetBytes = table.Column<long>(type: "bigint", nullable: false),
                    Volume = table.Column<int>(type: "integer", nullable: false),
                    HeadroomBytes = table.Column<long>(type: "bigint", nullable: false),
                    Outstanding = table.Column<int>(type: "integer", nullable: false),
                    ChargeBytes = table.Column<long>(type: "bigint", nullable: false),
                    UnattributedBytes = table.Column<long>(type: "bigint", nullable: false),
                    ConfiguredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MeasuredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_completion_capacity", x => x.Id);
                    table.CheckConstraint("capacity_bounds", "\"MaximumOutstanding\" > 0 AND \"MaximumOutstandingPerTenant\" > 0 AND \"BudgetBytes\" >= 0 AND \"Outstanding\" >= 0\nAND \"UnattributedBytes\" >= 0 AND \"ChargeBytes\" >= \"UnattributedBytes\" AND \"HeadroomBytes\" >= 0");
                    table.CheckConstraint("capacity_configured", "(\"ConfiguredAt\" IS NULL AND \"BudgetBytes\" = 0) OR (\"ConfiguredAt\" IS NOT NULL AND \"BudgetBytes\" > 0)");
                    table.CheckConstraint("capacity_single_row", "\"Id\" = 1");
                });

            migrationBuilder.CreateTable(
                name: "data_protection_keys",
                schema: "system",
                columns: table => new
                {
                    KeyId = table.Column<Guid>(type: "uuid", nullable: false),
                    FriendlyName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Xml = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_data_protection_keys", x => x.KeyId);
                });

            migrationBuilder.CreateTable(
                name: "dpop_proof_uses",
                schema: "oauth",
                columns: table => new
                {
                    Jkt = table.Column<string>(type: "character varying(43)", maxLength: 43, nullable: false),
                    Jti = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dpop_proof_uses", x => new { x.Jkt, x.Jti });
                });

            migrationBuilder.CreateTable(
                name: "engine_nodes",
                schema: "serving",
                columns: table => new
                {
                    NodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Role = table.Column<int>(type: "integer", nullable: false),
                    Incarnation = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthorityRevision = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Health = table.Column<int>(type: "integer", nullable: false),
                    Routable = table.Column<bool>(type: "boolean", nullable: false),
                    EngineRelease = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ProtocolVersion = table.Column<int>(type: "integer", nullable: false),
                    ArtifactFormat = table.Column<int>(type: "integer", nullable: false),
                    SupportedProtocolVersions = table.Column<long[]>(type: "bigint[]", nullable: false),
                    SupportedArtifactFormats = table.Column<long[]>(type: "bigint[]", nullable: false),
                    OutputRevision = table.Column<int>(type: "integer", nullable: false),
                    Slots = table.Column<int>(type: "integer", nullable: false),
                    MaximumBuildMemoryBytes = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    ManagedMemoryBytes = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    MaximumDiskBytes = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    MaximumArtifactBytes = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    MaximumAssignments = table.Column<int>(type: "integer", nullable: false),
                    LoadConcurrency = table.Column<int>(type: "integer", nullable: false),
                    StorageBackends = table.Column<string[]>(type: "text[]", nullable: false),
                    CacheId = table.Column<Guid>(type: "uuid", nullable: true),
                    AdvertisedEndpoint = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    Zone = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RevokedBefore = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StoppedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    HeartbeatSequence = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    RegisteredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastHeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_engine_nodes", x => x.NodeId);
                    table.CheckConstraint("engine_node_capacity", "\"MaximumBuildMemoryBytes\" >= 0 AND \"MaximumArtifactBytes\" >= 0 AND cardinality(\"StorageBackends\") <= 16 AND ((\"Role\" = 2 AND \"Slots\" BETWEEN 1 AND 64 AND cardinality(\"StorageBackends\") >= 1) OR (\"Role\" = 1 AND \"LoadConcurrency\" BETWEEN 1 AND 64 AND \"MaximumDiskBytes\" > 0 AND \"ManagedMemoryBytes\" > 0))");
                    table.CheckConstraint("engine_node_health", "\"Health\" BETWEEN 0 AND 2");
                    table.CheckConstraint("engine_node_identity", "\"NodeId\" ~ '^[A-Za-z0-9_.-]{1,128}$' AND \"NodeId\" NOT IN ('.', '..') AND \"Incarnation\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"Role\" IN (1, 2) AND \"AuthorityRevision\" > 0");
                    table.CheckConstraint("engine_node_state", "\"State\" BETWEEN 0 AND 1 AND \"ProtocolVersion\" > 0 AND \"ArtifactFormat\" > 0 AND \"OutputRevision\" >= 0 AND \"HeartbeatSequence\" >= 0 AND \"MaximumAssignments\" BETWEEN 0 AND 16384");
                    table.CheckConstraint("engine_node_supported_versions", "cardinality(\"SupportedProtocolVersions\") BETWEEN 1 AND 16 AND cardinality(\"SupportedArtifactFormats\") BETWEEN 1 AND 16 AND 0 < ALL(\"SupportedProtocolVersions\") AND 0 < ALL(\"SupportedArtifactFormats\")");
                });

            migrationBuilder.CreateTable(
                name: "entries",
                schema: "weaknesses",
                columns: table => new
                {
                    CweId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Summary = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Status = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_entries", x => x.CweId);
                    table.CheckConstraint("weakness_entry_values", "\"Kind\" BETWEEN 0 AND 2 AND \"Status\" BETWEEN 0 AND 5");
                });

            migrationBuilder.CreateTable(
                name: "events",
                schema: "audit",
                columns: table => new
                {
                    AuditEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Action = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ChangeSetId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Source = table.Column<int>(type: "integer", nullable: false),
                    SourceName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Channel = table.Column<int>(type: "integer", nullable: true),
                    Origin = table.Column<int>(type: "integer", nullable: true),
                    CredentialKind = table.Column<int>(type: "integer", nullable: true),
                    CredentialReference = table.Column<Guid>(type: "uuid", nullable: true),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    ToolInvocationId = table.Column<Guid>(type: "uuid", nullable: true),
                    CorrelationId = table.Column<Guid>(type: "uuid", nullable: true),
                    UserAgent = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ClientName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ClientVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    NetworkAddress = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SubjectKind = table.Column<int>(type: "integer", nullable: false),
                    SubjectKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    SubjectLabel = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Detail = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_events", x => x.AuditEventId);
                    table.CheckConstraint("audit_events_channel", "(\"Channel\" IS NOT NULL) = (\"Source\" = 1) AND (\"Origin\" IS NOT NULL) = (\"Source\" = 1) AND (\"Channel\" IS NULL OR \"Channel\" BETWEEN 1 AND 6) AND (\"Origin\" IS NULL OR \"Origin\" BETWEEN 1 AND 6)");
                    table.CheckConstraint("audit_events_credential", "(\"CredentialKind\" IS NULL) = (\"CredentialReference\" IS NULL) AND (\"CredentialKind\" IS NULL OR \"CredentialKind\" BETWEEN 1 AND 4)");
                    table.CheckConstraint("audit_events_run", "(\"RunId\" IS NULL) = (\"ToolInvocationId\" IS NULL) AND (\"RunId\" IS NULL OR (\"Source\" = 1 AND \"Channel\" = 4 AND \"CredentialKind\" IS NULL AND \"UserAgent\" IS NULL AND \"ClientName\" IS NULL AND \"ClientVersion\" IS NULL AND \"NetworkAddress\" IS NULL))");
                    table.CheckConstraint("audit_events_source_name", "(\"SourceName\" <> '') = (\"Source\" IN (4, 5))");
                    table.CheckConstraint("audit_events_values", "\"Action\" <> '' AND \"SubjectKey\" <> '' AND \"ActorId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ChangeSetId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"Source\" BETWEEN 1 AND 7 AND \"SubjectKind\" BETWEEN 1 AND 27 AND (\"Detail\" IS NULL OR octet_length(\"Detail\"::text) <= 4096)");
                });

            migrationBuilder.CreateTable(
                name: "forge_throttles",
                schema: "catalog",
                columns: table => new
                {
                    BudgetScope = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: false),
                    Bucket = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Remaining = table.Column<long>(type: "bigint", nullable: true),
                    Limit = table.Column<long>(type: "bigint", nullable: true),
                    ResetAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    BlockedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_forge_throttles", x => new { x.BudgetScope, x.Bucket });
                    table.CheckConstraint("forge_throttle_state", "octet_length(\"BudgetScope\") BETWEEN 1 AND 600 AND octet_length(\"Bucket\") BETWEEN 1 AND 64 AND (\"Remaining\" IS NULL OR \"Remaining\" >= 0) AND (\"Limit\" IS NULL OR \"Limit\" >= 0)");
                });

            migrationBuilder.CreateTable(
                name: "group_claim_values",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClaimValue = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    SourceKind = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_group_claim_values", x => new { x.TenantId, x.GroupId, x.ClaimValue });
                    table.CheckConstraint("group_claim_value_bounded", "octet_length(\"ClaimValue\") BETWEEN 1 AND 1024");
                    table.CheckConstraint("group_claim_value_source", "\"SourceKind\" = 1");
                });

            migrationBuilder.CreateTable(
                name: "installation_envelopes",
                schema: "secrets",
                columns: table => new
                {
                    SecretId = table.Column<Guid>(type: "uuid", nullable: false),
                    Purpose = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    KeyId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Nonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    Tag = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_installation_envelopes", x => x.SecretId);
                    table.CheckConstraint("installation_secret_crypto", "octet_length(\"Nonce\") = 12 AND octet_length(\"Tag\") = 16");
                });

            migrationBuilder.CreateTable(
                name: "integration_inbound_replies",
                schema: "channels",
                columns: table => new
                {
                    InboundId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Reason = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_inbound_replies", x => x.InboundId);
                    table.CheckConstraint("integration_inbound_reply_reason", "\"Reason\" BETWEEN 0 AND 6");
                });

            migrationBuilder.CreateTable(
                name: "integration_sends",
                schema: "channels",
                columns: table => new
                {
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Step = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_sends", x => new { x.OwnerId, x.Step });
                    table.CheckConstraint("integration_send_step", "char_length(\"Step\") BETWEEN 1 AND 64");
                });

            migrationBuilder.CreateTable(
                name: "observation",
                schema: "serving",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    ObservedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    GapStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ObservingSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_observation", x => x.Id);
                    table.CheckConstraint("serving_observation_order", "\"Id\" = 1 AND \"GapStartedAt\" <= \"ObservingSince\" AND \"ObservingSince\" <= \"ObservedUntil\"");
                });

            migrationBuilder.CreateTable(
                name: "policy",
                schema: "serving",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ReplicaCount = table.Column<int>(type: "integer", nullable: false),
                    RetentionSeconds = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_policy", x => x.Id);
                    table.CheckConstraint("serving_policy_bounds", "\"Id\" = 1 AND \"Revision\" > 0 AND \"ReplicaCount\" BETWEEN 1 AND 3 AND \"RetentionSeconds\" BETWEEN 30 AND 3600");
                });

            migrationBuilder.CreateTable(
                name: "scopes",
                schema: "oauth",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Description = table.Column<string>(type: "text", nullable: true),
                    Descriptions = table.Column<string>(type: "text", nullable: true),
                    DisplayName = table.Column<string>(type: "text", nullable: true),
                    DisplayNames = table.Column<string>(type: "text", nullable: true),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Properties = table.Column<string>(type: "text", nullable: true),
                    Resources = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scopes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "search_history",
                schema: "catalog",
                columns: table => new
                {
                    EntryId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Query = table.Column<string>(type: "character varying(16384)", maxLength: 16384, nullable: false),
                    CaseMode = table.Column<int>(type: "integer", nullable: false),
                    ResultType = table.Column<int>(type: "integer", nullable: false),
                    LastSubmittedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CanonicalHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    Scope = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_search_history", x => x.EntryId);
                    table.CheckConstraint("search_history_hash", "octet_length(\"CanonicalHash\") = 32");
                    table.CheckConstraint("search_history_options", "\"CaseMode\" BETWEEN 0 AND 1 AND \"ResultType\" BETWEEN 1 AND 4");
                    table.CheckConstraint("search_history_query", "char_length(\"Query\") BETWEEN 1 AND 16384");
                });

            migrationBuilder.CreateTable(
                name: "setup_sessions",
                schema: "system",
                columns: table => new
                {
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Purpose = table.Column<int>(type: "integer", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    HandOffHash = table.Column<byte[]>(type: "bytea", nullable: true),
                    HandOffExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    TestKind = table.Column<int>(type: "integer", nullable: true),
                    TestConnectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    TestRevision = table.Column<long>(type: "bigint", nullable: true),
                    TestSubject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    TestEmail = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    TestDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    TestAdmitted = table.Column<bool>(type: "boolean", nullable: true),
                    TestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_setup_sessions", x => x.SessionId);
                    table.CheckConstraint("setup_session_bounds", "\"Purpose\" IN (0, 1) AND octet_length(\"TokenHash\") = 32 AND \"ExpiresAt\" > \"CreatedAt\" AND \"Revision\" > 0 AND (\"HandOffHash\" IS NULL) = (\"HandOffExpiresAt\" IS NULL) AND (\"HandOffHash\" IS NULL OR octet_length(\"HandOffHash\") = 32)");
                    table.CheckConstraint("setup_session_test", "(\"TestKind\" IS NULL) = (\"TestConnectionId\" IS NULL) AND (\"TestKind\" IS NULL) = (\"TestRevision\" IS NULL) AND (\"TestKind\" IS NULL) = (\"TestSubject\" IS NULL) AND (\"TestKind\" IS NULL) = (\"TestAdmitted\" IS NULL) AND (\"TestKind\" IS NULL) = (\"TestedAt\" IS NULL) AND (\"TestKind\" IS NULL OR \"TestKind\" IN (0, 1))");
                });

            migrationBuilder.CreateTable(
                name: "shared_storage",
                schema: "system",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Identity = table.Column<Guid>(type: "uuid", nullable: false),
                    Driver = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Endpoint = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    Location = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    Prefix = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ClaimedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ActivatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_shared_storage", x => x.Id);
                    table.CheckConstraint("shared_storage_claim", "\"Id\" = 1 AND \"Identity\" <> '00000000-0000-0000-0000-000000000000'::uuid AND octet_length(\"Location\") BETWEEN 1 AND 4096\nAND ((\"Driver\" = 'Disk' AND \"Endpoint\" IS NULL AND \"Prefix\" = '') OR (\"Driver\" = 'S3' AND \"Endpoint\" IS NOT NULL AND octet_length(\"Endpoint\") BETWEEN 1 AND 2048))\nAND (\"ActivatedAt\" IS NULL OR \"ActivatedAt\" >= \"ClaimedAt\")");
                });

            migrationBuilder.CreateTable(
                name: "storage_orphans",
                schema: "indexing",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    FirstObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_orphans", x => x.Key);
                    table.CheckConstraint("orphan_bytes", "\"Bytes\" >= 0 AND \"LastObservedAt\" >= \"FirstObservedAt\"");
                });

            migrationBuilder.CreateTable(
                name: "tenants",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Slug = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    BaseRepositoryRole = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenants", x => x.TenantId);
                    table.CheckConstraint("tenant_base_repository_role", "\"BaseRepositoryRole\" IN (0, 1)");
                    table.CheckConstraint("tenant_slug_format", "\"Slug\" ~ '^[a-z0-9](?:[a-z0-9-]{0,38}[a-z0-9])$' AND \"Slug\" NOT LIKE '%--%'");
                });

            migrationBuilder.CreateTable(
                name: "upgrade_evaluations",
                schema: "intelligence",
                columns: table => new
                {
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Version = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    ActiveGroups = table.Column<long[]>(type: "bigint[]", nullable: false),
                    EvaluatedRevision = table.Column<long>(type: "bigint", nullable: false),
                    MatcherVersion = table.Column<int>(type: "integer", nullable: false),
                    EvaluatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_upgrade_evaluations", x => new { x.Ecosystem, x.CanonicalName, x.Version });
                    table.CheckConstraint("upgrade_evaluation_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"EvaluatedRevision\" >= 0 AND \"MatcherVersion\" > 0");
                });

            migrationBuilder.CreateTable(
                name: "vulnerability_finding_transitions",
                schema: "intelligence",
                columns: table => new
                {
                    TransitionId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    FindingId = table.Column<long>(type: "bigint", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Cause = table.Column<short>(type: "smallint", nullable: false),
                    FromState = table.Column<short>(type: "smallint", nullable: true),
                    ToState = table.Column<short>(type: "smallint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vulnerability_finding_transitions", x => x.TransitionId);
                    table.CheckConstraint("vulnerability_finding_transition_values", "\"Cause\" BETWEEN 0 AND 13 AND (\"FromState\" IS NULL OR \"FromState\" BETWEEN 0 AND 3) AND (\"ToState\" IS NULL OR \"ToState\" BETWEEN 0 AND 3) AND (\"FromState\" IS NOT NULL OR \"ToState\" IS NOT NULL) AND \"FromState\" IS DISTINCT FROM \"ToState\"");
                });

            migrationBuilder.CreateTable(
                name: "external_identities",
                schema: "identity",
                columns: table => new
                {
                    Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    SubjectMapping = table.Column<int>(type: "integer", nullable: false),
                    Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    VerifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_external_identities", x => new { x.Issuer, x.SubjectMapping, x.Subject });
                    table.CheckConstraint("external_identity_bounded", "octet_length(\"Issuer\") BETWEEN 1 AND 512 AND octet_length(\"Subject\") BETWEEN 1 AND 512");
                    table.ForeignKey(
                        name: "FK_external_identities_actors_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "identity",
                        principalTable: "actors",
                        principalColumn: "ActorId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "search_history_preferences",
                schema: "catalog",
                columns: table => new
                {
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    KeepSearchHistory = table.Column<bool>(type: "boolean", nullable: false),
                    SearchHistoryClearedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_search_history_preferences", x => x.ActorId);
                    table.ForeignKey(
                        name: "FK_search_history_preferences_actors_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "identity",
                        principalTable: "actors",
                        principalColumn: "ActorId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "advisory_feed_entries",
                schema: "intelligence",
                columns: table => new
                {
                    Feed = table.Column<string>(type: "character varying(64)", nullable: false),
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ModifiedNanos = table.Column<long>(type: "bigint", nullable: false),
                    Outcome = table.Column<short>(type: "smallint", nullable: false),
                    Code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ParserVersion = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_feed_entries", x => new { x.Feed, x.OsvId });
                    table.CheckConstraint("advisory_feed_entry_values", "\"Outcome\" BETWEEN 0 AND 2 AND (\"Code\" IS NULL) = (\"Outcome\" = 0)");
                    table.ForeignKey(
                        name: "FK_advisory_feed_entries_advisory_feeds_Feed",
                        column: x => x.Feed,
                        principalSchema: "intelligence",
                        principalTable: "advisory_feeds",
                        principalColumn: "Feed",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "advisory_group_members",
                schema: "intelligence",
                columns: table => new
                {
                    Token = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    GroupId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_group_members", x => x.Token);
                    table.ForeignKey(
                        name: "FK_advisory_group_members_advisory_groups_GroupId",
                        column: x => x.GroupId,
                        principalSchema: "intelligence",
                        principalTable: "advisory_groups",
                        principalColumn: "GroupId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "advisory_affected",
                schema: "intelligence",
                columns: table => new
                {
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AffectedOrdinal = table.Column<int>(type: "integer", nullable: false),
                    OsvEcosystem = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    EcosystemSuffix = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Ecosystem = table.Column<int>(type: "integer", nullable: true),
                    Name = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    CanonicalName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    Purl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    Versions = table.Column<string[]>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_affected", x => new { x.OsvId, x.AffectedOrdinal });
                    table.CheckConstraint("advisory_affected_values", "\"AffectedOrdinal\" >= 0 AND (\"Ecosystem\" IS NULL OR \"Ecosystem\" BETWEEN 0 AND 18) AND (\"OsvEcosystem\" IS NULL) = (\"Name\" IS NULL) AND (\"CanonicalName\" IS NULL) = (\"Ecosystem\" IS NULL) AND (\"Ecosystem\" IS NULL OR \"Name\" IS NOT NULL) AND (\"EcosystemSuffix\" IS NULL OR \"OsvEcosystem\" IS NOT NULL) AND (\"Purl\" IS NULL OR \"Name\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_advisory_affected_advisory_records_OsvId",
                        column: x => x.OsvId,
                        principalSchema: "intelligence",
                        principalTable: "advisory_records",
                        principalColumn: "OsvId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "advisory_cwes",
                schema: "intelligence",
                columns: table => new
                {
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CweId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_cwes", x => new { x.OsvId, x.CweId });
                    table.CheckConstraint("advisory_cwe_id", "\"CweId\" ~ '^CWE-[0-9]+$'");
                    table.ForeignKey(
                        name: "FK_advisory_cwes_advisory_records_OsvId",
                        column: x => x.OsvId,
                        principalSchema: "intelligence",
                        principalTable: "advisory_records",
                        principalColumn: "OsvId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "advisory_record_links",
                schema: "intelligence",
                columns: table => new
                {
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    Target = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_record_links", x => new { x.OsvId, x.Kind, x.Target });
                    table.CheckConstraint("advisory_record_link_kind", "\"Kind\" BETWEEN 0 AND 2");
                    table.ForeignKey(
                        name: "FK_advisory_record_links_advisory_records_OsvId",
                        column: x => x.OsvId,
                        principalSchema: "intelligence",
                        principalTable: "advisory_records",
                        principalColumn: "OsvId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "advisory_references",
                schema: "intelligence",
                columns: table => new
                {
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ReferenceOrdinal = table.Column<int>(type: "integer", nullable: false),
                    Type = table.Column<short>(type: "smallint", nullable: false),
                    Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_references", x => new { x.OsvId, x.ReferenceOrdinal });
                    table.CheckConstraint("advisory_reference_values", "\"ReferenceOrdinal\" >= 0 AND \"Type\" BETWEEN 0 AND 11");
                    table.ForeignKey(
                        name: "FK_advisory_references_advisory_records_OsvId",
                        column: x => x.OsvId,
                        principalSchema: "intelligence",
                        principalTable: "advisory_records",
                        principalColumn: "OsvId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "advisory_severities",
                schema: "intelligence",
                columns: table => new
                {
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SeverityOrdinal = table.Column<int>(type: "integer", nullable: false),
                    AffectedOrdinal = table.Column<int>(type: "integer", nullable: true),
                    Type = table.Column<short>(type: "smallint", nullable: false),
                    TypeText = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Score = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Source = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_severities", x => new { x.OsvId, x.SeverityOrdinal });
                    table.CheckConstraint("advisory_severity_values", "\"SeverityOrdinal\" >= 0 AND (\"AffectedOrdinal\" IS NULL OR \"AffectedOrdinal\" >= 0) AND \"Type\" BETWEEN 0 AND 4 AND (\"TypeText\" IS NOT NULL) = (\"Type\" = 4)");
                    table.ForeignKey(
                        name: "FK_advisory_severities_advisory_records_OsvId",
                        column: x => x.OsvId,
                        principalSchema: "intelligence",
                        principalTable: "advisory_records",
                        principalColumn: "OsvId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "authorizations",
                schema: "oauth",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    CreationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Properties = table.Column<string>(type: "text", nullable: true),
                    Scopes = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Subject = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    Type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_authorizations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_authorizations_applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalSchema: "oauth",
                        principalTable: "applications",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "engine_incarnations",
                schema: "serving",
                columns: table => new
                {
                    NodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Incarnation = table.Column<Guid>(type: "uuid", nullable: false),
                    RegistrationHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    RegisteredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_engine_incarnations", x => new { x.NodeId, x.Incarnation });
                    table.CheckConstraint("engine_incarnation_hash", "octet_length(\"RegistrationHash\") = 32 AND \"Incarnation\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.ForeignKey(
                        name: "FK_engine_incarnations_engine_nodes_NodeId",
                        column: x => x.NodeId,
                        principalSchema: "serving",
                        principalTable: "engine_nodes",
                        principalColumn: "NodeId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "event_references",
                schema: "audit",
                columns: table => new
                {
                    AuditEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Label = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_event_references", x => new { x.AuditEventId, x.Role, x.Kind, x.Key });
                    table.CheckConstraint("audit_event_references_values", "\"Key\" <> '' AND \"Role\" BETWEEN 1 AND 11 AND \"Kind\" BETWEEN 1 AND 27");
                    table.ForeignKey(
                        name: "FK_event_references_events_AuditEventId",
                        column: x => x.AuditEventId,
                        principalSchema: "audit",
                        principalTable: "events",
                        principalColumn: "AuditEventId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dependency_directories",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    NextOrdinal = table.Column<int>(type: "integer", nullable: false),
                    SetLength = table.Column<int>(type: "integer", nullable: false),
                    Grouping = table.Column<int>(type: "integer", nullable: false),
                    RebuildRequestedRevision = table.Column<long>(type: "bigint", nullable: false),
                    RebuildConvergedRevision = table.Column<long>(type: "bigint", nullable: false),
                    RebuildClaimedRevision = table.Column<long>(type: "bigint", nullable: true),
                    RebuildGrouping = table.Column<int>(type: "integer", nullable: true),
                    RebuildAfter = table.Column<long>(type: "bigint", nullable: true),
                    RebuildFailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RebuildError = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_directories", x => x.TenantId);
                    table.CheckConstraint("dependency_directory_values", "\"Revision\" >= 0 AND \"NextOrdinal\" >= 0 AND \"SetLength\" > 0 AND \"SetLength\" % 1024 = 0 AND \"SetLength\" >= \"NextOrdinal\" AND \"Grouping\" >= 0 AND \"RebuildConvergedRevision\" >= 0 AND \"RebuildRequestedRevision\" >= \"RebuildConvergedRevision\"");
                    table.ForeignKey(
                        name: "FK_dependency_directories_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "installation",
                schema: "system",
                columns: table => new
                {
                    InstallationId = table.Column<int>(type: "integer", nullable: false),
                    SingleTenant = table.Column<bool>(type: "boolean", nullable: true),
                    DefaultTenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    SetupCompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ConfigurationRevision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_installation", x => x.InstallationId);
                    table.CheckConstraint("installation_setup", "(\"SingleTenant\" IS NULL) = (\"DefaultTenantId\" IS NULL) AND (\"SetupCompletedAt\" IS NULL OR \"DefaultTenantId\" IS NOT NULL)");
                    table.CheckConstraint("single_installation", "\"InstallationId\" = 1 AND \"ConfigurationRevision\" > 0");
                    table.ForeignKey(
                        name: "FK_installation_tenants_DefaultTenantId",
                        column: x => x.DefaultTenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "integration_apps",
                schema: "channels",
                columns: table => new
                {
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_apps", x => x.AppId);
                    table.CheckConstraint("integration_app_state", "\"Provider\" BETWEEN 1 AND 2 AND \"State\" BETWEEN 0 AND 2 AND \"Revision\" > 0 AND char_length(\"Name\") BETWEEN 1 AND 64");
                    table.ForeignKey(
                        name: "FK_integration_apps_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "profiles",
                schema: "ai",
                columns: table => new
                {
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Availability = table.Column<int>(type: "integer", nullable: false),
                    CurrentVersion = table.Column<int>(type: "integer", nullable: false),
                    IsDeleted = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_profiles", x => x.ProfileId);
                    table.UniqueConstraint("AK_profiles_TenantId_ProfileId", x => new { x.TenantId, x.ProfileId });
                    table.CheckConstraint("profile_state", "\"Availability\" BETWEEN 0 AND 1 AND \"CurrentVersion\" > 0 AND \"Revision\" > 0 AND char_length(\"Name\") BETWEEN 1 AND 200");
                    table.ForeignKey(
                        name: "FK_profiles_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "prompt_definitions",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    Text = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Omissions = table.Column<string>(type: "jsonb", nullable: false),
                    Sections = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_prompt_definitions", x => new { x.TenantId, x.Hash });
                    table.CheckConstraint("prompt_definition_hash", "octet_length(\"Hash\") = 32");
                    table.ForeignKey(
                        name: "FK_prompt_definitions_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "recovery_capabilities",
                schema: "system",
                columns: table => new
                {
                    CapabilityId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recovery_capabilities", x => x.CapabilityId);
                    table.CheckConstraint("recovery_capability_bounds", "octet_length(\"TokenHash\") = 32 AND \"ExpiresAt\" > \"CreatedAt\"");
                    table.ForeignKey(
                        name: "FK_recovery_capabilities_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repositories",
                schema: "catalog",
                columns: table => new
                {
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<int>(type: "integer", nullable: false),
                    ForgeOrigin = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ExternalRepositoryId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ExternalGlobalId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CurrentName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    CloneUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    Lifecycle = table.Column<int>(type: "integer", nullable: false),
                    IndexingEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    Archived = table.Column<bool>(type: "boolean", nullable: false),
                    Fork = table.Column<bool>(type: "boolean", nullable: false),
                    Visibility = table.Column<int>(type: "integer", nullable: false),
                    DesiredGeneration = table.Column<long>(type: "bigint", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    LastCheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSeenCommit = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LastCheckFailure = table.Column<int>(type: "integer", nullable: true),
                    LastCheckFailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    GoneSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repositories", x => x.RepositoryId);
                    table.UniqueConstraint("AK_repositories_TenantId_RepositoryId", x => new { x.TenantId, x.RepositoryId });
                    table.CheckConstraint("repository_change_check", "(\"LastSeenCommit\" IS NULL OR \"LastSeenCommit\" ~ '^([0-9a-f]{40}|[0-9a-f]{64})$') AND (\"LastCheckFailure\" IS NULL) = (\"LastCheckFailedAt\" IS NULL) AND (\"LastCheckFailure\" IS NULL OR \"LastCheckFailure\" BETWEEN 0 AND 6)");
                    table.CheckConstraint("repository_global_id", "\"ExternalGlobalId\" IS NULL OR octet_length(\"ExternalGlobalId\") BETWEEN 1 AND 256");
                    table.CheckConstraint("repository_identity", "\"RepositoryId\" > 0 AND \"Provider\" BETWEEN 0 AND 6 AND octet_length(\"ForgeOrigin\") BETWEEN 1 AND 512 AND octet_length(\"ExternalRepositoryId\") BETWEEN 1 AND 256");
                    table.CheckConstraint("repository_state", "\"Lifecycle\" BETWEEN 0 AND 2 AND \"Visibility\" BETWEEN 0 AND 1 AND \"DesiredGeneration\" >= 0 AND \"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_repositories_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "revoked_credentials",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CredentialReference = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_revoked_credentials", x => new { x.TenantId, x.CredentialReference });
                    table.CheckConstraint("revoked_credential_revision", "\"Revision\" >= 0");
                    table.ForeignKey(
                        name: "FK_revoked_credentials_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "security_workspaces",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_workspaces", x => x.TenantId);
                    table.CheckConstraint("security_workspace_values", "\"Version\" >= 0");
                    table.ForeignKey(
                        name: "FK_security_workspaces_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sign_in_connections",
                schema: "identity",
                columns: table => new
                {
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ManagedKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    WorkingRevision = table.Column<long>(type: "bigint", nullable: true),
                    CandidateRevision = table.Column<long>(type: "bigint", nullable: true),
                    LastConfigurationRevision = table.Column<long>(type: "bigint", nullable: false),
                    IdentityRevision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TestRevision = table.Column<long>(type: "bigint", nullable: true),
                    TestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    TesterActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    TestSubject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    TestEmail = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    TestDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    TestActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    TestAdmitted = table.Column<bool>(type: "boolean", nullable: false),
                    TestKeepsAdministrator = table.Column<bool>(type: "boolean", nullable: false),
                    TestGroupIds = table.Column<Guid[]>(type: "uuid[]", nullable: true),
                    TestUnmappedGroupValues = table.Column<string[]>(type: "text[]", nullable: true),
                    TestGroupsError = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sign_in_connections", x => x.ConnectionId);
                    table.UniqueConstraint("AK_sign_in_connections_TenantId_ConnectionId", x => new { x.TenantId, x.ConnectionId });
                    table.CheckConstraint("sign_in_connection_revisions", "\"Revision\" > 0 AND \"IdentityRevision\" > 0 AND \"LastConfigurationRevision\" > 0");
                    table.CheckConstraint("sign_in_connection_state", "\"State\" IN (0, 1, 2, 3, 4) AND (\"State\" = 4 OR (\"State\" IN (0, 1)) = (\"WorkingRevision\" IS NULL)) AND (\"State\" NOT IN (0, 1) OR \"CandidateRevision\" IS NOT NULL) AND (\"State\" <> 4 OR \"WorkingRevision\" IS NULL AND \"CandidateRevision\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_sign_in_connections_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sign_in_envelopes",
                schema: "secrets",
                columns: table => new
                {
                    SecretId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Purpose = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    KeyId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Nonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    Tag = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sign_in_envelopes", x => x.SecretId);
                    table.UniqueConstraint("AK_sign_in_envelopes_TenantId_SecretId", x => new { x.TenantId, x.SecretId });
                    table.CheckConstraint("sign_in_secret_crypto", "octet_length(\"Nonce\") = 12 AND octet_length(\"Tag\") = 16");
                    table.ForeignKey(
                        name: "FK_sign_in_envelopes_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_access",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_access", x => x.TenantId);
                    table.CheckConstraint("tenant_access_revision_positive", "\"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_tenant_access_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_catalogue",
                schema: "catalog",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_catalogue", x => x.TenantId);
                    table.CheckConstraint("tenant_catalogue_revision", "\"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_tenant_catalogue_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_client_policies",
                schema: "oauth",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ApiAccess = table.Column<int>(type: "integer", nullable: false),
                    McpAccess = table.Column<int>(type: "integer", nullable: false),
                    McpClients = table.Column<int>(type: "integer", nullable: false),
                    SelectedMcpClients = table.Column<string[]>(type: "text[]", nullable: false),
                    PersonalApiKeys = table.Column<int>(type: "integer", nullable: false),
                    PersonalApiKeyMaxLifetimeSeconds = table.Column<int>(type: "integer", nullable: true),
                    ServiceApiKeyMaxLifetimeSeconds = table.Column<int>(type: "integer", nullable: true),
                    MaxAuthenticationAgeSeconds = table.Column<int>(type: "integer", nullable: true),
                    ConnectionLifetimeSeconds = table.Column<int>(type: "integer", nullable: true),
                    InactivityExpirySeconds = table.Column<int>(type: "integer", nullable: true),
                    RequiredAuthenticationContextClass = table.Column<string>(type: "text", nullable: true),
                    RequiredAuthenticationMethod = table.Column<string>(type: "text", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_client_policies", x => x.TenantId);
                    table.CheckConstraint("tenant_channel_access", "\"ApiAccess\" IN (0, 1, 2) AND \"McpAccess\" IN (0, 1, 2)");
                    table.CheckConstraint("tenant_client_policy_revision_positive", "\"Revision\" > 0");
                    table.CheckConstraint("tenant_mcp_clients", "\"McpClients\" IN (0, 1) AND (\"McpClients\" = 1 OR cardinality(\"SelectedMcpClients\") = 0)");
                    table.CheckConstraint("tenant_personal_api_key_lifetime", "\"PersonalApiKeyMaxLifetimeSeconds\" IS NULL OR \"PersonalApiKeyMaxLifetimeSeconds\" BETWEEN 1 AND 315360000");
                    table.CheckConstraint("tenant_personal_api_key_policy", "\"PersonalApiKeys\" IN (0, 1, 2)");
                    table.CheckConstraint("tenant_service_api_key_lifetime", "\"ServiceApiKeyMaxLifetimeSeconds\" IS NULL OR \"ServiceApiKeyMaxLifetimeSeconds\" BETWEEN 1 AND 315360000");
                    table.ForeignKey(
                        name: "FK_tenant_client_policies_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_envelopes",
                schema: "secrets",
                columns: table => new
                {
                    SecretId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Purpose = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    KeyId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Nonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    Tag = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_envelopes", x => x.SecretId);
                    table.UniqueConstraint("AK_tenant_envelopes_TenantId_SecretId", x => new { x.TenantId, x.SecretId });
                    table.CheckConstraint("tenant_secret_crypto", "octet_length(\"Nonce\") = 12 AND octet_length(\"Tag\") = 16");
                    table.ForeignKey(
                        name: "FK_tenant_envelopes_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_monthly_spend",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Month = table.Column<DateOnly>(type: "date", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_monthly_spend", x => new { x.TenantId, x.Month });
                    table.CheckConstraint("tenant_monthly_spend_value", "\"Amount\" >= 0 AND extract(day FROM \"Month\") = 1");
                    table.ForeignKey(
                        name: "FK_tenant_monthly_spend_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_network_policies",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    AllowedNetworks = table.Column<IPNetwork[]>(type: "cidr[]", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_network_policies", x => x.TenantId);
                    table.CheckConstraint("tenant_network_policy_networks", "cardinality(\"AllowedNetworks\") BETWEEN 1 AND 256");
                    table.CheckConstraint("tenant_network_policy_revision_positive", "\"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_tenant_network_policies_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_routing",
                schema: "serving",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_routing", x => x.TenantId);
                    table.CheckConstraint("tenant_routing_revision", "\"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_tenant_routing_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_settings",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    SearchDiagnostics = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    ShowNetworkAddresses = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    MaskCredentials = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_settings", x => x.TenantId);
                    table.CheckConstraint("tenant_settings_revision_nonnegative", "\"Revision\" >= 0");
                    table.CheckConstraint("tenant_settings_search_diagnostics", "\"SearchDiagnostics\" IN (0, 1, 2)");
                    table.ForeignKey(
                        name: "FK_tenant_settings_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_slugs",
                schema: "identity",
                columns: table => new
                {
                    Slug = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_slugs", x => x.Slug);
                    table.CheckConstraint("tenant_slug_alias_format", "\"Slug\" ~ '^[a-z0-9](?:[a-z0-9-]{0,38}[a-z0-9])$' AND \"Slug\" NOT LIKE '%--%'");
                    table.ForeignKey(
                        name: "FK_tenant_slugs_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tool_definitions",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    ParametersSchema = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tool_definitions", x => new { x.TenantId, x.Hash });
                    table.CheckConstraint("tool_definition_identity", "octet_length(\"Hash\") = 32 AND \"Kind\" BETWEEN 0 AND 1 AND char_length(\"Name\") BETWEEN 1 AND 64");
                    table.ForeignKey(
                        name: "FK_tool_definitions_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "verification_envelopes",
                schema: "secrets",
                columns: table => new
                {
                    SecretId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Purpose = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    KeyId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Nonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    Tag = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_verification_envelopes", x => x.SecretId);
                    table.UniqueConstraint("AK_verification_envelopes_TenantId_SecretId", x => new { x.TenantId, x.SecretId });
                    table.CheckConstraint("verification_secret_crypto", "octet_length(\"Nonce\") = 12 AND octet_length(\"Tag\") = 16");
                    table.ForeignKey(
                        name: "FK_verification_envelopes_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vulnerability_checkpoints",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    AdvisoryRevision = table.Column<long>(type: "bigint", nullable: false),
                    MatcherVersion = table.Column<int>(type: "integer", nullable: false),
                    PassRevision = table.Column<long>(type: "bigint", nullable: true),
                    PassAfterRepositoryId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vulnerability_checkpoints", x => x.TenantId);
                    table.CheckConstraint("vulnerability_checkpoint_values", "\"AdvisoryRevision\" >= 0 AND \"MatcherVersion\" > 0 AND (\"PassRevision\" IS NULL) = (\"PassAfterRepositoryId\" IS NULL) AND (\"PassRevision\" IS NULL OR \"PassRevision\" > \"AdvisoryRevision\") AND (\"PassAfterRepositoryId\" IS NULL OR \"PassAfterRepositoryId\" >= 0)");
                    table.ForeignKey(
                        name: "FK_vulnerability_checkpoints_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "upgrade_candidates",
                schema: "intelligence",
                columns: table => new
                {
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Version = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    Candidate = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    SourceGroups = table.Column<long[]>(type: "bigint[]", nullable: false),
                    AffectingGroups = table.Column<long[]>(type: "bigint[]", nullable: false),
                    UncertainGroups = table.Column<long[]>(type: "bigint[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_upgrade_candidates", x => new { x.Ecosystem, x.CanonicalName, x.Version, x.Ordinal });
                    table.CheckConstraint("upgrade_candidate_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Ordinal\" >= 0 AND cardinality(\"SourceGroups\") > 0");
                    table.ForeignKey(
                        name: "FK_upgrade_candidates_upgrade_evaluations_Ecosystem_CanonicalN~",
                        columns: x => new { x.Ecosystem, x.CanonicalName, x.Version },
                        principalSchema: "intelligence",
                        principalTable: "upgrade_evaluations",
                        principalColumns: new[] { "Ecosystem", "CanonicalName", "Version" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "advisory_ranges",
                schema: "intelligence",
                columns: table => new
                {
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AffectedOrdinal = table.Column<int>(type: "integer", nullable: false),
                    RangeOrdinal = table.Column<int>(type: "integer", nullable: false),
                    Type = table.Column<short>(type: "smallint", nullable: false),
                    Repo = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_ranges", x => new { x.OsvId, x.AffectedOrdinal, x.RangeOrdinal });
                    table.CheckConstraint("advisory_range_values", "\"RangeOrdinal\" >= 0 AND \"Type\" BETWEEN 0 AND 2 AND (\"Repo\" IS NOT NULL) = (\"Type\" = 2)");
                    table.ForeignKey(
                        name: "FK_advisory_ranges_advisory_affected_OsvId_AffectedOrdinal",
                        columns: x => new { x.OsvId, x.AffectedOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "advisory_affected",
                        principalColumns: new[] { "OsvId", "AffectedOrdinal" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "tokens",
                schema: "oauth",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicationId = table.Column<Guid>(type: "uuid", nullable: true),
                    AuthorizationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    CreationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpirationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Payload = table.Column<string>(type: "text", nullable: true),
                    Properties = table.Column<string>(type: "text", nullable: true),
                    RedemptionDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReferenceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Subject = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    Type = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tokens", x => x.Id);
                    table.ForeignKey(
                        name: "FK_tokens_applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalSchema: "oauth",
                        principalTable: "applications",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_tokens_authorizations_AuthorizationId",
                        column: x => x.AuthorizationId,
                        principalSchema: "oauth",
                        principalTable: "authorizations",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "node_manifests",
                schema: "serving",
                columns: table => new
                {
                    NodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ReadinessIncarnation = table.Column<Guid>(type: "uuid", nullable: true),
                    ReadinessRevision = table.Column<long>(type: "bigint", nullable: true),
                    LastReadinessAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReadinessGeneration = table.Column<long>(type: "bigint", nullable: false),
                    RefusedRevision = table.Column<long>(type: "bigint", nullable: true),
                    RefusalCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RefusalMessage = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RefusedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_node_manifests", x => x.NodeId);
                    table.CheckConstraint("node_manifest_readiness", "(\"ReadinessIncarnation\" IS NULL AND \"ReadinessRevision\" IS NULL AND \"LastReadinessAt\" IS NULL) OR (\"ReadinessIncarnation\" IS NOT NULL AND \"ReadinessRevision\" IS NOT NULL AND \"LastReadinessAt\" IS NOT NULL AND \"ReadinessRevision\" > 0 AND \"ReadinessRevision\" <= \"Revision\")");
                    table.CheckConstraint("node_manifest_refusal", "(\"RefusedRevision\" IS NULL AND \"RefusalCode\" IS NULL AND \"RefusalMessage\" IS NULL AND \"RefusedAt\" IS NULL) OR (\"RefusedRevision\" > 0 AND \"RefusedRevision\" <= \"Revision\" AND \"RefusalCode\" IS NOT NULL AND \"RefusalMessage\" IS NOT NULL AND \"RefusedAt\" IS NOT NULL)");
                    table.CheckConstraint("node_manifest_revisions", "\"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_node_manifests_engine_incarnations_NodeId_ReadinessIncarnat~",
                        columns: x => new { x.NodeId, x.ReadinessIncarnation },
                        principalSchema: "serving",
                        principalTable: "engine_incarnations",
                        principalColumns: new[] { "NodeId", "Incarnation" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_node_manifests_engine_nodes_NodeId",
                        column: x => x.NodeId,
                        principalSchema: "serving",
                        principalTable: "engine_nodes",
                        principalColumn: "NodeId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dependency_workspace_packages",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                    Members = table.Column<int[]>(type: "integer[]", nullable: true),
                    MemberBits = table.Column<BitArray>(type: "bit varying", nullable: true),
                    Repositories = table.Column<int>(type: "integer", nullable: false),
                    Versions = table.Column<int>(type: "integer", nullable: false),
                    Newest = table.Column<string[]>(type: "character varying(1024)[]", nullable: false),
                    Open = table.Column<int>(type: "integer", nullable: false),
                    Uncertain = table.Column<int>(type: "integer", nullable: false),
                    RankCounts = table.Column<int[]>(type: "integer[]", nullable: false),
                    MaxRank = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_workspace_packages", x => new { x.TenantId, x.Ecosystem, x.CanonicalName });
                    table.CheckConstraint("dependency_workspace_package_set", "CASE WHEN \"Repositories\" = 0 THEN \"Members\" IS NULL AND \"MemberBits\" IS NULL ELSE \"Repositories\" > 0 AND (\"Members\" IS NULL) <> (\"MemberBits\" IS NULL) AND \"Repositories\" = COALESCE(cardinality(\"Members\"), bit_count(\"MemberBits\")::integer) END");
                    table.CheckConstraint("dependency_workspace_package_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Versions\" >= 0 AND \"Open\" >= 0 AND \"Uncertain\" >= 0 AND cardinality(\"Newest\") <= 3 AND cardinality(\"RankCounts\") = 6 AND \"MaxRank\" BETWEEN -1 AND 5");
                    table.ForeignKey(
                        name: "FK_dependency_workspace_packages_dependency_directories_Tenant~",
                        column: x => x.TenantId,
                        principalSchema: "intelligence",
                        principalTable: "dependency_directories",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "integration_app_checks",
                schema: "channels",
                columns: table => new
                {
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    CredentialId = table.Column<Guid>(type: "uuid", nullable: false),
                    SucceededAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FailureCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_app_checks", x => x.AppId);
                    table.CheckConstraint("integration_app_check_outcome", "(\"SucceededAt\" IS NOT NULL OR \"FailedAt\" IS NOT NULL) AND (\"FailedAt\" IS NULL) = (\"FailureCode\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_integration_app_checks_integration_apps_AppId",
                        column: x => x.AppId,
                        principalSchema: "channels",
                        principalTable: "integration_apps",
                        principalColumn: "AppId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "tenant_settings",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    DefaultProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    TenantMonthlyLimit = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: true),
                    ActorMonthlyLimit = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: true),
                    Instructions = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    ApiAgentEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    ApiAgentProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    McpAgentEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    McpAgentProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    OwnRunTraces = table.Column<int>(type: "integer", nullable: false, defaultValue: 11),
                    EveryRunTraces = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ai_tenant_settings", x => x.TenantId);
                    table.CheckConstraint("ai_tenant_settings_agent_traces", "\"OwnRunTraces\" BETWEEN 0 AND 15 AND (\"OwnRunTraces\" = 0 OR \"OwnRunTraces\" & 1 = 1) AND \"EveryRunTraces\" IN (0, 1, 3, 9, 11)");
                    table.CheckConstraint("ai_tenant_settings_client_agents", "(NOT \"ApiAgentEnabled\" OR \"ApiAgentProfileId\" IS NOT NULL) AND (NOT \"McpAgentEnabled\" OR \"McpAgentProfileId\" IS NOT NULL)");
                    table.CheckConstraint("ai_tenant_settings_instructions", "\"Instructions\" IS NULL OR char_length(\"Instructions\") BETWEEN 1 AND 4000");
                    table.CheckConstraint("ai_tenant_settings_limits", "\"Revision\" >= 0 AND (\"TenantMonthlyLimit\" IS NULL OR \"TenantMonthlyLimit\" >= 0) AND (\"ActorMonthlyLimit\" IS NULL OR \"ActorMonthlyLimit\" >= 0)");
                    table.ForeignKey(
                        name: "FK_tenant_settings_profiles_TenantId_ApiAgentProfileId",
                        columns: x => new { x.TenantId, x.ApiAgentProfileId },
                        principalSchema: "ai",
                        principalTable: "profiles",
                        principalColumns: new[] { "TenantId", "ProfileId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tenant_settings_profiles_TenantId_DefaultProfileId",
                        columns: x => new { x.TenantId, x.DefaultProfileId },
                        principalSchema: "ai",
                        principalTable: "profiles",
                        principalColumns: new[] { "TenantId", "ProfileId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tenant_settings_profiles_TenantId_McpAgentProfileId",
                        columns: x => new { x.TenantId, x.McpAgentProfileId },
                        principalSchema: "ai",
                        principalTable: "profiles",
                        principalColumns: new[] { "TenantId", "ProfileId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tenant_settings_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dependency_directory_repositories",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    IncludedBuildId = table.Column<Guid>(type: "uuid", nullable: true),
                    FindingsIncludedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_directory_repositories", x => new { x.TenantId, x.RepositoryId });
                    table.CheckConstraint("dependency_directory_repository_values", "\"Ordinal\" >= 0");
                    table.ForeignKey(
                        name: "FK_dependency_directory_repositories_dependency_directories_Te~",
                        column: x => x.TenantId,
                        principalSchema: "intelligence",
                        principalTable: "dependency_directories",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_dependency_directory_repositories_repositories_TenantId_Rep~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "index_configuration",
                schema: "catalog",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    RefSelector = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    SettingsHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Settings = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_index_configuration", x => new { x.TenantId, x.RepositoryId });
                    table.CheckConstraint("index_configuration_state", "\"Revision\" > 0 AND octet_length(\"SettingsHash\") = 32");
                    table.ForeignKey(
                        name: "FK_index_configuration_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repository_cleanup",
                schema: "catalog",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    FenceRevision = table.Column<long>(type: "bigint", nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ArtifactCleanupPending = table.Column<bool>(type: "boolean", nullable: false),
                    ProjectionCleanupPending = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repository_cleanup", x => new { x.TenantId, x.RepositoryId });
                    table.CheckConstraint("repository_cleanup_fence", "\"FenceRevision\" > 0");
                    table.ForeignKey(
                        name: "FK_repository_cleanup_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repository_reconciliation",
                schema: "serving",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    EvaluatedPolicyRevision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    LastEvaluatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    DesiredReplicaCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    ServingReadyReplicaCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    TargetReadyReplicaCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    EligibleNodeCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    WaitingReason = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    RetryAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    AttemptedGeneration = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    CancelRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ClaimedRevision = table.Column<long>(type: "bigint", nullable: true),
                    ConvergedGeneration = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    ConvergedRevision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndedCompletionId = table.Column<Guid>(type: "uuid", nullable: true),
                    EndedDigest = table.Column<byte[]>(type: "bytea", nullable: true),
                    ExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Failures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    FirstRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LeaseEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LeaseOwner = table.Column<Guid>(type: "uuid", nullable: true),
                    NotBefore = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RequestedRevision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    SettleFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    SettleRetryAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SettledEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    Takeovers = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repository_reconciliation", x => new { x.TenantId, x.RepositoryId });
                    table.CheckConstraint("reconciliation_outcome", "\"EvaluatedPolicyRevision\" >= 0 AND \"Outcome\" BETWEEN 0 AND 7");
                    table.CheckConstraint("reconciliation_replicas", "\"DesiredReplicaCount\" BETWEEN 1 AND 3 AND \"ServingReadyReplicaCount\" >= 0 AND \"TargetReadyReplicaCount\" >= 0 AND \"EligibleNodeCount\" >= 0 AND \"WaitingReason\" BETWEEN 0 AND 6");
                    table.ForeignKey(
                        name: "FK_repository_reconciliation_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vulnerability_coverage",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vulnerability_coverage", x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.Kind });
                    table.CheckConstraint("vulnerability_coverage_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Kind\" BETWEEN 0 AND 19 AND \"Count\" > 0");
                    table.ForeignKey(
                        name: "FK_vulnerability_coverage_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vulnerability_findings",
                schema: "intelligence",
                columns: table => new
                {
                    FindingId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    PackageName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    ManifestPath = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    Origin = table.Column<short>(type: "smallint", nullable: false),
                    Subject = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    IdentityHash = table.Column<Guid>(type: "uuid", nullable: false, computedColumnSql: "md5(length(\"CanonicalName\")::text || ':' || \"CanonicalName\" || length(\"ManifestPath\")::text || ':' || \"ManifestPath\" || \"Subject\")::uuid", stored: true),
                    Detection = table.Column<short>(type: "smallint", nullable: false),
                    UncertainReason = table.Column<short>(type: "smallint", nullable: true),
                    MatchKind = table.Column<short>(type: "smallint", nullable: false),
                    Resolution = table.Column<short>(type: "smallint", nullable: true),
                    ResolvedBuildId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResolvedAdvisoryRevision = table.Column<long>(type: "bigint", nullable: true),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FirstDetectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FirstDetectedBuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSeenBuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    Severity = table.Column<short>(type: "smallint", nullable: false),
                    SeverityRank = table.Column<short>(type: "smallint", nullable: false, computedColumnSql: "CASE \"Severity\" WHEN 4 THEN 5 WHEN 3 THEN 4 WHEN 2 THEN 3 WHEN 1 THEN 2 WHEN 0 THEN 1 ELSE 0 END", stored: true),
                    SeverityOsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    IsDirect = table.Column<bool>(type: "boolean", nullable: true),
                    InstanceCount = table.Column<int>(type: "integer", nullable: false),
                    DismissalReason = table.Column<short>(type: "smallint", nullable: true),
                    DismissalComment = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    DismissedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    DismissedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vulnerability_findings", x => x.FindingId);
                    table.CheckConstraint("vulnerability_finding_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Origin\" BETWEEN 0 AND 3 AND \"Detection\" BETWEEN 0 AND 2 AND \"MatchKind\" BETWEEN 0 AND 5 AND (\"UncertainReason\" IS NULL OR \"UncertainReason\" BETWEEN 0 AND 4) AND (\"Resolution\" IS NULL OR \"Resolution\" BETWEEN 0 AND 3) AND (\"DismissalReason\" IS NULL OR \"DismissalReason\" BETWEEN 0 AND 2) AND \"Severity\" BETWEEN 0 AND 6 AND (\"Detection\" = 1) = (\"UncertainReason\" IS NOT NULL) AND (\"Detection\" = 2) = (\"Resolution\" IS NOT NULL) AND (\"Detection\" = 2) = (\"ResolvedAt\" IS NOT NULL) AND (\"ResolvedBuildId\" IS NOT NULL) = (\"Resolution\" IS NOT NULL AND \"Resolution\" IN (0, 3)) AND (\"ResolvedAdvisoryRevision\" IS NOT NULL) = (\"Resolution\" IS NOT NULL AND \"Resolution\" NOT IN (0, 3)) AND (\"DismissalReason\" IS NULL) = (\"DismissedBy\" IS NULL) AND (\"DismissalReason\" IS NULL) = (\"DismissedAt\" IS NULL) AND (\"DismissalComment\" IS NULL OR \"DismissalReason\" IS NOT NULL) AND (\"DismissalReason\" IS NULL OR \"Detection\" <> 2) AND \"InstanceCount\" >= 0 AND \"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_vulnerability_findings_advisory_groups_GroupId",
                        column: x => x.GroupId,
                        principalSchema: "intelligence",
                        principalTable: "advisory_groups",
                        principalColumn: "GroupId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_vulnerability_findings_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vulnerability_package_keys",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vulnerability_package_keys", x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.CanonicalName });
                    table.CheckConstraint("vulnerability_package_key_values", "\"Ecosystem\" BETWEEN 0 AND 18");
                    table.ForeignKey(
                        name: "FK_vulnerability_package_keys_repositories_TenantId_Repository~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vulnerability_projections",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    EvaluatedBuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    EvaluatedDependencyVersionAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EvaluatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    MatcherVersion = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vulnerability_projections", x => new { x.TenantId, x.RepositoryId });
                    table.CheckConstraint("vulnerability_projection_values", "\"MatcherVersion\" > 0");
                    table.ForeignKey(
                        name: "FK_vulnerability_projections_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vulnerability_range_overlaps",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    IdentityHash = table.Column<Guid>(type: "uuid", nullable: false, computedColumnSql: "md5(length(\"CanonicalName\")::text || ':' || \"CanonicalName\" || length(\"ManifestPath\")::text || ':' || \"ManifestPath\" || \"Subject\")::uuid", stored: true),
                    CanonicalName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    ManifestPath = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    Subject = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vulnerability_range_overlaps", x => new { x.TenantId, x.RepositoryId, x.GroupId, x.Ecosystem, x.IdentityHash });
                    table.CheckConstraint("vulnerability_range_overlap_values", "\"Ecosystem\" BETWEEN 0 AND 18");
                    table.ForeignKey(
                        name: "FK_vulnerability_range_overlaps_repositories_TenantId_Reposito~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "security_repositories",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    FindingsChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_repositories", x => new { x.TenantId, x.RepositoryId });
                    table.ForeignKey(
                        name: "FK_security_repositories_security_workspaces_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "intelligence",
                        principalTable: "security_workspaces",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "security_workspace_keys",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false, collation: "C"),
                    Subject = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false, collation: "C"),
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    Repositories = table.Column<int>(type: "integer", nullable: false),
                    Open = table.Column<int>(type: "integer", nullable: false),
                    Uncertain = table.Column<int>(type: "integer", nullable: false),
                    OpenRanks = table.Column<int[]>(type: "integer[]", nullable: false),
                    ConcreteRanks = table.Column<int[]>(type: "integer[]", nullable: false),
                    Concrete = table.Column<int>(type: "integer", nullable: false),
                    Installed = table.Column<int>(type: "integer", nullable: false),
                    MaxRank = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_workspace_keys", x => new { x.TenantId, x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId });
                    table.CheckConstraint("security_workspace_key_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Repositories\" >= 0 AND \"Open\" >= 0 AND \"Uncertain\" >= 0 AND \"Open\" + \"Uncertain\" > 0 AND \"Concrete\" BETWEEN 0 AND \"Open\" AND \"Installed\" BETWEEN 0 AND \"Concrete\" AND cardinality(\"OpenRanks\") = 6 AND cardinality(\"ConcreteRanks\") = 6 AND \"MaxRank\" BETWEEN -1 AND 5");
                    table.ForeignKey(
                        name: "FK_security_workspace_keys_security_workspaces_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "intelligence",
                        principalTable: "security_workspaces",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "security_workspace_versions",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false, collation: "C"),
                    Subject = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false, collation: "C"),
                    ConcreteRanks = table.Column<int[]>(type: "integer[]", nullable: false),
                    ConcreteOpen = table.Column<int>(type: "integer", nullable: false),
                    ConcreteMaxRank = table.Column<short>(type: "smallint", nullable: false),
                    Installed = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_workspace_versions", x => new { x.TenantId, x.Ecosystem, x.CanonicalName, x.Subject });
                    table.CheckConstraint("security_workspace_version_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"ConcreteOpen\" > 0 AND \"Installed\" BETWEEN 0 AND \"ConcreteOpen\" AND cardinality(\"ConcreteRanks\") = 6 AND \"ConcreteMaxRank\" BETWEEN 0 AND 5");
                    table.ForeignKey(
                        name: "FK_security_workspace_versions_security_workspaces_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "intelligence",
                        principalTable: "security_workspaces",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "scim_directories",
                schema: "identity",
                columns: table => new
                {
                    DirectoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Preset = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    SubjectMapping = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedByActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProvenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ProvenByActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProvenIdentityRevision = table.Column<long>(type: "bigint", nullable: true),
                    ProvenUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProofAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ProofAttemptByActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProofAttemptSubject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ProofAttemptMatched = table.Column<bool>(type: "boolean", nullable: true),
                    DetachedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scim_directories", x => x.DirectoryId);
                    table.UniqueConstraint("AK_scim_directories_TenantId_DirectoryId", x => new { x.TenantId, x.DirectoryId });
                    table.CheckConstraint("scim_directory_issuer_bounded", "octet_length(\"Issuer\") BETWEEN 1 AND 512");
                    table.CheckConstraint("scim_directory_proof", "(\"ProvenAt\" IS NULL) = (\"ProvenIdentityRevision\" IS NULL) AND (\"ProvenAt\" IS NULL) = (\"ProvenByActorId\" IS NULL) AND (\"ProvenAt\" IS NULL) = (\"ProvenUserId\" IS NULL) AND (\"State\" IN (0, 3) OR \"ProvenAt\" IS NOT NULL) AND (\"ProofAttemptAt\" IS NULL) = (\"ProofAttemptByActorId\" IS NULL) AND (\"ProofAttemptAt\" IS NULL) = (\"ProofAttemptSubject\" IS NULL) AND (\"ProofAttemptAt\" IS NULL) = (\"ProofAttemptMatched\" IS NULL)");
                    table.CheckConstraint("scim_directory_state", "\"State\" IN (0, 1, 2, 3) AND (\"State\" = 3) = (\"DetachedAt\" IS NOT NULL) AND \"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_scim_directories_sign_in_connections_TenantId_ConnectionId",
                        columns: x => new { x.TenantId, x.ConnectionId },
                        principalSchema: "identity",
                        principalTable: "sign_in_connections",
                        principalColumns: new[] { "TenantId", "ConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_scim_directories_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sessions",
                schema: "identity",
                columns: table => new
                {
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    IdentityRevision = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorSecurityRevision = table.Column<long>(type: "bigint", nullable: false),
                    CredentialRevision = table.Column<long>(type: "bigint", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpstreamAuthenticatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpstreamAcr = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    UpstreamAmr = table.Column<string[]>(type: "text[]", nullable: false),
                    GroupClaimValues = table.Column<string[]>(type: "text[]", nullable: true),
                    AdmissionClaims = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sessions", x => x.SessionId);
                    table.CheckConstraint("session_times", "\"ExpiresAt\" > \"CreatedAt\" AND \"ActorSecurityRevision\" > 0 AND \"Revision\" > 0 AND \"IdentityRevision\" > 0");
                    table.ForeignKey(
                        name: "FK_sessions_actors_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "identity",
                        principalTable: "actors",
                        principalColumn: "ActorId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_sessions_sign_in_connections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalSchema: "identity",
                        principalTable: "sign_in_connections",
                        principalColumn: "ConnectionId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_sessions_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_sign_in_connections",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Preferred = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_sign_in_connections", x => new { x.TenantId, x.ConnectionId });
                    table.ForeignKey(
                        name: "FK_tenant_sign_in_connections_sign_in_connections_TenantId_Con~",
                        columns: x => new { x.TenantId, x.ConnectionId },
                        principalSchema: "identity",
                        principalTable: "sign_in_connections",
                        principalColumns: new[] { "TenantId", "ConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sign_in_connection_revisions",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ClientId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SecretId = table.Column<Guid>(type: "uuid", nullable: true),
                    InstallationSecretId = table.Column<Guid>(type: "uuid", nullable: true),
                    Scopes = table.Column<string[]>(type: "text[]", nullable: false),
                    Template = table.Column<int>(type: "integer", nullable: false),
                    SubjectMapping = table.Column<int>(type: "integer", nullable: false),
                    EmailClaim = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    DisplayNameClaim = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    GroupsClaim = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    GroupsClaimAbsent = table.Column<int>(type: "integer", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AdmissionConditions = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sign_in_connection_revisions", x => new { x.TenantId, x.ConnectionId, x.Revision });
                    table.CheckConstraint("sign_in_revision_bounded", "\"Revision\" > 0 AND octet_length(\"Issuer\") BETWEEN 1 AND 512 AND octet_length(\"ClientId\") BETWEEN 1 AND 256");
                    table.CheckConstraint("sign_in_revision_groups", "(\"GroupsClaim\" IS NULL) = (\"GroupsClaimAbsent\" IS NULL)");
                    table.CheckConstraint("sign_in_revision_secret", "(\"SecretId\" IS NULL) <> (\"InstallationSecretId\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_sign_in_connection_revisions_installation_envelopes_Install~",
                        column: x => x.InstallationSecretId,
                        principalSchema: "secrets",
                        principalTable: "installation_envelopes",
                        principalColumn: "SecretId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_sign_in_connection_revisions_sign_in_connections_TenantId_C~",
                        columns: x => new { x.TenantId, x.ConnectionId },
                        principalSchema: "identity",
                        principalTable: "sign_in_connections",
                        principalColumns: new[] { "TenantId", "ConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_sign_in_connection_revisions_sign_in_envelopes_TenantId_Sec~",
                        columns: x => new { x.TenantId, x.SecretId },
                        principalSchema: "secrets",
                        principalTable: "sign_in_envelopes",
                        principalColumns: new[] { "TenantId", "SecretId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "credential_fingerprint_keys",
                schema: "indexing",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SecretId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_credential_fingerprint_keys", x => x.TenantId);
                    table.ForeignKey(
                        name: "FK_credential_fingerprint_keys_tenant_envelopes_TenantId_Secre~",
                        columns: x => new { x.TenantId, x.SecretId },
                        principalSchema: "secrets",
                        principalTable: "tenant_envelopes",
                        principalColumns: new[] { "TenantId", "SecretId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_credential_fingerprint_keys_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "forge_connections",
                schema: "catalog",
                columns: table => new
                {
                    ForgeConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<int>(type: "integer", nullable: false),
                    ForgeOrigin = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CredentialRef = table.Column<Guid>(type: "uuid", nullable: false),
                    CredentialKind = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    LastCheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSucceededAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastErrorCategory = table.Column<int>(type: "integer", nullable: true),
                    LastErrorAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CredentialExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CredentialRotatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    BudgetScope = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: false),
                    RevisionResolution = table.Column<int>(type: "integer", nullable: true),
                    ChangeCheckMinutes = table.Column<int>(type: "integer", nullable: true),
                    DiscoveryMinutes = table.Column<int>(type: "integer", nullable: true),
                    ScheduledCheckAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ScheduledDiscoveryAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastChangeCheckAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SyncNotBefore = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SyncServedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSyncTrigger = table.Column<int>(type: "integer", nullable: true),
                    LastSyncSlice = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_forge_connections", x => x.ForgeConnectionId);
                    table.UniqueConstraint("AK_forge_connections_TenantId_ForgeConnectionId", x => new { x.TenantId, x.ForgeConnectionId });
                    table.CheckConstraint("forge_connection_error", "\"LastErrorCategory\" IS NULL OR (\"LastErrorCategory\" BETWEEN 0 AND 6 AND \"LastErrorAt\" IS NOT NULL)");
                    table.CheckConstraint("forge_connection_state", "\"Provider\" BETWEEN 0 AND 6 AND \"Revision\" > 0 AND octet_length(\"ForgeOrigin\") BETWEEN 1 AND 512 AND \"CredentialKind\" BETWEEN 0 AND 5");
                    table.CheckConstraint("forge_connection_sync", "octet_length(\"BudgetScope\") BETWEEN 1 AND 600 AND (\"ChangeCheckMinutes\" IS NULL OR \"ChangeCheckMinutes\" IN (15, 60, 360, 1440)) AND (\"DiscoveryMinutes\" IS NULL OR \"DiscoveryMinutes\" IN (60, 360, 1440)) AND (\"LastSyncSlice\" IS NULL OR \"LastSyncSlice\" BETWEEN 0 AND 1) AND (\"LastSyncTrigger\" IS NULL OR \"LastSyncTrigger\" BETWEEN 0 AND 1) AND (\"RevisionResolution\" IS NULL OR \"RevisionResolution\" BETWEEN 0 AND 1)");
                    table.ForeignKey(
                        name: "FK_forge_connections_tenant_envelopes_TenantId_CredentialRef",
                        columns: x => new { x.TenantId, x.CredentialRef },
                        principalSchema: "secrets",
                        principalTable: "tenant_envelopes",
                        principalColumns: new[] { "TenantId", "SecretId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_forge_connections_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "integration_installations",
                schema: "channels",
                columns: table => new
                {
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<int>(type: "integer", nullable: false),
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalWorkspaceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExternalWorkspaceName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    BotUserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CredentialSecretId = table.Column<Guid>(type: "uuid", nullable: true),
                    Scopes = table.Column<string[]>(type: "text[]", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    ChannelMode = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    AccessRevision = table.Column<long>(type: "bigint", nullable: false),
                    InstalledByActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstalledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UninstalledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Channels = table.Column<string>(type: "jsonb", nullable: false),
                    Selection = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_installations", x => x.InstallationId);
                    table.UniqueConstraint("AK_integration_installations_TenantId_InstallationId", x => new { x.TenantId, x.InstallationId });
                    table.CheckConstraint("integration_installation_state", "\"Provider\" BETWEEN 1 AND 2 AND \"State\" BETWEEN 0 AND 3 AND (\"State\" = 3) = (\"UninstalledAt\" IS NOT NULL) AND \"AccessRevision\" > 0 AND \"Revision\" > 0 AND char_length(\"ExternalWorkspaceId\") BETWEEN 1 AND 64 AND char_length(\"BotUserId\") BETWEEN 1 AND 64 AND \"ChannelMode\" BETWEEN 0 AND 2 AND jsonb_array_length(\"Channels\") <= 200 AND cardinality(\"Scopes\") <= 100");
                    table.ForeignKey(
                        name: "FK_integration_installations_integration_apps_AppId",
                        column: x => x.AppId,
                        principalSchema: "channels",
                        principalTable: "integration_apps",
                        principalColumn: "AppId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_integration_installations_tenant_envelopes_TenantId_Credent~",
                        columns: x => new { x.TenantId, x.CredentialSecretId },
                        principalSchema: "secrets",
                        principalTable: "tenant_envelopes",
                        principalColumns: new[] { "TenantId", "SecretId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_integration_installations_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "provider_connections",
                schema: "ai",
                columns: table => new
                {
                    ProviderConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Settings = table.Column<string>(type: "jsonb", nullable: false),
                    Protocol = table.Column<int>(type: "integer", nullable: false),
                    CredentialKind = table.Column<int>(type: "integer", nullable: false),
                    CredentialRef = table.Column<Guid>(type: "uuid", nullable: true),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    IsDeleted = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastTestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastTestFailure = table.Column<int>(type: "integer", nullable: true),
                    Models = table.Column<string[]>(type: "text[]", nullable: false),
                    ModelsListedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ModelsTruncated = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_connections", x => x.ProviderConnectionId);
                    table.UniqueConstraint("AK_provider_connections_TenantId_ProviderConnectionId", x => new { x.TenantId, x.ProviderConnectionId });
                    table.CheckConstraint("provider_connection_state", "\"Kind\" BETWEEN 0 AND 8 AND \"Protocol\" BETWEEN 0 AND 3 AND \"CredentialKind\" BETWEEN 0 AND 3 AND \"Revision\" > 0 AND char_length(\"Name\") BETWEEN 1 AND 200 AND jsonb_typeof(\"Settings\") = 'object' AND (\"IsDeleted\" OR \"CredentialRef\" IS NOT NULL) AND (\"LastTestFailure\" IS NULL OR \"LastTestFailure\" BETWEEN 0 AND 4) AND cardinality(\"Models\") <= 1000");
                    table.ForeignKey(
                        name: "FK_provider_connections_tenant_envelopes_TenantId_CredentialRef",
                        columns: x => new { x.TenantId, x.CredentialRef },
                        principalSchema: "secrets",
                        principalTable: "tenant_envelopes",
                        principalColumns: new[] { "TenantId", "SecretId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_provider_connections_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "teams_apps",
                schema: "channels",
                columns: table => new
                {
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Audience = table.Column<int>(type: "integer", nullable: false),
                    ApplicationId = table.Column<Guid>(type: "uuid", nullable: true),
                    HomeTenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    CredentialKind = table.Column<int>(type: "integer", nullable: true),
                    CredentialSecretId = table.Column<Guid>(type: "uuid", nullable: true),
                    PackageVersion = table.Column<int>(type: "integer", nullable: true),
                    PackageFingerprint = table.Column<byte[]>(type: "bytea", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_teams_apps", x => x.AppId);
                    table.CheckConstraint("teams_app_identity", "\"Audience\" BETWEEN 0 AND 1 AND (\"CredentialKind\" IS NULL OR \"CredentialKind\" BETWEEN 0 AND 1) AND (\"CredentialKind\" IS NULL) = (\"CredentialSecretId\" IS NULL) AND (\"PackageVersion\" IS NULL) = (\"PackageFingerprint\" IS NULL) AND (\"PackageVersion\" IS NULL OR \"PackageVersion\" >= 1) AND (\"TenantId\" IS NOT NULL AND \"Audience\" = 0 OR \"TenantId\" IS NULL AND \"Audience\" = 1 AND \"ApplicationId\" IS NOT NULL AND \"HomeTenantId\" IS NOT NULL AND \"CredentialSecretId\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_teams_apps_integration_apps_AppId",
                        column: x => x.AppId,
                        principalSchema: "channels",
                        principalTable: "integration_apps",
                        principalColumn: "AppId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_teams_apps_tenant_envelopes_TenantId_CredentialSecretId",
                        columns: x => new { x.TenantId, x.CredentialSecretId },
                        principalSchema: "secrets",
                        principalTable: "tenant_envelopes",
                        principalColumns: new[] { "TenantId", "SecretId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_teams_apps_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "slack_apps",
                schema: "channels",
                columns: table => new
                {
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Ingress = table.Column<int>(type: "integer", nullable: false),
                    SlackAppId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ClientId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ClientSecretId = table.Column<Guid>(type: "uuid", nullable: true),
                    SigningSecretId = table.Column<Guid>(type: "uuid", nullable: true),
                    AppTokenSecretId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_slack_apps", x => x.AppId);
                    table.CheckConstraint("slack_app_identity", "\"Ingress\" BETWEEN 0 AND 1 AND (\"SlackAppId\" IS NULL OR \"SlackAppId\" ~ '^A[A-Z0-9]{1,31}$') AND (\"TenantId\" IS NOT NULL OR \"SlackAppId\" IS NOT NULL AND \"ClientId\" IS NOT NULL AND \"ClientSecretId\" IS NULL AND \"SigningSecretId\" IS NULL AND \"AppTokenSecretId\" IS NULL AND \"Ingress\" = 0)");
                    table.ForeignKey(
                        name: "FK_slack_apps_integration_apps_AppId",
                        column: x => x.AppId,
                        principalSchema: "channels",
                        principalTable: "integration_apps",
                        principalColumn: "AppId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_slack_apps_tenant_envelopes_TenantId_AppTokenSecretId",
                        columns: x => new { x.TenantId, x.AppTokenSecretId },
                        principalSchema: "secrets",
                        principalTable: "tenant_envelopes",
                        principalColumns: new[] { "TenantId", "SecretId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_slack_apps_tenant_envelopes_TenantId_ClientSecretId",
                        columns: x => new { x.TenantId, x.ClientSecretId },
                        principalSchema: "secrets",
                        principalTable: "tenant_envelopes",
                        principalColumns: new[] { "TenantId", "SecretId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_slack_apps_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_slack_apps_verification_envelopes_TenantId_SigningSecretId",
                        columns: x => new { x.TenantId, x.SigningSecretId },
                        principalSchema: "secrets",
                        principalTable: "verification_envelopes",
                        principalColumns: new[] { "TenantId", "SecretId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "advisory_range_events",
                schema: "intelligence",
                columns: table => new
                {
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AffectedOrdinal = table.Column<int>(type: "integer", nullable: false),
                    RangeOrdinal = table.Column<int>(type: "integer", nullable: false),
                    EventOrdinal = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    Value = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_advisory_range_events", x => new { x.OsvId, x.AffectedOrdinal, x.RangeOrdinal, x.EventOrdinal });
                    table.CheckConstraint("advisory_range_event_values", "\"EventOrdinal\" >= 0 AND \"Kind\" BETWEEN 0 AND 3");
                    table.ForeignKey(
                        name: "FK_advisory_range_events_advisory_ranges_OsvId_AffectedOrdinal~",
                        columns: x => new { x.OsvId, x.AffectedOrdinal, x.RangeOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "advisory_ranges",
                        principalColumns: new[] { "OsvId", "AffectedOrdinal", "RangeOrdinal" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dependency_workspace_versions",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                    Origin = table.Column<short>(type: "smallint", nullable: false),
                    Text = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false, collation: "C"),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                    NameUses = table.Column<int>(type: "integer", nullable: false),
                    Repositories = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_workspace_versions", x => new { x.TenantId, x.Ecosystem, x.CanonicalName, x.Origin, x.Text });
                    table.CheckConstraint("dependency_workspace_version_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Origin\" BETWEEN 0 AND 2 AND \"Repositories\" >= 0 AND \"NameUses\" BETWEEN 0 AND \"Repositories\"");
                    table.ForeignKey(
                        name: "FK_dependency_workspace_versions_dependency_workspace_packages~",
                        columns: x => new { x.TenantId, x.Ecosystem, x.CanonicalName },
                        principalSchema: "intelligence",
                        principalTable: "dependency_workspace_packages",
                        principalColumns: new[] { "TenantId", "Ecosystem", "CanonicalName" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dependency_directory_findings",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                    Open = table.Column<int>(type: "integer", nullable: false),
                    Uncertain = table.Column<int>(type: "integer", nullable: false),
                    RankCounts = table.Column<int[]>(type: "integer[]", nullable: false),
                    MaxRank = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_directory_findings", x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.CanonicalName });
                    table.CheckConstraint("dependency_directory_finding_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Open\" >= 0 AND \"Uncertain\" >= 0 AND \"Open\" + \"Uncertain\" > 0 AND cardinality(\"RankCounts\") = 6 AND \"MaxRank\" BETWEEN 0 AND 5");
                    table.ForeignKey(
                        name: "FK_dependency_directory_findings_dependency_directory_reposito~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "intelligence",
                        principalTable: "dependency_directory_repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dependency_directory_gaps",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    Files = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_directory_gaps", x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.Kind });
                    table.CheckConstraint("dependency_directory_gap_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Kind\" BETWEEN 0 AND 2 AND \"Files\" > 0");
                    table.ForeignKey(
                        name: "FK_dependency_directory_gaps_dependency_directory_repositories~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "intelligence",
                        principalTable: "dependency_directory_repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dependency_directory_uses",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                    Origin = table.Column<short>(type: "smallint", nullable: false),
                    Text = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false, collation: "C"),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                    Directness = table.Column<short>(type: "smallint", nullable: false),
                    Instances = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_directory_uses", x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.CanonicalName, x.Origin, x.Text });
                    table.CheckConstraint("dependency_directory_use_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Origin\" BETWEEN 0 AND 2 AND \"Directness\" BETWEEN 0 AND 2 AND \"Instances\" > 0");
                    table.ForeignKey(
                        name: "FK_dependency_directory_uses_dependency_directory_repositories~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "intelligence",
                        principalTable: "dependency_directory_repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "vulnerability_finding_matches",
                schema: "intelligence",
                columns: table => new
                {
                    FindingId = table.Column<long>(type: "bigint", nullable: false),
                    OsvId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AffectedOrdinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    MatchKind = table.Column<short>(type: "smallint", nullable: false),
                    RangeType = table.Column<short>(type: "smallint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vulnerability_finding_matches", x => new { x.FindingId, x.OsvId, x.AffectedOrdinal });
                    table.CheckConstraint("vulnerability_finding_match_values", "\"AffectedOrdinal\" >= 0 AND \"MatchKind\" BETWEEN 0 AND 5 AND (\"RangeType\" IS NULL OR \"RangeType\" BETWEEN 0 AND 2) AND \"RangeType\" IS DISTINCT FROM 2");
                    table.ForeignKey(
                        name: "FK_vulnerability_finding_matches_vulnerability_findings_Findin~",
                        column: x => x.FindingId,
                        principalSchema: "intelligence",
                        principalTable: "vulnerability_findings",
                        principalColumn: "FindingId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "security_repository_counts",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    SeverityRank = table.Column<short>(type: "smallint", nullable: false),
                    Directness = table.Column<short>(type: "smallint", nullable: false),
                    Open = table.Column<int>(type: "integer", nullable: false),
                    Uncertain = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_repository_counts", x => new { x.TenantId, x.RepositoryId, x.SeverityRank, x.Directness });
                    table.CheckConstraint("security_repository_count_values", "\"SeverityRank\" BETWEEN 0 AND 5 AND \"Directness\" BETWEEN 0 AND 2 AND \"Open\" >= 0 AND \"Uncertain\" >= 0 AND \"Open\" + \"Uncertain\" > 0");
                    table.ForeignKey(
                        name: "FK_security_repository_counts_security_repositories_TenantId_R~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "intelligence",
                        principalTable: "security_repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "security_repository_keys",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false, collation: "C"),
                    Subject = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false, collation: "C"),
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    PackageName = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false, collation: "C"),
                    Open = table.Column<int>(type: "integer", nullable: false),
                    Uncertain = table.Column<int>(type: "integer", nullable: false),
                    OpenRanks = table.Column<int[]>(type: "integer[]", nullable: false),
                    ConcreteRanks = table.Column<int[]>(type: "integer[]", nullable: false),
                    Concrete = table.Column<int>(type: "integer", nullable: false),
                    Installed = table.Column<int>(type: "integer", nullable: false),
                    MaxRank = table.Column<short>(type: "smallint", nullable: false),
                    ConcreteMaxRank = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_repository_keys", x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId });
                    table.CheckConstraint("security_repository_key_values", "\"Ecosystem\" BETWEEN 0 AND 18 AND \"Open\" >= 0 AND \"Uncertain\" >= 0 AND \"Open\" + \"Uncertain\" > 0 AND \"Concrete\" BETWEEN 0 AND \"Open\" AND \"Installed\" BETWEEN 0 AND \"Concrete\" AND cardinality(\"OpenRanks\") = 6 AND cardinality(\"ConcreteRanks\") = 6 AND \"MaxRank\" BETWEEN -1 AND 5 AND \"ConcreteMaxRank\" BETWEEN -1 AND 5");
                    table.ForeignKey(
                        name: "FK_security_repository_keys_security_repositories_TenantId_Rep~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "intelligence",
                        principalTable: "security_repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "groups",
                schema: "identity",
                columns: table => new
                {
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    NameKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    IsDeleted = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    SourceKind = table.Column<int>(type: "integer", nullable: false),
                    SourceConnectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceDirectoryId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExternalId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_groups", x => x.GroupId);
                    table.UniqueConstraint("AK_groups_TenantId_GroupId", x => new { x.TenantId, x.GroupId });
                    table.CheckConstraint("group_external_id_bounded", "octet_length(\"ExternalId\") BETWEEN 1 AND 512");
                    table.CheckConstraint("group_source", "\"SourceKind\" IN (0, 1, 2) AND (\"SourceKind\" = 1) = (\"SourceConnectionId\" IS NOT NULL) AND (\"SourceKind\" = 2) = (\"SourceDirectoryId\" IS NOT NULL) AND (\"SourceKind\" = 2 OR \"ExternalId\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_groups_scim_directories_TenantId_SourceDirectoryId",
                        columns: x => new { x.TenantId, x.SourceDirectoryId },
                        principalSchema: "identity",
                        principalTable: "scim_directories",
                        principalColumns: new[] { "TenantId", "DirectoryId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_groups_sign_in_connections_TenantId_SourceConnectionId",
                        columns: x => new { x.TenantId, x.SourceConnectionId },
                        principalSchema: "identity",
                        principalTable: "sign_in_connections",
                        principalColumns: new[] { "TenantId", "ConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_groups_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "memberships",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    PersonalApiKeys = table.Column<int>(type: "integer", nullable: false),
                    Role = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RemovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSignInAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSignInConnectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CredentialRevision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    SourceDirectoryId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_memberships", x => new { x.TenantId, x.ActorId });
                    table.CheckConstraint("member_api_key_policy", "\"PersonalApiKeys\" IN (0, 1, 2)");
                    table.ForeignKey(
                        name: "FK_memberships_actors_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "identity",
                        principalTable: "actors",
                        principalColumn: "ActorId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_memberships_scim_directories_TenantId_SourceDirectoryId",
                        columns: x => new { x.TenantId, x.SourceDirectoryId },
                        principalSchema: "identity",
                        principalTable: "scim_directories",
                        principalColumns: new[] { "TenantId", "DirectoryId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_memberships_sign_in_connections_TenantId_LastSignInConnecti~",
                        columns: x => new { x.TenantId, x.LastSignInConnectionId },
                        principalSchema: "identity",
                        principalTable: "sign_in_connections",
                        principalColumns: new[] { "TenantId", "ConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_memberships_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "scim_directory_credentials",
                schema: "identity",
                columns: table => new
                {
                    CredentialId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    DirectoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedByActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastUsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scim_directory_credentials", x => x.CredentialId);
                    table.CheckConstraint("scim_directory_credential_hash", "octet_length(\"Hash\") = 32");
                    table.ForeignKey(
                        name: "FK_scim_directory_credentials_scim_directories_TenantId_Direct~",
                        columns: x => new { x.TenantId, x.DirectoryId },
                        principalSchema: "identity",
                        principalTable: "scim_directories",
                        principalColumns: new[] { "TenantId", "DirectoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "scim_directory_users",
                schema: "identity",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    DirectoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    UserNameKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ExternalId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    GivenName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    FamilyName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    FormattedName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    RefusedRevision = table.Column<long>(type: "bigint", nullable: true),
                    Emails = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scim_directory_users", x => x.UserId);
                    table.CheckConstraint("scim_directory_user_bounded", "octet_length(\"UserName\") BETWEEN 1 AND 512 AND octet_length(\"ExternalId\") BETWEEN 1 AND 512 AND octet_length(\"Subject\") BETWEEN 1 AND 512 AND jsonb_array_length(\"Emails\") <= 20 AND \"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_scim_directory_users_actors_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "identity",
                        principalTable: "actors",
                        principalColumn: "ActorId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_scim_directory_users_scim_directories_TenantId_DirectoryId",
                        columns: x => new { x.TenantId, x.DirectoryId },
                        principalSchema: "identity",
                        principalTable: "scim_directories",
                        principalColumns: new[] { "TenantId", "DirectoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "scim_request_problems",
                schema: "identity",
                columns: table => new
                {
                    ProblemId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    DirectoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Cause = table.Column<int>(type: "integer", nullable: false),
                    ResourceKind = table.Column<int>(type: "integer", nullable: false),
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: true),
                    SubjectKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    SubjectName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Count = table.Column<long>(type: "bigint", nullable: false),
                    FirstAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Method = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ScimType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Detail = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scim_request_problems", x => x.ProblemId);
                    table.CheckConstraint("scim_request_problem_bounded", "octet_length(\"Method\") BETWEEN 1 AND 10 AND octet_length(\"Path\") BETWEEN 1 AND 512 AND octet_length(\"Detail\") <= 1024 AND octet_length(\"ScimType\") <= 64 AND \"Status\" BETWEEN 400 AND 599 AND octet_length(\"SubjectKey\") <= 512 AND octet_length(\"SubjectName\") <= 512 AND \"Count\" >= 1");
                    table.ForeignKey(
                        name: "FK_scim_request_problems_scim_directories_TenantId_DirectoryId",
                        columns: x => new { x.TenantId, x.DirectoryId },
                        principalSchema: "identity",
                        principalTable: "scim_directories",
                        principalColumns: new[] { "TenantId", "DirectoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "browser_tickets",
                schema: "system",
                columns: table => new
                {
                    TicketHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProtectedTicket = table.Column<byte[]>(type: "bytea", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_browser_tickets", x => x.TicketHash);
                    table.CheckConstraint("ticket_bounds", "length(\"TicketHash\") = 64 AND octet_length(\"ProtectedTicket\") BETWEEN 1 AND 65536");
                    table.ForeignKey(
                        name: "FK_browser_tickets_sessions_SessionId",
                        column: x => x.SessionId,
                        principalSchema: "identity",
                        principalTable: "sessions",
                        principalColumn: "SessionId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "change_check_runs",
                schema: "catalog",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ForgeConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionRevision = table.Column<long>(type: "bigint", nullable: false),
                    Trigger = table.Column<int>(type: "integer", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    LastRepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    RepositoriesToCheck = table.Column<int>(type: "integer", nullable: false),
                    RepositoriesChecked = table.Column<int>(type: "integer", nullable: false),
                    RepositoriesChanged = table.Column<int>(type: "integer", nullable: false),
                    BuildsRequested = table.Column<int>(type: "integer", nullable: false),
                    RepositoriesFailed = table.Column<int>(type: "integer", nullable: false),
                    FailureCategory = table.Column<int>(type: "integer", nullable: true),
                    NotBefore = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_change_check_runs", x => x.RunId);
                    table.UniqueConstraint("AK_change_check_runs_TenantId_RunId", x => new { x.TenantId, x.RunId });
                    table.CheckConstraint("change_check_run_state", "\"ConnectionRevision\" > 0 AND \"State\" BETWEEN 0 AND 2 AND \"Trigger\" BETWEEN 0 AND 1 AND (\"Trigger\" = 1) = (\"RequestedBy\" IS NOT NULL) AND \"LastRepositoryId\" >= 0 AND \"RepositoriesChecked\" >= 0 AND \"RepositoriesChanged\" BETWEEN 0 AND \"RepositoriesChecked\" AND \"BuildsRequested\" BETWEEN 0 AND \"RepositoriesChecked\" AND \"RepositoriesFailed\" BETWEEN 0 AND \"RepositoriesChecked\" AND (\"State\" = 0) = (\"CompletedAt\" IS NULL) AND (\"FailureCategory\" IS NULL OR \"FailureCategory\" BETWEEN 0 AND 6)");
                    table.ForeignKey(
                        name: "FK_change_check_runs_forge_connections_TenantId_ForgeConnectio~",
                        columns: x => new { x.TenantId, x.ForgeConnectionId },
                        principalSchema: "catalog",
                        principalTable: "forge_connections",
                        principalColumns: new[] { "TenantId", "ForgeConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "discovery_rules",
                schema: "catalog",
                columns: table => new
                {
                    RuleId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ForgeConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Owner = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    IncludeArchived = table.Column<bool>(type: "boolean", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    RunGeneration = table.Column<long>(type: "bigint", nullable: false),
                    ListSize = table.Column<int>(type: "integer", nullable: true),
                    Include = table.Column<string[]>(type: "text[]", nullable: false),
                    Exclude = table.Column<string[]>(type: "text[]", nullable: false),
                    IndexAutomatically = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_discovery_rules", x => x.RuleId);
                    table.UniqueConstraint("AK_discovery_rules_TenantId_RuleId", x => new { x.TenantId, x.RuleId });
                    table.CheckConstraint("discovery_rule_patterns", "cardinality(\"Include\") <= 20 AND cardinality(\"Exclude\") <= 20 AND (\"ListSize\" IS NULL OR cardinality(\"Include\") = 0 AND cardinality(\"Exclude\") = 0)");
                    table.CheckConstraint("discovery_rule_revision", "\"Revision\" > 0 AND \"RunGeneration\" >= 0 AND (\"ListSize\" IS NULL OR \"ListSize\" BETWEEN 1 AND 1000 AND \"Owner\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_discovery_rules_forge_connections_TenantId_ForgeConnectionId",
                        columns: x => new { x.TenantId, x.ForgeConnectionId },
                        principalSchema: "catalog",
                        principalTable: "forge_connections",
                        principalColumns: new[] { "TenantId", "ForgeConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repository_connections",
                schema: "catalog",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    ForgeConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Priority = table.Column<int>(type: "integer", nullable: false),
                    Eligible = table.Column<bool>(type: "boolean", nullable: false),
                    MissingSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repository_connections", x => new { x.TenantId, x.RepositoryId, x.ForgeConnectionId });
                    table.CheckConstraint("repository_connection_priority", "\"Priority\" BETWEEN 0 AND 1000");
                    table.ForeignKey(
                        name: "FK_repository_connections_forge_connections_TenantId_ForgeConn~",
                        columns: x => new { x.TenantId, x.ForgeConnectionId },
                        principalSchema: "catalog",
                        principalTable: "forge_connections",
                        principalColumns: new[] { "TenantId", "ForgeConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repository_connections_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "integration_conversation_bindings",
                schema: "channels",
                columns: table => new
                {
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalChannelId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ExternalThreadId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessRevision = table.Column<long>(type: "bigint", nullable: false),
                    BoundAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_conversation_bindings", x => new { x.InstallationId, x.ExternalChannelId, x.ExternalThreadId, x.ActorId });
                    table.CheckConstraint("integration_conversation_binding_identity", "char_length(\"ExternalChannelId\") BETWEEN 1 AND 256 AND char_length(\"ExternalThreadId\") <= 64 AND \"AccessRevision\" > 0");
                    table.ForeignKey(
                        name: "FK_integration_conversation_bindings_integration_installations~",
                        columns: x => new { x.TenantId, x.InstallationId },
                        principalSchema: "channels",
                        principalTable: "integration_installations",
                        principalColumns: new[] { "TenantId", "InstallationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "integration_deliveries",
                schema: "channels",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    InboundId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalChannelId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ExternalThreadId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Cursor = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LastErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LastFailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Answered = table.Column<bool>(type: "boolean", nullable: true),
                    RunEnding = table.Column<int>(type: "integer", nullable: true),
                    RunFailure = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    WithdrawnAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CancelRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndedCompletionId = table.Column<Guid>(type: "uuid", nullable: true),
                    EndedDigest = table.Column<byte[]>(type: "bytea", nullable: true),
                    ExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Failures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LeaseEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LeaseOwner = table.Column<Guid>(type: "uuid", nullable: true),
                    SettleFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    SettleRetryAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SettledEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    Takeovers = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_deliveries", x => x.RunId);
                    table.UniqueConstraint("AK_integration_deliveries_TenantId_RunId", x => new { x.TenantId, x.RunId });
                    table.CheckConstraint("integration_delivery_state", "\"State\" BETWEEN 0 AND 3 AND \"Cursor\" >= 0 AND \"Revision\" > 0 AND char_length(\"ExternalChannelId\") BETWEEN 1 AND 256 AND char_length(\"ExternalThreadId\") <= 64 AND \"Attempts\" >= 0 AND (\"Attempts\" = 0) = (\"LastFailedAt\" IS NULL) AND (\"LastErrorCode\" IS NULL) = (\"LastFailedAt\" IS NULL) AND (\"LastErrorCode\" IS NULL OR char_length(\"LastErrorCode\") BETWEEN 1 AND 64) AND (\"State\" <> 2 OR \"Attempts\" > 0) AND (\"Answered\" IS NULL) = (\"RunEnding\" IS NULL) AND (\"Answered\" IS NULL OR \"State\" = 1 AND \"RunEnding\" BETWEEN 0 AND 3) AND (\"RunFailure\" IS NULL OR \"RunEnding\" = 3 AND char_length(\"RunFailure\") BETWEEN 1 AND 64)");
                    table.ForeignKey(
                        name: "FK_integration_deliveries_integration_installations_TenantId_I~",
                        columns: x => new { x.TenantId, x.InstallationId },
                        principalSchema: "channels",
                        principalTable: "integration_installations",
                        principalColumns: new[] { "TenantId", "InstallationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "integration_inbound_records",
                schema: "channels",
                columns: table => new
                {
                    InboundId = table.Column<Guid>(type: "uuid", nullable: false),
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    DeduplicationKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: true),
                    Question = table.Column<int>(type: "integer", nullable: true),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: true),
                    Failure = table.Column<int>(type: "integer", nullable: true),
                    FailureCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CancelRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndedCompletionId = table.Column<Guid>(type: "uuid", nullable: true),
                    EndedDigest = table.Column<byte[]>(type: "bytea", nullable: true),
                    ExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Failures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LeaseEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LeaseOwner = table.Column<Guid>(type: "uuid", nullable: true),
                    SettleFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    SettleRetryAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SettledEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    Takeovers = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_inbound_records", x => x.InboundId);
                    table.CheckConstraint("integration_inbound_record_failure", "(\"Failure\" IS NULL OR \"Failure\" BETWEEN 0 AND 1 AND \"Payload\" IS NULL) AND (\"FailureCode\" IS NULL OR \"Failure\" = 0) AND (\"FailureCode\" IS NULL OR char_length(\"FailureCode\") BETWEEN 1 AND 64)");
                    table.CheckConstraint("integration_inbound_record_identity", "\"Provider\" BETWEEN 1 AND 2 AND \"Kind\" BETWEEN 0 AND 3 AND char_length(\"DeduplicationKey\") BETWEEN 1 AND 256 AND (\"InstallationId\" IS NULL OR \"TenantId\" IS NOT NULL) AND (\"Question\" IS NULL OR \"Question\" BETWEEN 1 AND 2 AND \"Kind\" IN (0, 3))");
                    table.ForeignKey(
                        name: "FK_integration_inbound_records_integration_installations_Tenan~",
                        columns: x => new { x.TenantId, x.InstallationId },
                        principalSchema: "channels",
                        principalTable: "integration_installations",
                        principalColumns: new[] { "TenantId", "InstallationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "integration_link_requests",
                schema: "channels",
                columns: table => new
                {
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalUserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExternalDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PromptChannelId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    PromptMessageId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_link_requests", x => x.RequestId);
                    table.UniqueConstraint("AK_integration_link_requests_TenantId_RequestId", x => new { x.TenantId, x.RequestId });
                    table.CheckConstraint("integration_link_request_identity", "char_length(\"ExternalUserId\") BETWEEN 1 AND 64 AND \"ExpiresAt\" > \"CreatedAt\"");
                    table.ForeignKey(
                        name: "FK_integration_link_requests_integration_installations_TenantI~",
                        columns: x => new { x.TenantId, x.InstallationId },
                        principalSchema: "channels",
                        principalTable: "integration_installations",
                        principalColumns: new[] { "TenantId", "InstallationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "integration_sessions",
                schema: "channels",
                columns: table => new
                {
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalChannelId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ExternalThreadId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActiveInboundId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActivatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_sessions", x => new { x.InstallationId, x.ExternalChannelId, x.ExternalThreadId });
                    table.CheckConstraint("integration_session_identity", "char_length(\"ExternalChannelId\") BETWEEN 1 AND 256 AND char_length(\"ExternalThreadId\") <= 64 AND (\"ActiveInboundId\" IS NULL) = (\"ActivatedAt\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_integration_sessions_integration_installations_TenantId_Ins~",
                        columns: x => new { x.TenantId, x.InstallationId },
                        principalSchema: "channels",
                        principalTable: "integration_installations",
                        principalColumns: new[] { "TenantId", "InstallationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "teams_conversations",
                schema: "channels",
                columns: table => new
                {
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    ServiceUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    AddedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RemovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_teams_conversations", x => new { x.InstallationId, x.ConversationId });
                    table.CheckConstraint("teams_conversation_identity", "\"Kind\" BETWEEN 0 AND 1 AND char_length(\"ConversationId\") BETWEEN 1 AND 256 AND char_length(\"ServiceUrl\") BETWEEN 1 AND 512 AND (\"RemovedAt\" IS NULL OR \"RemovedAt\" >= \"AddedAt\")");
                    table.ForeignKey(
                        name: "FK_teams_conversations_integration_installations_TenantId_Inst~",
                        columns: x => new { x.TenantId, x.InstallationId },
                        principalSchema: "channels",
                        principalTable: "integration_installations",
                        principalColumns: new[] { "TenantId", "InstallationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "teams_installations",
                schema: "channels",
                columns: table => new
                {
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    PersonalChatThreads = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_teams_installations", x => x.InstallationId);
                    table.ForeignKey(
                        name: "FK_teams_installations_integration_installations_TenantId_Inst~",
                        columns: x => new { x.TenantId, x.InstallationId },
                        principalSchema: "channels",
                        principalTable: "integration_installations",
                        principalColumns: new[] { "TenantId", "InstallationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "teams_user_addresses",
                schema: "channels",
                columns: table => new
                {
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalUserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ServiceUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_teams_user_addresses", x => new { x.InstallationId, x.ExternalUserId });
                    table.CheckConstraint("teams_user_address_identity", "char_length(\"ExternalUserId\") BETWEEN 1 AND 64 AND char_length(\"UserId\") BETWEEN 1 AND 128 AND char_length(\"ServiceUrl\") BETWEEN 1 AND 512");
                    table.ForeignKey(
                        name: "FK_teams_user_addresses_integration_installations_TenantId_Ins~",
                        columns: x => new { x.TenantId, x.InstallationId },
                        principalSchema: "channels",
                        principalTable: "integration_installations",
                        principalColumns: new[] { "TenantId", "InstallationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "model_limits",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ContextWindow = table.Column<int>(type: "integer", nullable: false),
                    MaximumOutputTokens = table.Column<int>(type: "integer", nullable: false),
                    StructuredOutput = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_model_limits", x => new { x.TenantId, x.ProviderConnectionId, x.Model });
                    table.CheckConstraint("model_limit_values", "char_length(\"Model\") BETWEEN 1 AND 200 AND \"ContextWindow\" BETWEEN 1000 AND 10000000 AND \"MaximumOutputTokens\" BETWEEN 1 AND 1000000 AND \"MaximumOutputTokens\" < \"ContextWindow\"");
                    table.ForeignKey(
                        name: "FK_model_limits_provider_connections_TenantId_ProviderConnecti~",
                        columns: x => new { x.TenantId, x.ProviderConnectionId },
                        principalSchema: "ai",
                        principalTable: "provider_connections",
                        principalColumns: new[] { "TenantId", "ProviderConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "model_prices",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    FromInputTokens = table.Column<long>(type: "bigint", nullable: false),
                    InputPerMillion = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    OutputPerMillion = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    CacheReadPerMillion = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    CacheWritePerMillion = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    ReasoningPerMillion = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_model_prices", x => new { x.TenantId, x.ProviderConnectionId, x.Model, x.FromInputTokens });
                    table.CheckConstraint("model_price_values", "\"FromInputTokens\" >= 0 AND char_length(\"Model\") BETWEEN 1 AND 200 AND \"InputPerMillion\" >= 0 AND \"OutputPerMillion\" >= 0 AND \"CacheReadPerMillion\" >= 0 AND \"CacheWritePerMillion\" >= 0 AND \"ReasoningPerMillion\" >= 0");
                    table.ForeignKey(
                        name: "FK_model_prices_provider_connections_TenantId_ProviderConnecti~",
                        columns: x => new { x.TenantId, x.ProviderConnectionId },
                        principalSchema: "ai",
                        principalTable: "provider_connections",
                        principalColumns: new[] { "TenantId", "ProviderConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "profile_versions",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    ProviderConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    SubagentModel = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Instructions = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    CreatedByActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Settings = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_profile_versions", x => new { x.TenantId, x.ProfileId, x.Version });
                    table.CheckConstraint("profile_version_identity", "\"Version\" > 0 AND char_length(\"Model\") BETWEEN 1 AND 200 AND char_length(\"Description\") <= 1000");
                    table.CheckConstraint("profile_version_instructions", "\"Instructions\" IS NULL OR char_length(\"Instructions\") BETWEEN 1 AND 4000");
                    table.ForeignKey(
                        name: "FK_profile_versions_actors_CreatedByActorId",
                        column: x => x.CreatedByActorId,
                        principalSchema: "identity",
                        principalTable: "actors",
                        principalColumn: "ActorId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_profile_versions_profiles_TenantId_ProfileId",
                        columns: x => new { x.TenantId, x.ProfileId },
                        principalSchema: "ai",
                        principalTable: "profiles",
                        principalColumns: new[] { "TenantId", "ProfileId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_profile_versions_provider_connections_TenantId_ProviderConn~",
                        columns: x => new { x.TenantId, x.ProviderConnectionId },
                        principalSchema: "ai",
                        principalTable: "provider_connections",
                        principalColumns: new[] { "TenantId", "ProviderConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "slack_socket_leases",
                schema: "channels",
                columns: table => new
                {
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    Slot = table.Column<int>(type: "integer", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_slack_socket_leases", x => new { x.AppId, x.Slot });
                    table.CheckConstraint("slack_socket_lease_slot", "\"Slot\" >= 0 AND \"Slot\" < 10 AND \"Generation\" > 0");
                    table.ForeignKey(
                        name: "FK_slack_socket_leases_slack_apps_AppId",
                        column: x => x.AppId,
                        principalSchema: "channels",
                        principalTable: "slack_apps",
                        principalColumn: "AppId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "group_grants",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_group_grants", x => new { x.TenantId, x.GroupId, x.Role });
                    table.CheckConstraint("tenant_group_role", "\"Role\" IN (0, 1, 2, 3, 6, 7, 8)");
                    table.ForeignKey(
                        name: "FK_group_grants_groups_TenantId_GroupId",
                        columns: x => new { x.TenantId, x.GroupId },
                        principalSchema: "identity",
                        principalTable: "groups",
                        principalColumns: new[] { "TenantId", "GroupId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "profile_groups",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_profile_groups", x => new { x.TenantId, x.ProfileId, x.GroupId });
                    table.ForeignKey(
                        name: "FK_profile_groups_groups_TenantId_GroupId",
                        columns: x => new { x.TenantId, x.GroupId },
                        principalSchema: "identity",
                        principalTable: "groups",
                        principalColumns: new[] { "TenantId", "GroupId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_profile_groups_profiles_TenantId_ProfileId",
                        columns: x => new { x.TenantId, x.ProfileId },
                        principalSchema: "ai",
                        principalTable: "profiles",
                        principalColumns: new[] { "TenantId", "ProfileId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repository_group_grants",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repository_group_grants", x => new { x.TenantId, x.RepositoryId, x.GroupId, x.Role });
                    table.CheckConstraint("repository_group_role", "\"Role\" IN (0, 1, 2, 3, 4)");
                    table.ForeignKey(
                        name: "FK_repository_group_grants_groups_TenantId_GroupId",
                        columns: x => new { x.TenantId, x.GroupId },
                        principalSchema: "identity",
                        principalTable: "groups",
                        principalColumns: new[] { "TenantId", "GroupId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repository_group_grants_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "scim_group_handovers",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    DirectoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Match = table.Column<int>(type: "integer", nullable: false),
                    ExternalId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedByActorId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scim_group_handovers", x => new { x.TenantId, x.GroupId });
                    table.CheckConstraint("scim_group_handover_external_id_bounded", "octet_length(\"ExternalId\") BETWEEN 1 AND 512");
                    table.CheckConstraint("scim_group_handover_match", "\"Match\" IN (0, 1) AND (\"Match\" = 0) = (\"ExternalId\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_scim_group_handovers_groups_TenantId_GroupId",
                        columns: x => new { x.TenantId, x.GroupId },
                        principalSchema: "identity",
                        principalTable: "groups",
                        principalColumns: new[] { "TenantId", "GroupId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_scim_group_handovers_scim_directories_TenantId_DirectoryId",
                        columns: x => new { x.TenantId, x.DirectoryId },
                        principalSchema: "identity",
                        principalTable: "scim_directories",
                        principalColumns: new[] { "TenantId", "DirectoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_client_policy_groups",
                schema: "oauth",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Channel = table.Column<int>(type: "integer", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_client_policy_groups", x => new { x.TenantId, x.Channel, x.GroupId });
                    table.CheckConstraint("tenant_client_policy_group_channel", "\"Channel\" IN (0, 1)");
                    table.ForeignKey(
                        name: "FK_tenant_client_policy_groups_groups_TenantId_GroupId",
                        columns: x => new { x.TenantId, x.GroupId },
                        principalSchema: "identity",
                        principalTable: "groups",
                        principalColumns: new[] { "TenantId", "GroupId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tenant_client_policy_groups_tenant_client_policies_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "oauth",
                        principalTable: "tenant_client_policies",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "actor_grants",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_actor_grants", x => new { x.TenantId, x.ActorId, x.Role });
                    table.CheckConstraint("tenant_actor_role", "\"Role\" IN (0, 1, 2, 3, 6, 7, 8)");
                    table.ForeignKey(
                        name: "FK_actor_grants_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "actor_monthly_spend",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Month = table.Column<DateOnly>(type: "date", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_actor_monthly_spend", x => new { x.TenantId, x.ActorId, x.Month });
                    table.CheckConstraint("actor_monthly_spend_value", "\"Amount\" >= 0 AND extract(day FROM \"Month\") = 1");
                    table.ForeignKey(
                        name: "FK_actor_monthly_spend_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "actor_spending_limits",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    MonthlyLimit = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_actor_spending_limits", x => new { x.TenantId, x.ActorId });
                    table.CheckConstraint("actor_spending_limit_value", "\"MonthlyLimit\" >= 0");
                    table.ForeignKey(
                        name: "FK_actor_spending_limits_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "builds",
                schema: "indexing",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    RequestIdempotencyKey = table.Column<Guid>(type: "uuid", nullable: false),
                    Origin = table.Column<int>(type: "integer", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    DiscoveryRuleId = table.Column<Guid>(type: "uuid", nullable: true),
                    ForgeConnectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConfigurationRevision = table.Column<long>(type: "bigint", nullable: false),
                    RefSelector = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    SettingsHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    WorkspaceInputsHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    PolicyHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    ArtifactFormat = table.Column<int>(type: "integer", nullable: false),
                    OutputRevision = table.Column<int>(type: "integer", nullable: false),
                    RepositoryName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    PinnedCommit = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    CurrentAttemptNumber = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    AttemptsUsed = table.Column<int>(type: "integer", nullable: false),
                    AcceptedManifestHash = table.Column<byte[]>(type: "bytea", nullable: true),
                    CommittedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CancelRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndedCompletionId = table.Column<Guid>(type: "uuid", nullable: true),
                    EndedDigest = table.Column<byte[]>(type: "bytea", nullable: true),
                    ExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Failures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LeaseOutstanding = table.Column<int>(type: "integer", nullable: true, computedColumnSql: "CASE WHEN \"SettledEpoch\" < \"CurrentAttemptNumber\" THEN 1 END", stored: true),
                    LeaseOwner = table.Column<Guid>(type: "uuid", nullable: true),
                    SettleFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    SettleRetryAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SettledEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    Takeovers = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    CapturedSettings = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_builds", x => x.BuildId);
                    table.UniqueConstraint("AK_builds_TenantId_RepositoryId_BuildId", x => new { x.TenantId, x.RepositoryId, x.BuildId });
                    table.CheckConstraint("index_build_inputs", "octet_length(\"SettingsHash\") = 32 AND octet_length(\"WorkspaceInputsHash\") = 32 AND octet_length(\"PolicyHash\") = 32 AND \"ArtifactFormat\" > 0 AND \"OutputRevision\" >= 0 AND \"PinnedCommit\" ~ '^([0-9a-f]{40}|[0-9a-f]{64})$' AND (\"AcceptedManifestHash\" IS NULL OR octet_length(\"AcceptedManifestHash\") = 32) AND (\"AcceptedManifestHash\" IS NULL) = (\"CommittedAt\" IS NULL)");
                    table.CheckConstraint("index_build_origin", "\"Origin\" BETWEEN 0 AND 3 AND (\"Origin\" = 0) = (\"RequestedBy\" IS NOT NULL) AND (\"Origin\" = 1) = (\"DiscoveryRuleId\" IS NOT NULL) AND (\"Origin\" = 2) = (\"ForgeConnectionId\" IS NOT NULL)");
                    table.CheckConstraint("index_build_state", "\"Generation\" > 0 AND \"ConfigurationRevision\" > 0 AND \"CurrentAttemptNumber\" >= 0 AND \"AttemptsUsed\" BETWEEN 0 AND \"CurrentAttemptNumber\" AND \"State\" BETWEEN 0 AND 5");
                    table.ForeignKey(
                        name: "FK_builds_memberships_TenantId_RequestedBy",
                        columns: x => new { x.TenantId, x.RequestedBy },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_builds_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "client_connections",
                schema: "oauth",
                columns: table => new
                {
                    ClientConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthorizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Resource = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    RepositorySelection = table.Column<int>(type: "integer", nullable: false),
                    CapabilityCeiling = table.Column<string[]>(type: "text[]", nullable: false),
                    UpstreamConnectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpstreamIdentityRevision = table.Column<long>(type: "bigint", nullable: true),
                    AuthenticatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AuthenticationContextClass = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AuthenticationMethods = table.Column<string[]>(type: "text[]", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Label = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedByActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    AbsoluteExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DpopJkt = table.Column<string>(type: "character varying(43)", maxLength: 43, nullable: true),
                    AuthenticationExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    InactivityExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastUsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AllowedNetworks = table.Column<IPNetwork[]>(type: "cidr[]", nullable: true),
                    CredentialRevision = table.Column<long>(type: "bigint", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_connections", x => x.ClientConnectionId);
                    table.UniqueConstraint("AK_client_connections_TenantId_ClientConnectionId", x => new { x.TenantId, x.ClientConnectionId });
                    table.CheckConstraint("client_connection_allowed_networks", "\"AllowedNetworks\" IS NULL OR \"Kind\" = 1 AND cardinality(\"AllowedNetworks\") BETWEEN 1 AND 32");
                    table.CheckConstraint("client_connection_dpop_binding", "\"Kind\" = 0 OR \"DpopJkt\" IS NULL");
                    table.CheckConstraint("client_connection_interactive_expiry", "\"Kind\" = 1 OR \"AbsoluteExpiresAt\" IS NOT NULL");
                    table.CheckConstraint("client_connection_kind", "\"Kind\" IN (0, 1)");
                    table.CheckConstraint("client_connection_label", "(\"Kind\" = 0 AND \"Label\" IS NULL) OR (\"Kind\" = 1 AND char_length(\"Label\") BETWEEN 1 AND 100 AND \"Label\" IS NOT NULL)");
                    table.CheckConstraint("client_connection_repository_selection", "\"RepositorySelection\" IN (0, 1)");
                    table.CheckConstraint("client_connection_revision_positive", "\"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_client_connections_authorizations_AuthorizationId",
                        column: x => x.AuthorizationId,
                        principalSchema: "oauth",
                        principalTable: "authorizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_client_connections_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "client_consents",
                schema: "oauth",
                columns: table => new
                {
                    ConsentId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Resource = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Capabilities = table.Column<string[]>(type: "text[]", nullable: false),
                    GrantedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_consents", x => x.ConsentId);
                    table.ForeignKey(
                        name: "FK_client_consents_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "conversations",
                schema: "ai",
                columns: table => new
                {
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Source = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    MessageCount = table.Column<int>(type: "integer", nullable: false),
                    LastEvidenceOrdinal = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastActivityAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_conversations", x => x.ConversationId);
                    table.UniqueConstraint("AK_conversations_TenantId_ConversationId", x => new { x.TenantId, x.ConversationId });
                    table.CheckConstraint("conversation_state", "\"State\" BETWEEN 0 AND 1 AND \"Source\" BETWEEN 0 AND 4 AND \"MessageCount\" >= 0 AND \"LastEvidenceOrdinal\" >= 0 AND \"Revision\" > 0 AND char_length(\"Title\") BETWEEN 1 AND 200");
                    table.ForeignKey(
                        name: "FK_conversations_memberships_TenantId_OwnerActorId",
                        columns: x => new { x.TenantId, x.OwnerActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "group_members",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_group_members", x => new { x.TenantId, x.GroupId, x.ActorId });
                    table.ForeignKey(
                        name: "FK_group_members_groups_TenantId_GroupId",
                        columns: x => new { x.TenantId, x.GroupId },
                        principalSchema: "identity",
                        principalTable: "groups",
                        principalColumns: new[] { "TenantId", "GroupId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_group_members_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "integration_account_links",
                schema: "channels",
                columns: table => new
                {
                    LinkId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalUserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExternalDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    CredentialRevision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_account_links", x => x.LinkId);
                    table.CheckConstraint("integration_account_link_identity", "char_length(\"ExternalUserId\") BETWEEN 1 AND 64");
                    table.ForeignKey(
                        name: "FK_integration_account_links_integration_installations_TenantI~",
                        columns: x => new { x.TenantId, x.InstallationId },
                        principalSchema: "channels",
                        principalTable: "integration_installations",
                        principalColumns: new[] { "TenantId", "InstallationId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_integration_account_links_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "integration_pending_installs",
                schema: "channels",
                columns: table => new
                {
                    PendingId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    Selection = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_pending_installs", x => x.PendingId);
                    table.CheckConstraint("integration_pending_install_times", "\"ExpiresAt\" > \"CreatedAt\"");
                    table.ForeignKey(
                        name: "FK_integration_pending_installs_integration_apps_AppId",
                        column: x => x.AppId,
                        principalSchema: "channels",
                        principalTable: "integration_apps",
                        principalColumn: "AppId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_integration_pending_installs_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repository_actor_grants",
                schema: "identity",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repository_actor_grants", x => new { x.TenantId, x.RepositoryId, x.ActorId, x.Role });
                    table.CheckConstraint("repository_actor_role", "\"Role\" IN (0, 1, 2, 3, 4)");
                    table.ForeignKey(
                        name: "FK_repository_actor_grants_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repository_actor_grants_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "saved_contexts",
                schema: "catalog",
                columns: table => new
                {
                    ContextId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_saved_contexts", x => x.ContextId);
                    table.UniqueConstraint("AK_saved_contexts_TenantId_ContextId", x => new { x.TenantId, x.ContextId });
                    table.CheckConstraint("saved_context_revision", "\"Revision\" > 0");
                    table.CheckConstraint("saved_context_text", "char_length(\"Name\") BETWEEN 1 AND 200 AND char_length(\"Description\") BETWEEN 1 AND 500");
                    table.ForeignKey(
                        name: "FK_saved_contexts_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "service_accounts",
                schema: "identity",
                columns: table => new
                {
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedByActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_service_accounts", x => x.ActorId);
                    table.CheckConstraint("service_account_name", "char_length(\"Name\") BETWEEN 1 AND 100");
                    table.CheckConstraint("service_account_revision_positive", "\"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_service_accounts_actors_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "identity",
                        principalTable: "actors",
                        principalColumn: "ActorId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_service_accounts_memberships_TenantId_ActorId",
                        columns: x => new { x.TenantId, x.ActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "discovery_rule_entries",
                schema: "catalog",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RuleId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: true),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: true),
                    CheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_discovery_rule_entries", x => new { x.TenantId, x.RuleId, x.Position });
                    table.CheckConstraint("discovery_rule_entry_state", "\"Position\" BETWEEN 0 AND 999 AND octet_length(\"Name\") BETWEEN 3 AND 512 AND (\"Outcome\" IS NULL OR \"Outcome\" BETWEEN 0 AND 5) AND (\"Outcome\" IS NULL) = (\"CheckedAt\" IS NULL) AND (\"RepositoryId\" IS NULL OR \"Outcome\" IN (0, 1))");
                    table.ForeignKey(
                        name: "FK_discovery_rule_entries_discovery_rules_TenantId_RuleId",
                        columns: x => new { x.TenantId, x.RuleId },
                        principalSchema: "catalog",
                        principalTable: "discovery_rules",
                        principalColumns: new[] { "TenantId", "RuleId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_discovery_rule_entries_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "discovery_runs",
                schema: "catalog",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RuleId = table.Column<Guid>(type: "uuid", nullable: false),
                    RuleRevision = table.Column<long>(type: "bigint", nullable: false),
                    ConnectionRevision = table.Column<long>(type: "bigint", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    NextPage = table.Column<int>(type: "integer", nullable: false),
                    ProviderCursor = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    RepositoriesSeen = table.Column<int>(type: "integer", nullable: false),
                    RepositoriesSelected = table.Column<int>(type: "integer", nullable: false),
                    RepositoriesAdded = table.Column<int>(type: "integer", nullable: false),
                    RepositoriesNoLongerMatched = table.Column<int>(type: "integer", nullable: false),
                    RepositoriesUnavailable = table.Column<int>(type: "integer", nullable: false),
                    FailureCategory = table.Column<int>(type: "integer", nullable: true),
                    FailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NotBefore = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Trigger = table.Column<int>(type: "integer", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_discovery_runs", x => x.RunId);
                    table.UniqueConstraint("AK_discovery_runs_TenantId_RuleId_RunId", x => new { x.TenantId, x.RuleId, x.RunId });
                    table.CheckConstraint("discovery_run_state", "\"RuleRevision\" > 0 AND \"ConnectionRevision\" > 0 AND \"Generation\" > 0 AND \"NextPage\" BETWEEN 1 AND 1001 AND \"State\" BETWEEN 0 AND 3 AND \"Trigger\" BETWEEN 0 AND 1 AND (\"Trigger\" = 1) = (\"RequestedBy\" IS NOT NULL) AND \"RepositoriesSeen\" BETWEEN 0 AND 100000 AND \"RepositoriesSelected\" BETWEEN 0 AND \"RepositoriesSeen\" AND \"RepositoriesAdded\" BETWEEN 0 AND \"RepositoriesSelected\" AND \"RepositoriesNoLongerMatched\" >= 0 AND \"RepositoriesUnavailable\" >= 0 AND (\"FailureCategory\" IS NULL) = (\"FailedAt\" IS NULL) AND (\"FailureCategory\" IS NULL OR \"FailureCategory\" BETWEEN 0 AND 6)");
                    table.ForeignKey(
                        name: "FK_discovery_runs_discovery_rules_TenantId_RuleId",
                        columns: x => new { x.TenantId, x.RuleId },
                        principalSchema: "catalog",
                        principalTable: "discovery_rules",
                        principalColumns: new[] { "TenantId", "RuleId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "integration_delivery_uploads",
                schema: "channels",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalFileId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_delivery_uploads", x => new { x.RunId, x.IdempotencyKey });
                    table.CheckConstraint("integration_delivery_upload_identity", "char_length(\"IdempotencyKey\") BETWEEN 1 AND 128 AND (\"ExternalFileId\" IS NULL OR char_length(\"ExternalFileId\") BETWEEN 1 AND 64)");
                    table.ForeignKey(
                        name: "FK_integration_delivery_uploads_integration_deliveries_TenantI~",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "channels",
                        principalTable: "integration_deliveries",
                        principalColumns: new[] { "TenantId", "RunId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "slack_deliveries",
                schema: "channels",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientUserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RecipientTeamId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    StreamTimestamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    StreamStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StreamedCharacters = table.Column<int>(type: "integer", nullable: false),
                    ProgressTimestamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AnswerMessages = table.Column<int>(type: "integer", nullable: false),
                    SessionStatus = table.Column<int>(type: "integer", nullable: false),
                    SessionStatusAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_slack_deliveries", x => x.RunId);
                    table.CheckConstraint("slack_delivery_state", "\"State\" BETWEEN 0 AND 4 AND (\"State\" NOT IN (2, 4) OR \"StreamTimestamp\" IS NOT NULL AND \"StreamStartedAt\" IS NOT NULL) AND (\"State\" <> 3 OR \"ProgressTimestamp\" IS NOT NULL) AND \"StreamedCharacters\" >= 0 AND \"AnswerMessages\" >= 0 AND \"SessionStatus\" BETWEEN 0 AND 3 AND char_length(\"RecipientUserId\") BETWEEN 1 AND 64 AND char_length(\"RecipientTeamId\") BETWEEN 1 AND 64 AND (\"Title\" IS NULL OR char_length(\"Title\") BETWEEN 1 AND 200)");
                    table.ForeignKey(
                        name: "FK_slack_deliveries_integration_deliveries_TenantId_RunId",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "channels",
                        principalTable: "integration_deliveries",
                        principalColumns: new[] { "TenantId", "RunId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "teams_deliveries",
                schema: "channels",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RecipientName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    RequestActivityId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ServiceUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    TeamId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    StreamId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    StreamSequence = table.Column<int>(type: "integer", nullable: false),
                    StreamStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ProgressMessageId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AnswerMessages = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_teams_deliveries", x => x.RunId);
                    table.CheckConstraint("teams_delivery_identity", "\"Kind\" BETWEEN 0 AND 3 AND char_length(\"RecipientUserId\") BETWEEN 1 AND 128 AND char_length(\"ServiceUrl\") BETWEEN 1 AND 512 AND char_length(\"RecipientName\") <= 256 AND (\"Kind\" = 2) = (\"TeamId\" IS NOT NULL) AND \"State\" BETWEEN 0 AND 4 AND (\"State\" <> 2 OR \"StreamId\" IS NOT NULL AND \"StreamStartedAt\" IS NOT NULL) AND (\"State\" <> 3 OR \"ProgressMessageId\" IS NOT NULL) AND \"StreamSequence\" >= 0 AND \"AnswerMessages\" >= 0");
                    table.ForeignKey(
                        name: "FK_teams_deliveries_integration_deliveries_TenantId_RunId",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "channels",
                        principalTable: "integration_deliveries",
                        principalColumns: new[] { "TenantId", "RunId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "integration_inbound_unanswered",
                schema: "channels",
                columns: table => new
                {
                    InboundId = table.Column<Guid>(type: "uuid", nullable: false),
                    Reason = table.Column<int>(type: "integer", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_inbound_unanswered", x => x.InboundId);
                    table.CheckConstraint("integration_inbound_unanswered_reason", "\"Reason\" BETWEEN 1 AND 6");
                    table.ForeignKey(
                        name: "FK_integration_inbound_unanswered_integration_inbound_records_~",
                        column: x => x.InboundId,
                        principalSchema: "channels",
                        principalTable: "integration_inbound_records",
                        principalColumn: "InboundId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "integration_link_attempts",
                schema: "channels",
                columns: table => new
                {
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    CodeVerifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_link_attempts", x => x.AttemptId);
                    table.CheckConstraint("integration_link_attempt_identity", "char_length(\"CodeVerifier\") BETWEEN 43 AND 128 AND \"ExpiresAt\" > \"CreatedAt\"");
                    table.ForeignKey(
                        name: "FK_integration_link_attempts_integration_link_requests_TenantI~",
                        columns: x => new { x.TenantId, x.RequestId },
                        principalSchema: "channels",
                        principalTable: "integration_link_requests",
                        principalColumns: new[] { "TenantId", "RequestId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "teams_link_prompts",
                schema: "channels",
                columns: table => new
                {
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ServiceUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Targeted = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_teams_link_prompts", x => x.RequestId);
                    table.CheckConstraint("teams_link_prompt_identity", "char_length(\"UserId\") BETWEEN 1 AND 128 AND char_length(\"ServiceUrl\") BETWEEN 1 AND 512");
                    table.ForeignKey(
                        name: "FK_teams_link_prompts_integration_link_requests_TenantId_Reque~",
                        columns: x => new { x.TenantId, x.RequestId },
                        principalSchema: "channels",
                        principalTable: "integration_link_requests",
                        principalColumns: new[] { "TenantId", "RequestId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "integration_session_requests",
                schema: "channels",
                columns: table => new
                {
                    InboundId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalChannelId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ExternalThreadId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: false),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_session_requests", x => x.InboundId);
                    table.CheckConstraint("integration_session_request_identity", "char_length(\"ExternalChannelId\") BETWEEN 1 AND 256 AND char_length(\"ExternalThreadId\") <= 64");
                    table.ForeignKey(
                        name: "FK_integration_session_requests_integration_sessions_Installat~",
                        columns: x => new { x.InstallationId, x.ExternalChannelId, x.ExternalThreadId },
                        principalSchema: "channels",
                        principalTable: "integration_sessions",
                        principalColumns: new[] { "InstallationId", "ExternalChannelId", "ExternalThreadId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "build_attempts",
                schema: "indexing",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    WorkerId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    WorkerIncarnation = table.Column<Guid>(type: "uuid", nullable: false),
                    CacheId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AssignedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    OutputBackend = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OutputKeyPrefix = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ProgressSequence = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    Phase = table.Column<int>(type: "integer", nullable: false),
                    FilesProcessed = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    BytesProcessed = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    SymbolsExtracted = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    BytesUploaded = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    CompletionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CompletionFingerprint = table.Column<byte[]>(type: "bytea", nullable: true),
                    FailureKind = table.Column<int>(type: "integer", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletionReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletionOutcomeKind = table.Column<int>(type: "integer", nullable: true),
                    CompletionPayloadVersion = table.Column<int>(type: "integer", nullable: true),
                    CompletionPayload = table.Column<byte[]>(type: "bytea", nullable: true),
                    ValidationFailureCount = table.Column<int>(type: "integer", nullable: false),
                    ValidationLastErrorCode = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: true),
                    ValidationLastFailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ValidationMissingSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ValidationMissingArtifactHash = table.Column<byte[]>(type: "bytea", nullable: true),
                    ValidationMissingObservationCount = table.Column<int>(type: "integer", nullable: false),
                    CompletionCapacityHeld = table.Column<bool>(type: "boolean", nullable: false),
                    MaximumOutputBytes = table.Column<long>(type: "bigint", nullable: false),
                    StorageChargeBytes = table.Column<long>(type: "bigint", nullable: false),
                    StorageState = table.Column<int>(type: "integer", nullable: false),
                    ValidationCancelRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ValidationDueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ValidationEndedCompletionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ValidationEndedDigest = table.Column<byte[]>(type: "bytea", nullable: true),
                    ValidationEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    ValidationExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ValidationFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ValidationLeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ValidationOwner = table.Column<Guid>(type: "uuid", nullable: true),
                    ValidationSettleFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ValidationSettleRetryAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ValidationSettledEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    ValidationTakeovers = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_build_attempts", x => new { x.BuildId, x.AttemptNumber });
                    table.UniqueConstraint("AK_build_attempts_TenantId_RepositoryId_BuildId_AttemptNumber", x => new { x.TenantId, x.RepositoryId, x.BuildId, x.AttemptNumber });
                    table.CheckConstraint("attempt_assignment", "(\"AssignedAt\" IS NOT NULL AND \"AssignedAt\" >= \"CreatedAt\" AND \"State\" <> 7)\nOR (\"AssignedAt\" IS NULL AND \"State\" IN (3,4,7)\n  AND \"CompletionReceivedAt\" IS NULL\n  AND (\"State\" = 7 OR (\"StorageChargeBytes\" = 0 AND \"StorageState\" = 2)))");
                    table.CheckConstraint("attempt_capacity", "\"MaximumOutputBytes\" > 0 AND \"StorageChargeBytes\" >= 0 AND \"StorageState\" BETWEEN 0 AND 2\nAND ((\"State\" IN (0,5,7) AND \"CompletionCapacityHeld\" AND \"StorageChargeBytes\" >= \"MaximumOutputBytes\" AND \"StorageState\" = 0)\n  OR (\"State\" NOT IN (0,5,7) AND NOT \"CompletionCapacityHeld\"))\nAND (\"StorageState\" = 0 OR \"State\" NOT IN (0,5,7))\nAND (\"StorageState\" <> 2 OR \"StorageChargeBytes\" = 0)");
                    table.CheckConstraint("attempt_completion", "COALESCE((\n  (\"CompletionId\" IS NULL AND \"CompletionFingerprint\" IS NULL AND \"CompletionReceivedAt\" IS NULL\n    AND \"CompletionPayload\" IS NULL AND \"CompletionPayloadVersion\" IS NULL AND \"CompletionOutcomeKind\" IS NULL\n    AND \"FailureKind\" IS NULL AND \"State\" IN (0,3,4,7)\n    AND ((\"State\" IN (0,7) AND \"CompletedAt\" IS NULL) OR (\"State\" IN (3,4) AND \"CompletedAt\" IS NOT NULL)))\n  OR (\"CompletionId\" IS NOT NULL AND octet_length(\"CompletionFingerprint\") = 32 AND \"CompletionReceivedAt\" IS NOT NULL\n    AND \"CompletionOutcomeKind\" IN (3,4) AND \"CompletionPayloadVersion\" = 1 AND octet_length(\"CompletionPayload\") BETWEEN 1 AND 4194304\n    AND ((\"State\" = 5 AND \"CompletedAt\" IS NULL AND \"FailureKind\" IS NULL)\n      OR (\"CompletedAt\" IS NOT NULL AND ((\"State\" = 1 AND \"CompletionOutcomeKind\" = 3 AND \"FailureKind\" IS NULL)\n        OR (\"State\" = 2 AND \"CompletionOutcomeKind\" = 4 AND \"FailureKind\" BETWEEN 1 AND 6)\n        OR (\"State\" IN (4,6) AND \"FailureKind\" IS NULL)))))\n), FALSE)");
                    table.CheckConstraint("attempt_progress", "\"ProgressSequence\" >= 0 AND \"Phase\" BETWEEN 0 AND 5 AND \"FilesProcessed\" >= 0 AND \"BytesProcessed\" >= 0 AND \"SymbolsExtracted\" >= 0 AND \"BytesUploaded\" >= 0");
                    table.CheckConstraint("attempt_state", "\"AttemptNumber\" > 0 AND \"State\" BETWEEN 0 AND 7");
                    table.CheckConstraint("attempt_validation", "\"ValidationFailureCount\" >= 0 AND \"ValidationMissingObservationCount\" >= 0\nAND ((\"ValidationMissingSince\" IS NULL AND \"ValidationMissingArtifactHash\" IS NULL AND \"ValidationMissingObservationCount\" = 0)\n  OR (\"ValidationMissingSince\" IS NOT NULL AND \"ValidationMissingArtifactHash\" IS NOT NULL\n    AND octet_length(\"ValidationMissingArtifactHash\") = 32 AND \"ValidationMissingObservationCount\" > 0))");
                    table.ForeignKey(
                        name: "FK_build_attempts_builds_TenantId_RepositoryId_BuildId",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId },
                        principalSchema: "indexing",
                        principalTable: "builds",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_build_attempts_engine_incarnations_WorkerId_WorkerIncarnati~",
                        columns: x => new { x.WorkerId, x.WorkerIncarnation },
                        principalSchema: "serving",
                        principalTable: "engine_incarnations",
                        principalColumns: new[] { "NodeId", "Incarnation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dependency_projections",
                schema: "intelligence",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    DesiredBuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    AppliedBuildId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProcessingState = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_projections", x => new { x.TenantId, x.RepositoryId });
                    table.CheckConstraint("projection_state", "\"ProcessingState\" BETWEEN 0 AND 2");
                    table.ForeignKey(
                        name: "FK_dependency_projections_builds_TenantId_RepositoryId_Applied~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.AppliedBuildId },
                        principalSchema: "indexing",
                        principalTable: "builds",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_dependency_projections_builds_TenantId_RepositoryId_Desired~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.DesiredBuildId },
                        principalSchema: "indexing",
                        principalTable: "builds",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dependency_versions",
                schema: "intelligence",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_versions", x => x.BuildId);
                    table.UniqueConstraint("AK_dependency_versions_TenantId_RepositoryId_BuildId", x => new { x.TenantId, x.RepositoryId, x.BuildId });
                    table.CheckConstraint("dependency_version_outcome", "(\"Outcome\" = 0 AND \"Error\" IS NULL) OR (\"Outcome\" = 1 AND \"Error\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_dependency_versions_builds_TenantId_RepositoryId_BuildId",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId },
                        principalSchema: "indexing",
                        principalTable: "builds",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repository_publications",
                schema: "serving",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    TargetBuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServingBuildId = table.Column<Guid>(type: "uuid", nullable: true),
                    ServingCommittedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RetainedBuildId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetainUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PublishedPolicyRevision = table.Column<long>(type: "bigint", nullable: true),
                    PublishedReplicaCount = table.Column<int>(type: "integer", nullable: true),
                    PublishedRetentionSeconds = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repository_publications", x => new { x.TenantId, x.RepositoryId });
                    table.CheckConstraint("publication_policy", "(\"PublishedAt\" IS NULL AND \"PublishedPolicyRevision\" IS NULL AND \"PublishedReplicaCount\" IS NULL AND \"PublishedRetentionSeconds\" IS NULL) OR (\"PublishedAt\" IS NOT NULL AND \"PublishedPolicyRevision\" IS NOT NULL AND \"PublishedPolicyRevision\" > 0 AND \"PublishedReplicaCount\" IS NOT NULL AND \"PublishedReplicaCount\" BETWEEN 1 AND 3 AND \"PublishedRetentionSeconds\" IS NOT NULL AND \"PublishedRetentionSeconds\" BETWEEN 30 AND 3600)");
                    table.CheckConstraint("publication_retention", "(\"RetainedBuildId\" IS NULL AND \"RetainUntil\" IS NULL) OR (\"RetainedBuildId\" IS NOT NULL AND \"RetainUntil\" IS NOT NULL AND \"ServingBuildId\" IS NOT NULL AND \"RetainedBuildId\" <> \"ServingBuildId\")");
                    table.CheckConstraint("publication_serving_commit", "(\"ServingBuildId\" IS NULL) = (\"ServingCommittedAt\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_repository_publications_builds_TenantId_RepositoryId_Retain~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.RetainedBuildId },
                        principalSchema: "indexing",
                        principalTable: "builds",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repository_publications_builds_TenantId_RepositoryId_Servin~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.ServingBuildId },
                        principalSchema: "indexing",
                        principalTable: "builds",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repository_publications_builds_TenantId_RepositoryId_Target~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.TargetBuildId },
                        principalSchema: "indexing",
                        principalTable: "builds",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "client_connection_repositories",
                schema: "oauth",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_connection_repositories", x => new { x.TenantId, x.ClientConnectionId, x.RepositoryId });
                    table.ForeignKey(
                        name: "FK_client_connection_repositories_client_connections_TenantId_~",
                        columns: x => new { x.TenantId, x.ClientConnectionId },
                        principalSchema: "oauth",
                        principalTable: "client_connections",
                        principalColumns: new[] { "TenantId", "ClientConnectionId" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_client_connection_repositories_repositories_TenantId_Reposi~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "evidence",
                schema: "ai",
                columns: table => new
                {
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: true),
                    Revision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    Advisory = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    FindingId = table.Column<long>(type: "bigint", nullable: true),
                    LineCount = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_evidence", x => new { x.ConversationId, x.Ordinal });
                    table.UniqueConstraint("AK_evidence_TenantId_ConversationId_Ordinal", x => new { x.TenantId, x.ConversationId, x.Ordinal });
                    table.CheckConstraint("evidence_identity", "\"Ordinal\" > 0 AND \"Kind\" IN (0, 1, 3, 8, 9) AND (\"Kind\" = 9) = (\"RepositoryId\" IS NULL) AND (\"RepositoryId\" IS NULL OR \"RepositoryId\" > 0) AND (\"Kind\" IN (1, 3)) = (\"Path\" IS NOT NULL) AND (\"Kind\" IN (1, 3) OR \"Revision\" IS NULL) AND (\"Kind\" = 9) = (\"Advisory\" IS NOT NULL) AND (\"Kind\" = 8) = (\"FindingId\" IS NOT NULL) AND (\"FindingId\" IS NULL OR \"FindingId\" > 0) AND (\"LineCount\" IS NULL OR (\"Kind\" = 1 AND \"LineCount\" >= 0))");
                    table.ForeignKey(
                        name: "FK_evidence_conversations_TenantId_ConversationId",
                        columns: x => new { x.TenantId, x.ConversationId },
                        principalSchema: "ai",
                        principalTable: "conversations",
                        principalColumns: new[] { "TenantId", "ConversationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "messages",
                schema: "ai",
                columns: table => new
                {
                    MessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthorActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientMessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    Text = table.Column<string>(type: "character varying(100000)", maxLength: 100000, nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileVersion = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RequestFingerprint = table.Column<byte[]>(type: "bytea", maxLength: 32, nullable: false),
                    ContextReferences = table.Column<string>(type: "jsonb", nullable: false),
                    SourceRestriction = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_messages", x => x.MessageId);
                    table.UniqueConstraint("AK_messages_TenantId_ConversationId_MessageId", x => new { x.TenantId, x.ConversationId, x.MessageId });
                    table.CheckConstraint("message_identity", "\"Ordinal\" > 0 AND \"ProfileVersion\" > 0 AND char_length(\"Text\") BETWEEN 1 AND 100000");
                    table.ForeignKey(
                        name: "FK_messages_conversations_TenantId_ConversationId",
                        columns: x => new { x.TenantId, x.ConversationId },
                        principalSchema: "ai",
                        principalTable: "conversations",
                        principalColumns: new[] { "TenantId", "ConversationId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_messages_memberships_TenantId_AuthorActorId",
                        columns: x => new { x.TenantId, x.AuthorActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_messages_profile_versions_TenantId_ProfileId_ProfileVersion",
                        columns: x => new { x.TenantId, x.ProfileId, x.ProfileVersion },
                        principalSchema: "ai",
                        principalTable: "profile_versions",
                        principalColumns: new[] { "TenantId", "ProfileId", "Version" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "workspaces",
                schema: "ai",
                columns: table => new
                {
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspaces", x => x.WorkspaceId);
                    table.UniqueConstraint("AK_workspaces_TenantId_ConversationId_WorkspaceId", x => new { x.TenantId, x.ConversationId, x.WorkspaceId });
                    table.ForeignKey(
                        name: "FK_workspaces_conversations_TenantId_ConversationId",
                        columns: x => new { x.TenantId, x.ConversationId },
                        principalSchema: "ai",
                        principalTable: "conversations",
                        principalColumns: new[] { "TenantId", "ConversationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "teams_pending_bindings",
                schema: "channels",
                columns: table => new
                {
                    PendingId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Forwarded = table.Column<bool>(type: "boolean", nullable: false),
                    Consent = table.Column<int>(type: "integer", nullable: true),
                    ConsentTenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConsentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    End = table.Column<int>(type: "integer", nullable: true),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_teams_pending_bindings", x => x.PendingId);
                    table.CheckConstraint("teams_pending_binding_state", "char_length(\"TenantName\") BETWEEN 1 AND 64 AND (\"Consent\" IS NULL OR \"Consent\" BETWEEN 0 AND 1) AND (\"Consent\" IS NULL) = (\"ConsentAt\" IS NULL) AND (\"ConsentTenantId\" IS NOT NULL) = (\"Consent\" IS NOT DISTINCT FROM 0) AND (\"End\" IS NULL OR \"End\" BETWEEN 0 AND 2 AND \"Forwarded\") AND (\"End\" IS NULL) = (\"EndedAt\" IS NULL) AND (\"End\" IS DISTINCT FROM 0 OR \"Consent\" = 0)");
                    table.ForeignKey(
                        name: "FK_teams_pending_bindings_integration_pending_installs_Pending~",
                        column: x => x.PendingId,
                        principalSchema: "channels",
                        principalTable: "integration_pending_installs",
                        principalColumn: "PendingId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_teams_pending_bindings_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "identity",
                        principalTable: "tenants",
                        principalColumn: "TenantId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "saved_context_repositories",
                schema: "catalog",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContextId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_saved_context_repositories", x => new { x.TenantId, x.ContextId, x.RepositoryId });
                    table.ForeignKey(
                        name: "FK_saved_context_repositories_repositories_TenantId_Repository~",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_saved_context_repositories_saved_contexts_TenantId_ContextId",
                        columns: x => new { x.TenantId, x.ContextId },
                        principalSchema: "catalog",
                        principalTable: "saved_contexts",
                        principalColumns: new[] { "TenantId", "ContextId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "discovery_links",
                schema: "catalog",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RuleId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    LastSeenRunId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_discovery_links", x => new { x.TenantId, x.RuleId, x.RepositoryId });
                    table.ForeignKey(
                        name: "FK_discovery_links_discovery_runs_TenantId_RuleId_LastSeenRunId",
                        columns: x => new { x.TenantId, x.RuleId, x.LastSeenRunId },
                        principalSchema: "catalog",
                        principalTable: "discovery_runs",
                        principalColumns: new[] { "TenantId", "RuleId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_discovery_links_repositories_TenantId_RepositoryId",
                        columns: x => new { x.TenantId, x.RepositoryId },
                        principalSchema: "catalog",
                        principalTable: "repositories",
                        principalColumns: new[] { "TenantId", "RepositoryId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "artifacts",
                schema: "indexing",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    ArtifactId = table.Column<Guid>(type: "uuid", nullable: false),
                    PartitionCount = table.Column<int>(type: "integer", nullable: true),
                    ContentHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    ResidentBytes = table.Column<long>(type: "bigint", nullable: false),
                    FormatVersion = table.Column<int>(type: "integer", nullable: false),
                    StorageBackend = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    StorageKey = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_artifacts", x => new { x.BuildId, x.Kind, x.Ordinal });
                    table.UniqueConstraint("AK_artifacts_TenantId_RepositoryId_BuildId_Kind_Ordinal", x => new { x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal });
                    table.CheckConstraint("artifact_content", "\"Kind\" IN (1, 2, 4, 5) AND octet_length(\"ContentHash\") = 32 AND \"SizeBytes\" > 0 AND \"ResidentBytes\" >= 0 AND \"FormatVersion\" = 1");
                    table.CheckConstraint("artifact_partition", "(\"Kind\" = 1 AND \"PartitionCount\" IS NOT NULL AND \"PartitionCount\" > \"Ordinal\" AND \"Ordinal\" >= 0) OR (\"Kind\" <> 1 AND \"PartitionCount\" IS NULL AND \"Ordinal\" = 0)");
                    table.ForeignKey(
                        name: "FK_artifacts_build_attempts_TenantId_RepositoryId_BuildId_Atte~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId, x.AttemptNumber },
                        principalSchema: "indexing",
                        principalTable: "build_attempts",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId", "AttemptNumber" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dependency_files",
                schema: "intelligence",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileOrdinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    Path = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Format = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    Code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Ownership = table.Column<short>(type: "smallint", nullable: true),
                    CoveringLockfileOrdinal = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_files", x => new { x.BuildId, x.FileOrdinal });
                    table.CheckConstraint("dependency_file_values", "\"FileOrdinal\" >= 0 AND \"Ecosystem\" BETWEEN 0 AND 18 AND \"Kind\" BETWEEN 0 AND 3 AND \"Outcome\" BETWEEN 0 AND 6 AND \"Bytes\" >= 0 AND (\"Ownership\" IS NULL OR \"Ownership\" BETWEEN 0 AND 2) AND (\"Ownership\" IS NOT NULL) = (\"Kind\" = 0 AND \"Outcome\" = 0) AND (\"CoveringLockfileOrdinal\" IS NULL OR \"Ownership\" = 0)");
                    table.ForeignKey(
                        name: "FK_dependency_files_dependency_versions_TenantId_RepositoryId_~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId },
                        principalSchema: "intelligence",
                        principalTable: "dependency_versions",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "runs",
                schema: "ai",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    MessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    EffectiveActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileVersion = table.Column<int>(type: "integer", nullable: false),
                    ProviderConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    SubagentModel = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Origin = table.Column<int>(type: "integer", nullable: false),
                    CredentialReference = table.Column<Guid>(type: "uuid", nullable: true),
                    CredentialRevision = table.Column<long>(type: "bigint", nullable: true),
                    ContinuityId = table.Column<Guid>(type: "uuid", nullable: false),
                    CorrelationId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserAgent = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ClientName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ClientVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    NetworkAddress = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ModelCallBudget = table.Column<int>(type: "integer", nullable: false),
                    ToolCallsPerResponse = table.Column<int>(type: "integer", nullable: false),
                    ScriptCallsPerRun = table.Column<int>(type: "integer", nullable: false),
                    OutputTokensPerCall = table.Column<int>(type: "integer", nullable: false),
                    MaximumDepth = table.Column<int>(type: "integer", nullable: false),
                    MaximumFanOut = table.Column<int>(type: "integer", nullable: false),
                    ContextThresholdPercent = table.Column<int>(type: "integer", nullable: false),
                    Deadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CostCap = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: true),
                    ModelCallsAdmitted = table.Column<int>(type: "integer", nullable: false),
                    ScriptCallsUsed = table.Column<int>(type: "integer", nullable: false),
                    FinalCallsReserved = table.Column<int>(type: "integer", nullable: false),
                    CostCommitted = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    CostReserved = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    LastEventSequence = table.Column<long>(type: "bigint", nullable: false),
                    ReplayFloor = table.Column<long>(type: "bigint", nullable: false),
                    StateRevision = table.Column<long>(type: "bigint", nullable: false),
                    CancellationRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CancellationRequestedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: true),
                    FailureCategory = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Authority = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_runs", x => x.Id);
                    table.UniqueConstraint("AK_runs_TenantId_ConversationId_Id", x => new { x.TenantId, x.ConversationId, x.Id });
                    table.UniqueConstraint("AK_runs_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("run_budgets", "\"ModelCallBudget\" > 0 AND \"ToolCallsPerResponse\" > 0 AND \"ScriptCallsPerRun\" >= 0 AND \"OutputTokensPerCall\" > 0 AND \"MaximumDepth\" BETWEEN 0 AND 3 AND \"MaximumFanOut\" >= 0 AND \"ContextThresholdPercent\" BETWEEN 1 AND 100 AND (\"CostCap\" IS NULL OR \"CostCap\" >= 0)");
                    table.CheckConstraint("run_counters", "\"ModelCallsAdmitted\" >= 0 AND \"FinalCallsReserved\" >= 0 AND \"ModelCallsAdmitted\" + \"FinalCallsReserved\" <= \"ModelCallBudget\" AND \"ScriptCallsUsed\" BETWEEN 0 AND \"ScriptCallsPerRun\" AND \"CostCommitted\" >= 0 AND \"CostReserved\" >= 0 AND \"LastEventSequence\" >= 0 AND \"ReplayFloor\" BETWEEN 0 AND \"LastEventSequence\" AND \"StateRevision\" > 0");
                    table.CheckConstraint("run_credential_revision", "\"CredentialRevision\" IS NULL OR (\"CredentialRevision\" >= 0 AND \"CredentialReference\" IS NOT NULL)");
                    table.CheckConstraint("run_outcome", "\"Origin\" IN (1, 2, 3, 4, 6) AND (\"Outcome\" IS NULL OR \"Outcome\" BETWEEN 0 AND 10) AND (\"Outcome\" IS NULL) = (\"CompletedAt\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_runs_memberships_TenantId_EffectiveActorId",
                        columns: x => new { x.TenantId, x.EffectiveActorId },
                        principalSchema: "identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "TenantId", "ActorId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_runs_messages_TenantId_ConversationId_MessageId",
                        columns: x => new { x.TenantId, x.ConversationId, x.MessageId },
                        principalSchema: "ai",
                        principalTable: "messages",
                        principalColumns: new[] { "TenantId", "ConversationId", "MessageId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_runs_profile_versions_TenantId_ProfileId_ProfileVersion",
                        columns: x => new { x.TenantId, x.ProfileId, x.ProfileVersion },
                        principalSchema: "ai",
                        principalTable: "profile_versions",
                        principalColumns: new[] { "TenantId", "ProfileId", "Version" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_runs_provider_connections_TenantId_ProviderConnectionId",
                        columns: x => new { x.TenantId, x.ProviderConnectionId },
                        principalSchema: "ai",
                        principalTable: "provider_connections",
                        principalColumns: new[] { "TenantId", "ProviderConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "desired_placements",
                schema: "serving",
                columns: table => new
                {
                    NodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    AssignmentRevision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_desired_placements", x => new { x.NodeId, x.BuildId, x.Kind, x.Ordinal });
                    table.UniqueConstraint("AK_desired_placements_NodeId_TenantId_RepositoryId_BuildId_Kin~", x => new { x.NodeId, x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal });
                    table.CheckConstraint("desired_assignment_revision", "\"AssignmentRevision\" > 0 AND \"Kind\" = 1");
                    table.ForeignKey(
                        name: "FK_desired_placements_artifacts_TenantId_RepositoryId_BuildId_~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal },
                        principalSchema: "indexing",
                        principalTable: "artifacts",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId", "Kind", "Ordinal" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_desired_placements_engine_nodes_NodeId",
                        column: x => x.NodeId,
                        principalSchema: "serving",
                        principalTable: "engine_nodes",
                        principalColumn: "NodeId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dependency_contexts",
                schema: "intelligence",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContextOrdinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    FileOrdinal = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    RefinesContextOrdinal = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_contexts", x => new { x.BuildId, x.ContextOrdinal });
                    table.CheckConstraint("dependency_context_values", "\"ContextOrdinal\" >= 0 AND \"RefinesContextOrdinal\" IS DISTINCT FROM \"ContextOrdinal\"");
                    table.ForeignKey(
                        name: "FK_dependency_contexts_dependency_contexts_BuildId_RefinesCont~",
                        columns: x => new { x.BuildId, x.RefinesContextOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_contexts",
                        principalColumns: new[] { "BuildId", "ContextOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_contexts_dependency_files_BuildId_FileOrdinal",
                        columns: x => new { x.BuildId, x.FileOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_files",
                        principalColumns: new[] { "BuildId", "FileOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_contexts_dependency_versions_TenantId_Repository~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId },
                        principalSchema: "intelligence",
                        principalTable: "dependency_versions",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dependency_packages",
                schema: "intelligence",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    PackageOrdinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    FileOrdinal = table.Column<int>(type: "integer", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    Namespace = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Version = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Location = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    Kind = table.Column<int>(type: "integer", nullable: true),
                    IsDirect = table.Column<bool>(type: "boolean", nullable: true),
                    Directness = table.Column<short>(type: "smallint", nullable: false),
                    SourceKind = table.Column<short>(type: "smallint", nullable: true),
                    Source = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    ReferenceKind = table.Column<short>(type: "smallint", nullable: true),
                    Reference = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ContextOrdinals = table.Column<int[]>(type: "integer[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_packages", x => new { x.BuildId, x.PackageOrdinal });
                    table.CheckConstraint("dependency_package_values", "\"PackageOrdinal\" >= 0 AND \"Ecosystem\" BETWEEN 0 AND 18 AND (\"Kind\" IS NULL OR \"Kind\" BETWEEN 0 AND 4) AND \"Directness\" BETWEEN 0 AND 2 AND (\"SourceKind\" IS NULL OR \"SourceKind\" BETWEEN 0 AND 4) AND (\"ReferenceKind\" IS NULL OR \"ReferenceKind\" BETWEEN 0 AND 5) AND (\"Source\" IS NULL OR \"SourceKind\" IS NOT NULL) AND (\"Reference\" IS NULL OR COALESCE(\"ReferenceKind\" IN (2, 3, 4), false)) AND (\"ReferenceKind\" IS DISTINCT FROM 5 OR COALESCE(\"SourceKind\" IN (3, 4), false))");
                    table.ForeignKey(
                        name: "FK_dependency_packages_dependency_files_BuildId_FileOrdinal",
                        columns: x => new { x.BuildId, x.FileOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_files",
                        principalColumns: new[] { "BuildId", "FileOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_packages_dependency_versions_TenantId_Repository~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId },
                        principalSchema: "intelligence",
                        principalTable: "dependency_versions",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dependency_published_packages",
                schema: "intelligence",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    PackageOrdinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    FileOrdinal = table.Column<int>(type: "integer", nullable: false),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    Namespace = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Source = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_published_packages", x => new { x.BuildId, x.PackageOrdinal });
                    table.CheckConstraint("dependency_published_values", "\"PackageOrdinal\" >= 0 AND \"Ecosystem\" BETWEEN 0 AND 18 AND \"Source\" BETWEEN 0 AND 5");
                    table.ForeignKey(
                        name: "FK_dependency_published_packages_dependency_files_BuildId_File~",
                        columns: x => new { x.BuildId, x.FileOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_files",
                        principalColumns: new[] { "BuildId", "FileOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_published_packages_dependency_versions_TenantId_~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId },
                        principalSchema: "intelligence",
                        principalTable: "dependency_versions",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "events",
                schema: "ai",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExecutionVersion = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    SchemaVersion = table.Column<short>(type: "smallint", nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ai_events", x => new { x.RunId, x.Sequence });
                    table.CheckConstraint("event_identity", "\"Sequence\" > 0 AND \"ExecutionVersion\" >= 0 AND \"Kind\" > 0 AND \"SchemaVersion\" > 0");
                    table.ForeignKey(
                        name: "FK_events_runs_TenantId_RunId",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "ai",
                        principalTable: "runs",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "evidence_citations",
                schema: "ai",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    StartLine = table.Column<int>(type: "integer", nullable: true),
                    EndLine = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_evidence_citations", x => new { x.RunId, x.Number });
                    table.CheckConstraint("evidence_citation_lines", "\"Number\" >= 0 AND (\"StartLine\" IS NULL) = (\"EndLine\" IS NULL) AND (\"StartLine\" IS NULL OR (\"StartLine\" > 0 AND \"EndLine\" >= \"StartLine\"))");
                    table.ForeignKey(
                        name: "FK_evidence_citations_evidence_TenantId_ConversationId_Ordinal",
                        columns: x => new { x.TenantId, x.ConversationId, x.Ordinal },
                        principalSchema: "ai",
                        principalTable: "evidence",
                        principalColumns: new[] { "TenantId", "ConversationId", "Ordinal" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_evidence_citations_runs_TenantId_ConversationId_RunId",
                        columns: x => new { x.TenantId, x.ConversationId, x.RunId },
                        principalSchema: "ai",
                        principalTable: "runs",
                        principalColumns: new[] { "TenantId", "ConversationId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "run_compositions",
                schema: "ai",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    OutputChannel = table.Column<int>(type: "integer", nullable: false),
                    OutputSchema = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_run_compositions", x => x.RunId);
                    table.CheckConstraint("run_composition_channel", "\"OutputChannel\" BETWEEN 0 AND 3");
                    table.CheckConstraint("run_composition_output_schema", "octet_length(\"OutputSchema\") <= 32768");
                    table.ForeignKey(
                        name: "FK_run_compositions_runs_TenantId_RunId",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "ai",
                        principalTable: "runs",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "run_prompts",
                schema: "ai",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Composition = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    PromptHash = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_run_prompts", x => new { x.RunId, x.Composition });
                    table.CheckConstraint("run_prompt_composition", "\"Composition\" BETWEEN 0 AND 2");
                    table.ForeignKey(
                        name: "FK_run_prompts_prompt_definitions_TenantId_PromptHash",
                        columns: x => new { x.TenantId, x.PromptHash },
                        principalSchema: "ai",
                        principalTable: "prompt_definitions",
                        principalColumns: new[] { "TenantId", "Hash" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_run_prompts_runs_TenantId_RunId",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "ai",
                        principalTable: "runs",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "run_tools",
                schema: "ai",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Composition = table.Column<int>(type: "integer", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToolDefinitionHash = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_run_tools", x => new { x.RunId, x.Composition, x.Ordinal });
                    table.CheckConstraint("run_tool_position", "\"Ordinal\" >= 0 AND \"Composition\" BETWEEN 0 AND 2");
                    table.ForeignKey(
                        name: "FK_run_tools_runs_TenantId_RunId",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "ai",
                        principalTable: "runs",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_run_tools_tool_definitions_TenantId_ToolDefinitionHash",
                        columns: x => new { x.TenantId, x.ToolDefinitionHash },
                        principalSchema: "ai",
                        principalTable: "tool_definitions",
                        principalColumns: new[] { "TenantId", "Hash" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "observed_placements",
                schema: "serving",
                columns: table => new
                {
                    NodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    NodeIncarnation = table.Column<Guid>(type: "uuid", nullable: false),
                    AssignmentRevision = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    StateChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DiagnosticCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DiagnosticMessage = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    FailureObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_observed_placements", x => new { x.NodeId, x.BuildId, x.Kind, x.Ordinal });
                    table.CheckConstraint("observed_assignment_state", "\"AssignmentRevision\" > 0 AND \"State\" BETWEEN 1 AND 3");
                    table.ForeignKey(
                        name: "FK_observed_placements_desired_placements_NodeId_TenantId_Repo~",
                        columns: x => new { x.NodeId, x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal },
                        principalSchema: "serving",
                        principalTable: "desired_placements",
                        principalColumns: new[] { "NodeId", "TenantId", "RepositoryId", "BuildId", "Kind", "Ordinal" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_observed_placements_engine_incarnations_NodeId_NodeIncarnat~",
                        columns: x => new { x.NodeId, x.NodeIncarnation },
                        principalSchema: "serving",
                        principalTable: "engine_incarnations",
                        principalColumns: new[] { "NodeId", "Incarnation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dependency_requirements",
                schema: "intelligence",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequirementOrdinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    FileOrdinal = table.Column<int>(type: "integer", nullable: false),
                    FromPackageOrdinal = table.Column<int>(type: "integer", nullable: true),
                    Ecosystem = table.Column<int>(type: "integer", nullable: false),
                    Namespace = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    CanonicalName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Constraint = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: true),
                    ResolvedPackageOrdinal = table.Column<int>(type: "integer", nullable: true),
                    Resolution = table.Column<int>(type: "integer", nullable: true),
                    SourceKind = table.Column<short>(type: "smallint", nullable: true),
                    Source = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    ReferenceKind = table.Column<short>(type: "smallint", nullable: true),
                    Reference = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ContextOrdinal = table.Column<int>(type: "integer", nullable: true),
                    Strength = table.Column<short>(type: "smallint", nullable: true),
                    Version = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    SuppliedValue = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    SuppliedPath = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    SuppliedProperty = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Condition = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    GapKind = table.Column<short>(type: "smallint", nullable: true),
                    GapDetail = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    RecordedByLockfile = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_requirements", x => new { x.BuildId, x.RequirementOrdinal });
                    table.CheckConstraint("dependency_requirement_values", "\"RequirementOrdinal\" >= 0 AND \"Ecosystem\" BETWEEN 0 AND 18 AND (\"Kind\" IS NULL OR \"Kind\" BETWEEN 0 AND 4) AND (\"Resolution\" IS NULL OR \"Resolution\" BETWEEN 0 AND 2) AND (\"Resolution\" IS NULL) = (\"ResolvedPackageOrdinal\" IS NULL) AND (\"SourceKind\" IS NULL OR \"SourceKind\" BETWEEN 0 AND 4) AND (\"ReferenceKind\" IS NULL OR \"ReferenceKind\" BETWEEN 0 AND 5) AND (\"Source\" IS NULL OR \"SourceKind\" IS NOT NULL) AND (\"Reference\" IS NULL OR COALESCE(\"ReferenceKind\" IN (2, 3, 4), false)) AND (\"ReferenceKind\" IS DISTINCT FROM 5 OR COALESCE(\"SourceKind\" IN (3, 4), false)) AND (\"Strength\" IS NULL OR \"Strength\" BETWEEN 0 AND 2) AND (\"GapKind\" IS NULL OR \"GapKind\" BETWEEN 0 AND 4) AND (\"GapKind\" IS NULL) = (\"ReferenceKind\" IS NOT NULL) AND (\"Strength\" IS NOT NULL) = COALESCE(\"ReferenceKind\" IN (0, 1), false) AND (\"Version\" IS NOT NULL OR \"ReferenceKind\" IS DISTINCT FROM 0) AND (\"Version\" IS NULL OR \"ReferenceKind\" = 0 OR \"ReferenceKind\" = 1 AND \"Strength\" = 1) AND num_nulls(\"SuppliedValue\", \"SuppliedPath\") IN (0, 2) AND (\"SuppliedProperty\" IS NULL OR \"SuppliedValue\" IS NOT NULL) AND (\"GapDetail\" IS NULL OR \"GapKind\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_dependency_requirements_dependency_contexts_BuildId_Context~",
                        columns: x => new { x.BuildId, x.ContextOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_contexts",
                        principalColumns: new[] { "BuildId", "ContextOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_requirements_dependency_files_BuildId_FileOrdinal",
                        columns: x => new { x.BuildId, x.FileOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_files",
                        principalColumns: new[] { "BuildId", "FileOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_requirements_dependency_packages_BuildId_FromPac~",
                        columns: x => new { x.BuildId, x.FromPackageOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_packages",
                        principalColumns: new[] { "BuildId", "PackageOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_requirements_dependency_packages_BuildId_Resolve~",
                        columns: x => new { x.BuildId, x.ResolvedPackageOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_packages",
                        principalColumns: new[] { "BuildId", "PackageOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_requirements_dependency_versions_TenantId_Reposi~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId },
                        principalSchema: "intelligence",
                        principalTable: "dependency_versions",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dependency_hashes",
                schema: "intelligence",
                columns: table => new
                {
                    BuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    HashOrdinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<long>(type: "bigint", nullable: false),
                    FileOrdinal = table.Column<int>(type: "integer", nullable: false),
                    PackageOrdinal = table.Column<int>(type: "integer", nullable: true),
                    RequirementOrdinal = table.Column<int>(type: "integer", nullable: true),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Version = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    Algorithm = table.Column<short>(type: "smallint", nullable: true),
                    Value = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dependency_hashes", x => new { x.BuildId, x.HashOrdinal });
                    table.CheckConstraint("dependency_hash_values", "\"HashOrdinal\" >= 0 AND \"Kind\" BETWEEN 0 AND 16 AND (\"Algorithm\" IS NULL OR \"Algorithm\" BETWEEN 0 AND 3) AND num_nonnulls(\"PackageOrdinal\", \"RequirementOrdinal\", \"Name\") = 1 AND (\"Name\" IS NULL) = (\"Version\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_dependency_hashes_dependency_files_BuildId_FileOrdinal",
                        columns: x => new { x.BuildId, x.FileOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_files",
                        principalColumns: new[] { "BuildId", "FileOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_hashes_dependency_packages_BuildId_PackageOrdinal",
                        columns: x => new { x.BuildId, x.PackageOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_packages",
                        principalColumns: new[] { "BuildId", "PackageOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_hashes_dependency_requirements_BuildId_Requireme~",
                        columns: x => new { x.BuildId, x.RequirementOrdinal },
                        principalSchema: "intelligence",
                        principalTable: "dependency_requirements",
                        principalColumns: new[] { "BuildId", "RequirementOrdinal" });
                    table.ForeignKey(
                        name: "FK_dependency_hashes_dependency_versions_TenantId_RepositoryId~",
                        columns: x => new { x.TenantId, x.RepositoryId, x.BuildId },
                        principalSchema: "intelligence",
                        principalTable: "dependency_versions",
                        principalColumns: new[] { "TenantId", "RepositoryId", "BuildId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_instances",
                schema: "ai",
                columns: table => new
                {
                    AgentInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentInvocationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ParentInstanceId = table.Column<Guid>(type: "uuid", nullable: true),
                    Depth = table.Column<int>(type: "integer", nullable: false),
                    Mode = table.Column<int>(type: "integer", nullable: false),
                    Composition = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Deadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsecutiveRecoveries = table.Column<int>(type: "integer", nullable: false),
                    FinalCallReserved = table.Column<bool>(type: "boolean", nullable: false),
                    FailureCategory = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CancelRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndedCompletionId = table.Column<Guid>(type: "uuid", nullable: true),
                    EndedDigest = table.Column<byte[]>(type: "bytea", nullable: true),
                    ExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Failures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LeaseEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LeaseOwner = table.Column<Guid>(type: "uuid", nullable: true),
                    SettleFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    SettleRetryAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SettledEpoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    Takeovers = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_instances", x => x.AgentInstanceId);
                    table.UniqueConstraint("AK_agent_instances_TenantId_RunId_AgentInstanceId", x => new { x.TenantId, x.RunId, x.AgentInstanceId });
                    table.CheckConstraint("agent_instance_state", "\"Mode\" BETWEEN 0 AND 1 AND \"State\" BETWEEN 0 AND 6 AND \"Depth\" BETWEEN 0 AND 3 AND \"ConsecutiveRecoveries\" >= 0 AND (\"Depth\" = 0) = (\"ParentInvocationId\" IS NULL) AND (\"ParentInvocationId\" IS NULL) = (\"ParentInstanceId\" IS NULL) AND \"Composition\" BETWEEN 0 AND 2 AND (\"Depth\" > 0 OR \"Composition\" = 0)");
                    table.ForeignKey(
                        name: "FK_agent_instances_agent_instances_TenantId_RunId_ParentInstan~",
                        columns: x => new { x.TenantId, x.RunId, x.ParentInstanceId },
                        principalSchema: "ai",
                        principalTable: "agent_instances",
                        principalColumns: new[] { "TenantId", "RunId", "AgentInstanceId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_agent_instances_runs_TenantId_RunId",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "ai",
                        principalTable: "runs",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "attempts",
                schema: "ai",
                columns: table => new
                {
                    AgentInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExecutionVersion = table.Column<long>(type: "bigint", nullable: false),
                    ExecutorId = table.Column<Guid>(type: "uuid", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: true),
                    FailureCategory = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ToolCallCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_attempts", x => new { x.AgentInstanceId, x.AttemptNumber });
                    table.UniqueConstraint("AK_attempts_TenantId_AgentInstanceId_AttemptNumber", x => new { x.TenantId, x.AgentInstanceId, x.AttemptNumber });
                    table.CheckConstraint("attempt_identity", "\"AttemptNumber\" > 0 AND \"ExecutionVersion\" > 0 AND \"ToolCallCount\" >= 0 AND (\"Outcome\" IS NULL OR \"Outcome\" BETWEEN 0 AND 4) AND (\"Outcome\" IS NULL) = (\"EndedAt\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_attempts_agent_instances_TenantId_RunId_AgentInstanceId",
                        columns: x => new { x.TenantId, x.RunId, x.AgentInstanceId },
                        principalSchema: "ai",
                        principalTable: "agent_instances",
                        principalColumns: new[] { "TenantId", "RunId", "AgentInstanceId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tool_invocations",
                schema: "ai",
                columns: table => new
                {
                    ToolInvocationId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentInvocationId = table.Column<Guid>(type: "uuid", nullable: true),
                    StepNumber = table.Column<int>(type: "integer", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    ErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ResultCount = table.Column<int>(type: "integer", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tool_invocations", x => x.ToolInvocationId);
                    table.UniqueConstraint("AK_tool_invocations_TenantId_RunId_ToolInvocationId", x => new { x.TenantId, x.RunId, x.ToolInvocationId });
                    table.UniqueConstraint("AK_tool_invocations_TenantId_ToolInvocationId", x => new { x.TenantId, x.ToolInvocationId });
                    table.CheckConstraint("tool_invocation_state", "\"Kind\" BETWEEN 0 AND 2 AND \"State\" BETWEEN 0 AND 2 AND \"StepNumber\" > 0 AND \"Ordinal\" >= 0 AND (\"ResultCount\" IS NULL OR \"ResultCount\" >= 0) AND (\"State\" = 0) = (\"CompletedAt\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_tool_invocations_agent_instances_TenantId_RunId_AgentInstan~",
                        columns: x => new { x.TenantId, x.RunId, x.AgentInstanceId },
                        principalSchema: "ai",
                        principalTable: "agent_instances",
                        principalColumns: new[] { "TenantId", "RunId", "AgentInstanceId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tool_invocations_tool_invocations_TenantId_RunId_ParentInvo~",
                        columns: x => new { x.TenantId, x.RunId, x.ParentInvocationId },
                        principalSchema: "ai",
                        principalTable: "tool_invocations",
                        principalColumns: new[] { "TenantId", "RunId", "ToolInvocationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "model_calls",
                schema: "ai",
                columns: table => new
                {
                    CallId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    ExecutionVersion = table.Column<long>(type: "bigint", nullable: false),
                    StepNumber = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    ProviderConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CostEstimate = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    Cost = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: true),
                    CostSource = table.Column<int>(type: "integer", nullable: true),
                    InputTokens = table.Column<long>(type: "bigint", nullable: true),
                    OutputTokens = table.Column<long>(type: "bigint", nullable: true),
                    CacheReadTokens = table.Column<long>(type: "bigint", nullable: true),
                    CacheWriteTokens = table.Column<long>(type: "bigint", nullable: true),
                    ReasoningTokens = table.Column<long>(type: "bigint", nullable: true),
                    AdmittedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SettledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_model_calls", x => x.CallId);
                    table.CheckConstraint("model_call_state", "\"StepNumber\" > 0 AND \"Kind\" BETWEEN 0 AND 2 AND \"State\" BETWEEN 0 AND 2 AND \"CostEstimate\" >= 0 AND (\"State\" = 0) = (\"SettledAt\" IS NULL) AND (\"Cost\" IS NULL OR \"Cost\" >= 0) AND (\"Cost\" IS NULL) = (\"CostSource\" IS NULL)");
                    table.CheckConstraint("model_call_usage", "coalesce(\"InputTokens\", 0) >= 0 AND coalesce(\"OutputTokens\", 0) >= 0 AND coalesce(\"CacheReadTokens\", 0) >= 0 AND coalesce(\"CacheWriteTokens\", 0) >= 0 AND coalesce(\"ReasoningTokens\", 0) >= 0");
                    table.ForeignKey(
                        name: "FK_model_calls_agent_instances_TenantId_RunId_AgentInstanceId",
                        columns: x => new { x.TenantId, x.RunId, x.AgentInstanceId },
                        principalSchema: "ai",
                        principalTable: "agent_instances",
                        principalColumns: new[] { "TenantId", "RunId", "AgentInstanceId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_model_calls_attempts_TenantId_AgentInstanceId_AttemptNumber",
                        columns: x => new { x.TenantId, x.AgentInstanceId, x.AttemptNumber },
                        principalSchema: "ai",
                        principalTable: "attempts",
                        principalColumns: new[] { "TenantId", "AgentInstanceId", "AttemptNumber" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_model_calls_provider_connections_TenantId_ProviderConnectio~",
                        columns: x => new { x.TenantId, x.ProviderConnectionId },
                        principalSchema: "ai",
                        principalTable: "provider_connections",
                        principalColumns: new[] { "TenantId", "ProviderConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "evidence_occurrences",
                schema: "ai",
                columns: table => new
                {
                    ToolInvocationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Rank = table.Column<int>(type: "integer", nullable: false),
                    Lines = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_evidence_occurrences", x => new { x.ToolInvocationId, x.Ordinal });
                    table.CheckConstraint("evidence_occurrence_rank", "\"Rank\" >= 0");
                    table.ForeignKey(
                        name: "FK_evidence_occurrences_evidence_TenantId_ConversationId_Ordin~",
                        columns: x => new { x.TenantId, x.ConversationId, x.Ordinal },
                        principalSchema: "ai",
                        principalTable: "evidence",
                        principalColumns: new[] { "TenantId", "ConversationId", "Ordinal" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_evidence_occurrences_runs_TenantId_ConversationId_RunId",
                        columns: x => new { x.TenantId, x.ConversationId, x.RunId },
                        principalSchema: "ai",
                        principalTable: "runs",
                        principalColumns: new[] { "TenantId", "ConversationId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_evidence_occurrences_tool_invocations_TenantId_RunId_ToolIn~",
                        columns: x => new { x.TenantId, x.RunId, x.ToolInvocationId },
                        principalSchema: "ai",
                        principalTable: "tool_invocations",
                        principalColumns: new[] { "TenantId", "RunId", "ToolInvocationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "transcript",
                schema: "ai",
                columns: table => new
                {
                    AgentInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    StepNumber = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    Text = table.Column<string>(type: "text", nullable: true),
                    Provider = table.Column<int>(type: "integer", nullable: true),
                    Endpoint = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Continuation = table.Column<string>(type: "text", nullable: true),
                    ToolInvocationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ToolName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Arguments = table.Column<string>(type: "text", nullable: true),
                    Content = table.Column<string>(type: "text", nullable: true),
                    IsError = table.Column<bool>(type: "boolean", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_transcript", x => new { x.AgentInstanceId, x.Ordinal });
                    table.CheckConstraint("transcript_position", "\"Ordinal\" > 0 AND \"StepNumber\" >= 0");
                    table.ForeignKey(
                        name: "FK_transcript_agent_instances_TenantId_RunId_AgentInstanceId",
                        columns: x => new { x.TenantId, x.RunId, x.AgentInstanceId },
                        principalSchema: "ai",
                        principalTable: "agent_instances",
                        principalColumns: new[] { "TenantId", "RunId", "AgentInstanceId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_transcript_tool_invocations_TenantId_ToolInvocationId",
                        columns: x => new { x.TenantId, x.ToolInvocationId },
                        principalSchema: "ai",
                        principalTable: "tool_invocations",
                        principalColumns: new[] { "TenantId", "ToolInvocationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "waits",
                schema: "ai",
                columns: table => new
                {
                    WaitId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToolInvocationId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: true),
                    Deadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    Result = table.Column<string>(type: "character varying(65536)", maxLength: 65536, nullable: true),
                    ResultHash = table.Column<byte[]>(type: "bytea", nullable: true),
                    ChildInstanceId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_waits", x => x.WaitId);
                    table.CheckConstraint("wait_state", "\"State\" BETWEEN 0 AND 1 AND (\"State\" = 0) = (\"Outcome\" IS NULL) AND (\"State\" = 0) = (\"ResolvedAt\" IS NULL) AND (\"Outcome\" IS NULL OR \"Outcome\" BETWEEN 0 AND 3)");
                    table.ForeignKey(
                        name: "FK_waits_agent_instances_TenantId_RunId_AgentInstanceId",
                        columns: x => new { x.TenantId, x.RunId, x.AgentInstanceId },
                        principalSchema: "ai",
                        principalTable: "agent_instances",
                        principalColumns: new[] { "TenantId", "RunId", "AgentInstanceId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_waits_agent_instances_TenantId_RunId_ChildInstanceId",
                        columns: x => new { x.TenantId, x.RunId, x.ChildInstanceId },
                        principalSchema: "ai",
                        principalTable: "agent_instances",
                        principalColumns: new[] { "TenantId", "RunId", "AgentInstanceId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_waits_tool_invocations_TenantId_RunId_ToolInvocationId",
                        columns: x => new { x.TenantId, x.RunId, x.ToolInvocationId },
                        principalSchema: "ai",
                        principalTable: "tool_invocations",
                        principalColumns: new[] { "TenantId", "RunId", "ToolInvocationId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "workspace_files",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    MediaType = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ByteSize = table.Column<long>(type: "bigint", nullable: false),
                    LineCount = table.Column<int>(type: "integer", nullable: false),
                    ContentHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    Content = table.Column<byte[]>(type: "bytea", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    ToolInvocationId = table.Column<Guid>(type: "uuid", nullable: true),
                    WritePosition = table.Column<int>(type: "integer", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspace_files", x => new { x.TenantId, x.WorkspaceId, x.Path, x.Version });
                    table.UniqueConstraint("AK_workspace_files_TenantId_ConversationId_WorkspaceId_Path_Ve~", x => new { x.TenantId, x.ConversationId, x.WorkspaceId, x.Path, x.Version });
                    table.CheckConstraint("workspace_file_identity", "\"Version\" > 0 AND \"ByteSize\" = octet_length(\"Content\") AND octet_length(\"ContentHash\") = 32 AND char_length(\"Path\") BETWEEN 1 AND 1024 AND \"LineCount\" >= 0 AND (\"ToolInvocationId\" IS NULL) = (\"WritePosition\" IS NULL) AND (\"ToolInvocationId\" IS NULL OR \"RunId\" IS NOT NULL) AND (\"WritePosition\" IS NULL OR \"WritePosition\" >= 0)");
                    table.ForeignKey(
                        name: "FK_workspace_files_runs_TenantId_ConversationId_RunId",
                        columns: x => new { x.TenantId, x.ConversationId, x.RunId },
                        principalSchema: "ai",
                        principalTable: "runs",
                        principalColumns: new[] { "TenantId", "ConversationId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_workspace_files_tool_invocations_TenantId_RunId_ToolInvocat~",
                        columns: x => new { x.TenantId, x.RunId, x.ToolInvocationId },
                        principalSchema: "ai",
                        principalTable: "tool_invocations",
                        principalColumns: new[] { "TenantId", "RunId", "ToolInvocationId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_workspace_files_workspaces_TenantId_ConversationId_Workspac~",
                        columns: x => new { x.TenantId, x.ConversationId, x.WorkspaceId },
                        principalSchema: "ai",
                        principalTable: "workspaces",
                        principalColumns: new[] { "TenantId", "ConversationId", "WorkspaceId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "artifacts",
                schema: "ai",
                columns: table => new
                {
                    ArtifactId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToolInvocationId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Format = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ai_artifacts", x => x.ArtifactId);
                    table.CheckConstraint("artifact_identity", "\"Version\" > 0 AND \"Format\" = 0 AND char_length(\"Name\") BETWEEN 1 AND 200");
                    table.ForeignKey(
                        name: "FK_artifacts_runs_TenantId_ConversationId_RunId",
                        columns: x => new { x.TenantId, x.ConversationId, x.RunId },
                        principalSchema: "ai",
                        principalTable: "runs",
                        principalColumns: new[] { "TenantId", "ConversationId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_artifacts_tool_invocations_TenantId_RunId_ToolInvocationId",
                        columns: x => new { x.TenantId, x.RunId, x.ToolInvocationId },
                        principalSchema: "ai",
                        principalTable: "tool_invocations",
                        principalColumns: new[] { "TenantId", "RunId", "ToolInvocationId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_artifacts_workspace_files_TenantId_ConversationId_Workspace~",
                        columns: x => new { x.TenantId, x.ConversationId, x.WorkspaceId, x.Path, x.Version },
                        principalSchema: "ai",
                        principalTable: "workspace_files",
                        principalColumns: new[] { "TenantId", "ConversationId", "WorkspaceId", "Path", "Version" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "file_citations",
                schema: "ai",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    StartLine = table.Column<int>(type: "integer", nullable: true),
                    EndLine = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_citations", x => new { x.TenantId, x.WorkspaceId, x.Path, x.Version, x.Number });
                    table.CheckConstraint("file_citation_lines", "\"Number\" >= 0 AND (\"StartLine\" IS NULL) = (\"EndLine\" IS NULL) AND (\"StartLine\" IS NULL OR (\"StartLine\" > 0 AND \"EndLine\" >= \"StartLine\"))");
                    table.ForeignKey(
                        name: "FK_file_citations_evidence_TenantId_ConversationId_Ordinal",
                        columns: x => new { x.TenantId, x.ConversationId, x.Ordinal },
                        principalSchema: "ai",
                        principalTable: "evidence",
                        principalColumns: new[] { "TenantId", "ConversationId", "Ordinal" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_file_citations_workspace_files_TenantId_ConversationId_Work~",
                        columns: x => new { x.TenantId, x.ConversationId, x.WorkspaceId, x.Path, x.Version },
                        principalSchema: "ai",
                        principalTable: "workspace_files",
                        principalColumns: new[] { "TenantId", "ConversationId", "WorkspaceId", "Path", "Version" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                schema: "serving",
                table: "policy",
                columns: new[] { "Id", "ReplicaCount", "RetentionSeconds", "Revision" },
                values: new object[] { 1, 1, 300, 1L });

            migrationBuilder.CreateIndex(
                name: "IX_advisory_affected_Ecosystem_CanonicalName",
                schema: "intelligence",
                table: "advisory_affected",
                columns: new[] { "Ecosystem", "CanonicalName" });

            migrationBuilder.CreateIndex(
                name: "IX_advisory_group_members_GroupId",
                schema: "intelligence",
                table: "advisory_group_members",
                column: "GroupId");

            migrationBuilder.CreateIndex(
                name: "IX_advisory_groups_MergedIntoGroupId",
                schema: "intelligence",
                table: "advisory_groups",
                column: "MergedIntoGroupId",
                filter: "\"MergedIntoGroupId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_advisory_groups_SplitFromGroupId",
                schema: "intelligence",
                table: "advisory_groups",
                column: "SplitFromGroupId",
                filter: "\"SplitFromGroupId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_advisory_record_links_alias_target",
                schema: "intelligence",
                table: "advisory_record_links",
                column: "Target",
                filter: "\"Kind\" = 0");

            migrationBuilder.CreateIndex(
                name: "ix_agent_instances_DueAt_due",
                schema: "ai",
                table: "agent_instances",
                column: "DueAt",
                filter: "\"LeaseExpiresAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_agent_instances_LeaseExpiresAt_expiry",
                schema: "ai",
                table: "agent_instances",
                column: "LeaseExpiresAt",
                filter: "\"LeaseExpiresAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_agent_instances_root",
                schema: "ai",
                table: "agent_instances",
                column: "RunId",
                unique: true,
                filter: "\"ParentInvocationId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_agent_instances_TenantId_RunId_ParentInstanceId",
                schema: "ai",
                table: "agent_instances",
                columns: new[] { "TenantId", "RunId", "ParentInstanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_agent_instances_TenantId_RunId_ParentInvocationId",
                schema: "ai",
                table: "agent_instances",
                columns: new[] { "TenantId", "RunId", "ParentInvocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_applications_ClientId",
                schema: "oauth",
                table: "applications",
                column: "ClientId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_TenantId_ConversationId",
                schema: "ai",
                table: "artifacts",
                columns: new[] { "TenantId", "ConversationId" });

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_TenantId_ConversationId_RunId",
                schema: "ai",
                table: "artifacts",
                columns: new[] { "TenantId", "ConversationId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_TenantId_ConversationId_WorkspaceId_Path_Version",
                schema: "ai",
                table: "artifacts",
                columns: new[] { "TenantId", "ConversationId", "WorkspaceId", "Path", "Version" });

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_TenantId_RunId_ToolInvocationId",
                schema: "ai",
                table: "artifacts",
                columns: new[] { "TenantId", "RunId", "ToolInvocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_TenantId_RunId_WorkspaceId_Path_Version",
                schema: "ai",
                table: "artifacts",
                columns: new[] { "TenantId", "RunId", "WorkspaceId", "Path", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_TenantId_ToolInvocationId",
                schema: "ai",
                table: "artifacts",
                columns: new[] { "TenantId", "ToolInvocationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_ArtifactId",
                schema: "indexing",
                table: "artifacts",
                column: "ArtifactId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_TenantId_RepositoryId_BuildId_AttemptNumber",
                schema: "indexing",
                table: "artifacts",
                columns: new[] { "TenantId", "RepositoryId", "BuildId", "AttemptNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_attempts_AgentInstanceId_ExecutionVersion",
                schema: "ai",
                table: "attempts",
                columns: new[] { "AgentInstanceId", "ExecutionVersion" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_attempts_TenantId_RunId_AgentInstanceId",
                schema: "ai",
                table: "attempts",
                columns: new[] { "TenantId", "RunId", "AgentInstanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_authorization_interaction_uses_ExpiresAt",
                schema: "oauth",
                table: "authorization_interaction_uses",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_authorizations_ApplicationId_Status_Subject_Type",
                schema: "oauth",
                table: "authorizations",
                columns: new[] { "ApplicationId", "Status", "Subject", "Type" });

            migrationBuilder.CreateIndex(
                name: "IX_browser_tickets_ExpiresAt",
                schema: "system",
                table: "browser_tickets",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_browser_tickets_SessionId",
                schema: "system",
                table: "browser_tickets",
                column: "SessionId");

            migrationBuilder.CreateIndex(
                name: "IX_build_attempts_OutputKeyPrefix",
                schema: "indexing",
                table: "build_attempts",
                column: "OutputKeyPrefix");

            migrationBuilder.CreateIndex(
                name: "IX_build_attempts_StorageState_State",
                schema: "indexing",
                table: "build_attempts",
                columns: new[] { "StorageState", "State" },
                filter: "\"StorageState\" <> 2");

            migrationBuilder.CreateIndex(
                name: "IX_build_attempts_TenantId_CompletionCapacityHeld",
                schema: "indexing",
                table: "build_attempts",
                columns: new[] { "TenantId", "CompletionCapacityHeld" },
                filter: "\"CompletionCapacityHeld\"");

            migrationBuilder.CreateIndex(
                name: "IX_build_attempts_TenantId_RepositoryId_CompletedAt",
                schema: "indexing",
                table: "build_attempts",
                columns: new[] { "TenantId", "RepositoryId", "CompletedAt" },
                filter: "\"State\" = 1");

            migrationBuilder.CreateIndex(
                name: "ix_build_attempts_ValidationDueAt_due",
                schema: "indexing",
                table: "build_attempts",
                column: "ValidationDueAt",
                filter: "\"ValidationLeaseExpiresAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_build_attempts_ValidationLeaseExpiresAt_expiry",
                schema: "indexing",
                table: "build_attempts",
                column: "ValidationLeaseExpiresAt",
                filter: "\"ValidationLeaseExpiresAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_build_attempts_WorkerId_WorkerIncarnation_State",
                schema: "indexing",
                table: "build_attempts",
                columns: new[] { "WorkerId", "WorkerIncarnation", "State" });

            migrationBuilder.CreateIndex(
                name: "ix_builds_DueAt_due",
                schema: "indexing",
                table: "builds",
                column: "DueAt",
                filter: "\"LeaseExpiresAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_builds_LeaseExpiresAt_expiry",
                schema: "indexing",
                table: "builds",
                column: "LeaseExpiresAt",
                filter: "\"LeaseExpiresAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_builds_LeaseOutstanding_settle",
                schema: "indexing",
                table: "builds",
                columns: new[] { "LeaseOutstanding", "LeaseExpiresAt" },
                filter: "\"LeaseExpiresAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_builds_RepositoryId_Generation",
                schema: "indexing",
                table: "builds",
                columns: new[] { "RepositoryId", "Generation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_builds_RequestedAt",
                schema: "indexing",
                table: "builds",
                column: "RequestedAt",
                filter: "\"Origin\" = 3");

            migrationBuilder.CreateIndex(
                name: "IX_builds_State_RequestedAt_BuildId",
                schema: "indexing",
                table: "builds",
                columns: new[] { "State", "RequestedAt", "BuildId" });

            migrationBuilder.CreateIndex(
                name: "IX_builds_TenantId_RepositoryId_RequestIdempotencyKey",
                schema: "indexing",
                table: "builds",
                columns: new[] { "TenantId", "RepositoryId", "RequestIdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_builds_TenantId_RequestedBy",
                schema: "indexing",
                table: "builds",
                columns: new[] { "TenantId", "RequestedBy" });

            migrationBuilder.CreateIndex(
                name: "IX_cache_purges_CreatedAt",
                schema: "indexing",
                table: "cache_purges",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_change_check_runs_TenantId_ForgeConnectionId",
                schema: "catalog",
                table: "change_check_runs",
                columns: new[] { "TenantId", "ForgeConnectionId" },
                unique: true,
                filter: "\"State\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_change_check_runs_TenantId_ForgeConnectionId_StartedAt",
                schema: "catalog",
                table: "change_check_runs",
                columns: new[] { "TenantId", "ForgeConnectionId", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_change_feed_CreatedAt",
                schema: "system",
                table: "change_feed",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_change_feed_TransactionId",
                schema: "system",
                table: "change_feed",
                column: "TransactionId");

            migrationBuilder.CreateIndex(
                name: "IX_client_assertion_uses_ExpiresAt",
                schema: "oauth",
                table: "client_assertion_uses",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_client_connection_repositories_TenantId_RepositoryId",
                schema: "oauth",
                table: "client_connection_repositories",
                columns: new[] { "TenantId", "RepositoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_client_connections_AbsoluteExpiresAt",
                schema: "oauth",
                table: "client_connections",
                column: "AbsoluteExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_client_connections_AuthorizationId",
                schema: "oauth",
                table: "client_connections",
                column: "AuthorizationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_client_connections_ClientId",
                schema: "oauth",
                table: "client_connections",
                column: "ClientId",
                unique: true,
                filter: "\"Kind\" = 1");

            migrationBuilder.CreateIndex(
                name: "IX_client_connections_TenantId_ActorId_Kind",
                schema: "oauth",
                table: "client_connections",
                columns: new[] { "TenantId", "ActorId", "Kind" });

            migrationBuilder.CreateIndex(
                name: "IX_client_consents_TenantId_ActorId_ClientId_Resource",
                schema: "oauth",
                table: "client_consents",
                columns: new[] { "TenantId", "ActorId", "ClientId", "Resource" });

            migrationBuilder.CreateIndex(
                name: "IX_conversations_deleted",
                schema: "ai",
                table: "conversations",
                column: "LastActivityAt",
                filter: "\"State\" = 1");

            migrationBuilder.CreateIndex(
                name: "IX_conversations_TenantId_OwnerActorId_Source_LastActivityAt",
                schema: "ai",
                table: "conversations",
                columns: new[] { "TenantId", "OwnerActorId", "Source", "LastActivityAt" });

            migrationBuilder.CreateIndex(
                name: "IX_credential_fingerprint_keys_TenantId_SecretId",
                schema: "indexing",
                table: "credential_fingerprint_keys",
                columns: new[] { "TenantId", "SecretId" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_contexts_BuildId_FileOrdinal",
                schema: "intelligence",
                table: "dependency_contexts",
                columns: new[] { "BuildId", "FileOrdinal" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_contexts_BuildId_RefinesContextOrdinal",
                schema: "intelligence",
                table: "dependency_contexts",
                columns: new[] { "BuildId", "RefinesContextOrdinal" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_directory_findings_TenantId_Ecosystem_CanonicalN~",
                schema: "intelligence",
                table: "dependency_directory_findings",
                columns: new[] { "TenantId", "Ecosystem", "CanonicalName" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_directory_gaps_by_ecosystem",
                schema: "intelligence",
                table: "dependency_directory_gaps",
                columns: new[] { "TenantId", "Ecosystem", "RepositoryId" })
                .Annotation("Npgsql:IndexInclude", new[] { "Kind", "Files" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_directory_repositories_TenantId_Ordinal",
                schema: "intelligence",
                table: "dependency_directory_repositories",
                columns: new[] { "TenantId", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_dependency_directory_uses_by_package",
                schema: "intelligence",
                table: "dependency_directory_uses",
                columns: new[] { "TenantId", "Ecosystem", "CanonicalName", "RepositoryId" })
                .Annotation("Npgsql:IndexInclude", new[] { "Name" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_hashes_BuildId_FileOrdinal",
                schema: "intelligence",
                table: "dependency_hashes",
                columns: new[] { "BuildId", "FileOrdinal" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_hashes_BuildId_PackageOrdinal",
                schema: "intelligence",
                table: "dependency_hashes",
                columns: new[] { "BuildId", "PackageOrdinal" },
                filter: "\"PackageOrdinal\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_dependency_hashes_BuildId_RequirementOrdinal",
                schema: "intelligence",
                table: "dependency_hashes",
                columns: new[] { "BuildId", "RequirementOrdinal" },
                filter: "\"RequirementOrdinal\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_dependency_packages_BuildId_FileOrdinal",
                schema: "intelligence",
                table: "dependency_packages",
                columns: new[] { "BuildId", "FileOrdinal" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_projections_TenantId_RepositoryId_AppliedBuildId",
                schema: "intelligence",
                table: "dependency_projections",
                columns: new[] { "TenantId", "RepositoryId", "AppliedBuildId" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_projections_TenantId_RepositoryId_DesiredBuildId",
                schema: "intelligence",
                table: "dependency_projections",
                columns: new[] { "TenantId", "RepositoryId", "DesiredBuildId" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_published_packages_BuildId_FileOrdinal",
                schema: "intelligence",
                table: "dependency_published_packages",
                columns: new[] { "BuildId", "FileOrdinal" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_requirements_BuildId_ContextOrdinal",
                schema: "intelligence",
                table: "dependency_requirements",
                columns: new[] { "BuildId", "ContextOrdinal" },
                filter: "\"ContextOrdinal\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_dependency_requirements_BuildId_FileOrdinal",
                schema: "intelligence",
                table: "dependency_requirements",
                columns: new[] { "BuildId", "FileOrdinal" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_requirements_BuildId_FromPackageOrdinal",
                schema: "intelligence",
                table: "dependency_requirements",
                columns: new[] { "BuildId", "FromPackageOrdinal" },
                filter: "\"FromPackageOrdinal\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_dependency_requirements_BuildId_ResolvedPackageOrdinal",
                schema: "intelligence",
                table: "dependency_requirements",
                columns: new[] { "BuildId", "ResolvedPackageOrdinal" },
                filter: "\"ResolvedPackageOrdinal\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_dependency_requirements_root_by_build",
                schema: "intelligence",
                table: "dependency_requirements",
                columns: new[] { "BuildId", "Ecosystem", "CanonicalName" },
                filter: "\"FromPackageOrdinal\" IS NULL")
                .Annotation("Npgsql:IndexInclude", new[] { "TenantId", "Name" });

            migrationBuilder.CreateIndex(
                name: "IX_dependency_workspace_packages_ranking",
                schema: "intelligence",
                table: "dependency_workspace_packages",
                columns: new[] { "TenantId", "MaxRank", "Repositories", "CanonicalName", "Ecosystem" },
                descending: new[] { false, true, true, false, false });

            migrationBuilder.CreateIndex(
                name: "IX_desired_placements_TenantId_RepositoryId",
                schema: "serving",
                table: "desired_placements",
                columns: new[] { "TenantId", "RepositoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_desired_placements_TenantId_RepositoryId_BuildId_Kind_Ordin~",
                schema: "serving",
                table: "desired_placements",
                columns: new[] { "TenantId", "RepositoryId", "BuildId", "Kind", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_discovery_links_TenantId_RepositoryId",
                schema: "catalog",
                table: "discovery_links",
                columns: new[] { "TenantId", "RepositoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_discovery_links_TenantId_RuleId_LastSeenRunId",
                schema: "catalog",
                table: "discovery_links",
                columns: new[] { "TenantId", "RuleId", "LastSeenRunId" });

            migrationBuilder.CreateIndex(
                name: "IX_discovery_rule_entries_TenantId_RepositoryId",
                schema: "catalog",
                table: "discovery_rule_entries",
                columns: new[] { "TenantId", "RepositoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_discovery_rules_TenantId_ForgeConnectionId",
                schema: "catalog",
                table: "discovery_rules",
                columns: new[] { "TenantId", "ForgeConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_discovery_runs_active",
                schema: "catalog",
                table: "discovery_runs",
                columns: new[] { "TenantId", "RuleId" },
                unique: true,
                filter: "\"State\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_discovery_runs_TenantId_RuleId_Generation",
                schema: "catalog",
                table: "discovery_runs",
                columns: new[] { "TenantId", "RuleId", "Generation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_discovery_runs_TenantId_StartedAt",
                schema: "catalog",
                table: "discovery_runs",
                columns: new[] { "TenantId", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_dpop_proof_uses_ExpiresAt",
                schema: "oauth",
                table: "dpop_proof_uses",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_event_references_TenantId_Kind_Key_CreatedAt_AuditEventId",
                schema: "audit",
                table: "event_references",
                columns: new[] { "TenantId", "Kind", "Key", "CreatedAt", "AuditEventId" });

            migrationBuilder.CreateIndex(
                name: "IX_events_TenantId_RunId",
                schema: "ai",
                table: "events",
                columns: new[] { "TenantId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_events_ChangeSetId",
                schema: "audit",
                table: "events",
                column: "ChangeSetId");

            migrationBuilder.CreateIndex(
                name: "IX_events_TenantId_Action_CreatedAt_AuditEventId",
                schema: "audit",
                table: "events",
                columns: new[] { "TenantId", "Action", "CreatedAt", "AuditEventId" });

            migrationBuilder.CreateIndex(
                name: "IX_events_TenantId_ActorId_CreatedAt_AuditEventId",
                schema: "audit",
                table: "events",
                columns: new[] { "TenantId", "ActorId", "CreatedAt", "AuditEventId" });

            migrationBuilder.CreateIndex(
                name: "IX_events_TenantId_CreatedAt_AuditEventId",
                schema: "audit",
                table: "events",
                columns: new[] { "TenantId", "CreatedAt", "AuditEventId" });

            migrationBuilder.CreateIndex(
                name: "IX_evidence_ConversationId_Kind_RepositoryId_Revision_Path_Adv~",
                schema: "ai",
                table: "evidence",
                columns: new[] { "ConversationId", "Kind", "RepositoryId", "Revision", "Path", "Advisory", "FindingId" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_evidence_citations_TenantId_ConversationId_Ordinal",
                schema: "ai",
                table: "evidence_citations",
                columns: new[] { "TenantId", "ConversationId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_evidence_citations_TenantId_ConversationId_RunId",
                schema: "ai",
                table: "evidence_citations",
                columns: new[] { "TenantId", "ConversationId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_evidence_occurrences_TenantId_ConversationId_Ordinal",
                schema: "ai",
                table: "evidence_occurrences",
                columns: new[] { "TenantId", "ConversationId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_evidence_occurrences_TenantId_ConversationId_RunId",
                schema: "ai",
                table: "evidence_occurrences",
                columns: new[] { "TenantId", "ConversationId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_evidence_occurrences_TenantId_RunId_ToolInvocationId",
                schema: "ai",
                table: "evidence_occurrences",
                columns: new[] { "TenantId", "RunId", "ToolInvocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_external_identities_ActorId",
                schema: "identity",
                table: "external_identities",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_file_citations_TenantId_ConversationId_Ordinal",
                schema: "ai",
                table: "file_citations",
                columns: new[] { "TenantId", "ConversationId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_file_citations_TenantId_ConversationId_WorkspaceId_Path_Ver~",
                schema: "ai",
                table: "file_citations",
                columns: new[] { "TenantId", "ConversationId", "WorkspaceId", "Path", "Version" });

            migrationBuilder.CreateIndex(
                name: "IX_forge_connections_BudgetScope",
                schema: "catalog",
                table: "forge_connections",
                column: "BudgetScope");

            migrationBuilder.CreateIndex(
                name: "IX_forge_connections_TenantId_CredentialRef",
                schema: "catalog",
                table: "forge_connections",
                columns: new[] { "TenantId", "CredentialRef" });

            migrationBuilder.CreateIndex(
                name: "IX_group_members_TenantId_ActorId",
                schema: "identity",
                table: "group_members",
                columns: new[] { "TenantId", "ActorId" });

            migrationBuilder.CreateIndex(
                name: "IX_groups_TenantId_NameKey",
                schema: "identity",
                table: "groups",
                columns: new[] { "TenantId", "NameKey" },
                unique: true,
                filter: "NOT \"IsDeleted\"");

            migrationBuilder.CreateIndex(
                name: "IX_groups_TenantId_SourceConnectionId",
                schema: "identity",
                table: "groups",
                columns: new[] { "TenantId", "SourceConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_groups_TenantId_SourceDirectoryId",
                schema: "identity",
                table: "groups",
                columns: new[] { "TenantId", "SourceDirectoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_installation_DefaultTenantId",
                schema: "system",
                table: "installation",
                column: "DefaultTenantId");

            migrationBuilder.CreateIndex(
                name: "IX_integration_account_links_InstallationId_ActorId",
                schema: "channels",
                table: "integration_account_links",
                columns: new[] { "InstallationId", "ActorId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_integration_account_links_InstallationId_ExternalUserId",
                schema: "channels",
                table: "integration_account_links",
                columns: new[] { "InstallationId", "ExternalUserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_integration_account_links_TenantId_ActorId",
                schema: "channels",
                table: "integration_account_links",
                columns: new[] { "TenantId", "ActorId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_account_links_TenantId_InstallationId",
                schema: "channels",
                table: "integration_account_links",
                columns: new[] { "TenantId", "InstallationId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_apps_TenantId",
                schema: "channels",
                table: "integration_apps",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_integration_conversation_bindings_TenantId_ConversationId",
                schema: "channels",
                table: "integration_conversation_bindings",
                columns: new[] { "TenantId", "ConversationId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_conversation_bindings_TenantId_InstallationId",
                schema: "channels",
                table: "integration_conversation_bindings",
                columns: new[] { "TenantId", "InstallationId" });

            migrationBuilder.CreateIndex(
                name: "ix_integration_deliveries_DueAt_due",
                schema: "channels",
                table: "integration_deliveries",
                column: "DueAt",
                filter: "\"LeaseExpiresAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_integration_deliveries_InboundId",
                schema: "channels",
                table: "integration_deliveries",
                column: "InboundId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_integration_deliveries_InstallationId_ExternalChannelId_Ext~",
                schema: "channels",
                table: "integration_deliveries",
                columns: new[] { "InstallationId", "ExternalChannelId", "ExternalThreadId" },
                filter: "\"State\" = 0");

            migrationBuilder.CreateIndex(
                name: "ix_integration_deliveries_LeaseExpiresAt_expiry",
                schema: "channels",
                table: "integration_deliveries",
                column: "LeaseExpiresAt",
                filter: "\"LeaseExpiresAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_integration_deliveries_TenantId_ConversationId",
                schema: "channels",
                table: "integration_deliveries",
                columns: new[] { "TenantId", "ConversationId" },
                filter: "\"State\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_integration_deliveries_TenantId_InstallationId_CreatedAt",
                schema: "channels",
                table: "integration_deliveries",
                columns: new[] { "TenantId", "InstallationId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_delivery_uploads_TenantId_RunId",
                schema: "channels",
                table: "integration_delivery_uploads",
                columns: new[] { "TenantId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_inbound_records_AppId_Kind_DeduplicationKey",
                schema: "channels",
                table: "integration_inbound_records",
                columns: new[] { "AppId", "Kind", "DeduplicationKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_integration_inbound_records_DueAt_due",
                schema: "channels",
                table: "integration_inbound_records",
                column: "DueAt",
                filter: "\"LeaseExpiresAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_integration_inbound_records_InstallationId_ReceivedAt",
                schema: "channels",
                table: "integration_inbound_records",
                columns: new[] { "InstallationId", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "ix_integration_inbound_records_LeaseExpiresAt_expiry",
                schema: "channels",
                table: "integration_inbound_records",
                column: "LeaseExpiresAt",
                filter: "\"LeaseExpiresAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_integration_inbound_records_questions",
                schema: "channels",
                table: "integration_inbound_records",
                columns: new[] { "InstallationId", "ReceivedAt" },
                filter: "\"Question\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_integration_inbound_records_TenantId_InstallationId",
                schema: "channels",
                table: "integration_inbound_records",
                columns: new[] { "TenantId", "InstallationId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_inbound_replies_TenantId",
                schema: "channels",
                table: "integration_inbound_replies",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_integration_installations_AppId_ExternalWorkspaceId",
                schema: "channels",
                table: "integration_installations",
                columns: new[] { "AppId", "ExternalWorkspaceId" },
                unique: true,
                filter: "\"State\" <> 3");

            migrationBuilder.CreateIndex(
                name: "IX_integration_installations_TenantId_CredentialSecretId",
                schema: "channels",
                table: "integration_installations",
                columns: new[] { "TenantId", "CredentialSecretId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_link_attempts_TenantId_ActorId",
                schema: "channels",
                table: "integration_link_attempts",
                columns: new[] { "TenantId", "ActorId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_link_attempts_TenantId_RequestId",
                schema: "channels",
                table: "integration_link_attempts",
                columns: new[] { "TenantId", "RequestId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_link_requests_InstallationId_ExternalUserId",
                schema: "channels",
                table: "integration_link_requests",
                columns: new[] { "InstallationId", "ExternalUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_link_requests_TenantId_InstallationId",
                schema: "channels",
                table: "integration_link_requests",
                columns: new[] { "TenantId", "InstallationId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_pending_installs_AppId",
                schema: "channels",
                table: "integration_pending_installs",
                column: "AppId");

            migrationBuilder.CreateIndex(
                name: "IX_integration_pending_installs_TenantId_ActorId",
                schema: "channels",
                table: "integration_pending_installs",
                columns: new[] { "TenantId", "ActorId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_sends_StartedAt",
                schema: "channels",
                table: "integration_sends",
                column: "StartedAt");

            migrationBuilder.CreateIndex(
                name: "IX_integration_sends_TenantId",
                schema: "channels",
                table: "integration_sends",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_integration_session_requests_InstallationId_ExternalChannel~",
                schema: "channels",
                table: "integration_session_requests",
                columns: new[] { "InstallationId", "ExternalChannelId", "ExternalThreadId", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_session_requests_TenantId_InstallationId",
                schema: "channels",
                table: "integration_session_requests",
                columns: new[] { "TenantId", "InstallationId" });

            migrationBuilder.CreateIndex(
                name: "IX_integration_sessions_ActivatedAt",
                schema: "channels",
                table: "integration_sessions",
                column: "ActivatedAt",
                filter: "\"ActiveInboundId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_integration_sessions_TenantId_InstallationId",
                schema: "channels",
                table: "integration_sessions",
                columns: new[] { "TenantId", "InstallationId" });

            migrationBuilder.CreateIndex(
                name: "IX_memberships_ActorId",
                schema: "identity",
                table: "memberships",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_memberships_TenantId_LastSignInConnectionId",
                schema: "identity",
                table: "memberships",
                columns: new[] { "TenantId", "LastSignInConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_memberships_TenantId_SourceDirectoryId",
                schema: "identity",
                table: "memberships",
                columns: new[] { "TenantId", "SourceDirectoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_messages_TenantId_AuthorActorId_ClientMessageId",
                schema: "ai",
                table: "messages",
                columns: new[] { "TenantId", "AuthorActorId", "ClientMessageId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_messages_TenantId_ConversationId_Ordinal",
                schema: "ai",
                table: "messages",
                columns: new[] { "TenantId", "ConversationId", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_messages_TenantId_ProfileId_ProfileVersion",
                schema: "ai",
                table: "messages",
                columns: new[] { "TenantId", "ProfileId", "ProfileVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_model_calls_RunId_AgentInstanceId",
                schema: "ai",
                table: "model_calls",
                columns: new[] { "RunId", "AgentInstanceId" },
                filter: "\"State\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_model_calls_TenantId_AgentInstanceId_AttemptNumber",
                schema: "ai",
                table: "model_calls",
                columns: new[] { "TenantId", "AgentInstanceId", "AttemptNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_model_calls_TenantId_ProviderConnectionId",
                schema: "ai",
                table: "model_calls",
                columns: new[] { "TenantId", "ProviderConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_model_calls_TenantId_RunId_AgentInstanceId",
                schema: "ai",
                table: "model_calls",
                columns: new[] { "TenantId", "RunId", "AgentInstanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_node_manifests_NodeId_ReadinessIncarnation",
                schema: "serving",
                table: "node_manifests",
                columns: new[] { "NodeId", "ReadinessIncarnation" });

            migrationBuilder.CreateIndex(
                name: "IX_observed_placements_NodeId_NodeIncarnation",
                schema: "serving",
                table: "observed_placements",
                columns: new[] { "NodeId", "NodeIncarnation" });

            migrationBuilder.CreateIndex(
                name: "IX_observed_placements_NodeId_TenantId_RepositoryId_BuildId_Ki~",
                schema: "serving",
                table: "observed_placements",
                columns: new[] { "NodeId", "TenantId", "RepositoryId", "BuildId", "Kind", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_profile_groups_TenantId_GroupId",
                schema: "ai",
                table: "profile_groups",
                columns: new[] { "TenantId", "GroupId" });

            migrationBuilder.CreateIndex(
                name: "IX_profile_versions_CreatedByActorId",
                schema: "ai",
                table: "profile_versions",
                column: "CreatedByActorId");

            migrationBuilder.CreateIndex(
                name: "IX_profile_versions_TenantId_ProviderConnectionId",
                schema: "ai",
                table: "profile_versions",
                columns: new[] { "TenantId", "ProviderConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_profiles_TenantId_Name",
                schema: "ai",
                table: "profiles",
                columns: new[] { "TenantId", "Name" },
                unique: true,
                filter: "NOT \"IsDeleted\"");

            migrationBuilder.CreateIndex(
                name: "IX_provider_connections_TenantId_CredentialRef",
                schema: "ai",
                table: "provider_connections",
                columns: new[] { "TenantId", "CredentialRef" });

            migrationBuilder.CreateIndex(
                name: "IX_provider_connections_TenantId_Name",
                schema: "ai",
                table: "provider_connections",
                columns: new[] { "TenantId", "Name" },
                unique: true,
                filter: "NOT \"IsDeleted\"");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_capabilities_ExpiresAt",
                schema: "system",
                table: "recovery_capabilities",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_capabilities_TenantId",
                schema: "system",
                table: "recovery_capabilities",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_repositories_TenantId_Provider_ForgeOrigin_ExternalReposito~",
                schema: "catalog",
                table: "repositories",
                columns: new[] { "TenantId", "Provider", "ForgeOrigin", "ExternalRepositoryId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_repository_actor_grants_TenantId_ActorId",
                schema: "identity",
                table: "repository_actor_grants",
                columns: new[] { "TenantId", "ActorId" });

            migrationBuilder.CreateIndex(
                name: "IX_repository_connections_TenantId_ForgeConnectionId",
                schema: "catalog",
                table: "repository_connections",
                columns: new[] { "TenantId", "ForgeConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_repository_group_grants_TenantId_GroupId",
                schema: "identity",
                table: "repository_group_grants",
                columns: new[] { "TenantId", "GroupId" });

            migrationBuilder.CreateIndex(
                name: "IX_repository_publications_TenantId_RepositoryId_RetainedBuild~",
                schema: "serving",
                table: "repository_publications",
                columns: new[] { "TenantId", "RepositoryId", "RetainedBuildId" });

            migrationBuilder.CreateIndex(
                name: "IX_repository_publications_TenantId_RepositoryId_ServingBuildId",
                schema: "serving",
                table: "repository_publications",
                columns: new[] { "TenantId", "RepositoryId", "ServingBuildId" });

            migrationBuilder.CreateIndex(
                name: "IX_repository_publications_TenantId_RepositoryId_TargetBuildId",
                schema: "serving",
                table: "repository_publications",
                columns: new[] { "TenantId", "RepositoryId", "TargetBuildId" });

            migrationBuilder.CreateIndex(
                name: "ix_repository_reconciliation_AttemptedGeneration_generation",
                schema: "serving",
                table: "repository_reconciliation",
                column: "AttemptedGeneration");

            migrationBuilder.CreateIndex(
                name: "ix_repository_reconciliation_DueAt_due",
                schema: "serving",
                table: "repository_reconciliation",
                column: "DueAt",
                filter: "\"LeaseExpiresAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_repository_reconciliation_LeaseExpiresAt_expiry",
                schema: "serving",
                table: "repository_reconciliation",
                column: "LeaseExpiresAt",
                filter: "\"LeaseExpiresAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_run_compositions_TenantId_RunId",
                schema: "ai",
                table: "run_compositions",
                columns: new[] { "TenantId", "RunId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_run_prompts_TenantId_PromptHash",
                schema: "ai",
                table: "run_prompts",
                columns: new[] { "TenantId", "PromptHash" });

            migrationBuilder.CreateIndex(
                name: "IX_run_prompts_TenantId_RunId",
                schema: "ai",
                table: "run_prompts",
                columns: new[] { "TenantId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_run_tools_TenantId_RunId",
                schema: "ai",
                table: "run_tools",
                columns: new[] { "TenantId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_run_tools_TenantId_ToolDefinitionHash",
                schema: "ai",
                table: "run_tools",
                columns: new[] { "TenantId", "ToolDefinitionHash" });

            migrationBuilder.CreateIndex(
                name: "IX_runs_active",
                schema: "ai",
                table: "runs",
                columns: new[] { "TenantId", "ConversationId" },
                unique: true,
                filter: "\"Outcome\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_runs_CredentialReference",
                schema: "ai",
                table: "runs",
                column: "CredentialReference",
                filter: "\"Outcome\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_runs_Deadline",
                schema: "ai",
                table: "runs",
                column: "Deadline",
                filter: "\"Outcome\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_runs_request_metadata",
                schema: "ai",
                table: "runs",
                column: "CreatedAt",
                filter: "\"NetworkAddress\" IS NOT NULL OR \"UserAgent\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_runs_TenantId_ConversationId_CreatedAt",
                schema: "ai",
                table: "runs",
                columns: new[] { "TenantId", "ConversationId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_runs_TenantId_ConversationId_MessageId",
                schema: "ai",
                table: "runs",
                columns: new[] { "TenantId", "ConversationId", "MessageId" });

            migrationBuilder.CreateIndex(
                name: "IX_runs_TenantId_CreatedAt_Id",
                schema: "ai",
                table: "runs",
                columns: new[] { "TenantId", "CreatedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_runs_TenantId_EffectiveActorId_CreatedAt_Id",
                schema: "ai",
                table: "runs",
                columns: new[] { "TenantId", "EffectiveActorId", "CreatedAt", "Id" },
                descending: new[] { false, false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_runs_TenantId_MessageId",
                schema: "ai",
                table: "runs",
                columns: new[] { "TenantId", "MessageId" });

            migrationBuilder.CreateIndex(
                name: "IX_runs_TenantId_ProfileId_ProfileVersion",
                schema: "ai",
                table: "runs",
                columns: new[] { "TenantId", "ProfileId", "ProfileVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_runs_TenantId_ProviderConnectionId",
                schema: "ai",
                table: "runs",
                columns: new[] { "TenantId", "ProviderConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_saved_context_repositories_TenantId_RepositoryId",
                schema: "catalog",
                table: "saved_context_repositories",
                columns: new[] { "TenantId", "RepositoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_saved_contexts_TenantId_ActorId",
                schema: "catalog",
                table: "saved_contexts",
                columns: new[] { "TenantId", "ActorId" });

            migrationBuilder.CreateIndex(
                name: "IX_scim_directories_ConnectionId",
                schema: "identity",
                table: "scim_directories",
                column: "ConnectionId",
                unique: true,
                filter: "\"State\" <> 3");

            migrationBuilder.CreateIndex(
                name: "IX_scim_directories_TenantId_ConnectionId",
                schema: "identity",
                table: "scim_directories",
                columns: new[] { "TenantId", "ConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_scim_directories_TenantId_Issuer_SubjectMapping",
                schema: "identity",
                table: "scim_directories",
                columns: new[] { "TenantId", "Issuer", "SubjectMapping" },
                unique: true,
                filter: "\"State\" <> 3");

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_credentials_DirectoryId",
                schema: "identity",
                table: "scim_directory_credentials",
                column: "DirectoryId");

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_credentials_Hash",
                schema: "identity",
                table: "scim_directory_credentials",
                column: "Hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_credentials_TenantId_DirectoryId",
                schema: "identity",
                table: "scim_directory_credentials",
                columns: new[] { "TenantId", "DirectoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_users_ActorId",
                schema: "identity",
                table: "scim_directory_users",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_users_DirectoryId_ActorId",
                schema: "identity",
                table: "scim_directory_users",
                columns: new[] { "DirectoryId", "ActorId" });

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_users_DirectoryId_ExternalId",
                schema: "identity",
                table: "scim_directory_users",
                columns: new[] { "DirectoryId", "ExternalId" },
                unique: true,
                filter: "\"DeletedAt\" IS NULL AND \"ExternalId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_users_DirectoryId_Subject",
                schema: "identity",
                table: "scim_directory_users",
                columns: new[] { "DirectoryId", "Subject" },
                unique: true,
                filter: "\"DeletedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_users_DirectoryId_UserNameKey",
                schema: "identity",
                table: "scim_directory_users",
                columns: new[] { "DirectoryId", "UserNameKey" },
                unique: true,
                filter: "\"DeletedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_users_TenantId_ActorId",
                schema: "identity",
                table: "scim_directory_users",
                columns: new[] { "TenantId", "ActorId" },
                unique: true,
                filter: "\"DeletedAt\" IS NULL AND \"ActorId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_scim_directory_users_TenantId_DirectoryId",
                schema: "identity",
                table: "scim_directory_users",
                columns: new[] { "TenantId", "DirectoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_scim_group_handovers_DirectoryId",
                schema: "identity",
                table: "scim_group_handovers",
                column: "DirectoryId");

            migrationBuilder.CreateIndex(
                name: "IX_scim_group_handovers_TenantId_DirectoryId",
                schema: "identity",
                table: "scim_group_handovers",
                columns: new[] { "TenantId", "DirectoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_scim_request_problems_DirectoryId_Cause_ResourceKind_Subjec~",
                schema: "identity",
                table: "scim_request_problems",
                columns: new[] { "DirectoryId", "Cause", "ResourceKind", "SubjectKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_scim_request_problems_DirectoryId_LastAt",
                schema: "identity",
                table: "scim_request_problems",
                columns: new[] { "DirectoryId", "LastAt" });

            migrationBuilder.CreateIndex(
                name: "IX_scim_request_problems_TenantId_DirectoryId",
                schema: "identity",
                table: "scim_request_problems",
                columns: new[] { "TenantId", "DirectoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_scopes_Name",
                schema: "oauth",
                table: "scopes",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_search_history_LastSubmittedAt",
                schema: "catalog",
                table: "search_history",
                column: "LastSubmittedAt");

            migrationBuilder.CreateIndex(
                name: "IX_search_history_TenantId_ActorId_CanonicalHash",
                schema: "catalog",
                table: "search_history",
                columns: new[] { "TenantId", "ActorId", "CanonicalHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_search_history_TenantId_ActorId_LastSubmittedAt_EntryId",
                schema: "catalog",
                table: "search_history",
                columns: new[] { "TenantId", "ActorId", "LastSubmittedAt", "EntryId" });

            migrationBuilder.CreateIndex(
                name: "IX_security_repository_keys_by_key",
                schema: "intelligence",
                table: "security_repository_keys",
                columns: new[] { "TenantId", "Ecosystem", "CanonicalName", "Subject", "GroupId" });

            migrationBuilder.CreateIndex(
                name: "IX_security_workspace_keys_ranking",
                schema: "intelligence",
                table: "security_workspace_keys",
                columns: new[] { "TenantId", "MaxRank", "Repositories", "GroupId", "CanonicalName", "Subject" },
                descending: new[] { false, true, true, false, false, false },
                filter: "\"Open\" > 0");

            migrationBuilder.CreateIndex(
                name: "IX_security_workspace_versions_bound",
                schema: "intelligence",
                table: "security_workspace_versions",
                columns: new[] { "TenantId", "ConcreteMaxRank", "ConcreteOpen" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_service_accounts_TenantId_ActorId",
                schema: "identity",
                table: "service_accounts",
                columns: new[] { "TenantId", "ActorId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sessions_ActorId",
                schema: "identity",
                table: "sessions",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_sessions_ConnectionId",
                schema: "identity",
                table: "sessions",
                column: "ConnectionId");

            migrationBuilder.CreateIndex(
                name: "IX_sessions_ExpiresAt",
                schema: "identity",
                table: "sessions",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_sessions_TenantId",
                schema: "identity",
                table: "sessions",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_setup_sessions_ExpiresAt",
                schema: "system",
                table: "setup_sessions",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_sign_in_connection_revisions_InstallationSecretId",
                schema: "identity",
                table: "sign_in_connection_revisions",
                column: "InstallationSecretId");

            migrationBuilder.CreateIndex(
                name: "IX_sign_in_connection_revisions_TenantId_SecretId",
                schema: "identity",
                table: "sign_in_connection_revisions",
                columns: new[] { "TenantId", "SecretId" });

            migrationBuilder.CreateIndex(
                name: "IX_sign_in_connections_ManagedKey",
                schema: "identity",
                table: "sign_in_connections",
                column: "ManagedKey",
                unique: true,
                filter: "\"ManagedKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_slack_apps_SlackAppId",
                schema: "channels",
                table: "slack_apps",
                column: "SlackAppId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_slack_apps_TenantId",
                schema: "channels",
                table: "slack_apps",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_slack_apps_TenantId_AppTokenSecretId",
                schema: "channels",
                table: "slack_apps",
                columns: new[] { "TenantId", "AppTokenSecretId" });

            migrationBuilder.CreateIndex(
                name: "IX_slack_apps_TenantId_ClientSecretId",
                schema: "channels",
                table: "slack_apps",
                columns: new[] { "TenantId", "ClientSecretId" });

            migrationBuilder.CreateIndex(
                name: "IX_slack_apps_TenantId_SigningSecretId",
                schema: "channels",
                table: "slack_apps",
                columns: new[] { "TenantId", "SigningSecretId" });

            migrationBuilder.CreateIndex(
                name: "IX_slack_deliveries_TenantId",
                schema: "channels",
                table: "slack_deliveries",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_slack_deliveries_TenantId_RunId",
                schema: "channels",
                table: "slack_deliveries",
                columns: new[] { "TenantId", "RunId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_teams_apps_ApplicationId",
                schema: "channels",
                table: "teams_apps",
                column: "ApplicationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_teams_apps_TenantId",
                schema: "channels",
                table: "teams_apps",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_teams_apps_TenantId_CredentialSecretId",
                schema: "channels",
                table: "teams_apps",
                columns: new[] { "TenantId", "CredentialSecretId" });

            migrationBuilder.CreateIndex(
                name: "IX_teams_conversations_TenantId_InstallationId",
                schema: "channels",
                table: "teams_conversations",
                columns: new[] { "TenantId", "InstallationId" });

            migrationBuilder.CreateIndex(
                name: "IX_teams_deliveries_TenantId_RunId",
                schema: "channels",
                table: "teams_deliveries",
                columns: new[] { "TenantId", "RunId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_teams_installations_TenantId_InstallationId",
                schema: "channels",
                table: "teams_installations",
                columns: new[] { "TenantId", "InstallationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_teams_link_prompts_TenantId_RequestId",
                schema: "channels",
                table: "teams_link_prompts",
                columns: new[] { "TenantId", "RequestId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_teams_pending_bindings_TenantId",
                schema: "channels",
                table: "teams_pending_bindings",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_teams_user_addresses_TenantId_InstallationId",
                schema: "channels",
                table: "teams_user_addresses",
                columns: new[] { "TenantId", "InstallationId" });

            migrationBuilder.CreateIndex(
                name: "IX_tenant_client_policy_groups_TenantId_GroupId",
                schema: "oauth",
                table: "tenant_client_policy_groups",
                columns: new[] { "TenantId", "GroupId" });

            migrationBuilder.CreateIndex(
                name: "IX_tenant_settings_TenantId_ApiAgentProfileId",
                schema: "ai",
                table: "tenant_settings",
                columns: new[] { "TenantId", "ApiAgentProfileId" });

            migrationBuilder.CreateIndex(
                name: "IX_tenant_settings_TenantId_DefaultProfileId",
                schema: "ai",
                table: "tenant_settings",
                columns: new[] { "TenantId", "DefaultProfileId" });

            migrationBuilder.CreateIndex(
                name: "IX_tenant_settings_TenantId_McpAgentProfileId",
                schema: "ai",
                table: "tenant_settings",
                columns: new[] { "TenantId", "McpAgentProfileId" });

            migrationBuilder.CreateIndex(
                name: "IX_tenant_sign_in_connections_TenantId",
                schema: "identity",
                table: "tenant_sign_in_connections",
                column: "TenantId",
                unique: true,
                filter: "\"Preferred\"");

            migrationBuilder.CreateIndex(
                name: "IX_tenant_slugs_TenantId",
                schema: "identity",
                table: "tenant_slugs",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_tenants_Slug",
                schema: "identity",
                table: "tenants",
                column: "Slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tokens_ApplicationId_Status_Subject_Type",
                schema: "oauth",
                table: "tokens",
                columns: new[] { "ApplicationId", "Status", "Subject", "Type" });

            migrationBuilder.CreateIndex(
                name: "IX_tokens_AuthorizationId",
                schema: "oauth",
                table: "tokens",
                column: "AuthorizationId");

            migrationBuilder.CreateIndex(
                name: "IX_tokens_ReferenceId",
                schema: "oauth",
                table: "tokens",
                column: "ReferenceId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tokens_request_ExpirationDate",
                schema: "oauth",
                table: "tokens",
                column: "ExpirationDate",
                filter: "\"Type\" = 'urn:openiddict:params:oauth:token-type:request_token'");

            migrationBuilder.CreateIndex(
                name: "IX_tool_invocations_AgentInstanceId_StepNumber_Ordinal",
                schema: "ai",
                table: "tool_invocations",
                columns: new[] { "AgentInstanceId", "StepNumber", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tool_invocations_TenantId_RunId_AgentInstanceId",
                schema: "ai",
                table: "tool_invocations",
                columns: new[] { "TenantId", "RunId", "AgentInstanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_tool_invocations_TenantId_RunId_ParentInvocationId",
                schema: "ai",
                table: "tool_invocations",
                columns: new[] { "TenantId", "RunId", "ParentInvocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_transcript_TenantId_RunId_AgentInstanceId",
                schema: "ai",
                table: "transcript",
                columns: new[] { "TenantId", "RunId", "AgentInstanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_transcript_TenantId_ToolInvocationId",
                schema: "ai",
                table: "transcript",
                columns: new[] { "TenantId", "ToolInvocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_finding_transitions_TenantId_RepositoryId_At",
                schema: "intelligence",
                table: "vulnerability_finding_transitions",
                columns: new[] { "TenantId", "RepositoryId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_GroupId_TenantId",
                schema: "intelligence",
                table: "vulnerability_findings",
                columns: new[] { "GroupId", "TenantId" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_ManifestPath",
                schema: "intelligence",
                table: "vulnerability_findings",
                column: "ManifestPath")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_PackageName",
                schema: "intelligence",
                table: "vulnerability_findings",
                column: "PackageName")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_Subject",
                schema: "intelligence",
                table: "vulnerability_findings",
                column: "Subject")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_TenantId_Detection_SeverityRank_Find~",
                schema: "intelligence",
                table: "vulnerability_findings",
                columns: new[] { "TenantId", "Detection", "SeverityRank", "FindingId" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_TenantId_Ecosystem_CanonicalName_Fin~",
                schema: "intelligence",
                table: "vulnerability_findings",
                columns: new[] { "TenantId", "Ecosystem", "CanonicalName", "FindingId" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_TenantId_FirstDetectedAt_FindingId",
                schema: "intelligence",
                table: "vulnerability_findings",
                columns: new[] { "TenantId", "FirstDetectedAt", "FindingId" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_TenantId_RepositoryId_ChangedAt",
                schema: "intelligence",
                table: "vulnerability_findings",
                columns: new[] { "TenantId", "RepositoryId", "ChangedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_TenantId_RepositoryId_Detection",
                schema: "intelligence",
                table: "vulnerability_findings",
                columns: new[] { "TenantId", "RepositoryId", "Detection" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_TenantId_RepositoryId_GroupId_Ecosys~",
                schema: "intelligence",
                table: "vulnerability_findings",
                columns: new[] { "TenantId", "RepositoryId", "GroupId", "Ecosystem", "Origin", "IdentityHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_findings_TenantId_SeverityRank_FindingId",
                schema: "intelligence",
                table: "vulnerability_findings",
                columns: new[] { "TenantId", "SeverityRank", "FindingId" });

            migrationBuilder.CreateIndex(
                name: "IX_vulnerability_package_keys_TenantId_Ecosystem_CanonicalName",
                schema: "intelligence",
                table: "vulnerability_package_keys",
                columns: new[] { "TenantId", "Ecosystem", "CanonicalName" });

            migrationBuilder.CreateIndex(
                name: "IX_waits_AgentInstanceId_State",
                schema: "ai",
                table: "waits",
                columns: new[] { "AgentInstanceId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_waits_Deadline",
                schema: "ai",
                table: "waits",
                column: "Deadline",
                filter: "\"State\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_waits_TenantId_RunId_AgentInstanceId",
                schema: "ai",
                table: "waits",
                columns: new[] { "TenantId", "RunId", "AgentInstanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_waits_TenantId_RunId_ChildInstanceId",
                schema: "ai",
                table: "waits",
                columns: new[] { "TenantId", "RunId", "ChildInstanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_waits_TenantId_RunId_ToolInvocationId",
                schema: "ai",
                table: "waits",
                columns: new[] { "TenantId", "RunId", "ToolInvocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_waits_ToolInvocationId",
                schema: "ai",
                table: "waits",
                column: "ToolInvocationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_workspace_files_TenantId_ConversationId_RunId",
                schema: "ai",
                table: "workspace_files",
                columns: new[] { "TenantId", "ConversationId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_workspace_files_TenantId_RunId_ToolInvocationId",
                schema: "ai",
                table: "workspace_files",
                columns: new[] { "TenantId", "RunId", "ToolInvocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_workspace_files_TenantId_ToolInvocationId_WritePosition",
                schema: "ai",
                table: "workspace_files",
                columns: new[] { "TenantId", "ToolInvocationId", "WritePosition" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_workspaces_TenantId_ConversationId",
                schema: "ai",
                table: "workspaces",
                columns: new[] { "TenantId", "ConversationId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_agent_instances_tool_invocations_TenantId_RunId_ParentInvoc~",
                schema: "ai",
                table: "agent_instances",
                columns: new[] { "TenantId", "RunId", "ParentInvocationId" },
                principalSchema: "ai",
                principalTable: "tool_invocations",
                principalColumns: new[] { "TenantId", "RunId", "ToolInvocationId" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql(DatabaseObjects);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DropDatabaseObjects);

            migrationBuilder.DropForeignKey(
                name: "FK_conversations_memberships_TenantId_OwnerActorId",
                schema: "ai",
                table: "conversations");

            migrationBuilder.DropForeignKey(
                name: "FK_messages_memberships_TenantId_AuthorActorId",
                schema: "ai",
                table: "messages");

            migrationBuilder.DropForeignKey(
                name: "FK_runs_memberships_TenantId_EffectiveActorId",
                schema: "ai",
                table: "runs");

            migrationBuilder.DropForeignKey(
                name: "FK_agent_instances_runs_TenantId_RunId",
                schema: "ai",
                table: "agent_instances");

            migrationBuilder.DropForeignKey(
                name: "FK_agent_instances_tool_invocations_TenantId_RunId_ParentInvoc~",
                schema: "ai",
                table: "agent_instances");

            migrationBuilder.DropTable(
                name: "actor_grants",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "actor_monthly_spend",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "actor_spending_limits",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "advisory_cwes",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "advisory_feed_entries",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "advisory_group_members",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "advisory_range_events",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "advisory_record_links",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "advisory_references",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "advisory_severities",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "artifacts",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "authorization_interaction_uses",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "browser_tickets",
                schema: "system");

            migrationBuilder.DropTable(
                name: "cache_purges",
                schema: "indexing");

            migrationBuilder.DropTable(
                name: "catalogues",
                schema: "weaknesses");

            migrationBuilder.DropTable(
                name: "change_check_runs",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "change_feed",
                schema: "system");

            migrationBuilder.DropTable(
                name: "client_assertion_uses",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "client_connection_repositories",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "client_consents",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "client_registration_windows",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "completion_capacity",
                schema: "indexing");

            migrationBuilder.DropTable(
                name: "credential_fingerprint_keys",
                schema: "indexing");

            migrationBuilder.DropTable(
                name: "data_protection_keys",
                schema: "system");

            migrationBuilder.DropTable(
                name: "dependency_directory_findings",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_directory_gaps",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_directory_uses",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_hashes",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_projections",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_published_packages",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_workspace_versions",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "discovery_links",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "discovery_rule_entries",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "dpop_proof_uses",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "entries",
                schema: "weaknesses");

            migrationBuilder.DropTable(
                name: "event_references",
                schema: "audit");

            migrationBuilder.DropTable(
                name: "events",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "evidence_citations",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "evidence_occurrences",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "external_identities",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "file_citations",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "forge_throttles",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "group_claim_values",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "group_grants",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "group_members",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "index_configuration",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "installation",
                schema: "system");

            migrationBuilder.DropTable(
                name: "integration_account_links",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_app_checks",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_conversation_bindings",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_delivery_uploads",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_inbound_replies",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_inbound_unanswered",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_link_attempts",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_sends",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_session_requests",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "model_calls",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "model_limits",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "model_prices",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "node_manifests",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "observation",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "observed_placements",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "policy",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "profile_groups",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "recovery_capabilities",
                schema: "system");

            migrationBuilder.DropTable(
                name: "repository_actor_grants",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "repository_cleanup",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "repository_connections",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "repository_group_grants",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "repository_publications",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "repository_reconciliation",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "revoked_credentials",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "run_compositions",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "run_prompts",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "run_tools",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "saved_context_repositories",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "scim_directory_credentials",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "scim_directory_users",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "scim_group_handovers",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "scim_request_problems",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "scopes",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "search_history",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "search_history_preferences",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "security_repository_counts",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "security_repository_keys",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "security_workspace_keys",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "security_workspace_versions",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "service_accounts",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "setup_sessions",
                schema: "system");

            migrationBuilder.DropTable(
                name: "shared_storage",
                schema: "system");

            migrationBuilder.DropTable(
                name: "sign_in_connection_revisions",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "slack_deliveries",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "slack_socket_leases",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "storage_orphans",
                schema: "indexing");

            migrationBuilder.DropTable(
                name: "teams_apps",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "teams_conversations",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "teams_deliveries",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "teams_installations",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "teams_link_prompts",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "teams_pending_bindings",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "teams_user_addresses",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "tenant_access",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "tenant_catalogue",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "tenant_client_policy_groups",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "tenant_monthly_spend",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "tenant_network_policies",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "tenant_routing",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "tenant_settings",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "tenant_settings",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "tenant_sign_in_connections",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "tenant_slugs",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "tokens",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "transcript",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "upgrade_candidates",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "vulnerability_checkpoints",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "vulnerability_coverage",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "vulnerability_finding_matches",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "vulnerability_finding_transitions",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "vulnerability_package_keys",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "vulnerability_projections",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "vulnerability_range_overlaps",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "waits",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "advisory_feeds",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "advisory_ranges",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "sessions",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "client_connections",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "dependency_directory_repositories",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_requirements",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_workspace_packages",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "discovery_runs",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "events",
                schema: "audit");

            migrationBuilder.DropTable(
                name: "evidence",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "workspace_files",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "integration_inbound_records",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_sessions",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "attempts",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "desired_placements",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "prompt_definitions",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "tool_definitions",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "saved_contexts",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "security_repositories",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "installation_envelopes",
                schema: "secrets");

            migrationBuilder.DropTable(
                name: "sign_in_envelopes",
                schema: "secrets");

            migrationBuilder.DropTable(
                name: "slack_apps",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_deliveries",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_link_requests",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "integration_pending_installs",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "groups",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "tenant_client_policies",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "upgrade_evaluations",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "vulnerability_findings",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "advisory_affected",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "authorizations",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "dependency_contexts",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_packages",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "dependency_directories",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "discovery_rules",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "workspaces",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "artifacts",
                schema: "indexing");

            migrationBuilder.DropTable(
                name: "security_workspaces",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "verification_envelopes",
                schema: "secrets");

            migrationBuilder.DropTable(
                name: "integration_installations",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "advisory_groups",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "advisory_records",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "applications",
                schema: "oauth");

            migrationBuilder.DropTable(
                name: "dependency_files",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "forge_connections",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "build_attempts",
                schema: "indexing");

            migrationBuilder.DropTable(
                name: "integration_apps",
                schema: "channels");

            migrationBuilder.DropTable(
                name: "dependency_versions",
                schema: "intelligence");

            migrationBuilder.DropTable(
                name: "engine_incarnations",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "builds",
                schema: "indexing");

            migrationBuilder.DropTable(
                name: "engine_nodes",
                schema: "serving");

            migrationBuilder.DropTable(
                name: "repositories",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "memberships",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "scim_directories",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "sign_in_connections",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "runs",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "messages",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "conversations",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "profile_versions",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "actors",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "profiles",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "provider_connections",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "tenant_envelopes",
                schema: "secrets");

            migrationBuilder.DropTable(
                name: "tenants",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "tool_invocations",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "agent_instances",
                schema: "ai");

            migrationBuilder.DropSequence(
                name: "advisory_group_ids",
                schema: "intelligence");

            migrationBuilder.DropSequence(
                name: "advisory_group_revisions",
                schema: "intelligence");
        }
    }
}
