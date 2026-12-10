using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Knowledge;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests.Knowledge;

/// <summary>Runs the real migration scripts on a disposable SQL Server database (ADR 0015).</summary>
public sealed class KnowledgeSqlSchemaTests : IAsyncLifetime
{
    private readonly string? _baseConnectionString = Environment.GetEnvironmentVariable("OPSPILOT_TEST_SQL_CONNECTION");
    private string? _databaseName;
    private string? _connectionString;

    [SqlServerFact]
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
        Assert.NotEmpty(document.RowVersion);
        Assert.Single(await db.KnowledgeChunks.ToListAsync());
    }

    [SqlServerFact]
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
        Assert.IsType<SqlException>(duplicate.InnerException);
        Assert.Contains(((SqlException)duplicate.InnerException!).Number, new[] { 2601, 2627 });

        db.ChangeTracker.Clear();
        var stored = await db.KnowledgeDocuments.SingleAsync();
        stored.Status = KnowledgeDocumentStatus.Deleted;
        await db.SaveChangesAsync();
        db.KnowledgeDocuments.Add(NewDocument(tenant, "same"));
        await db.SaveChangesAsync();
        Assert.Equal(2, await db.KnowledgeDocuments.CountAsync());
    }

    [SqlServerFact]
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

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(_baseConnectionString))
            return;
        var master = new SqlConnectionStringBuilder(_baseConnectionString) { InitialCatalog = "master" };
        _databaseName = $"OpsPilotKnowledgeTests_{Guid.NewGuid():N}";
        await using (var connection = new SqlConnection(master.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{_databaseName}]";
            await command.ExecuteNonQueryAsync();
        }
        master.InitialCatalog = _databaseName;
        _connectionString = master.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (_baseConnectionString is null || _databaseName is null)
            return;
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(_baseConnectionString) { InitialCatalog = "master" };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}];";
        await command.ExecuteNonQueryAsync();
    }

    private async Task ApplyMigrationsAsync()
    {
        var directory = FindSqlDirectory();
        foreach (var file in Directory.GetFiles(directory, "*.sql").Order(StringComparer.Ordinal))
        {
            for (var pass = 0; pass < 2; pass++)
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = await File.ReadAllTextAsync(file);
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var db = Context(null);
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Test" });
        await db.SaveChangesAsync();
        return tenant;
    }

    private OpsPilotDbContext Context(Guid? tenant) =>
        new(new DbContextOptionsBuilder<OpsPilotDbContext>().UseSqlServer(_connectionString).Options, tenant);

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

    private static string FindSqlDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "infrastructure", "sql")))
            directory = directory.Parent;
        return directory is null
            ? throw new DirectoryNotFoundException("infrastructure/sql was not found above the test output directory.")
            : Path.Combine(directory.FullName, "infrastructure", "sql");
    }
}
