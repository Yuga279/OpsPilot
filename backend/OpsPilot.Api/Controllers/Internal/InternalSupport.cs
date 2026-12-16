using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace OpsPilot.Api.Controllers;

/// <summary>Helpers shared by the investigation controllers. Internal routes speak snake_case JSON.</summary>
public static class InvestigationHttp
{
    public static readonly JsonSerializerOptions SnakeCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
    };

    public static JsonResult SnakeJson(object value, int statusCode = StatusCodes.Status200OK) =>
        new(value, SnakeCase) { StatusCode = statusCode };

    public static ObjectResult InternalError(int statusCode, string code, string message) =>
        new(new InternalErrorBody(new InternalErrorDetail(code, message))) { StatusCode = statusCode };

    /// <summary>Reads a snake_case JSON body; null when it is missing or malformed.</summary>
    public static async Task<T?> ReadSnakeBodyAsync<T>(HttpRequest request, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(request.Body, SnakeCase, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The header is client input: accept only a short token so it cannot overflow the audit column
    // or inject text into logs and outbox rows.
    public static string CorrelationId(HttpContext context) =>
        context.Request.Headers.TryGetValue("X-Correlation-Id", out var value)
        && value.ToString() is { Length: >= 1 and <= 100 } candidate
        && candidate.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':')
            ? candidate
            : context.TraceIdentifier;

    public static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: 2601 or 2627 };

    public static string ProblemType(string code) => $"https://opspilot.local/problems/{code}";
}

/// <summary>The error body of every internal route: <c>{ "error": { "code": ..., "message": ... } }</c>.</summary>
public sealed record InternalErrorBody(InternalErrorDetail Error);

public sealed record InternalErrorDetail(string Code, string Message);
