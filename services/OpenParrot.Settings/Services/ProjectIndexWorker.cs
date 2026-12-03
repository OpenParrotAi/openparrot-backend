using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;

namespace OpenParrot.Settings.Services;

public sealed class ProjectIndexWorker(IServiceScopeFactory scopes, ILogger<ProjectIndexWorker> logger) : BackgroundService
{
    private static readonly Meter Meter = new("OpenParrot.Projects.Index");
    private static long pendingProjects;
    private static readonly ObservableGauge<long> Backlog = Meter.CreateObservableGauge("project.index.pending", () => Interlocked.Read(ref pendingProjects));
    private static readonly Counter<long> Errors = Meter.CreateCounter<long>("project.index.errors");
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            string? failedProject = null;
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
                Interlocked.Exchange(ref pendingProjects, await db.Set<ProjectEntity>().CountAsync(x => x.NextIndexAt <= DateTimeOffset.UtcNow, stoppingToken));
                await using var tx = await db.Database.BeginTransactionAsync(stoppingToken);
                var project = await db.Set<ProjectEntity>().FromSqlRaw("SELECT * FROM \"Projects\" WHERE \"NextIndexAt\" <= now() ORDER BY \"NextIndexAt\" LIMIT 1 FOR UPDATE SKIP LOCKED").FirstOrDefaultAsync(stoppingToken);
                if (project is not null)
                {
                    failedProject = project.ProjectId;
                    await scope.ServiceProvider.GetRequiredService<ProjectStore>().IndexAsync(project, stoppingToken);
                    await tx.CommitAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                Errors.Add(1);
                logger.LogWarning("Project indexing is temporarily unavailable; a later attempt will retry.");
                if (failedProject is not null)
                {
                    try
                    {
                        using var retryScope = scopes.CreateScope();
                        await retryScope.ServiceProvider.GetRequiredService<SettingsDbContext>().Set<ProjectEntity>().Where(x => x.ProjectId == failedProject)
                            .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextIndexAt, DateTimeOffset.UtcNow.AddMinutes(5)).SetProperty(x => x.IndexState, "unavailable"), stoppingToken);
                    }
                    catch (Exception) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning("Project indexing retry could not be scheduled."); }
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
