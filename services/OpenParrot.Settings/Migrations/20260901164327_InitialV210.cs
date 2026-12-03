using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenParrot.Settings.Migrations
{
    /// <inheritdoc />
    public partial class InitialV210 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Agents",
                columns: table => new
                {
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SecondaryProvider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SecondaryModel = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "UserAgent"),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    MaxToolIterations = table.Column<int>(type: "integer", nullable: true),
                    ToolAllowlistJson = table.Column<string>(type: "text", nullable: false),
                    SkillAllowlistJson = table.Column<string>(type: "text", nullable: false),
                    DelegationAllowlistJson = table.Column<string>(type: "text", nullable: false),
                    AllowedToolRiskLevelsJson = table.Column<string>(type: "text", nullable: false),
                    OwnerUserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Agents", x => x.AgentId);
                });

            migrationBuilder.CreateTable(
                name: "DataProtectionKeys",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FriendlyName = table.Column<string>(type: "text", nullable: true),
                    Xml = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DataProtectionKeys", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "EmailAccounts",
                columns: table => new
                {
                    AccountId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    ImapHost = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ImapPort = table.Column<int>(type: "integer", nullable: false),
                    ImapUseSsl = table.Column<bool>(type: "boolean", nullable: false),
                    ImapUsername = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ImapPasswordCiphertext = table.Column<string>(type: "text", nullable: true),
                    SmtpHost = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SmtpPort = table.Column<int>(type: "integer", nullable: false),
                    SmtpSecurity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SmtpUsername = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SmtpPasswordCiphertext = table.Column<string>(type: "text", nullable: true),
                    FromAddress = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    OwnerUserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailAccounts", x => x.AccountId);
                });

            migrationBuilder.CreateTable(
                name: "ExternalToolRuntimeConfigs",
                columns: table => new
                {
                    ToolName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ValuesJson = table.Column<string>(type: "text", nullable: false),
                    SecretValuesCiphertext = table.Column<string>(type: "text", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExternalToolRuntimeConfigs", x => x.ToolName);
                });

            migrationBuilder.CreateTable(
                name: "McpServers",
                columns: table => new
                {
                    ServerId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Transport = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Command = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    ArgumentsJson = table.Column<string>(type: "text", nullable: false),
                    Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    EnvironmentVariablesJson = table.Column<string>(type: "text", nullable: false),
                    SecretValuesCiphertext = table.Column<string>(type: "text", nullable: true),
                    LegacyConfigurationQuarantineCiphertext = table.Column<string>(type: "text", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_McpServers", x => x.ServerId);
                });

            migrationBuilder.CreateTable(
                name: "MonitoringSettings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    CollectionIntervalSeconds = table.Column<int>(type: "integer", nullable: false),
                    ThresholdsJson = table.Column<string>(type: "jsonb", nullable: false),
                    ServiceOverridesJson = table.Column<string>(type: "jsonb", nullable: false),
                    BreachSampleCount = table.Column<int>(type: "integer", nullable: false),
                    RecoverySampleCount = table.Column<int>(type: "integer", nullable: false),
                    HysteresisPercentagePoints = table.Column<double>(type: "double precision", nullable: false),
                    RestartCount = table.Column<int>(type: "integer", nullable: false),
                    RestartWindowMinutes = table.Column<int>(type: "integer", nullable: false),
                    NotificationCooldownMinutes = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MonitoringSettings", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "ProviderSettings",
                columns: table => new
                {
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ApiKeyCiphertext = table.Column<string>(type: "text", nullable: true),
                    AvailableModelsJson = table.Column<string>(type: "text", nullable: false),
                    EnabledModelsJson = table.Column<string>(type: "text", nullable: false),
                    ModelPricingJson = table.Column<string>(type: "text", nullable: false),
                    BaseUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    MonthlyCapUsd = table.Column<decimal>(type: "numeric", nullable: true),
                    MonthlyTokenCap = table.Column<long>(type: "bigint", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderSettings", x => x.Provider);
                });

            migrationBuilder.CreateTable(
                name: "SecurityAuditOutbox",
                columns: table => new
                {
                    EventId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Scope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Action = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Details = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeliveredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeadLetteredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SecurityAuditOutbox", x => x.EventId);
                });

            migrationBuilder.CreateTable(
                name: "UserErasureTombstones",
                columns: table => new
                {
                    UserIdHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ErasedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserErasureTombstones", x => x.UserIdHash);
                });

            migrationBuilder.CreateTable(
                name: "Skills",
                columns: table => new
                {
                    Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    Markdown = table.Column<string>(type: "text", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    OwnerAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    OwnerUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ShortName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SynonymsJson = table.Column<string>(type: "text", nullable: false),
                    Availability = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Editability = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AgentAllowance = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SkillType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Skills", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "TelegramChannels",
                columns: table => new
                {
                    ChannelId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    BotTokenCiphertext = table.Column<string>(type: "text", nullable: true),
                    PollingEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    ParseMode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramChannels", x => x.ChannelId);
                });

            migrationBuilder.CreateTable(
                name: "Tools",
                columns: table => new
                {
                    Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    DefinitionJson = table.Column<string>(type: "text", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Tools", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "UserVaultProfiles",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    AccessMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    InstructionsMarkdown = table.Column<string>(type: "text", nullable: false),
                    DefaultInboxFolder = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    TemplatesFolder = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    AllowedWriteFoldersJson = table.Column<string>(type: "text", nullable: false),
                    DeniedFoldersJson = table.Column<string>(type: "text", nullable: false),
                    LinkStyle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ConflictPolicy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserVaultProfiles", x => x.UserId);
                });

            migrationBuilder.CreateTable(
                name: "UserWorkspaceProfiles",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    DisplayNameNormalized = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    IsRuntimePersonalVault = table.Column<bool>(type: "boolean", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    AccessMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    InstructionsMarkdown = table.Column<string>(type: "text", nullable: false),
                    DefaultInboxFolder = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    TemplatesFolder = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    AllowedWriteFoldersJson = table.Column<string>(type: "text", nullable: false),
                    DeniedFoldersJson = table.Column<string>(type: "text", nullable: false),
                    LinkStyle = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ConflictPolicy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserWorkspaceProfiles", x => new { x.UserId, x.WorkspaceId });
                });

            migrationBuilder.CreateTable(
                name: "WebSearchSettings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TavilyApiKeyCiphertext = table.Column<string>(type: "text", nullable: true),
                    ExternalToolName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    SearchDepth = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    MaxResults = table.Column<int>(type: "integer", nullable: false),
                    IncludeAnswer = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WebSearchSettings", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceSettings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    GlobalInstructions = table.Column<string>(type: "text", nullable: false),
                    ChatHistoryWarningEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    ChatHistoryWarningInputTokenThreshold = table.Column<int>(type: "integer", nullable: false, defaultValue: 80000),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceSettings", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "AgentAvatars",
                columns: table => new
                {
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Content = table.Column<byte[]>(type: "bytea", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentAvatars", x => x.AgentId);
                    table.ForeignKey(
                        name: "FK_AgentAvatars_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "AgentId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentChannelBindings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ChannelKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ChannelId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentChannelBindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentChannelBindings_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "AgentId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentDocuments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DocumentType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ContentFormat = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ContentText = table.Column<string>(type: "text", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    ETag = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentDocuments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentDocuments_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "AgentId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentEmailBindingExtras",
                columns: table => new
                {
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PollingIntervalSeconds = table.Column<int>(type: "integer", nullable: false),
                    Folder = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    LastSeenImapUid = table.Column<long>(type: "bigint", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentEmailBindingExtras", x => x.AgentId);
                    table.ForeignKey(
                        name: "FK_AgentEmailBindingExtras_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "AgentId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Jobs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    JobId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    Schedule = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Message = table.Column<string>(type: "text", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    TimeZone = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatorUserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ExecutionMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DelegationTemplateId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Jobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Jobs_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "AgentId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "UserAgentAssignments",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserAgentAssignments", x => new { x.UserId, x.AgentId });
                    table.ForeignKey(
                        name: "FK_UserAgentAssignments_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "AgentId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "UserAgentMemoryDocuments",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ContentFormat = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ContentText = table.Column<string>(type: "text", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    ETag = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserAgentMemoryDocuments", x => new { x.UserId, x.AgentId });
                    table.ForeignKey(
                        name: "FK_UserAgentMemoryDocuments_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "AgentId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "EmailAccountPollingStates",
                columns: table => new
                {
                    AccountId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Folder = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PollingIntervalSeconds = table.Column<int>(type: "integer", nullable: false),
                    LastSeenImapUid = table.Column<long>(type: "bigint", nullable: true),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailAccountPollingStates", x => x.AccountId);
                    table.ForeignKey(
                        name: "FK_EmailAccountPollingStates_EmailAccounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "EmailAccounts",
                        principalColumn: "AccountId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "EmailRoutingRules",
                columns: table => new
                {
                    RuleId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AccountId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Priority = table.Column<int>(type: "integer", nullable: false),
                    MatchFolder = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    MatchFromContains = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    MatchToContains = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    MatchSubjectContains = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    TargetAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailRoutingRules", x => x.RuleId);
                    table.ForeignKey(
                        name: "FK_EmailRoutingRules_Agents_TargetAgentId",
                        column: x => x.TargetAgentId,
                        principalTable: "Agents",
                        principalColumn: "AgentId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_EmailRoutingRules_EmailAccounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "EmailAccounts",
                        principalColumn: "AccountId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TelegramChannelAllowedUsers",
                columns: table => new
                {
                    ChannelId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ChatId = table.Column<long>(type: "bigint", nullable: false),
                    UserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramChannelAllowedUsers", x => new { x.ChannelId, x.ChatId });
                    table.ForeignKey(
                        name: "FK_TelegramChannelAllowedUsers_TelegramChannels_ChannelId",
                        column: x => x.ChannelId,
                        principalTable: "TelegramChannels",
                        principalColumn: "ChannelId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AgentChannelBindings_AgentId_ChannelKind",
                table: "AgentChannelBindings",
                columns: new[] { "AgentId", "ChannelKind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentChannelBindings_ChannelKind_ChannelId",
                table: "AgentChannelBindings",
                columns: new[] { "ChannelKind", "ChannelId" },
                unique: true,
                filter: "\"ChannelKind\" = 'Telegram'");

            migrationBuilder.CreateIndex(
                name: "IX_AgentDocuments_AgentId_DocumentType",
                table: "AgentDocuments",
                columns: new[] { "AgentId", "DocumentType" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Agents_OwnerUserId",
                table: "Agents",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_EmailAccounts_OwnerUserId",
                table: "EmailAccounts",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_EmailRoutingRules_AccountId_Priority",
                table: "EmailRoutingRules",
                columns: new[] { "AccountId", "Priority" });

            migrationBuilder.CreateIndex(
                name: "IX_EmailRoutingRules_TargetAgentId",
                table: "EmailRoutingRules",
                column: "TargetAgentId");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_AgentId_JobId",
                table: "Jobs",
                columns: new[] { "AgentId", "JobId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_CreatorUserId",
                table: "Jobs",
                column: "CreatorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_DelegationTemplateId",
                table: "Jobs",
                column: "DelegationTemplateId");

            migrationBuilder.CreateIndex(
                name: "IX_SecurityAuditOutbox_CreatedAt",
                table: "SecurityAuditOutbox",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_SecurityAuditOutbox_DeadLetteredAt",
                table: "SecurityAuditOutbox",
                column: "DeadLetteredAt");

            migrationBuilder.CreateIndex(
                name: "IX_SecurityAuditOutbox_DeliveredAt_NextAttemptAt",
                table: "SecurityAuditOutbox",
                columns: new[] { "DeliveredAt", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Skills_OwnerUserId",
                table: "Skills",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannelAllowedUsers_ChannelId_UserId",
                table: "TelegramChannelAllowedUsers",
                columns: new[] { "ChannelId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "IX_UserAgentAssignments_AgentId",
                table: "UserAgentAssignments",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_UserAgentMemoryDocuments_AgentId",
                table: "UserAgentMemoryDocuments",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_UserWorkspaceProfiles_UserId_DisplayNameNormalized",
                table: "UserWorkspaceProfiles",
                columns: new[] { "UserId", "DisplayNameNormalized" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AgentAvatars");

            migrationBuilder.DropTable(
                name: "AgentChannelBindings");

            migrationBuilder.DropTable(
                name: "AgentDocuments");

            migrationBuilder.DropTable(
                name: "AgentEmailBindingExtras");

            migrationBuilder.DropTable(
                name: "DataProtectionKeys");

            migrationBuilder.DropTable(
                name: "EmailAccountPollingStates");

            migrationBuilder.DropTable(
                name: "EmailRoutingRules");

            migrationBuilder.DropTable(
                name: "ExternalToolRuntimeConfigs");

            migrationBuilder.DropTable(
                name: "Jobs");

            migrationBuilder.DropTable(
                name: "McpServers");

            migrationBuilder.DropTable(
                name: "MonitoringSettings");

            migrationBuilder.DropTable(
                name: "ProviderSettings");

            migrationBuilder.DropTable(
                name: "SecurityAuditOutbox");

            migrationBuilder.DropTable(
                name: "Skills");

            migrationBuilder.DropTable(
                name: "TelegramChannelAllowedUsers");

            migrationBuilder.DropTable(
                name: "Tools");

            migrationBuilder.DropTable(
                name: "UserErasureTombstones");

            migrationBuilder.DropTable(
                name: "UserAgentAssignments");

            migrationBuilder.DropTable(
                name: "UserAgentMemoryDocuments");

            migrationBuilder.DropTable(
                name: "UserVaultProfiles");

            migrationBuilder.DropTable(
                name: "UserWorkspaceProfiles");

            migrationBuilder.DropTable(
                name: "WebSearchSettings");

            migrationBuilder.DropTable(
                name: "WorkspaceSettings");

            migrationBuilder.DropTable(
                name: "EmailAccounts");

            migrationBuilder.DropTable(
                name: "TelegramChannels");

            migrationBuilder.DropTable(
                name: "Agents");
        }
    }
}
