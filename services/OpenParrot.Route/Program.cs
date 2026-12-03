using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Llm;
using System.Text.Json.Serialization;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Endpoints;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Delegation;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Data;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Filesystem;
using OpenParrot.Shared.Jobs;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Skills;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<ProjectRuntime>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool, ProjectRememberTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool, ProjectSearchTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool, ProjectReadTool>();
builder.Services.AddSingleton<OpenParrot.Shared.Pricing.BillingCurrencyClient>();
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
var toolRunnerPolicy = new OpenParrotToolRunnerPolicyOptions(builder.Configuration);
var auditOutboxPolicy = OpenParrotAuditOutboxPolicyOptions.Load(builder.Configuration);
builder.Services.AddSingleton(toolRunnerPolicy);
builder.Services.AddSingleton(auditOutboxPolicy);
builder.Services.AddSingleton(TimeProvider.System);
OpenParrotSecurity.ValidateApiKeyConfiguration(builder.Configuration);
OpenParrotJwt.ValidateVerificationConfiguration(builder.Configuration);
OpenParrotInternalMeshTls.ConfigureServer(builder);

// Add services to the container.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
var routeConnectionString = OpenParrotPostgresConnection.PrepareConnectionString(
    builder.Configuration["OpenParrot:RouteConnectionString"]
        ?? throw new InvalidOperationException("OpenParrot:RouteConnectionString must be configured."),
    builder.Configuration);
