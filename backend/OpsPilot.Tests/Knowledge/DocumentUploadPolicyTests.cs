using System.Text;
using OpsPilot.Application.Knowledge;
using OpsPilot.Infrastructure.Knowledge;

namespace OpsPilot.Tests.Knowledge;

public sealed class DocumentUploadPolicyTests
{
    [Theory]
    [InlineData("runbook.md", "text/markdown")]
    [InlineData("NOTES.TXT", "text/plain")]
    public void Valid_text_files_get_their_content_type_from_the_extension(string fileName, string contentType)
    {
        var result = DocumentUploadPolicy.Validate(fileName, "# Héllo\n"u8);

        Assert.True(result.IsValid);
        Assert.Equal(contentType, result.ContentType);
    }

    [Fact]
    public void A_pdf_must_have_the_signature_and_must_not_be_encrypted()
    {
        Assert.True(DocumentUploadPolicy.Validate("a.pdf", "%PDF-1.7\n..."u8).IsValid);
        Assert.Equal("invalid_content", DocumentUploadPolicy.Validate("a.pdf", "PK\u0003\u0004"u8).Code);
        Assert.Equal("encrypted_pdf", DocumentUploadPolicy.Validate("a.pdf", "%PDF-1.7 trailer<</Encrypt 9 0 R>>"u8).Code);
    }

    [Fact]
    public void Only_the_head_and_trailer_of_a_large_pdf_are_scanned_for_an_encrypt_entry()
    {
        var filler = new string(' ', 10_000);
        var mentionsEncryptInBody = Encoding.ASCII.GetBytes($"%PDF-1.7\n{filler}(See the /Encrypt entry){filler}\ntrailer<</Root 1 0 R>>\n%%EOF");
        var encryptedTrailer = Encoding.ASCII.GetBytes($"%PDF-1.7\n{filler}{filler}\ntrailer<</Encrypt 9 0 R>>\n%%EOF");

        Assert.True(DocumentUploadPolicy.Validate("a.pdf", mentionsEncryptInBody).IsValid);
        Assert.Equal("encrypted_pdf", DocumentUploadPolicy.Validate("a.pdf", encryptedTrailer).Code);
    }

    [Theory]
    [InlineData("a.exe", 415, "unsupported_content_type")]
    [InlineData("a", 415, "unsupported_content_type")]
    [InlineData("a.md.exe", 415, "unsupported_content_type")]
    public void Other_extensions_are_rejected(string fileName, int status, string code)
    {
        var result = DocumentUploadPolicy.Validate(fileName, "text"u8);

        Assert.Equal((false, status, code), (result.IsValid, result.StatusCode, result.Code));
    }

    [Fact]
    public void Text_must_be_utf8_without_nul_bytes_and_files_must_be_within_the_size_limit()
    {
        Assert.Equal("invalid_content", DocumentUploadPolicy.Validate("a.txt", new byte[] { 0xC3, 0x28 }).Code);
        Assert.Equal("invalid_content", DocumentUploadPolicy.Validate("a.txt", "a\0b"u8).Code);
        Assert.Equal("empty_file", DocumentUploadPolicy.Validate("a.txt", ReadOnlySpan<byte>.Empty).Code);
        Assert.Equal(413, DocumentUploadPolicy.CheckLength(DocumentUploadPolicy.MaxBytes + 1)!.StatusCode);
        Assert.Null(DocumentUploadPolicy.CheckLength(DocumentUploadPolicy.MaxBytes));
    }

    [Theory]
    [InlineData("C:\\Users\\me\\runbook.md", "runbook.md")]
    [InlineData("../../etc/passwd.txt", "passwd.txt")]
    [InlineData("bad\u0007name.md", "badname.md")]
    public void File_names_are_reduced_to_a_safe_name(string input, string expected)
    {
        Assert.Equal(expected, DocumentUploadPolicy.SanitizeFileName(input));
    }

    [Fact]
    public void Long_file_names_keep_their_extension()
    {
        var name = DocumentUploadPolicy.SanitizeFileName(new string('a', 400) + ".md");

        Assert.Equal(DocumentUploadPolicy.MaxFileNameLength, name.Length);
        Assert.EndsWith(".md", name);
    }
}

public sealed class LocalDiskDocumentStoreTests
{
    [Fact]
    public async Task Saves_reads_and_deletes_under_the_root()
    {
        using var directory = new TemporaryDirectory();
        var store = new LocalDiskDocumentStore(directory.Path);
        var tenant = Guid.NewGuid();
        var document = Guid.NewGuid();

        var key = await store.SaveAsync(tenant, document, 1, ".md", Encoding.UTF8.GetBytes("body"), CancellationToken.None);

        Assert.Equal($"{tenant:D}/{document:D}/v1.md", key);
        Assert.Equal("body", Encoding.UTF8.GetString(await store.ReadAsync(key, CancellationToken.None)));
        await store.DeleteAsync(key, CancellationToken.None);
        await store.DeleteAsync(key, CancellationToken.None);
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.ReadAsync(key, CancellationToken.None));
    }

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("a/../../outside.md")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("")]
    public async Task Keys_cannot_escape_the_root(string key)
    {
        using var directory = new TemporaryDirectory();
        var store = new LocalDiskDocumentStore(directory.Path);

        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task Only_allowed_extensions_are_stored()
    {
        using var directory = new TemporaryDirectory();
        var store = new LocalDiskDocumentStore(directory.Path);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SaveAsync(Guid.NewGuid(), Guid.NewGuid(), 1, ".exe", [1], CancellationToken.None));
    }
}

public sealed class R2DocumentStoreTests
{
    [Fact]
    public async Task Saves_reads_and_deletes_under_the_configured_prefix()
    {
        var client = new FakeR2ObjectClient();
        using var store = new R2DocumentStore(client, "opspilot-documents");
        var tenant = Guid.NewGuid();
        var document = Guid.NewGuid();

        var key = await store.SaveAsync(tenant, document, 1, ".md", "body"u8.ToArray(), CancellationToken.None);

        Assert.Equal($"{tenant:D}/{document:D}/v1.md", key);
        Assert.True(client.Objects.ContainsKey($"opspilot-documents/{key}"));
        Assert.Equal("body", Encoding.UTF8.GetString(await store.ReadAsync(key, CancellationToken.None)));
        await store.DeleteAsync(key, CancellationToken.None);
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.ReadAsync(key, CancellationToken.None));
    }

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("a/../../outside.md")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("")]
    public async Task Keys_cannot_escape_the_bucket_prefix(string key)
    {
        using var store = new R2DocumentStore(new FakeR2ObjectClient());

        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(key, CancellationToken.None));
    }

    [Fact]
    public void R2_configuration_requires_an_https_endpoint_and_credentials()
    {
        var options = new R2DocumentStoreOptions
        {
            Endpoint = "http://example.test",
            Bucket = "opspilot-documents",
            AccessKeyId = "key",
            SecretAccessKey = "secret",
        };

        var exception = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains("HTTPS", exception.Message);
    }

    private sealed class FakeR2ObjectClient : IR2ObjectClient
    {
        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

        public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken)
        {
            Objects[key] = content;
            return Task.CompletedTask;
        }

        public Task<byte[]> GetAsync(string key, CancellationToken cancellationToken) =>
            Objects.TryGetValue(key, out var content)
                ? Task.FromResult(content)
                : Task.FromException<byte[]>(new FileNotFoundException());

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            Objects.Remove(key);
            return Task.CompletedTask;
        }
    }
}
