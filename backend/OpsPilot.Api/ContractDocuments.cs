using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using OpsPilot.Api.Controllers.Internal;
using OpsPilot.Domain.Investigations;

namespace OpsPilot.Api;

/// <summary>
/// The two OpenAPI documents the API produces (ADR 0013). Their output is committed as
/// <c>contracts/public/opspilot-api.v1.json</c> and <c>contracts/internal/opspilot-api-internal.v1.json</c>,
/// and <c>ContractSnapshotTests</c> fails when either file is stale.
/// </summary>
public static class ContractDocuments
{
    public const string Public = "v1";
    public const string Internal = "internal";

    private const string InternalPrefix = "internal/";

    public static void ConfigurePublic(OpenApiOptions options)
    {
        options.ShouldInclude = description => !IsInternal(description.RelativePath);
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "OpsPilot API",
                Version = "1.0.0",
                Description =
                    "Public API for the React frontend. Authentication: the OpsPilot.Auth cookie (development sign-in or OIDC). " +
                    "Outside Development, state-changing requests carry the X-OpsPilot-Antiforgery header. " +
                    "The tenant always comes from the signed-in user, so another tenant's resource returns 404. " +
                    "Errors are RFC 7807 ProblemDetails.",
            };
            document.Servers = [];
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            AddAuthorizationResponses(operation, context);
            PruneContentTypes(operation);
            return Task.CompletedTask;
        });
    }

    public static void ConfigureInternal(OpenApiOptions options)
    {
        options.ShouldInclude = description => IsInternal(description.RelativePath);
        // The internal routes speak snake_case JSON, so the schemas name their properties the same way.
        options.AddSchemaTransformer((schema, context, _) =>
        {
            InternalSchemas.Apply(schema, context.JsonTypeInfo.Type);
            return Task.CompletedTask;
        });
        options.AddOperationTransformer(async (operation, context, cancellationToken) =>
        {
            await InternalOperations.ApplyAsync(operation, context, cancellationToken);
            PruneContentTypes(operation);
        });
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "OpsPilot API Internal Routes (called by the Agent Runtime)",
                Version = "1.0.0",
                Description =
                    "Authentication: X-Service-Name agent-runtime plus Authorization Bearer token (AGENT_RUNTIME_TO_API_TOKEN); " +
                    "cookie users cannot reach these routes. The tenant is the trusted X-Tenant-Id header; the task, its incident " +
                    "and its tenant are always read from the stored task, so a task of another tenant looks absent " +
                    "(404 task_not_found) and no body field or model output can choose a tenant. Every request needs X-Tenant-Id, " +
                    "X-Correlation-Id, X-Request-Id and, on POST, Idempotency-Key (400 missing_context otherwise); traceparent is " +
                    "propagated when sent. Bodies and responses are snake_case JSON. Errors use { error: { code, message } }. " +
                    "409 task_not_active means the task is not Dispatched or Running: stop the run, do not retry. " +
                    "409 concurrency_conflict means the task row changed while saving: retry the same request. All routes are " +
                    "idempotent and safe to retry; cancellation is signalled to the runtime through cancellation_requested in " +
                    "the events response.",
            };
            document.Servers = [];
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
            {
                ["serviceToken"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    Description = "AGENT_RUNTIME_TO_API_TOKEN, sent with X-Service-Name: agent-runtime.",
                },
            };
            document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("serviceToken", document)] = [] }];
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Adds the 401 and 403 responses that authorization produces before an action runs, so they are documented
    /// without repeating an attribute on every action.
    /// </summary>
    private static void AddAuthorizationResponses(OpenApiOperation operation, OpenApiOperationTransformerContext context)
    {
        var metadata = context.Description.ActionDescriptor.EndpointMetadata;
        if (metadata.OfType<IAllowAnonymous>().Any())
            return;
        var authorize = metadata.OfType<IAuthorizeData>().ToList();
        if (authorize.Count == 0)
            return;
        operation.Responses ??= [];
        operation.Responses.TryAdd("401", new OpenApiResponse { Description = "Not signed in" });
        if (authorize.Any(x => !string.IsNullOrEmpty(x.Policy) || !string.IsNullOrEmpty(x.Roles)))
            operation.Responses.TryAdd("403", new OpenApiResponse { Description = "The signed-in role may not use this route" });
    }

    /// <summary>
    /// Without a [Produces] attribute ApiExplorer lists every JSON-capable output formatter. The API answers JSON,
    /// so the text/plain and text/json duplicates are dropped from the document (the wire behaviour is untouched).
    /// </summary>
    private static void PruneContentTypes(OpenApiOperation operation)
    {
        if (operation.Responses is null)
            return;
        foreach (var response in operation.Responses.Values)
        {
            if (response.Content is not { Count: > 0 } content)
                continue;
            content.Remove("text/plain");
            content.Remove("text/json");
        }
    }

    private static bool IsInternal(string? relativePath) =>
        relativePath is not null && relativePath.StartsWith(InternalPrefix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Declares the JSON body of an internal action. The internal controllers read the snake_case body by hand (so a
/// malformed body can answer with the internal error shape), which leaves ApiExplorer without a request body to document.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class InternalRequestBodyAttribute(Type bodyType) : Attribute
{
    public Type BodyType { get; } = bodyType;
}

internal static class InternalSchemas
{
    private static readonly JsonNamingPolicy Snake = JsonNamingPolicy.SnakeCaseLower;

    // Request bodies are read leniently (nothing is rejected by the deserializer for a missing property), so the
    // generator's "every constructor parameter is required" does not describe them. Semantic rules are listed below.
    private static readonly HashSet<Type> RequestTypes =
    [
        typeof(InternalTasksController.EventRequestBody),
        typeof(InternalSimulationController.EvidenceRequestBody),
        typeof(OpsPilot.Application.Investigations.AgentResultRequest),
        typeof(OpsPilot.Application.Investigations.AgentTriage),
        typeof(OpsPilot.Application.Investigations.AgentHypothesis),
        typeof(OpsPilot.Application.Investigations.AgentProposal),
        typeof(OpsPilot.Application.Investigations.AgentModelUsage),
    ];

    public static void Apply(OpenApiSchema schema, Type type)
    {
        if (schema.Properties is { Count: > 0 } properties)
        {
            var renamed = new Dictionary<string, IOpenApiSchema>();
            foreach (var (name, value) in properties)
            {
                // The internal serializer options do not read numbers from strings, so the framework's
                // string alternative for integer and number properties is not accepted here.
                if (value is OpenApiSchema { Pattern: { } pattern } numeric && pattern.StartsWith("^-?", StringComparison.Ordinal))
                {
                    numeric.Pattern = null;
                    numeric.Type &= ~JsonSchemaType.String;
                }
                renamed[Snake.ConvertName(name)] = value;
            }
            schema.Properties = renamed;
            if (RequestTypes.Contains(type))
                schema.Required = null;
            else if (schema.Required is { Count: > 0 } required)
                schema.Required = new SortedSet<string>(required.Select(Snake.ConvertName), StringComparer.Ordinal);
        }

        if (type == typeof(InternalTasksController.EventRequestBody))
        {
            Constrain(schema, "type", InvestigationVocabulary.EventTypes);
            Constrain(schema, "step", InvestigationVocabulary.GraphSteps);
            Require(schema, "sequence", "type");
            Range(schema, "sequence", "1", null);
        }
        else if (type == typeof(OpsPilot.Application.Investigations.AgentResultRequest))
        {
            Constrain(schema, "outcome", ["Succeeded", "Failed", "Cancelled"]);
            Constrain(schema, "error_code", InvestigationVocabulary.ErrorCodes);
            Require(schema, "outcome");
        }
        else if (type == typeof(InternalSimulationController.EvidenceRequestBody))
        {
            Constrain(schema, "operation", Enum.GetNames<EvidenceKind>().Where(n => Enum.Parse<EvidenceKind>(n) < EvidenceKind.KnowledgeReference));
            Require(schema, "service", "operation");
            Range(schema, "window_minutes", InternalSimulationController.MinWindowMinutes.ToString(), InternalSimulationController.MaxWindowMinutes.ToString());
        }
        else if (type == typeof(OpsPilot.Application.Investigations.AgentProposal))
        {
            Constrain(schema, "action_type", ["RestartService", "ScaleDeployment", "RollbackDeployment"]);
        }
    }

    private static void Range(OpenApiSchema schema, string property, string? minimum, string? maximum)
    {
        if (schema.Properties is null || !schema.Properties.TryGetValue(property, out var value) || value is not OpenApiSchema target)
            return;
        target.Minimum = minimum;
        target.Maximum = maximum;
    }

    private static void Require(OpenApiSchema schema, params string[] names)
    {
        schema.Required ??= new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
            schema.Required.Add(name);
    }

    // The values are documented as an enum on the string property; the code still accepts only these values.
    private static void Constrain(OpenApiSchema schema, string property, IEnumerable<string> values)
    {
        if (schema.Properties is null || !schema.Properties.TryGetValue(property, out var value) || value is not OpenApiSchema target)
            return;
        target.Enum = values.Select(v => (JsonNode)JsonValue.Create(v)!).ToList();
    }
}

internal static class InternalOperations
{
    private sealed record Doc(string Summary, Dictionary<string, string> Responses);

    private const string Unauthorized = "Missing or invalid service token, or unknown X-Service-Name";

    private static readonly Dictionary<string, Doc> Docs = new()
    {
        ["Evidence"] = new(
            "Read simulated evidence for the task in X-Task-Id. Read-only, never changes simulation state. Idempotent: the same task, operation, service, window and query return the same evidence row and evidence_id.",
            new()
            {
                ["200"] = "Evidence (stored row)",
                ["400"] = "missing_context, invalid_request, unknown_operation, invalid_window or invalid_query",
                ["404"] = "task_not_found (missing or other tenant) or service_not_found",
                ["409"] = "task_not_active: stop the run",
            }),
        ["Events"] = new(
            "Append a progress event. Idempotent by sequence: a repeated sequence returns stored false and still refreshes the task heartbeat. The first event moves the task from Dispatched to Running; StepStarted sets the current step. The payload must not contain prompts, model input or credentials (such keys are dropped).",
            new()
            {
                ["200"] = "Event stored or already stored",
                ["400"] = "missing_context or invalid_event (sequence, type, step or payload over 16 KB)",
                ["404"] = "task_not_found (missing or other tenant)",
                ["409"] = "task_not_active (stop the run) or concurrency_conflict (retry the same request)",
            }),
        ["Result"] = new(
            "Post the final outcome. Idempotent: a result for an already finished task changes nothing and returns that task's status. .NET validates the result (evidence IDs, citations, services, action allowlist) and may store Unverified hypotheses or fail the task with result_rejected.",
            new()
            {
                ["200"] = "Resulting task status",
                ["400"] = "missing_context or invalid_result (outcome must be Succeeded, Failed or Cancelled)",
                ["404"] = "task_not_found (missing or other tenant)",
                ["409"] = "task_not_active (stop the run) or concurrency_conflict (retry the same request)",
            }),
    };

    public static async Task ApplyAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.Description.ActionDescriptor is not ControllerActionDescriptor action)
            return;

        if (action.MethodInfo.GetCustomAttributes(typeof(InternalRequestBodyAttribute), inherit: false)
                .OfType<InternalRequestBodyAttribute>().FirstOrDefault() is { } body)
        {
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new() { Schema = await context.GetOrCreateSchemaAsync(body.BodyType, null, cancellationToken) },
                },
            };
        }

        operation.Parameters ??= [];
        AddHeader(operation, "X-Service-Name", true, "Caller: agent-runtime", new OpenApiSchema { Type = JsonSchemaType.String, Enum = [JsonValue.Create("agent-runtime")!] });
        AddHeader(operation, "X-Correlation-Id", true, null, new OpenApiSchema { Type = JsonSchemaType.String });
        AddHeader(operation, "X-Request-Id", true, null, new OpenApiSchema { Type = JsonSchemaType.String });
        AddHeader(operation, "X-Tenant-Id", true, "Trusted tenant of the task; the task must belong to it",
            new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" });
        AddHeader(operation, "traceparent", false, "W3C trace context, propagated when sent", new OpenApiSchema { Type = JsonSchemaType.String });
        AddHeader(operation, "Idempotency-Key", true, null, new OpenApiSchema { Type = JsonSchemaType.String });
        if (action.ActionName == "Evidence")
            AddHeader(operation, "X-Task-Id", true, "Investigation task the evidence belongs to",
                new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" });

        operation.Responses ??= [];
        operation.Responses.TryAdd("401", new OpenApiResponse());
        if (Docs.TryGetValue(action.ActionName, out var doc))
        {
            operation.Summary = doc.Summary;
            foreach (var (code, description) in doc.Responses)
            {
                if (operation.Responses.TryGetValue(code, out var response) && response is OpenApiResponse concrete)
                    concrete.Description = description;
            }
        }
        if (operation.Responses["401"] is OpenApiResponse unauthorized)
            unauthorized.Description = Unauthorized;
    }

    private static void AddHeader(OpenApiOperation operation, string name, bool required, string? description, OpenApiSchema schema) =>
        operation.Parameters!.Add(new OpenApiParameter
        {
            Name = name,
            In = ParameterLocation.Header,
            Required = required,
            Description = description,
            Schema = schema,
        });
}
