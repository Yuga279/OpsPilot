using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Knowledge;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Knowledge;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

[ApiController]
[Route("api/knowledge")]
[Authorize]
public sealed class KnowledgeController(
    OpsPilotDbContext db,
    IAuditWriter audit,
    IDocumentStore documentStore,
    IRagClient ragClient,
    ILogger<KnowledgeController> logger) : ControllerBase
{
    public const string SearchRateLimitPolicy = "knowledge-search";
    public const string UploadRateLimitPolicy = "knowledge-upload";
    private const long MultipartLimit = DocumentUploadPolicy.MaxBytes + (1024 * 1024);

    public sealed class UploadForm
    {
        public IFormFile? File { get; set; }
        public string? Title { get; set; }
        public string? Source { get; set; }
    }

    public sealed record KnowledgeDocumentResponse(
        Guid Id,
        string Title,
        string FileName,
        string ContentType,
        long SizeBytes,
        string Sha256,
        string? Source,
        int Version,
        string Status,
        string? FailureCode,
        string? FailureMessage,
        int ChunkCount,
        string? EmbeddingIdentity,
        Guid UploadedByUserId,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset UpdatedAtUtc,
        DateTimeOffset? IndexedAtUtc);

    public sealed record KnowledgeDocumentPage(IReadOnlyList<KnowledgeDocumentResponse> Items, int Page, int PageSize, int TotalCount);

    public sealed record ReindexAllResponse(int Queued);

    public sealed record SearchRequest(string? Query, int? TopK, IReadOnlyList<Guid>? DocumentIds);

    public sealed record SearchResultResponse(
        string ChunkId,
        Guid DocumentId,
        string DocumentTitle,
        int Version,
        int ChunkIndex,
        string? HeadingPath,
        int? Page,
        double? Score,
        string Text);

    public sealed record SearchResponse(string EmbeddingIdentity, IReadOnlyList<SearchResultResponse> Results);

    [HttpPost("documents")]
    [Authorize(Policy = AuthorizationPolicies.Engineer)]
    [EnableRateLimiting(UploadRateLimitPolicy)]
    [RequestSizeLimit(MultipartLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = MultipartLimit)]
    [Consumes("multipart/form-data")]
    [ProducesResponseType<KnowledgeDocumentResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<KnowledgeDocumentResponse>> Upload([FromForm] UploadForm form, CancellationToken cancellationToken)
    {
        if (TenantId() is not Guid tenantId || UserId() is not Guid userId)
            return Unauthorized();
        if (form.File is null)
            return Problem(statusCode: 400, title: "A file is required.", type: ProblemType("file_required"));

        var lengthProblem = DocumentUploadPolicy.CheckLength(form.File.Length);
        if (lengthProblem is not null)
            return UploadProblem(lengthProblem);

        var fileName = DocumentUploadPolicy.SanitizeFileName(form.File.FileName ?? string.Empty);
        var title = string.IsNullOrWhiteSpace(form.Title) ? Path.GetFileNameWithoutExtension(fileName).Trim() : form.Title.Trim();
        var source = string.IsNullOrWhiteSpace(form.Source) ? null : form.Source.Trim();
        if (fileName.Length == 0 || title.Length == 0)
            return Problem(statusCode: 400, title: "The file name is invalid.", type: ProblemType("validation_error"));
        if (title.Length > DocumentUploadPolicy.MaxTitleLength || source?.Length > DocumentUploadPolicy.MaxSourceLength)
            return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]>
            {
                ["title"] = [$"Title must be at most {DocumentUploadPolicy.MaxTitleLength} characters."],
                ["source"] = [$"Source must be at most {DocumentUploadPolicy.MaxSourceLength} characters."],
            }));

        byte[] content;
        await using (var stream = form.File.OpenReadStream())
        using (var buffer = new MemoryStream((int)form.File.Length))
        {
            await stream.CopyToAsync(buffer, cancellationToken);
            content = buffer.ToArray();
        }

        var validation = DocumentUploadPolicy.Validate(fileName, content);
        if (!validation.IsValid)
            return UploadProblem(validation);

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        var existingId = await FindActiveDuplicateAsync(sha256, cancellationToken);
        if (existingId is Guid duplicate)
            return DuplicateProblem(duplicate);

        var document = new KnowledgeDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Title = title,
            FileName = fileName,
            ContentType = validation.ContentType,
            SizeBytes = content.LongLength,
            Sha256 = sha256,
            Source = source,
            Version = 1,
            Status = KnowledgeDocumentStatus.Pending,
            UploadedByUserId = userId,
        };
        document.StorageKey = await documentStore.SaveAsync(tenantId, document.Id, document.Version, validation.Extension, content, cancellationToken);

        var correlationId = CorrelationId();
        db.KnowledgeDocuments.Add(document);
        db.OutboxMessages.Add(KnowledgeOutbox.Create(tenantId, KnowledgeMessageTypes.IndexDocument,
            new IndexDocumentPayload(document.Id, document.Version), correlationId));
        audit.Write(tenantId, AuditActorType.User, userId.ToString(), "knowledge.document.upload",
            "KnowledgeDocument", document.Id.ToString(), correlationId,
            new { document.FileName, document.ContentType, document.SizeBytes, document.Sha256, document.Version });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            await documentStore.DeleteAsync(document.StorageKey, CancellationToken.None);
            db.ChangeTracker.Clear();
            var raced = await FindActiveDuplicateAsync(sha256, cancellationToken);
            return raced is Guid racedId ? DuplicateProblem(racedId) : Conflict();
        }
        catch
        {
            await documentStore.DeleteAsync(document.StorageKey, CancellationToken.None);
            throw;
        }

        return Created($"/api/knowledge/documents/{document.Id}", ToResponse(document));
    }

    [HttpGet("documents")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<KnowledgeDocumentPage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<KnowledgeDocumentPage>> List(
        [FromQuery] string? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken cancellationToken = default)
    {
        if (page < 1 || pageSize is < 1 or > 100)
            return Problem(statusCode: 400, title: "page must be at least 1 and pageSize between 1 and 100.", type: ProblemType("validation_error"));

        var query = db.KnowledgeDocuments.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<KnowledgeDocumentStatus>(status, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed) || int.TryParse(status, out _))
                return Problem(statusCode: 400, title: $"Unknown status '{status}'.", type: ProblemType("validation_error"));
            query = query.Where(x => x.Status == parsed);
        }
        else
        {
            query = query.Where(x => x.Status != KnowledgeDocumentStatus.Deleted);
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        return new KnowledgeDocumentPage(items.Select(ToResponse).ToList(), page, pageSize, total);
    }

    [HttpGet("documents/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<KnowledgeDocumentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<KnowledgeDocumentResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var document = await db.KnowledgeDocuments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        return document is null ? NotFound() : ToResponse(document);
    }

    [HttpDelete("documents/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ProducesResponseType<KnowledgeDocumentResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<KnowledgeDocumentResponse>> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (TenantId() is not Guid tenantId)
            return Unauthorized();
        var document = await db.KnowledgeDocuments.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (document is null || document.Status == KnowledgeDocumentStatus.Deleted)
            return NotFound();
        if (!document.CanDelete)
            return Problem(statusCode: 409, title: $"A {document.Status} document cannot be deleted now.", type: ProblemType("invalid_status"));

        var previous = document.Status;
        document.MarkDeleting();
        var correlationId = CorrelationId();
        db.OutboxMessages.Add(KnowledgeOutbox.Create(tenantId, KnowledgeMessageTypes.DeleteDocumentVectors,
            new DeleteDocumentVectorsPayload(document.Id, null), correlationId));
        audit.Write(tenantId, AuditActorType.User, ActorId(), "knowledge.document.delete",
            "KnowledgeDocument", document.Id.ToString(), correlationId, new { previousStatus = previous.ToString() });
        if (!await TrySaveAsync(cancellationToken))
            return Problem(statusCode: 409, title: "The document changed; reload and try again.", type: ProblemType("concurrency_conflict"));
        return Accepted(ToResponse(document));
    }

    [HttpPost("documents/{id:guid}/reindex")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ProducesResponseType<KnowledgeDocumentResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<KnowledgeDocumentResponse>> Reindex(Guid id, CancellationToken cancellationToken)
    {
        if (TenantId() is not Guid tenantId)
            return Unauthorized();
        var document = await db.KnowledgeDocuments.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (document is null || document.Status == KnowledgeDocumentStatus.Deleted)
            return NotFound();
        if (!document.CanReindex)
            return Problem(statusCode: 409, title: $"A {document.Status} document cannot be re-indexed now.", type: ProblemType("invalid_status"));

        QueueReindex(tenantId, document, CorrelationId());
        audit.Write(tenantId, AuditActorType.User, ActorId(), "knowledge.document.reindex",
            "KnowledgeDocument", document.Id.ToString(), CorrelationId(), new { document.Version });
        if (!await TrySaveAsync(cancellationToken))
            return Problem(statusCode: 409, title: "The document changed; reload and try again.", type: ProblemType("concurrency_conflict"));
        return Accepted(ToResponse(document));
    }

    [HttpPost("reindex")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ProducesResponseType<ReindexAllResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ReindexAllResponse>> ReindexAll(CancellationToken cancellationToken)
    {
        if (TenantId() is not Guid tenantId)
            return Unauthorized();
        var documents = await db.KnowledgeDocuments
            .Where(x => x.Status == KnowledgeDocumentStatus.Indexed || x.Status == KnowledgeDocumentStatus.Failed)
            .ToListAsync(cancellationToken);
        var correlationId = CorrelationId();
        foreach (var document in documents)
            QueueReindex(tenantId, document, correlationId);
        audit.Write(tenantId, AuditActorType.User, ActorId(), "knowledge.reindex-all",
            "KnowledgeDocument", "*", correlationId, new { queued = documents.Count });
        if (!await TrySaveAsync(cancellationToken))
            return Problem(statusCode: 409, title: "Documents changed while queuing; try again.", type: ProblemType("concurrency_conflict"));
        return Accepted(new ReindexAllResponse(documents.Count));
    }

    [HttpPost("search")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [EnableRateLimiting(SearchRateLimitPolicy)]
    [ProducesResponseType<SearchResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<SearchResponse>> Search(SearchRequest request, CancellationToken cancellationToken)
    {
        if (TenantId() is not Guid tenantId)
            return Unauthorized();
        var query = request.Query?.Trim() ?? string.Empty;
        var topK = request.TopK ?? 5;
        if (query.Length is < 1 or > 2000 || topK is < 1 or > 20 || request.DocumentIds?.Count > 100)
            return Problem(statusCode: 400, title: "query must be 1–2000 characters, topK 1–20, and at most 100 documentIds.", type: ProblemType("validation_error"));

        var requestId = Guid.NewGuid().ToString();
        RagSearchResult result;
        try
        {
            result = await ragClient.SearchAsync(
                new RagRequestContext(tenantId, CorrelationId(), requestId, requestId, Activity.Current?.Id),
                new RagSearchRequest(query, topK, request.DocumentIds),
                cancellationToken);
        }
        catch (RagServiceException exception)
        {
            logger.LogWarning("Knowledge search failed with {Code} (HTTP {Status}).", exception.Code, exception.StatusCode);
            if (exception.TimedOut)
                return Problem(statusCode: 504, title: "Knowledge search timed out.", type: ProblemType("search_timeout"));
            if (exception.Code == "validation_error")
                return Problem(statusCode: 400, title: "The search request was rejected.", type: ProblemType("validation_error"));
            return Problem(statusCode: 503, title: "Knowledge search is unavailable.", type: ProblemType("search_unavailable"));
        }

        // Citations must resolve to stored chunks of Indexed documents in this tenant (ADR 0018).
        var chunkIds = result.Results.Select(hit => hit.ChunkId).Distinct().ToList();
        var stored = await db.KnowledgeChunks.AsNoTracking()
            .Where(chunk => chunkIds.Contains(chunk.Id))
            .Join(db.KnowledgeDocuments.AsNoTracking().Where(document => document.Status == KnowledgeDocumentStatus.Indexed),
                chunk => chunk.DocumentId,
                document => document.Id,
                (chunk, document) => new { Chunk = chunk, document.Title, document.Version })
            .Where(row => row.Chunk.Version == row.Version)
            .ToDictionaryAsync(row => row.Chunk.Id, cancellationToken);

        var results = new List<SearchResultResponse>();
        foreach (var hit in result.Results)
        {
            if (!stored.TryGetValue(hit.ChunkId, out var row) || row.Chunk.DocumentId != hit.DocumentId)
                continue;
            results.Add(new SearchResultResponse(
                row.Chunk.Id, row.Chunk.DocumentId, row.Title, row.Chunk.Version, row.Chunk.ChunkIndex,
                row.Chunk.HeadingPath, row.Chunk.Page, hit.Score, row.Chunk.Text));
        }
        if (results.Count < result.Results.Count)
            logger.LogInformation("Dropped {Count} search results that did not resolve to stored chunks.", result.Results.Count - results.Count);
        return new SearchResponse(result.EmbeddingIdentity, results);
    }

    private void QueueReindex(Guid tenantId, KnowledgeDocument document, string correlationId)
    {
        document.MarkPendingForReindex();
        db.OutboxMessages.Add(KnowledgeOutbox.Create(tenantId, KnowledgeMessageTypes.ReindexDocument,
            new IndexDocumentPayload(document.Id, document.Version), correlationId));
    }

    private async Task<bool> TrySaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    private Task<Guid?> FindActiveDuplicateAsync(string sha256, CancellationToken cancellationToken) =>
        db.KnowledgeDocuments.AsNoTracking()
            .Where(x => x.Sha256 == sha256 && x.Status != KnowledgeDocumentStatus.Deleted)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private ObjectResult DuplicateProblem(Guid existingDocumentId)
    {
        var problem = ProblemDetailsFactory.CreateProblemDetails(HttpContext, 409,
            "This document has already been uploaded.", ProblemType("duplicate_document"));
        problem.Extensions["existingDocumentId"] = existingDocumentId;
        return new ObjectResult(problem) { StatusCode = 409 };
    }

    private ObjectResult UploadProblem(UploadValidationResult result) =>
        Problem(statusCode: result.StatusCode, title: result.Message, type: ProblemType(result.Code));

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: 2601 or 2627 };

    private static string ProblemType(string code) => $"https://opspilot.local/problems/{code}";

    private static KnowledgeDocumentResponse ToResponse(KnowledgeDocument document) => new(
        document.Id,
        document.Title,
        document.FileName,
        document.ContentType,
        document.SizeBytes,
        document.Sha256,
        document.Source,
        document.Version,
        document.Status.ToString(),
        document.FailureCode,
        KnowledgeFailureMessages.For(document.FailureCode),
        document.ChunkCount,
        document.EmbeddingIdentity,
        document.UploadedByUserId,
        document.CreatedAtUtc,
        document.UpdatedAtUtc,
        document.IndexedAtUtc);

    private Guid? TenantId() => Guid.TryParse(User.FindFirstValue("tenant_id"), out var id) ? id : null;
    private Guid? UserId() => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
    private string ActorId() => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";
    // The header is client input: accept only a short token so it cannot overflow the audit column
    // or inject text into logs and outbox rows.
    private string CorrelationId() => Request.Headers.TryGetValue("X-Correlation-Id", out var value)
        && value.ToString() is { Length: >= 1 and <= 100 } candidate
        && candidate.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':')
        ? candidate
        : HttpContext.TraceIdentifier;
}
