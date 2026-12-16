using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Knowledge;
using OpsPilot.Tests.Knowledge;

namespace OpsPilot.Tests.Security;

/// <summary>
/// What the .NET API itself refuses on upload. It validates the extension, the PDF signature, a trailer or head
/// <c>/Encrypt</c> entry, UTF-8 and NUL bytes for text, and the size. Full PDF parsing (malformed structure, real
/// encryption through pypdf, page cap, extraction limits) happens in the RAG service and is covered by
/// <c>ai-platform/rag-service/tests/test_parsing_and_chunking.py</c> (<c>test_malformed_pdf_is_rejected</c>,
/// <c>test_encrypted_pdf_is_rejected</c>, <c>test_pdf_page_cap_is_enforced</c>) and <c>test_v1_api.py</c>
/// (<c>test_oversized_documents_are_rejected</c>).
/// </summary>
public sealed class UploadSecurityTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly KnowledgeApiFactory _factory = new();

    public Task InitializeAsync() => _factory.SeedAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    /// <summary>A DOS/PE header: "MZ", the DOS stub and NUL padding, as in a Windows executable.</summary>
    private static byte[] PortableExecutable()
    {
        var bytes = new byte[512];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        bytes[2] = 0x90;
        bytes[4] = 0x03;
        bytes[8] = 0x04;
        Encoding.ASCII.GetBytes("This program cannot be run in DOS mode.").CopyTo(bytes, 0x4E);
        bytes[0x3C] = 0x80;
        Encoding.ASCII.GetBytes("PE\0\0").CopyTo(bytes, 0x80);
        return bytes;
    }

    private static byte[] Elf() => [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    private static byte[] GzipBomb(int megabytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i < megabytes; i++)
                gzip.Write(zeros);
        }
        return output.ToArray();
    }

    private static byte[] ZipBomb(int megabytes)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("bomb.txt", CompressionLevel.SmallestSize).Open();
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i < megabytes; i++)
                entry.Write(zeros);
        }
        return output.ToArray();
    }

    public static TheoryData<string, string> RenamedBinaries()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in new[] { "pe", "elf", "gzip-bomb", "zip-bomb" })
            foreach (var name in new[] { "runbook.txt", "runbook.md", "runbook.pdf", "RUNBOOK.TXT", "runbook.md.txt" })
                data.Add(kind, name);
        return data;
    }

    [Theory]
    [MemberData(nameof(RenamedBinaries))]
    public async Task A_renamed_executable_or_archive_bomb_is_rejected_and_stores_nothing(string kind, string fileName)
    {
        var content = kind switch
        {
            "pe" => PortableExecutable(),
            "elf" => Elf(),
            "gzip-bomb" => GzipBomb(64),
            _ => ZipBomb(64),
        };
        Assert.True(content.Length < 200 * 1024, "The bomb must be small on the wire.");
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var response = await UploadAsync(client, fileName, content);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.EndsWith("invalid_content", await ProblemTypeAsync(response));
        await AssertNothingStoredAsync();
    }

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("runbook.md.exe")]
    [InlineData("runbook.pdf.exe")]
    [InlineData("runbook.txt.dll")]
    [InlineData("archive.zip")]
    [InlineData("archive.gz")]
    [InlineData("script.ps1")]
    [InlineData("runbook")]
    public async Task A_disallowed_extension_is_rejected_whatever_content_type_the_part_claims(string fileName)
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var response = await UploadAsync(client, fileName, PortableExecutable(), partContentType: "text/markdown");

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.EndsWith("unsupported_content_type", await ProblemTypeAsync(response));
        await AssertNothingStoredAsync();
    }

    [Fact]
    public async Task A_large_pdf_with_an_encrypt_entry_in_its_trailer_is_refused_as_encrypted()
    {
        var filler = new string(' ', 200_000);
        var pdf = Encoding.ASCII.GetBytes($"%PDF-1.7\n1 0 obj<</Type/Catalog>>endobj\n{filler}\ntrailer<</Root 1 0 R/Encrypt 9 0 R>>\nstartxref\n0\n%%EOF");
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var response = await UploadAsync(client, "locked.pdf", pdf);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.EndsWith("encrypted_pdf", await ProblemTypeAsync(response));
        await AssertNothingStoredAsync();
    }

    [Fact]
    public async Task A_pdf_signature_is_required_even_when_the_file_is_otherwise_harmless()
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var wrongSignature = await UploadAsync(client, "report.pdf", Encoding.ASCII.GetBytes(" %PDF-1.7\n%%EOF"));
        var empty = await UploadAsync(client, "report.pdf", []);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, wrongSignature.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        await AssertNothingStoredAsync();
    }

    /// <summary>
    /// Records the boundary: the .NET API checks only the signature and the Encrypt entry. A PDF with a valid signature but
    /// a broken structure is accepted here and rejected when the RAG service parses it (the document then fails indexing
    /// with a fixed message); see the Python tests named on the class.
    /// </summary>
    [Fact]
    public async Task A_structurally_malformed_pdf_with_a_signature_is_accepted_here_and_left_to_the_rag_parser()
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var response = await UploadAsync(client, "broken.pdf", Encoding.ASCII.GetBytes("%PDF-1.7\nthis is not a pdf body\n"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("Pending", (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_file_over_the_limit_is_refused_before_anything_is_stored_even_far_over_the_multipart_limit()
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var justOver = Encoding.ASCII.GetBytes(new string('a', (int)DocumentUploadPolicy.MaxBytes + 1));
        var farOver = Encoding.ASCII.GetBytes(new string('a', (int)DocumentUploadPolicy.MaxBytes + 3 * 1024 * 1024));

        var first = await UploadAsync(client, "big.txt", justOver);
        var second = await UploadAsync(client, "bigger.txt", farOver);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, first.StatusCode);
        Assert.True((int)second.StatusCode is 400 or 413, $"Expected 400 or 413 for a body far over the limit, got {(int)second.StatusCode}.");
        await AssertNothingStoredAsync();
    }

    [Fact]
    public async Task A_path_traversal_file_name_is_reduced_to_a_name_and_stays_under_the_storage_root()
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var response = await UploadAsync(client, "..\\..\\..\\windows\\evil.md", Encoding.UTF8.GetBytes("# Evil\n\ntext\n"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await using var db = _factory.NewContext(KnowledgeApiFactory.TenantA);
        var document = await db.KnowledgeDocuments.SingleAsync();
        Assert.Equal("evil.md", document.FileName);
        var stored = Path.GetFullPath(Path.Combine(_factory.StorageRoot, document.StorageKey));
        Assert.StartsWith(Path.GetFullPath(_factory.StorageRoot), stored);
        Assert.True(File.Exists(stored));
    }

    private async Task AssertNothingStoredAsync()
    {
        await using var db = _factory.NewContext(KnowledgeApiFactory.TenantA);
        Assert.Empty(await db.KnowledgeDocuments.ToListAsync());
        Assert.Empty(await db.OutboxMessages.ToListAsync());
        Assert.Empty(Directory.EnumerateFiles(_factory.StorageRoot, "*", SearchOption.AllDirectories));
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string fileName, byte[] content, string partContentType = "application/octet-stream")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(partContentType);
        form.Add(file, "file", fileName);
        return await client.PostAsync("/api/knowledge/documents", form);
    }

    private static async Task<string> ProblemTypeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("type").GetString() ?? string.Empty;
}
