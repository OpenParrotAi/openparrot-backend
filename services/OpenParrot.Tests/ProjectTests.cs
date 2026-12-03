using OpenParrot.Route.Services.Tools.Dispatch;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Llm;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Skills;
using OpenParrot.Route.Services.Tools.Contracts;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Settings.Data;
using OpenParrot.Settings.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ProjectTextTests
{
    [Theory]
    [InlineData("Website Relaunch", "website-relaunch")]
    [InlineData("Über größe Äpfel!", "ueber-groesse-aepfel")]
    [InlineData("😀 / ..", "project")]
    public void FolderNamesUseReadableSafeSlugs(string name, string expected) => Assert.Equal(expected, ProjectFolders.Name(name));

    [Fact]
    public void FolderNamesReserveSpaceForCollisionSuffixes()
    {
        var name = new string('a', 120);
        Assert.Equal(new string('a', 30), ProjectFolders.Name(name));
        Assert.Equal(new string('a', 28) + "-2", ProjectFolders.Name(name, 2));
        Assert.Equal(30, ProjectFolders.Name(name, 10000).Length);
        Assert.False(ProjectFolders.IsValid("projects/../escape"));
        Assert.False(ProjectFolders.IsValid("Projects/readable-name"));
        Assert.False(ProjectFolders.IsValid("projects/" + new string('a', 31)));
    }
    [Theory]
    [InlineData("../secret.md")]
    [InlineData("/etc/passwd")]
    [InlineData("folder/../../note.md")]
    [InlineData(".obsidian/config.json")]
    [InlineData("C:\\note.md")]
    public void RejectsPathsOutsideVisibleVault(string path) => Assert.Throws<ArgumentException>(() => ProjectText.Path(path));

    [Fact]
    public void SectionsCoverTheSourceWithoutSplittingSurrogates()
    {
        var text = string.Concat(Enumerable.Repeat("A sentence about operating costs. 😀\n\n", 400));
        var sections = ProjectText.Sections("Notes/budget.md", text);
        Assert.All(sections, s => { Assert.InRange(s.Text.Length, 1, 2000); Assert.False(char.IsLowSurrogate(s.Text[0])); Assert.False(char.IsHighSurrogate(s.Text[^1])); Assert.Equal(text.Substring(s.Offset, s.Text.Length), s.Text); });
        Assert.Equal(text.Length, sections[^1].Offset + sections[^1].Text.Length);
        for (var i = 1; i < sections.Count; i++) Assert.InRange(sections[i].Offset, sections[i - 1].Offset + 1, sections[i - 1].Offset + sections[i - 1].Text.Length);
    }
    [Fact]
    public void VectorsAndLexicalSearchHaveDeterministicBoundaries()
    {
        Assert.Equal(1, ProjectText.Cosine([1, 2], [2, 4]), 6);
        Assert.Equal(0, ProjectText.Cosine([1], [1, 2]));
        Assert.True(ProjectText.LexicalScore("budget costs", "budget.md", "monthly costs") > 0);
        Assert.False(ProjectText.Belongs("Projects/other/secret.md", "Projects/current", []));
        Assert.False(ProjectText.Belongs("Projects/current-other/a.md", "Projects/current", []));
    }
}

