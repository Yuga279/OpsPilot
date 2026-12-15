using System.Net;
using System.Text;
using Amazon.S3;
using Microsoft.Extensions.Configuration;
using OpsPilot.Infrastructure.Knowledge;

namespace OpsPilot.Tests.Deployment;

public sealed class R2DocumentStoreDeploymentTests
{
    [Fact]
    public void Document_store_factory_selects_local_disk_by_default_and_r2_when_configured()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"opspilot-factory-{Guid.NewGuid():N}");
        var localConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DocumentStorage:Root"] = tempRoot,
            })
            .Build();

        var localStore = DocumentStoreFactory.Create(localConfig);
        Assert.IsType<LocalDiskDocumentStore>(localStore);

        var r2Config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DocumentStorage:Provider"] = "R2",
                ["DocumentStorage:R2:Endpoint"] = "https://account.r2.cloudflarestorage.com",
                ["DocumentStorage:R2:Bucket"] = "opspilot-prod",
                ["DocumentStorage:R2:AccessKeyId"] = "key-id",
                ["DocumentStorage:R2:SecretAccessKey"] = "secret",
                ["DocumentStorage:R2:Prefix"] = "documents",
            })
            .Build();

        using var r2Store = Assert.IsType<R2DocumentStore>(DocumentStoreFactory.Create(r2Config));
    }

    [Fact]
    public void Document_store_factory_rejects_unknown_provider_and_invalid_r2_settings()
    {
        var unknownProvider = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DocumentStorage:Provider"] = "UnknownCloud",
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => DocumentStoreFactory.Create(unknownProvider));

        var missingSecret = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DocumentStorage:Provider"] = "R2",
                ["DocumentStorage:R2:Endpoint"] = "https://account.r2.cloudflarestorage.com",
                ["DocumentStorage:R2:Bucket"] = "opspilot-prod",
                ["DocumentStorage:R2:AccessKeyId"] = "key-id",
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => DocumentStoreFactory.Create(missingSecret));
    }

    [Fact]
    public async Task R2_store_isolates_tenants_is_retry_safe_and_surfaces_access_denied()
    {
        var client = new FakeR2Client();
        using var store = new R2DocumentStore(client, "prod/docs");
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var documentId = Guid.NewGuid();

        var keyA = await store.SaveAsync(tenantA, documentId, 1, ".md", "tenant-a-v1"u8.ToArray(), CancellationToken.None);
        var keyB = await store.SaveAsync(tenantB, documentId, 1, ".md", "tenant-b-v1"u8.ToArray(), CancellationToken.None);

        Assert.NotEqual(keyA, keyB);
        Assert.Equal("tenant-a-v1", Encoding.UTF8.GetString(await store.ReadAsync(keyA, CancellationToken.None)));
        Assert.Equal("tenant-b-v1", Encoding.UTF8.GetString(await store.ReadAsync(keyB, CancellationToken.None)));

        // Retry-safe indexing overwrite + idempotent delete
        var retriedKeyA = await store.SaveAsync(tenantA, documentId, 1, ".md", "tenant-a-retry"u8.ToArray(), CancellationToken.None);
        Assert.Equal(keyA, retriedKeyA);
        Assert.Equal("tenant-a-retry", Encoding.UTF8.GetString(await store.ReadAsync(keyA, CancellationToken.None)));
        await store.DeleteAsync(keyA, CancellationToken.None);
        await store.DeleteAsync(keyA, CancellationToken.None);

        // Access-denied from R2 must propagate rather than turning into FileNotFoundException
        client.NextException = new AmazonS3Exception("Access Denied") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "AccessDenied" };
        var denied = await Assert.ThrowsAsync<AmazonS3Exception>(() => store.ReadAsync(keyB, CancellationToken.None));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    private sealed class FakeR2Client : IR2ObjectClient
    {
        private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
        public Exception? NextException { get; set; }

        public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken)
        {
            ThrowIfFaultInjected();
            _objects[key] = content;
            return Task.CompletedTask;
        }

        public Task<byte[]> GetAsync(string key, CancellationToken cancellationToken)
        {
            ThrowIfFaultInjected();
            return _objects.TryGetValue(key, out var bytes)
                ? Task.FromResult(bytes)
                : Task.FromException<byte[]>(new FileNotFoundException("Not found", key));
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            ThrowIfFaultInjected();
            _objects.Remove(key);
            return Task.CompletedTask;
        }

        private void ThrowIfFaultInjected()
        {
            if (NextException is null)
                return;
            var ex = NextException;
            NextException = null;
            throw ex;
        }
    }
}
