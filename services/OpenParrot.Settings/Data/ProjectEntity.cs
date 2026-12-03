using Microsoft.EntityFrameworkCore;

namespace OpenParrot.Settings.Data;

public sealed class ProjectEntity
{
    public string ProjectId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Goal { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string? FolderPath { get; set; }
    public bool FolderProvisioned { get; set; }
    public bool Archived { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset NextIndexAt { get; set; }
    public DateTimeOffset? LastIndexedAt { get; set; }
    public string IndexState { get; set; } = "pending";
}
public sealed class ProjectSourceEntity
{
    public long Id { get; set; }
    public string ProjectId { get; set; } = "";
    public string Path { get; set; } = "";
}
public sealed class ProjectAssignmentEntity
{
    public string UserId { get; set; } = "";
    public string OperationId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string MembershipsJson { get; set; } = "[]";
    public string? DestinationPath { get; set; }
}
public sealed class ProjectSectionEntity
{
    public long Id { get; set; }
    public string ProjectId { get; set; } = "";
    public string Path { get; set; } = "";
    public string Version { get; set; } = "";
    public int Offset { get; set; }
    public string Text { get; set; } = "";
    public string Generation { get; set; } = "";
    public float[]? Vector { get; set; }
}
public sealed class ProjectEmbeddingEntity
{
    public string Id { get; set; } = "default";
    public string ConfigurationJson { get; set; } = "{}";
}
public static class ProjectModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<ProjectAssignmentEntity>(e =>
        {
            e.ToTable("ProjectAssignments"); e.HasKey(x => new { x.UserId, x.OperationId });
            e.HasOne<ProjectEntity>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<ProjectEntity>(e =>
        {
            e.ToTable("Projects"); e.HasKey(x => x.ProjectId);
            e.HasIndex(x => new { x.UserId, x.Archived }); e.HasIndex(x => x.NextIndexAt);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.Property<string>("FolderPathKey").HasComputedColumnSql("lower(\"FolderPath\")", stored: true);
            e.HasIndex("UserId", "FolderPathKey").IsUnique();
        });
        model.Entity<ProjectSourceEntity>(e => { e.ToTable("ProjectSources"); e.HasKey(x => x.Id); e.HasIndex(x => new { x.ProjectId, x.Path }).IsUnique(); e.HasOne<ProjectEntity>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<ProjectSectionEntity>(e => { e.ToTable("ProjectSections"); e.HasKey(x => x.Id); e.HasIndex(x => new { x.ProjectId, x.Path, x.Offset }).IsUnique(); e.Property(x => x.Vector).HasColumnType("real[]"); e.HasOne<ProjectEntity>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<ProjectEmbeddingEntity>(e => { e.ToTable("ProjectEmbeddingConfiguration"); e.HasKey(x => x.Id); });
    }
}
