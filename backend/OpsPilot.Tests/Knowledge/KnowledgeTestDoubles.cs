using System.Collections.Concurrent;
using OpsPilot.Application.Knowledge;

namespace OpsPilot.Tests.Knowledge;

public sealed class FakeRagClient : IRagClient
{
    public ConcurrentQueue<(RagRequestContext Context, RagIndexRequest Request)> IndexCalls { get; } = new();
    public ConcurrentQueue<(RagRequestContext Context, RagSearchRequest Request)> SearchCalls { get; } = new();
    public ConcurrentQueue<(RagRequestContext Context, IReadOnlyList<string> Ids)> DeleteCalls { get; } = new();

    public Func<RagIndexRequest, RagIndexResult>? OnIndex { get; set; }
    public Func<RagSearchRequest, RagSearchResult>? OnSearch { get; set; }
    public Exception? IndexException { get; set; }
    public Exception? SearchException { get; set; }
    public Exception? DeleteException { get; set; }

    public Task<RagIndexResult> IndexAsync(RagRequestContext context, RagIndexRequest request, CancellationToken cancellationToken)
    {
        IndexCalls.Enqueue((context, request));
        if (IndexException is not null)
            throw IndexException;
        return Task.FromResult(OnIndex?.Invoke(request) ?? Manifest(request, 2));
    }

    public Task<RagSearchResult> SearchAsync(RagRequestContext context, RagSearchRequest request, CancellationToken cancellationToken)
    {
        SearchCalls.Enqueue((context, request));
        if (SearchException is not null)
            throw SearchException;
        return Task.FromResult(OnSearch?.Invoke(request) ?? new RagSearchResult("test/model/8/v1", []));
    }

    public Task DeleteVectorsAsync(RagRequestContext context, IReadOnlyList<string> vectorIds, CancellationToken cancellationToken)
    {
        DeleteCalls.Enqueue((context, vectorIds));
        if (DeleteException is not null)
            throw DeleteException;
        return Task.CompletedTask;
    }

    public static RagIndexResult Manifest(RagIndexRequest request, int chunkCount) => new(
        request.DocumentId,
        request.Version,
        "test/model/8/v1",
        "opspilot-test",
        "tenant-test",
        chunkCount,
        Enumerable.Range(0, chunkCount).Select(index => new RagChunk(
            $"{request.DocumentId:D}:{request.Version}:{index}",
            index,
            index == 0 ? "Runbook > Diagnosis" : "Runbook > Mitigation",
            null,
            new string((char)('a' + index), 64),
            10,
            $"Chunk {index} text")).ToList());
}

public sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "opspilot-tests", Guid.NewGuid().ToString("N"));

    public TemporaryDirectory() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
