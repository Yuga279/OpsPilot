namespace OpsPilot.Application.Knowledge;

/// <summary>
/// Fixed, user-facing text for a document's failure code. The stored failure message can hold
/// provider or configuration detail, so it stays in the database and logs and never reaches the browser.
/// </summary>
public static class KnowledgeFailureMessages
{
    private const string Fallback = "Indexing failed. An Admin can re-index the document; details are in the service logs.";
    private const string Transient = "The knowledge service was unavailable after several attempts. An Admin can re-index the document.";
    private const string Configuration = "The knowledge service rejected the request because of its configuration. Ask an Admin to check it, then re-index.";

    private static readonly IReadOnlyDictionary<string, string> Messages = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["file_too_large"] = "The file is larger than 10 MB.",
        ["too_many_pages"] = "The PDF has more pages than the limit allows.",
        ["text_too_large"] = "The document has more text than the limit allows.",
        ["unsupported_content_type"] = "This file type is not supported. Upload .md, .txt, or .pdf.",
        ["invalid_content"] = "The file content does not match its type (bad PDF signature or invalid UTF-8).",
        ["encrypted_pdf"] = "The PDF is encrypted. Upload an unencrypted copy.",
        ["malformed_pdf"] = "The PDF could not be read.",
        ["no_text_extracted"] = "No text could be extracted. Scanned PDFs need OCR first.",
        ["sha256_mismatch"] = "The stored file does not match its checksum. Upload it again.",
        ["file_missing"] = "The stored file is missing. Delete the document and upload it again.",
        ["dimension_mismatch"] = Configuration,
        ["provider_rejected"] = Configuration,
        ["vector_store_rejected"] = Configuration,
        ["rag_not_configured"] = Configuration,
        ["provider_rate_limited"] = Transient,
        ["provider_unavailable"] = Transient,
        ["vector_store_unavailable"] = Transient,
        ["index_unavailable"] = Transient,
        ["rag_timeout"] = Transient,
        ["rag_unavailable"] = Transient,
        ["vector_delete_failed"] = "Deleting the document's indexed content failed. An Admin can delete it again.",
    };

    public static string? For(string? failureCode) =>
        failureCode is null ? null : Messages.TryGetValue(failureCode, out var message) ? message : Fallback;
}
