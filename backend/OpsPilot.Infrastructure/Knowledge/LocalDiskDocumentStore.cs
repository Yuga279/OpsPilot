using Microsoft.Extensions.Configuration;
using OpsPilot.Application.Knowledge;

namespace OpsPilot.Infrastructure.Knowledge;

/// <summary>
/// Stores document bytes on local disk under a root outside any web root (ADR 0018).
/// Keys are <c>{tenantId}/{documentId}/v{version}{extension}</c>.
/// </summary>
public sealed class LocalDiskDocumentStore : IDocumentStore
{
    public const string RootSetting = "DocumentStorage:Root";
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.Ordinal) { ".md", ".txt", ".pdf" };

    private readonly string _root;

    public LocalDiskDocumentStore(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("A document storage root is required.", nameof(root));
        _root = Path.GetFullPath(root);
    }

    public string Root => _root;

    /// <summary>The configured root, or a per-user default shared by the API and worker.</summary>
    public static string ResolveRoot(IConfiguration configuration)
    {
        var configured = configuration[RootSetting];
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpsPilot", "documents")
            : configured;
    }

    public async Task<string> SaveAsync(Guid tenantId, Guid documentId, int version, string extension, byte[] content, CancellationToken cancellationToken)
    {
        if (!AllowedExtensions.Contains(extension))
            throw new ArgumentException("Unsupported document extension.", nameof(extension));
        if (version < 1)
            throw new ArgumentOutOfRangeException(nameof(version));

        var key = $"{tenantId:D}/{documentId:D}/v{version}{extension}";
        var path = ResolvePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(temporary, content, cancellationToken);
        File.Move(temporary, path, overwrite: true);
        return key;
    }

    public Task<byte[]> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
        File.ReadAllBytesAsync(ResolvePath(storageKey), cancellationToken);

    public Task DeleteAsync(string storageKey, CancellationToken cancellationToken)
    {
        var path = ResolvePath(storageKey);
        if (File.Exists(path))
            File.Delete(path);
        return Task.CompletedTask;
    }

    private string ResolvePath(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey) || Path.IsPathRooted(storageKey))
            throw new ArgumentException("Invalid storage key.", nameof(storageKey));
        var path = Path.GetFullPath(Path.Combine(_root, storageKey));
        var rootWithSeparator = _root.EndsWith(Path.DirectorySeparatorChar) ? _root : _root + Path.DirectorySeparatorChar;
        if (!path.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The storage key resolves outside the storage root.", nameof(storageKey));
        return path;
    }
}
