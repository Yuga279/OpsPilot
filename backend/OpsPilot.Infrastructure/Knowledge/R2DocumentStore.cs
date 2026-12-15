using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using OpsPilot.Application.Knowledge;

namespace OpsPilot.Infrastructure.Knowledge;

/// <summary>Configuration for the private S3-compatible Cloudflare R2 document bucket.</summary>
public sealed class R2DocumentStoreOptions
{
    public const string SectionName = "DocumentStorage:R2";

    public required string Endpoint { get; init; }
    public required string Bucket { get; init; }
    public required string AccessKeyId { get; init; }
    public required string SecretAccessKey { get; init; }
    public string Prefix { get; init; } = "documents";

    public static R2DocumentStoreOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new R2DocumentStoreOptions
        {
            Endpoint = Required(configuration, "Endpoint"),
            Bucket = Required(configuration, "Bucket"),
            AccessKeyId = Required(configuration, "AccessKeyId"),
            SecretAccessKey = Required(configuration, "SecretAccessKey"),
            Prefix = configuration[$"{SectionName}:Prefix"] ?? "documents",
        };
        options.Validate();
        return options;
    }

    public void Validate()
    {
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException($"{SectionName}:Endpoint must be an absolute HTTPS URL.");
        if (!string.IsNullOrWhiteSpace(endpoint.Query) || !string.IsNullOrWhiteSpace(endpoint.Fragment))
            throw new InvalidOperationException($"{SectionName}:Endpoint must not contain a query string or fragment.");
        if (string.IsNullOrWhiteSpace(Bucket) || Bucket.Any(char.IsWhiteSpace) || Bucket.Contains('/') || Bucket.Contains('\\'))
            throw new InvalidOperationException($"{SectionName}:Bucket is invalid.");
        if (string.IsNullOrWhiteSpace(AccessKeyId) || string.IsNullOrWhiteSpace(SecretAccessKey))
            throw new InvalidOperationException($"{SectionName} access credentials must be configured.");
        _ = R2DocumentStore.NormalizePrefix(Prefix);
    }

    private static string Required(IConfiguration configuration, string name)
    {
        var value = configuration[$"{SectionName}:{name}"];
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"{SectionName}:{name} must be configured when DocumentStorage:Provider is R2.")
            : value;
    }
}

/// <summary>Small testable boundary around R2's S3-compatible object API.</summary>
public interface IR2ObjectClient
{
    Task PutAsync(string key, byte[] content, CancellationToken cancellationToken);
    Task<byte[]> GetAsync(string key, CancellationToken cancellationToken);
    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>
/// Stores document bytes in a private Cloudflare R2 bucket. The application never issues browser URLs for these objects.
/// </summary>
public sealed class R2DocumentStore : IDocumentStore, IDisposable
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.Ordinal) { ".md", ".txt", ".pdf" };
    private readonly IR2ObjectClient _client;
    private readonly string _prefix;

    public R2DocumentStore(IR2ObjectClient client, string? prefix = "documents")
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _prefix = NormalizePrefix(prefix);
    }

    public static R2DocumentStore Create(R2DocumentStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return new R2DocumentStore(new S3R2ObjectClient(options), options.Prefix);
    }

    public async Task<string> SaveAsync(
        Guid tenantId,
        Guid documentId,
        int version,
        string extension,
        byte[] content,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!AllowedExtensions.Contains(extension))
            throw new ArgumentException("Unsupported document extension.", nameof(extension));
        if (version < 1)
            throw new ArgumentOutOfRangeException(nameof(version));

        var storageKey = $"{tenantId:D}/{documentId:D}/v{version}{extension}";
        await _client.PutAsync(ToObjectKey(storageKey), content, cancellationToken);
        return storageKey;
    }

    public Task<byte[]> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
        _client.GetAsync(ToObjectKey(storageKey), cancellationToken);

    public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) =>
        _client.DeleteAsync(ToObjectKey(storageKey), cancellationToken);

    public void Dispose()
    {
        if (_client is IDisposable disposable)
            disposable.Dispose();
    }

    internal static string NormalizePrefix(string? prefix)
    {
        var normalized = (prefix ?? string.Empty).Trim().Trim('/');
        if (normalized.Length == 0)
            return string.Empty;
        if (normalized.Contains('\\') || normalized.Split('/').Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".."))
            throw new InvalidOperationException($"{R2DocumentStoreOptions.SectionName}:Prefix is invalid.");
        return normalized;
    }

    private string ToObjectKey(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey) || Path.IsPathRooted(storageKey) || storageKey.Contains('\\'))
            throw new ArgumentException("Invalid storage key.", nameof(storageKey));
        var segments = storageKey.Split('/');
        if (segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".."))
            throw new ArgumentException("Invalid storage key.", nameof(storageKey));
        return _prefix.Length == 0 ? storageKey : $"{_prefix}/{storageKey}";
    }

    private sealed class S3R2ObjectClient : IR2ObjectClient, IDisposable
    {
        private readonly IAmazonS3 _client;
        private readonly string _bucket;

        public S3R2ObjectClient(R2DocumentStoreOptions options)
        {
            _bucket = options.Bucket;
            _client = new AmazonS3Client(
                new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey),
                new AmazonS3Config
                {
                    ServiceURL = options.Endpoint.TrimEnd('/'),
                    AuthenticationRegion = "auto",
                    ForcePathStyle = true,
                    // Cloudflare R2 does not support AWS SDK v4's default flexible checksum trailers on PutObject.
                    RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                    ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                });
        }

        public async Task PutAsync(string key, byte[] content, CancellationToken cancellationToken)
        {
            await using var stream = new MemoryStream(content, writable: false);
            await _client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = _bucket,
                Key = key,
                InputStream = stream,
                AutoCloseStream = false,
                DisablePayloadSigning = true,
            }, cancellationToken);
        }

        public async Task<byte[]> GetAsync(string key, CancellationToken cancellationToken)
        {
            try
            {
                using var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
                await using var buffer = new MemoryStream();
                await response.ResponseStream.CopyToAsync(buffer, cancellationToken);
                return buffer.ToArray();
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound || exception.ErrorCode == "NoSuchKey")
            {
                throw new FileNotFoundException("The document object was not found in R2.", key, exception);
            }
        }

        public async Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            try
            {
                await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound || exception.ErrorCode == "NoSuchKey")
            {
                // Delete is deliberately idempotent, matching LocalDiskDocumentStore.
            }
        }

        public void Dispose() => _client.Dispose();
    }
}
