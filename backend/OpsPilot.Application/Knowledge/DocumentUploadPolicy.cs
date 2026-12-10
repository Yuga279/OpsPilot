using System.Text;

namespace OpsPilot.Application.Knowledge;

public sealed record UploadValidationResult(
    bool IsValid,
    int StatusCode,
    string Code,
    string Message,
    string ContentType,
    string Extension)
{
    public static UploadValidationResult Valid(string contentType, string extension) =>
        new(true, 200, string.Empty, string.Empty, contentType, extension);

    public static UploadValidationResult Invalid(int statusCode, string code, string message) =>
        new(false, statusCode, code, message, string.Empty, string.Empty);
}

/// <summary>The upload policy of ADR 0019: type by extension, checked against the content.</summary>
public static class DocumentUploadPolicy
{
    public const long MaxBytes = 10 * 1024 * 1024;
    public const int MaxTitleLength = 300;
    public const int MaxSourceLength = 200;
    public const int MaxFileNameLength = 260;

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".md"] = "text/markdown",
        [".txt"] = "text/plain",
        [".pdf"] = "application/pdf",
    };

    private static readonly byte[] PdfSignature = "%PDF-"u8.ToArray();
    private static readonly byte[] PdfEncryptToken = "/Encrypt"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static IReadOnlyCollection<string> AllowedExtensions => ContentTypes.Keys;

    /// <summary>Validates the declared length before the bytes are read.</summary>
    public static UploadValidationResult? CheckLength(long length)
    {
        if (length <= 0)
            return UploadValidationResult.Invalid(400, "empty_file", "The file is empty.");
        if (length > MaxBytes)
            return UploadValidationResult.Invalid(413, "file_too_large", $"The file exceeds the {MaxBytes / (1024 * 1024)} MB limit.");
        return null;
    }

    public static UploadValidationResult Validate(string fileName, ReadOnlySpan<byte> content)
    {
        var lengthProblem = CheckLength(content.Length);
        if (lengthProblem is not null)
            return lengthProblem;

        var extension = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(extension) || !ContentTypes.TryGetValue(extension, out var contentType))
            return UploadValidationResult.Invalid(415, "unsupported_content_type", "Only .md, .txt, and .pdf files are accepted.");
        extension = extension.ToLowerInvariant();

        if (contentType == "application/pdf")
        {
            if (!content.StartsWith(PdfSignature))
                return UploadValidationResult.Invalid(415, "invalid_content", "The file does not have a PDF signature.");
            // The /Encrypt entry lives in the trailer (or cross-reference stream) dictionary, which sits
            // at the end of the file, or at the start of a linearized one. Scanning only those regions
            // avoids rejecting PDFs whose body merely mentions "/Encrypt". The RAG API makes the
            // definitive check with pypdf.
            if (HasEncryptEntry(content))
                return UploadValidationResult.Invalid(422, "encrypted_pdf", "Encrypted PDFs are not supported.");
            return UploadValidationResult.Valid(contentType, extension);
        }

        if (content.IndexOf((byte)0) >= 0)
            return UploadValidationResult.Invalid(415, "invalid_content", "Text files must not contain NUL bytes.");
        try
        {
            StrictUtf8.GetCharCount(content);
        }
        catch (DecoderFallbackException)
        {
            return UploadValidationResult.Invalid(415, "invalid_content", "Text files must be valid UTF-8.");
        }
        return UploadValidationResult.Valid(contentType, extension);
    }

    private const int TrailerScanBytes = 4096;

    private static bool HasEncryptEntry(ReadOnlySpan<byte> content)
    {
        if (content.Length <= 2 * TrailerScanBytes)
            return content.IndexOf(PdfEncryptToken) >= 0;
        return content[..TrailerScanBytes].IndexOf(PdfEncryptToken) >= 0
            || content[^TrailerScanBytes..].IndexOf(PdfEncryptToken) >= 0;
    }

    /// <summary>Keeps only the file name part and removes control characters.</summary>
    public static string SanitizeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/').Split('/').Last());
        var cleaned = new string(name.Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (cleaned.Length > MaxFileNameLength)
        {
            var extension = Path.GetExtension(cleaned);
            cleaned = cleaned[..(MaxFileNameLength - extension.Length)] + extension;
        }
        return cleaned;
    }
}