builder.Services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(routeConnectionString));
builder.Services.AddSingleton<ChatSessionClient>();
builder.Services.AddScoped<RouteQueue>();
builder.Services.AddSingleton<IUserLifecycleClient, UserLifecycleClient>();
builder.Services.AddSingleton<RouteExecutionContext>();
builder.Services.AddHostedService<RouteClaimRecoveryService>();
builder.Services.AddScoped<UserErasureHandler>();
builder.Services.AddScoped<ScheduledJobStateStore>();
builder.Services.AddSingleton<RouteSettingsClient>();
builder.Services.AddSingleton<AgentRuntimeConfigResolver>();
builder.Services.AddSingleton<IJobRegistry, SettingsBackedJobRegistry>();
builder.Services.AddSingleton<ISkillRegistry, SettingsBackedSkillRegistry>();
builder.Services.AddSingleton<IToolRegistry, FileBasedToolRegistry>();
builder.Services.AddSingleton<IToolPolicyService, ToolPolicyService>();
builder.Services.AddSingleton<IToolArgumentValidator, ToolArgumentValidator>();
builder.Services.AddSingleton<IDelegationStatusResolver, DelegationStatusResolver>();
builder.Services.AddSingleton<IWorkflowArtifactStore, WorkflowArtifactStore>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.External.ToolRunnerWorkflowArchives>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Infrastructure.HttpToolGateway>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Execution.IToolConcurrencyLimiter, OpenParrot.Route.Services.Tools.Execution.ToolConcurrencyLimiter>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Execution.IToolRateLimiter, OpenParrot.Route.Services.Tools.Execution.ToolRateLimiter>();
builder.Services.AddSingleton<IRootedFileSystem, RootedFileSystem>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.IWorkspacePathGuard, OpenParrot.Route.Services.Tools.Workspace.WorkspacePathGuard>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.External.IExternalToolRunner, OpenParrot.Route.Services.Tools.External.ExternalToolRunner>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Archive.IArchiveExtractor, OpenParrot.Route.Services.Tools.Archive.ArchiveExtractor>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.FileExtractAdapter>(sp => new OpenParrot.Route.Services.Tools.FileExtractAdapter(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Archive.IArchiveExtractor>()));
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.FileExtractAdapter>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Archive.IArchiveCompressor, OpenParrot.Route.Services.Tools.Archive.ArchiveCompressor>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.FileCompressAdapter>(sp => new OpenParrot.Route.Services.Tools.FileCompressAdapter(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Archive.IArchiveCompressor>()));
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.FileCompressAdapter>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Utility.ClockTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Utility.ClockTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Utility.MathAddTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Utility.MathAddTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Utility.TextConcatTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Utility.TextConcatTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Utility.ArrayCountTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Utility.ArrayCountTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.LlmSession.LlmSessionInfoTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.LlmSession.LlmSessionInfoTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.LlmSession.SessionRestartTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.LlmSession.SessionRestartTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.Tools.FileReadTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileReadTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.Tools.FileWriteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileWriteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.Tools.FileAttachTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileAttachTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.Tools.FileRenameTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileRenameTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.Tools.FileDeleteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileDeleteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderViewTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderViewTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderCreateTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderCreateTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderDeleteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderDeleteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderRenameTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderRenameTool>());
builder.Services.AddSingleton<OpenParrot.Shared.Tools.Search.FileSearchService>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Search.FileGrepTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Search.FileGrepTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Search.FileGlobTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Search.FileGlobTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.IVaultPathResolver, OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultInfoTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultInfoTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultSearchTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultSearchTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultReadNoteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultReadNoteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultReadFileTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultReadFileTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultCreateNoteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultCreateNoteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultWriteFileTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultWriteFileTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultAppendNoteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultAppendNoteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultDeleteNoteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultDeleteNoteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultListFolderTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultListFolderTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultCreateFolderTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultCreateFolderTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Vault.VaultDeleteFolderTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultDeleteFolderTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Web.WebFetchTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Web.WebFetchTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Web.WebSearchTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Web.WebSearchTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Email.IEmailAccountResolver, OpenParrot.Route.Services.Tools.Email.EmailAccountResolver>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Email.EmailFetchTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Email.EmailFetchTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Email.EmailSendTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Email.EmailSendTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Email.EmailMarkTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Email.EmailMarkTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.ISettingsAccessPolicy, OpenParrot.Route.Services.Tools.Settings.SettingsAccessPolicy>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsAgentConfigReadTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsAgentConfigReadTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsAgentConfigWriteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsAgentConfigWriteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsAgentMarkdownReadTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsAgentMarkdownReadTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsAgentMarkdownWriteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsAgentMarkdownWriteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsMemoryReadTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsMemoryReadTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsMemoryWriteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsMemoryWriteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsJobReadTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsJobReadTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsJobWriteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsJobWriteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsSkillReadTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsSkillReadTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsSkillWriteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsSkillWriteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsToolDefinitionReadTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsToolDefinitionReadTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Settings.SettingsToolDefinitionWriteTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsToolDefinitionWriteTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegateTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegateTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanAppendTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanAppendTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationStatusTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationStatusTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanStatusTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanStatusTool>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Question.IPendingQuestionRegistry, OpenParrot.Route.Services.Tools.Question.PendingQuestionRegistry>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Question.IQuestionEventPublisher, OpenParrot.Route.Services.Tools.Question.QuestionEventPublisher>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Question.IChannelQuestionDispatcher, OpenParrot.Route.Services.Tools.Question.ChannelQuestionDispatcher>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Question.UserQuestionTool>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Question.UserQuestionTool>());
builder.Services.AddScoped<OpenParrot.Route.Services.Tools.Question.DurableQuestionCoordinator>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolRegistry>(sp => {
    var reg = new OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolRegistry();
    foreach (var tool in sp.GetServices<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>())
    {
        reg.Register(tool);
    }
    return reg;
});
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolDispatcher>();
builder.Services.AddSingleton<IBuiltinToolDispatcher>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolDispatcher>());
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolCatalogValidator>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolCatalogValidator>());
builder.Services.AddSingleton<IDelegationPlanDocumentBuilder, OpenParrot.Route.Services.Tools.Delegation.DelegationPlanDocumentBuilder>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Execution.IToolConcurrencyLimiter, OpenParrot.Route.Services.Tools.Execution.ToolConcurrencyLimiter>();
builder.Services.AddSingleton<OpenParrot.Route.Services.Tools.Execution.IToolRateLimiter, OpenParrot.Route.Services.Tools.Execution.ToolRateLimiter>();
builder.Services.AddSingleton<IToolExecutor, ToolExecutor>();
builder.Services.AddSingleton<IMcpToolRunner, McpToolRunner>();
builder.Services.AddSingleton<IAudioTranscriptionEngine, DisabledAudioTranscriptionEngine>();
builder.Services.AddSingleton<IAudioAttachmentPreparationService, AudioAttachmentPreparationService>();
builder.Services.AddHttpClient();
OpenParrotInternalMeshTls.AddInternalHttpClient(builder.Services);
builder.Services.AddRouteEgressHttpClient();
builder.Services.AddHttpClient(OpenParrot.Route.Services.Tools.External.ExternalToolRunner.HttpClientName, client =>
    {
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.MaxResponseContentBufferSize = toolRunnerPolicy.ResponseEnvelopeBytes;
    })
    .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
        OpenParrotInternalMeshTls.CreatePrimaryHandler(serviceProvider.GetRequiredService<IConfiguration>()))
    .AddHttpMessageHandler<InternalServiceAuthorizationHandler>();
