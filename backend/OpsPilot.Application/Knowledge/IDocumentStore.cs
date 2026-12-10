namespace OpsPilot.Application.Knowledge;

/// <summary>Stores uploaded document bytes outside the database (ADR 0018).</summary>
public interface IDocumentStore
{
    /// <summary>Saves the bytes and returns the internal storage key.</summary>
    Task<string> SaveAsync(Guid tenantId, Guid documentId, int version, string extension, byte[] content, CancellationToken cancellationToken);

    /// <exception cref="FileNotFoundException">The key has no stored bytes.</exception>
    Task<byte[]> ReadAsync(string storageKey, CancellationToken cancellationToken);

    /// <summary>Deletes the bytes; a missing file is not an error.</summary>
    Task DeleteAsync(string storageKey, CancellationToken cancellationToken);
}
