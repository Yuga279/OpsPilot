using Npgsql;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Knowledge;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Tests.Support;

namespace OpsPilot.Tests.Knowledge;

/// <summary>Runs the real migration scripts on a disposable PostgreSQL database (ADR 0015).</summary>
public sealed class KnowledgeSqlSchemaTests : IAsyncLifetime
{
    private PostgresTestDatabase? _database;

    [PostgresFact]
    public async Task Migrations_apply_twice_and_match_the_ef_model()
    {
        await ApplyMigrationsAsync();
        var tenant = await SeedTenantAsync();

        await using var db = Context(tenant);
        db.KnowledgeDocuments.Add(NewDocument(tenant, "a"));
        await db.SaveChangesAsync();
        var document = await db.KnowledgeDocuments.SingleAsync();
        db.KnowledgeChunks.Add(new KnowledgeChunk
        {
            Id = KnowledgeChunk.VectorId(document.Id, 1, 0),
            TenantId = tenant,
            DocumentId = document.Id,
            Version = 1,
            ChunkIndex = 0,
            HeadingPath = "A > B",
            ContentHash = new string('c', 64),
            Text = "passage",
            EmbeddingIdentity = "gemini/m/768/v1"
        });
        await db.SaveChangesAsync();
        Assert.NotEqual(0u, document.RowVersion);
        Assert.Single(await db.KnowledgeChunks.ToListAsync());
    }

    [PostgresFact]
    public async Task Tenant_and_sha256_are_unique_among_non_deleted_documents()
    {
        await ApplyMigrationsAsync();
        var tenant = await SeedTenantAsync();
        await using var db = Context(tenant);
        var first = NewDocument(tenant, "same");
        db.KnowledgeDocuments.Add(first);
        await db.SaveChangesAsync();

        db.KnowledgeDocuments.Add(NewDocument(tenant, "same"));
        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.IsType<PostgresException>(duplicate.InnerException);
        Assert.True(OpsPilotDatabase.IsUniqueViolation(duplicate));

        db.ChangeTracker.Clear();
        var stored = await db.KnowledgeDocuments.SingleAsync();
        stored.Status = KnowledgeDocumentStatus.Deleted;
        await db.SaveChangesAsync();
        db.KnowledgeDocuments.Add(NewDocument(tenant, "same"));
        await db.SaveChangesAsync();
        Assert.Equal(2, await db.KnowledgeDocuments.CountAsync());
    }

    [PostgresFact]
    public async Task A_stale_rowversion_is_rejected()
    {
        await ApplyMigrationsAsync();
        var tenant = await SeedTenantAsync();
        await using (var seed = Context(tenant))
        {
            seed.KnowledgeDocuments.Add(NewDocument(tenant, "r"));
            await seed.SaveChangesAsync();
        }

        await using var first = Context(tenant);
        await using var second = Context(tenant);
        var a = await first.KnowledgeDocuments.SingleAsync();
        var b = await second.KnowledgeDocuments.SingleAsync();
        a.Status = KnowledgeDocumentStatus.Deleting;
        await first.SaveChangesAsync();
        b.Status = KnowledgeDocumentStatus.Indexed;

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var db = Context(null);
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Test" });
        await db.SaveChangesAsync();
        return tenant;
    }

    private static KnowledgeDocument NewDocument(Guid tenant, string seed) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Title = seed,
        FileName = $"{seed}.md",
        ContentType = "text/markdown",
        SizeBytes = 10,
        Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed))),
        StorageKey = $"{tenant}/{seed}/v1.md",
        UploadedByUserId = Guid.NewGuid(),
    };

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateAsync("knowledge");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private Task ApplyMigrationsAsync() => _database!.ApplySchemaScriptsAsync();

    private OpsPilotDbContext Context(Guid? tenant) => _database!.Context(tenant);
}