[Collection("postgres")]
public sealed class ProjectPersistenceTests(PostgresFixture postgres)
{
    [Fact]
    public async Task AssignmentMovesTheSourceAndPreservesAutomaticAndExplicitMemberships()
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>()
            .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("projectassignment")).Options);
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        var factory = new ProjectHttpFactory();
        var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        var old = await store.SaveAsync("alice", null, new("Old"), default);
        var shared = await store.SaveAsync("alice", null, new("Shared"), default);
        var target = await store.SaveAsync("alice", null, new("Target"), default);
        await store.FilesAsync(await store.OwnedAsync("alice", old.ProjectId, default), default, provision: true, userOperation: true);
        var source = old.FolderPath + "/report.md";
        await store.LinkAsync("alice", shared.ProjectId, source, false, default);
        var request = new ProjectSourceAssign(source, Guid.NewGuid().ToString("N"));
        var result = await store.AssignSourceAsync("alice", target.ProjectId, request, default);
        Assert.Equal(target.FolderPath + "/report.md", result.Path);
        var memberships = await store.MembershipAsync("alice", result.Path, default);
        Assert.Equal(3, memberships.Count);
        Assert.Empty(await store.MembershipAsync("bob", result.Path, default));
        Assert.Empty(await db.Set<ProjectSourceEntity>().Where(x => x.Path == source).ToListAsync());
        Assert.Equal(2, await db.Set<ProjectSourceEntity>().CountAsync(x => x.Path == result.Path));
        Assert.Equal(result, await store.AssignSourceAsync("alice", target.ProjectId, request, default));
        Assert.Equal(1, factory.AssignmentCalls);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.AssignSourceAsync("alice", shared.ProjectId, request, default))).StatusCode);
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.AssignSourceAsync("bob", target.ProjectId, request, default))).StatusCode);
    }

    [Fact]
    public async Task AssignmentRetriesALostWorkspaceResponseAndKeepsExistingTargetLinks()
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>()
            .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("projectassignmentretry")).Options);
        await db.Database.MigrateAsync();
        var factory = new ProjectHttpFactory { LoseAssignmentReply = true };
        var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        var project = await store.SaveAsync("alice", null, new("Target"), default);
        await store.LinkAsync("alice", project.ProjectId, "report.md", false, default);
        var request = new ProjectSourceAssign("report.md", Guid.NewGuid().ToString("N"));
        await Assert.ThrowsAsync<HttpRequestException>(() => store.AssignSourceAsync("alice", project.ProjectId, request, default));
        db.ChangeTracker.Clear();
        Assert.Equal("report.md", Assert.Single(await store.LinksAsync(project.ProjectId, default)));
        var result = await store.AssignSourceAsync("alice", project.ProjectId, request, default);
        Assert.Empty(await store.LinksAsync(project.ProjectId, default));
        Assert.Single(await store.MembershipAsync("alice", result.Path, default));
        Assert.Single(factory.Assignments);

        var samePath = new ProjectSourceAssign(result.Path, Guid.NewGuid().ToString("N"));
        await store.AssignSourceAsync("alice", project.ProjectId, samePath, default);
        Assert.Empty(await store.LinksAsync(project.ProjectId, default));
        Assert.Single(await store.MembershipAsync("alice", result.Path, default));
    }

    [Fact]
    public async Task FolderReservationsAreUniqueStableAndSkipUnrelatedStorage()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("projectfolders");
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(connection).Options);
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        var factory = new ProjectHttpFactory();
        var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        var first = await store.SaveAsync("alice", null, new("Über Website"), default);
        var second = await store.SaveAsync("alice", null, new("Über Website"), default);
        Assert.Equal("projects/ueber-website", first.FolderPath);
        Assert.Equal("projects/ueber-website-2", second.FolderPath);
        factory.Folders[first.FolderPath] = null;
        factory.Folders["projects/ueber-website-3"] = null;
        await store.FilesAsync(await store.OwnedAsync("alice", first.ProjectId, default), default, provision: true, userOperation: true);
        var bound = await store.OwnedAsync("alice", first.ProjectId, default);
        Assert.Equal("projects/ueber-website-4", bound.FolderPath);
        var renamed = await store.SaveAsync("alice", first.ProjectId, new("New name", Revision: bound.Revision), default);
        Assert.Equal(bound.FolderPath, renamed.FolderPath);
        await store.FilesAsync(bound, default, provision: true, userOperation: true);
        Assert.Equal(3, factory.Folders.Count);
        Assert.Equal(first.ProjectId, factory.Folders[renamed.FolderPath]);
        Assert.Null(factory.Folders[first.FolderPath]);
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.FolderStatusAsync("bob", first.ProjectId, true, default))).StatusCode);
    }

    [Fact]
    public async Task ConcurrentProjectCreationReservesDifferentNames()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("projectfolderrace");
        await using (var schema = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(connection).Options))
            await schema.Database.MigrateAsync();
        var projects = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(connection).Options);
            var store = new ProjectStore(db, new ProjectHttpFactory(), new ConfigurationBuilder().Build());
            return await store.SaveAsync("alice", null, new(new string('a', 120)), default);
        }));
        Assert.Equal(8, projects.Select(p => p.FolderPath).Distinct().Count());
        Assert.All(projects, p => Assert.InRange(p.FolderPath[9..].Length, 1, 30));
    }

    [Theory]
    [InlineData("Projects")]
    [InlineData("projects")]
    public async Task LegacyFoldersAreInspectedWithoutWritesAndKeepTheirActualPath(string parent)
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("legacyfolders")).Options);
        await db.Database.MigrateAsync();
        var project = new ProjectEntity { ProjectId = new string('a', 32), UserId = "alice", Name = "Existing project", Revision = 1 };
        db.Add(project); await db.SaveChangesAsync();
        var factory = new ProjectHttpFactory(); factory.Folders[parent + "/" + project.ProjectId] = null;
        var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        var status = await store.FolderStatusAsync("alice", project.ProjectId, true, default);
        Assert.Equal(new ProjectFolderStatus(parent + "/" + project.ProjectId, "ready"), status);
        Assert.Null(project.FolderPath);
        await store.FilesAsync(project, default, provision: true, userOperation: true);
        Assert.Equal(status.FolderPath, project.FolderPath);
        Assert.True(project.FolderProvisioned);
        Assert.Single(factory.Folders);
    }

    [Fact]
    public async Task MissingLegacyFoldersReceiveReadableNamesButDeniedAndAmbiguousFoldersDoNot()
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("legacyfolderstates")).Options);
        await db.Database.MigrateAsync();
        var project = new ProjectEntity { ProjectId = new string('a', 32), UserId = "alice", Name = "Website Relaunch", Revision = 1 };
        db.Add(project); await db.SaveChangesAsync();
        var factory = new ProjectHttpFactory { VaultDenied = true };
        var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        Assert.Equal("unavailable", (await store.FolderStatusAsync("alice", project.ProjectId, true, default)).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.FilesAsync(project, default, provision: true, userOperation: true))).StatusCode);
        Assert.Null(project.FolderPath);
        factory.VaultDenied = false;
        factory.Folders["Projects/" + project.ProjectId] = null;
        factory.Folders["projects/" + project.ProjectId] = null;
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.FilesAsync(project, default, provision: true, userOperation: true))).StatusCode);
        Assert.Null(project.FolderPath);
        factory.Folders.Clear();
        await store.FilesAsync(project, default, provision: true, userOperation: true);
        Assert.Equal("projects/website-relaunch", project.FolderPath);
    }

    [Fact]
    public async Task LostProvisioningResponsesReuseThePersistedReservation()
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("folderretry")).Options);
        await db.Database.MigrateAsync();
        var factory = new ProjectHttpFactory { LoseProvisionReply = true };
        var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        var record = await store.SaveAsync("alice", null, new("Website Relaunch"), default);
        var project = await store.OwnedAsync("alice", record.ProjectId, default);
        await Assert.ThrowsAsync<HttpRequestException>(() => store.FilesAsync(project, default, provision: true, userOperation: true));
        Assert.False(project.FolderProvisioned);
        await store.FilesAsync(project, default, provision: true, userOperation: true);
        Assert.Equal(record.FolderPath, project.FolderPath);
        Assert.True(project.FolderProvisioned);
        Assert.Single(factory.Folders);
    }
    [Fact]
    public async Task ProjectsValidateOwnershipRevisionAndRemainAvailableWithoutEmbeddings()
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("projects")).Options);
        await db.Database.MigrateAsync();
        var factory = new ProjectHttpFactory(); var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        var project = await store.SaveAsync("alice", null, new("Relaunch", "Goal"), default);
        Assert.Equal("projects/relaunch", project.FolderPath);
        Assert.Empty(await store.ListAsync("bob", default));
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.OwnedAsync("bob", project.ProjectId, default))).StatusCode);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.SaveAsync("alice", project.ProjectId, new("New name"), default))).StatusCode);
        await Assert.ThrowsAsync<BadHttpRequestException>(() => store.SaveAsync("alice", null, new("Name", Instructions: new string('x', 2001)), default));
        factory.Files = new([new(project.FolderPath + "/costs.md", ProjectText.Hash("Monthly operating costs are 100 EUR."), "Monthly operating costs are 100 EUR.", "available")]);
        var result = await store.SearchAsync("alice", project.ProjectId, new("operating costs"), default);
        Assert.Equal("text", result.Mode); Assert.Single(result.Sections); Assert.NotNull(result.Notice);
        Assert.Equal(0, factory.EmbeddingCalls);
        await Assert.ThrowsAsync<BadHttpRequestException>(() => store.SearchAsync("alice", project.ProjectId, new("", "other/private.md"), default));
        await Assert.ThrowsAsync<BadHttpRequestException>(() => store.SaveEmbeddingAsync(new("OpenAI", "model", "v1"), default));
    }

    [Fact]
    public async Task ReindexReusesVectorsAndNeverReturnsDeletedOrChangedIndexedText()
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("projectindex")).Options);
        await db.Database.MigrateAsync();
        var factory = new ProjectHttpFactory(); var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        var settings = await store.SaveEmbeddingAsync(new("LMStudio", "local", "v1"), default); factory.Generation = settings.Generation;
        var project = await store.SaveAsync("alice", null, new("Test"), default);
        factory.Files = new([new(project.FolderPath + "/costs.md", ProjectText.Hash("Monthly operating expenses."), "Monthly operating expenses.", "available")]);
        var p = await store.OwnedAsync("alice", project.ProjectId, default);
        await store.IndexAsync(p, default); var calls = factory.EmbeddingCalls;
        await store.IndexAsync(p, default); Assert.Equal(calls, factory.EmbeddingCalls);
        var semantic = await store.SearchAsync("alice", project.ProjectId, new("laufende Kosten"), default);
        Assert.Equal("hybrid", semantic.Mode); Assert.Single(semantic.Sections);
        factory.Files = new([new(project.FolderPath + "/costs.md", ProjectText.Hash("Changed source."), "Changed source.", "available")]);
        var changed = await store.SearchAsync("alice", project.ProjectId, new("expenses"), default);
        Assert.Empty(changed.Sections); Assert.True(changed.Incomplete);
        factory.Files = new([]);
        Assert.Empty((await store.SearchAsync("alice", project.ProjectId, new("expenses"), default)).Sections);
    }

    [Fact]
    public async Task AssignmentPreservesMessagesAndRejectsForeignChatsAndActiveRuns()
    {
        await using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("projectchats")).Options);
        await db.Database.MigrateAsync(); var store = new SessionStore(db);
        var chat = await store.CreateChatAsync("agent", "alice", default); var id = Guid.NewGuid().ToString("N");
        await store.AddMessageAsync("agent", new("", "alice", "Keep this", ChannelKind.App, DateTimeOffset.UtcNow, Role: SessionMessageRole.User, ChatSessionId: chat.ChatSessionId), default);
        Assert.Equal(id, (await store.AssignProjectAsync("alice", "agent", chat.ChatSessionId, id, default)).ProjectId);
        Assert.Single(await store.GetMessagesAsync("agent", "alice", ChannelKind.App, 20, null, default, chat.ChatSessionId));
        await Assert.ThrowsAsync<BadHttpRequestException>(() => store.AssignProjectAsync("bob", "agent", chat.ChatSessionId, id, default));
        await store.AddRunAsync(new Run("active", "agent", "alice", ChannelKind.App, RunStatus.Running, DateTimeOffset.UtcNow, ChatSessionId: chat.ChatSessionId), default);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.AssignProjectAsync("alice", "agent", chat.ChatSessionId, null, default))).StatusCode);
    }

    [Fact]
    public async Task DurableBudgetIsSharedAcrossRunsAndSurvivesRuntimeRecreation()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("projectbudget");
        var services = new ServiceCollection().AddDbContext<RouteDbContext>(o => o.UseNpgsql(connection)).BuildServiceProvider();
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>(); await db.Database.MigrateAsync();
            db.AddRange(new ProjectRunEntity { RunId = "parent", BudgetId = "same", UserId = "alice", ChatSessionId = "chat", ProjectId = "project" }, new ProjectRunEntity { RunId = "child", BudgetId = "same", UserId = "alice", ChatSessionId = "chat", ProjectId = "project" }); await db.SaveChangesAsync();
        }
        var runtime = new ProjectRuntime(services.GetRequiredService<IServiceScopeFactory>(), new ProjectHttpFactory(), new ConfigurationBuilder().Build());
        var sections = ProjectText.Sections("note.md", new string('x', 20000));
        var first = await runtime.BudgetAsync("parent", new("text", sections.Take(5).ToArray(), false), default);
        var restarted = new ProjectRuntime(services.GetRequiredService<IServiceScopeFactory>(), new ProjectHttpFactory(), new ConfigurationBuilder().Build());
        var second = await restarted.BudgetAsync("child", new("text", sections, false), default);
        using var parsed = JsonDocument.Parse(second);
        Assert.InRange(parsed.RootElement.GetProperty("charactersUsed").GetInt32(), 10000, 12000);
        Assert.Equal(5, parsed.RootElement.GetProperty("alreadyLoaded").GetInt32());
        Assert.True(parsed.RootElement.GetProperty("budgetLimited").GetBoolean());
        Assert.NotEmpty(first);
        await services.DisposeAsync();
    }

    [Fact]
    public async Task IndexSplitsOversizedInputsAndResumesWithoutMixingGenerations()
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("projectsplit")).Options);
        await db.Database.MigrateAsync();
        var factory = new ProjectHttpFactory { MaximumInput = 600 }; var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        factory.Generation = (await store.SaveEmbeddingAsync(new("Ollama", "local", "v1"), default)).Generation;
        var project = await store.SaveAsync("alice", null, new("Test"), default);
        var content = new string('x', 1800);
        factory.Files = new([new(project.FolderPath + "/long.md", ProjectText.Hash(content), content, "available")]);
        var entity = await store.OwnedAsync("alice", project.ProjectId, default);
        await store.IndexAsync(entity, default);
        var rows = await db.Set<ProjectSectionEntity>().OrderBy(x => x.Offset).ToArrayAsync();
        Assert.All(rows, row => { Assert.InRange(row.Text.Length, 1, 600); Assert.NotNull(row.Vector); });
        Assert.Equal(content, string.Concat(rows.Select(x => x.Text)));
        var read = await store.SearchAsync("alice", project.ProjectId, new("", rows[0].Path, rows[0].Version, rows[1].Offset), default);
        Assert.Equal(rows[1].Offset, Assert.Single(read.Sections).Offset);
        Assert.Equal(content[rows[1].Offset..], read.Sections[0].Text);
        var calls = factory.EmbeddingCalls;
        await store.IndexAsync(entity, default); Assert.Equal(calls, factory.EmbeddingCalls);
        factory.Generation = (await store.SaveEmbeddingAsync(new("Ollama", "local", "v2"), default)).Generation;
        await store.IndexAsync(entity, default);
        var rebuilt = await db.Set<ProjectSectionEntity>().OrderBy(x => x.Offset).ToListAsync();
        Assert.All(rebuilt, row => Assert.Equal(factory.Generation, row.Generation));
        Assert.Equal(content, string.Concat(rebuilt.Select(x => x.Text)));
        factory.Offline = true;
        Assert.Equal("text", (await store.SearchAsync("alice", project.ProjectId, new("long"), default)).Mode);
    }

    [Fact]
    public async Task ModelSubdivisionHandlesOverlappingParagraphBoundaries()
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("projectoverlap")).Options);
        await db.Database.MigrateAsync();
        var factory = new ProjectHttpFactory { MaximumInput = 200 }; var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        factory.Generation = (await store.SaveEmbeddingAsync(new("Ollama", "local", "v1"), default)).Generation;
        var project = await store.SaveAsync("alice", null, new("Overlap"), default);
        var content = new string('x', 1599) + "\n" + new string('y', 2000);
        factory.Files = new([new(project.FolderPath + "/paragraphs.md", ProjectText.Hash(content), content, "available")]);
        var entity = await store.OwnedAsync("alice", project.ProjectId, default);
        for (var pass = 0; pass < 3 && entity.IndexState != "ready"; pass++) await store.IndexAsync(entity, default);
        Assert.Equal("ready", entity.IndexState);
        var covered = new bool[content.Length];
        foreach (var row in await db.Set<ProjectSectionEntity>().ToListAsync())
        {
            Assert.Equal(content.Substring(row.Offset, row.Text.Length), row.Text); Assert.NotNull(row.Vector);
            for (var i = row.Offset; i < row.Offset + row.Text.Length; i++) covered[i] = true;
        }
        Assert.All(covered, Assert.True);
    }

    [Fact]
    public async Task SourcePagingIndexesAndSearchesBeyondTheFirstPage()
    {
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("projectpages")).Options);
        await db.Database.MigrateAsync();
        var factory = new ProjectHttpFactory(); var store = new ProjectStore(db, factory, new ConfigurationBuilder().Build());
        var project = await store.SaveAsync("alice", null, new("Large project"), default);
        var first = project.FolderPath + "/a.md"; var last = project.FolderPath + "/z.md";
        factory.Files = new([new(first, ProjectText.Hash("Earlier notes"), "Earlier notes", "available")], NextPath: first);
        factory.LastPage = new([new(last, ProjectText.Hash("The final budget decision"), "The final budget decision", "available")]);
        await store.IndexAsync(await store.OwnedAsync("alice", project.ProjectId, default), default);
        Assert.Equal(2, await db.Set<ProjectSectionEntity>().CountAsync());
        Assert.Equal(last, Assert.Single((await store.SearchAsync("alice", project.ProjectId, new("budget decision"), default)).Sections).Path);
    }

    [Fact]
    public async Task ProjectModelCallsExcludeGlobalMemoryAndOldRawRetrieval()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("projectcontext");
        await using var container = new ServiceCollection().AddDbContext<RouteDbContext>(o => o.UseNpgsql(connection)).BuildServiceProvider();
        using (var scope = container.CreateScope()) await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
        var harness = new RuntimeHarness();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["OpenParrot:SessionBaseUrl"] = "http://session", ["OpenParrot:SettingsBaseUrl"] = "http://settings", ["OpenParrot:ConnectBaseUrl"] = "http://connect" }).Build();
        var runtime = new ProjectRuntime(container.GetRequiredService<IServiceScopeFactory>(), harness, config);
        var orchestrator = new AgentRunOrchestrator(harness, config, harness, harness, harness, new ToolPolicyService(config), harness, harness,
            new RouteSettingsClient(config, harness, NullLogger<RouteSettingsClient>.Instance), NullLogger<AgentRunOrchestrator>.Instance, projectRuntime: runtime);
        var tools = harness.GetRegisteredToolNames();
        var request = new AgentRequest("agent", "alice", "What is our budget?", ChannelKind.App, DateTimeOffset.UtcNow, ChatSessionId: "chat");
        var agent = new AgentRuntimeConfig(LlmProviderKind.OpenAI, "test", tools, 4, []);
        var first = await orchestrator.ExecuteAsync(request, agent, default);
        Assert.Equal(RunStatus.Completed, first.Status);
        var executor = ToolExecutor.CreateForTesting(harness, new ToolArgumentValidator(),
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance), new ToolPolicyService(config),
            new DelegationStatusResolver(harness, config), harness, config, builtinTools: [new ProjectRememberTool(runtime)], projectRuntime: runtime);
        foreach (var name in new[] { "settings_memory_read", "settings_memory_write" })
        {
            var denied = await executor.ExecuteAsync(new("agent", ChannelKind.App, first.RunId, "blocked", name, "{}", UserId: "alice", ChatSessionId: "chat"), default);
            Assert.Equal("project_memory_isolated", denied.Failure?.Code);
        }
        var remember = new ToolContext("agent", "alice", ChannelKind.App, first.RunId, "save", agent,
            OpenParrot.Shared.Tools.BuiltInToolCatalog.All.Single(x => x.Name == "project_remember"), "{\"title\":\"Budget\",\"content\":\"Approved\"}",
            "http://session", "http://connect", ChatSessionId: "chat");
        Assert.Equal("projects/project", await runtime.VaultFolderAsync(remember, true, default));
        Assert.Equal("projects/project", await runtime.VaultFolderAsync(remember, false, default));
        Assert.Null(await runtime.VaultFolderAsync(remember with { RunId = "non-project" }, true, default));
        await Assert.ThrowsAsync<ToolTerminalException>(() => runtime.VaultFolderAsync(remember with { UserId = "bob" }, true, default));
        harness.DenyProjectFolder = true;
        await Assert.ThrowsAsync<ToolTerminalException>(() => runtime.VaultFolderAsync(remember, true, default));
        harness.DenyProjectFolder = false;
        await runtime.ExecuteAsync(remember, default);
        await runtime.ExecuteAsync(remember with { ToolCallId = "retry" }, default);
        Assert.Equal(harness.Notes[0].OperationId, harness.Notes[1].OperationId);
        harness.DenyAuthority = true;
        var folderCalls = harness.Paths.Count(x => x.EndsWith("/provision"));
        await Assert.ThrowsAsync<ToolTerminalException>(() => runtime.VaultFolderAsync(remember, true, default));
        Assert.Equal(folderCalls, harness.Paths.Count(x => x.EndsWith("/provision")));
        var deniedSave = await executor.ExecuteAsync(new("agent", ChannelKind.App, first.RunId, "save-denied", "project_remember", remember.ArgumentsJson, UserId: "alice", ChatSessionId: "chat"), default);
        Assert.False(deniedSave.Success); Assert.Equal("project_access_denied", deniedSave.Failure?.Code);
        Assert.Equal(2, harness.Notes.Count);
        harness.DenyAuthority = false;
        Assert.Equal(harness.History.First(x => x.Role == SessionMessageRole.User).MessageId, harness.Notes[0].MessageId);
        Assert.Contains(harness.Turns, t => t.Messages.Any(m => m.Content.Contains("PRIVATE_RETRIEVED_SOURCE")));
        var second = await orchestrator.ExecuteAsync(request with { Message = "Rephrase your answer.", RequestedAt = request.RequestedAt.AddMinutes(1) }, agent, default);
        Assert.Equal(RunStatus.Completed, second.Status);
        Assert.DoesNotContain(harness.Turns[^1].Messages, m => m.Content.Contains("PRIVATE_RETRIEVED_SOURCE"));
        Assert.DoesNotContain(harness.History, m => m.Content.Contains("PRIVATE_RETRIEVED_SOURCE"));
        Assert.All(harness.Turns, t => Assert.DoesNotContain(t.Tools, tool => tool.Name.StartsWith("settings_memory", StringComparison.Ordinal)));
        Assert.DoesNotContain(harness.Paths, path => path.Contains("/memory") || path.Contains("/sources"));
        Assert.Equal(1, harness.ToolCalls);
        var parent = await runtime.RunAsync(first.RunId, default);
        await runtime.BeginAsync(request with { AgentId = "another", ProjectParentRunId = first.RunId }, "delegate", default);
        Assert.Equal(parent!.BudgetId, (await runtime.RunAsync("delegate", default))!.BudgetId);
        Assert.NotEqual(parent.BudgetId, (await runtime.RunAsync(second.RunId, default))!.BudgetId);
    }

    private sealed class RuntimeHarness : IHttpClientFactory, ILlmProviderFactory, ILlmProviderClient, IToolRegistry, ISkillRegistry, IToolExecutor, IAudioAttachmentPreparationService
    {
        public List<LlmTurnRequest> Turns { get; } = [];
        public List<SessionMessage> History { get; } = [];
        public List<string> Paths { get; } = [];
        public List<ProjectNoteWrite> Notes { get; } = [];
        public int ToolCalls { get; private set; }
        public bool DenyAuthority { get; set; }
        public bool DenyProjectFolder { get; set; }
        private readonly ToolDefinition[] definitions = OpenParrot.Shared.Tools.BuiltInToolCatalog.All.Where(x => x.Name is "project_search" or "project_remember" or "settings_memory_read" or "settings_memory_write").ToArray();
        public LlmProviderKind Provider => LlmProviderKind.OpenAI;
        public ILlmProviderClient Resolve(LlmProviderKind provider) => this;
        public Task<LlmTurnResult> CompleteTurnAsync(LlmTurnRequest request, CancellationToken ct)
        {
            Turns.Add(request with { Messages = request.Messages.ToArray() });
            return Task.FromResult(Turns.Count == 1
                ? new LlmTurnResult("OpenAI", "test", [new ToolCallOutput("search", "project_search", "{\"query\":\"budget\"}")], false, 1, 1)
                : new LlmTurnResult("OpenAI", "test", [new TextOutput("See [the decision](vault://personal/decision.md).")], true, 1, 1));
        }
        public Task<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken ct)
        { ToolCalls++; return Task.FromResult(new ToolExecutionResult(request.ToolName, "{\"text\":\"PRIVATE_RETRIEVED_SOURCE\"}", true)); }
        public Task<IReadOnlyList<MessageAttachment>?> PrepareAsync(AgentRuntimeConfig config, IReadOnlyList<MessageAttachment>? attachments, CancellationToken ct) => Task.FromResult(attachments);
        public SkillRegistrySnapshot GetSnapshot() => new(new Dictionary<string, SkillDefinition>(), new Dictionary<string, string>(), []);
        public IReadOnlyList<ToolDefinition> ListToolsForAgent(string agent) => definitions;
        public ToolDefinition? GetTool(string agent, string name) => definitions.FirstOrDefault(x => x.Name == name);
        public ToolDefinition? GetRegisteredTool(string agent, string name) => GetTool(agent, name);
        public IReadOnlyList<string> GetRegisteredToolNames() => definitions.Select(x => x.Name).ToArray();
        public IReadOnlyList<string> GetUnknownAllowedTools(string agent) => [];
        public ToolAllowlistDiagnostics GetAllowlistDiagnostics(string agent) => new([], []);
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(RuntimeHarness owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var path = request.RequestUri!.AbsolutePath; owner.Paths.Add(path);
                if (path.EndsWith("/vault-tools/vault_info") && owner.DenyAuthority) return new(HttpStatusCode.Forbidden);
                if (path.EndsWith("/provision") && owner.DenyProjectFolder) return new(HttpStatusCode.Forbidden);
                object? result = new { ok = true };
                if (path == "/api/projects/chats/chat") result = new ChatSessionRecord("chat", "agent", "Chat", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, ProjectId: "project");
                else if (path.EndsWith("/projects/project")) result = new ProjectRecord("project", "Project", "Goal", "Instructions", false, "Projects/project", DateTimeOffset.UtcNow, 1);
                else if (path.EndsWith("/provision")) result = new ProjectFilesResponse([], Folder: new("projects/project", "ready"));
                else if (path.EndsWith("/folder")) result = new ProjectFolderStatus("projects/project", "ready");
                else if (path.EndsWith("/vault")) result = new UserVaultProfile("alice", Guid.Empty.ToString(), "Vault", true, true, "readWrite", "", null, null, [], [], "wikilink", "append", DateTimeOffset.UtcNow);
                else if (path.EndsWith("/model-context")) result = new SessionModelContext(null, null, owner.History.ToArray());
                else if (path.EndsWith("/messages") && request.Method == HttpMethod.Get) result = new CursorPage<SessionMessage>(owner.History.ToArray());
                else if (path.EndsWith("/messages") && request.Method == HttpMethod.Post) owner.History.Add((await request.Content!.ReadFromJsonAsync<SessionMessage>(ct))! with { MessageId = Guid.NewGuid().ToString("N") });
                else if (path.EndsWith("/notes") && request.Method == HttpMethod.Post)
                { owner.Notes.Add((await request.Content!.ReadFromJsonAsync<ProjectNoteWrite>(ct))!); result = new ProjectFilesResponse([]); }
                else if (request.Method == HttpMethod.Get) return new(HttpStatusCode.NotFound);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
            }
        }
    }

    private sealed class ProjectHttpFactory : IHttpClientFactory
    {
        public Dictionary<string, ProjectSourceAssignment> Assignments { get; } = new();
        public int AssignmentCalls { get; private set; }
        public bool LoseAssignmentReply { get; set; }
        public Dictionary<string, string?> Folders { get; } = new(StringComparer.Ordinal);
        public bool VaultDenied { get; set; }
        public bool LoseProvisionReply { get; set; }
        public ProjectFilesResponse Files { get; set; } = new([]);
        public ProjectFilesResponse? LastPage { get; set; }
        public string Generation { get; set; } = "";
        public int MaximumInput { get; init; } = 2500;
        public bool Offline { get; set; }
        public int EmbeddingCalls { get; private set; }
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(ProjectHttpFactory owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/embed"))
                {
                    owner.EmbeddingCalls++;
                    var input = await request.Content!.ReadFromJsonAsync<ProjectEmbedRequest>(cancellationToken);
                    if (owner.Offline) return new(HttpStatusCode.ServiceUnavailable);
                    if (input!.Inputs.Any(x => x.Length > owner.MaximumInput)) return new(HttpStatusCode.UnprocessableEntity);
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ProjectEmbedResponse(owner.Generation, input!.Inputs.Select(_ => new float[] { 1, 0 }).ToArray())) };
                }
                var filesRequest = await request.Content!.ReadFromJsonAsync<ProjectFileRequest>(cancellationToken);
                if (filesRequest?.Assignment is { } assignment)
                {
                    owner.AssignmentCalls++;
                    if (!owner.Assignments.TryGetValue(assignment.OperationId, out var result))
                    {
                        result = new(assignment.Path, assignment.Path.StartsWith(filesRequest.FolderPath + "/")
                            ? assignment.Path : filesRequest.FolderPath + "/" + Path.GetFileName(assignment.Path));
                        owner.Assignments.Add(assignment.OperationId, result);
                    }
                    if (owner.LoseAssignmentReply) { owner.LoseAssignmentReply = false; throw new HttpRequestException("Lost assignment response"); }
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ProjectFilesResponse([], Assignment: result)) };
                }
                if (filesRequest is { FolderOnly: true } or { Provision: true })
                {
                    if (owner.VaultDenied) return new(HttpStatusCode.Forbidden);
                    var folder = filesRequest.FolderPath;
                    if (filesRequest.ResolveLegacyFolder)
                    {
                        var upper = "Projects/" + filesRequest.ProjectId;
                        var lower = "projects/" + filesRequest.ProjectId;
                        if (owner.Folders.ContainsKey(upper) && owner.Folders.ContainsKey(lower)) return new(HttpStatusCode.Conflict);
                        folder = owner.Folders.ContainsKey(lower) ? lower : upper;
                    }
                    var exists = owner.Folders.TryGetValue(folder, out var folderOwner);
                    var occupied = exists && filesRequest.RequireOwnership && folderOwner != filesRequest.ProjectId;
                    if (filesRequest.Provision && !occupied)
                    {
                        owner.Folders[folder] = filesRequest.ProjectId;
                        exists = true;
                        if (owner.LoseProvisionReply) { owner.LoseProvisionReply = false; throw new HttpRequestException("Lost response"); }
                    }
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ProjectFilesResponse([], Folder: new(folder, exists && !occupied ? "ready" : "missing"), FolderOccupied: occupied)) };
                }
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(filesRequest?.AfterPath is not null ? owner.LastPage ?? owner.Files : owner.Files) };
            }
        }
    }
}