builder.Services.AddSingleton<RouteEgressClient>();
foreach (var provider in Enum.GetValues<LlmProviderKind>())
{
    builder.Services.AddSingleton<ILlmProviderClient>(sp =>
        new EgressProviderClient(provider, sp.GetRequiredService<RouteEgressClient>()));
}
builder.Services.AddSingleton<ILlmProviderFactory, LlmProviderFactory>();
builder.Services.AddSingleton<IRunEventHub, RunEventHub>();
builder.Services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
builder.Services.AddSingleton<StandaloneDelegationCoordinator>();
builder.Services.AddSingleton<IStandaloneDelegationCoordinator>(sp => sp.GetRequiredService<StandaloneDelegationCoordinator>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<StandaloneDelegationCoordinator>());
builder.Services.AddSingleton<RouteUsageLimitGuard>();
builder.Services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
builder.Services.AddScoped<IDelegationPlanTemplateStore, DelegationPlanTemplateStore>();
builder.Services.AddSingleton<IWorkflowResultStore, WorkflowResultStore>();
builder.Services.AddHostedService<WorkflowResultReconciler>();
builder.Services.AddSingleton<PlanScheduler>();
builder.Services.AddSingleton<WorkflowTemplateRunner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PlanScheduler>());
builder.Services.AddSingleton<IAgentRunOrchestrator, AgentRunOrchestrator>();
builder.Services.AddSingleton<HistoryCompressionProcessor>();
builder.Services.AddHostedService<JobSchedulerService>();
builder.Services.AddHostedService<RouteRetentionCleanupService>();
builder.Services.AddHostedService<RouteSecurityAuditOutboxRelay>();
builder.Services.AddHostedService<RouteWorkerService>();
builder.Services.AddEndpointModules(typeof(Program).Assembly);

var openApiEnabled = builder.Environment.IsDevelopment()
    || builder.Configuration.GetValue("OpenParrot:OpenApi:Enabled", false);
if (openApiEnabled)
{
    builder.Services.AddOpenParrotSwagger("OpenParrot.Route", "v1",
        "Route worker queue and delegation engine. Owns the request queue, dead-letter handling, " +
        "tool execution, SSE event stream, and the delegation-plan/template APIs. " +
        "The `/api/route` endpoint is the only ingress for new agent work; everything else is internal.");
}

var app = builder.Build();
OpenParrotPolicyConfiguration.LogEffectivePolicy(app);
app.UseOpenParrotProblemDetails();
app.UseOpenParrotEndpointPolicyEnforcement();

if (openApiEnabled)
{
    app.UseSwagger(c => c.RouteTemplate = "openapi/{documentName}.json");
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/openapi/v1.json", "OpenParrot.Route v1");
        c.RoutePrefix = "swagger";
    });
}

OpenParrotInternalMeshTls.UseClientCertificatePrincipalResolution(app);

await OpenParrotPostgresConnection.ValidateServerVersionAsync(routeConnectionString);
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
    db.Database.Migrate();
    await LegacyChatSessionMigration.RunAsync(db, scope.ServiceProvider.GetRequiredService<ChatSessionClient>(), CancellationToken.None);
}

app.MapEndpointModules();
app.ValidateOpenParrotEndpointPolicies();

app.Run();

public partial class Program;
