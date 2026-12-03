using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenParrot.Route.Migrations
{
    /// <inheritdoc />
    public partial class InitialV210 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DeadLetterItems",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    JobId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    WorkflowPlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    WorkflowNodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    WorkflowArtifactPlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    WorkflowArtifactNodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DelegationOwnerAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Message = table.Column<string>(type: "text", nullable: false),
                    AttachmentsJson = table.Column<string>(type: "text", nullable: true),
                    Channel = table.Column<int>(type: "integer", nullable: false),
                    SuppressUserVisibleOutput = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    PersistRequestMessageToSession = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    LoadConversationHistory = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    Purpose = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    HistoryCompressionOperationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "text", nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeadLetterItems", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DelegationNodes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    NodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TargetAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Task = table.Column<string>(type: "text", nullable: false),
                    DependsOnJson = table.Column<string>(type: "text", nullable: false),
                    ContinueOnFailure = table.Column<bool>(type: "boolean", nullable: false),
                    IncludeConversationHistory = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DelegationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ChildRunId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MessageRecoverySourceRunId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MessageRecoveryAttemptCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    MessageRecoveryEnqueuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinalText = table.Column<string>(type: "text", nullable: true),
                    FailureReason = table.Column<string>(type: "text", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DelegationNodes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DelegationPlans",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OwnerAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DelegationOwnerAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    OwnerUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OwnerRunId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    OwnerToolCallId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Channel = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FinalNodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    OutputNodeIdsJson = table.Column<string>(type: "text", nullable: true),
                    UserPromptSnapshot = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FailureReason = table.Column<string>(type: "text", nullable: true),
                    ResumeRunId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Input = table.Column<string>(type: "text", nullable: true),
                    ResumeAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ResumeCorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ResumeJobId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    TemplateId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DelegationPlans", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DelegationPlanTemplates",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TemplateId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OwnerUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OwnerAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ShortName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Availability = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "User"),
                    Editability = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "User"),
                    Description = table.Column<string>(type: "text", nullable: false),
                    FinalNodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    OutputNodeIdsJson = table.Column<string>(type: "text", nullable: true),
                    NodesJson = table.Column<string>(type: "text", nullable: false),
                    LayoutJson = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DelegationPlanTemplates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DelegationPlanTemplateShares",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TemplateId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    GranteeUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DelegationPlanTemplateShares", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RouteIdempotencyRecords",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RequestHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RequestId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    QueueName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EnqueuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RouteIdempotencyRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RouteQueueItems",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    JobId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    WorkflowPlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    WorkflowNodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    WorkflowArtifactPlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    WorkflowArtifactNodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DelegationOwnerAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Message = table.Column<string>(type: "text", nullable: false),
                    AttachmentsJson = table.Column<string>(type: "text", nullable: true),
                    Channel = table.Column<int>(type: "integer", nullable: false),
                    SuppressUserVisibleOutput = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    PersistRequestMessageToSession = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    LoadConversationHistory = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    Purpose = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    HistoryCompressionOperationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EnqueuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RouteQueueItems", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RouteScopeGates",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Channel = table.Column<int>(type: "integer", nullable: false),
                    CompressionOperationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RouteScopeGates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ScheduledJobStates",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    JobId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    LastScheduledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastEnqueuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScheduledJobStates", x => x.Id);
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
                name: "StandaloneDelegations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DelegationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TargetAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OwnerAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SourceRunId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceToolCallId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SourceMessage = table.Column<string>(type: "text", nullable: false),
                    SourceCorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SourceJobId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SourceWorkflowPlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SourceWorkflowNodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SourceWorkflowArtifactPlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SourceWorkflowArtifactNodeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Channel = table.Column<int>(type: "integer", nullable: false),
                    SourceSuppressUserVisibleOutput = table.Column<bool>(type: "boolean", nullable: false),
                    SourceLoadConversationHistory = table.Column<bool>(type: "boolean", nullable: false),
                    DeliveryState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ChildStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ChildRunId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    FinalText = table.Column<string>(type: "text", nullable: true),
                    FailureReason = table.Column<string>(type: "text", nullable: true),
                    ResumeIdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ResumeRequestId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SuspendedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ChildCompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeliveredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StandaloneDelegations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorkflowResultPublications",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OwnerUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TemplateId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    WorkflowName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowResultPublications", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorkflowResultShares",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PlanId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    GranteeUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowResultShares", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DeadLetterItems_AgentId",
                table: "DeadLetterItems",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_DeadLetterItems_FailedAt",
                table: "DeadLetterItems",
                column: "FailedAt");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationNodes_DelegationId",
                table: "DelegationNodes",
                column: "DelegationId");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationNodes_MessageRecoverySourceRunId",
                table: "DelegationNodes",
                column: "MessageRecoverySourceRunId");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationNodes_PlanId_NodeId",
                table: "DelegationNodes",
                columns: new[] { "PlanId", "NodeId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DelegationPlans_PlanId",
                table: "DelegationPlans",
                column: "PlanId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DelegationPlans_Status",
                table: "DelegationPlans",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationPlans_TemplateId",
                table: "DelegationPlans",
                column: "TemplateId");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationPlanTemplates_OwnerUserId",
                table: "DelegationPlanTemplates",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationPlanTemplates_ShortName",
                table: "DelegationPlanTemplates",
                column: "ShortName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DelegationPlanTemplates_TemplateId",
                table: "DelegationPlanTemplates",
                column: "TemplateId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DelegationPlanTemplateShares_GranteeUserId",
                table: "DelegationPlanTemplateShares",
                column: "GranteeUserId");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationPlanTemplateShares_TemplateId_GranteeUserId",
                table: "DelegationPlanTemplateShares",
                columns: new[] { "TemplateId", "GranteeUserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RouteIdempotencyRecords_CreatedAt",
                table: "RouteIdempotencyRecords",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_RouteIdempotencyRecords_IdempotencyKey",
                table: "RouteIdempotencyRecords",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RouteQueueItems_AgentId_EnqueuedAt",
                table: "RouteQueueItems",
                columns: new[] { "AgentId", "EnqueuedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RouteScopeGates_AgentId_UserId_Channel",
                table: "RouteScopeGates",
                columns: new[] { "AgentId", "UserId", "Channel" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RouteScopeGates_LeaseExpiresAt",
                table: "RouteScopeGates",
                column: "LeaseExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_ScheduledJobStates_AgentId_JobId",
                table: "ScheduledJobStates",
                columns: new[] { "AgentId", "JobId" },
                unique: true);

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
                name: "IX_StandaloneDelegations_DelegationId",
                table: "StandaloneDelegations",
                column: "DelegationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StandaloneDelegations_DeliveryState",
                table: "StandaloneDelegations",
                column: "DeliveryState");

            migrationBuilder.CreateIndex(
                name: "IX_StandaloneDelegations_SourceWorkflowPlanId",
                table: "StandaloneDelegations",
                column: "SourceWorkflowPlanId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowResultPublications_OwnerUserId_DeletedAt_CompletedAt",
                table: "WorkflowResultPublications",
                columns: new[] { "OwnerUserId", "DeletedAt", "CompletedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowResultPublications_PlanId",
                table: "WorkflowResultPublications",
                column: "PlanId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowResultShares_GranteeUserId",
                table: "WorkflowResultShares",
                column: "GranteeUserId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowResultShares_PlanId_GranteeUserId",
                table: "WorkflowResultShares",
                columns: new[] { "PlanId", "GranteeUserId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DeadLetterItems");

            migrationBuilder.DropTable(
                name: "DelegationNodes");

            migrationBuilder.DropTable(
                name: "DelegationPlans");

            migrationBuilder.DropTable(
                name: "DelegationPlanTemplates");

            migrationBuilder.DropTable(
                name: "DelegationPlanTemplateShares");

            migrationBuilder.DropTable(
                name: "RouteIdempotencyRecords");

            migrationBuilder.DropTable(
                name: "RouteQueueItems");

            migrationBuilder.DropTable(
                name: "RouteScopeGates");

            migrationBuilder.DropTable(
                name: "ScheduledJobStates");

            migrationBuilder.DropTable(
                name: "SecurityAuditOutbox");

            migrationBuilder.DropTable(
                name: "StandaloneDelegations");

            migrationBuilder.DropTable(
                name: "WorkflowResultPublications");

            migrationBuilder.DropTable(
                name: "WorkflowResultShares");
        }
    }
}
