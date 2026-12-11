using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OpsPilot.Domain.Incidents;

namespace OpsPilot.Application.Remediation;

/// <summary>
/// The approval binding hash (ADR 0025): SHA-256 over RFC 8785 canonical JSON of incident, action type, target,
/// parameters and plan version. Parameter values are restricted to strings and integers by the policy engine, so
/// this writer covers exactly that subset of JSON: sorted keys (UTF-16 code unit order), no whitespace, and
/// ECMAScript string escaping.
/// </summary>
public static class ActionHash
{
    public static string Compute(
        Guid incidentId,
        string actionType,
        string targetService,
        IncidentEnvironment environment,
        IReadOnlyDictionary<string, object> parameters,
        int planVersion)
    {
        var canonical = Canonicalize(new Dictionary<string, object>
        {
            ["actionType"] = actionType,
            ["environment"] = environment.ToString(),
            ["incidentId"] = incidentId.ToString("D"),
            ["parameters"] = parameters,
            ["planVersion"] = (long)planVersion,
            ["targetService"] = targetService,
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>Canonical JSON for objects whose leaves are strings and integers.</summary>
    public static string Canonicalize(object value)
    {
        var builder = new StringBuilder();
        Write(builder, value);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, object value)
    {
        switch (value)
        {
            case string text:
                WriteString(builder, text);
                break;
            case int number:
                builder.Append(number.ToString(CultureInfo.InvariantCulture));
                break;
            case long number:
                builder.Append(number.ToString(CultureInfo.InvariantCulture));
                break;
            case IReadOnlyDictionary<string, object> map:
                WriteObject(builder, map);
                break;
            case IDictionary<string, object> map:
                WriteObject(builder, map.ToDictionary(x => x.Key, x => x.Value));
                break;
            default:
                throw new ArgumentException($"Canonical JSON supports strings, integers and objects, not {value.GetType().Name}.");
        }
    }

    private static void WriteObject(StringBuilder builder, IReadOnlyDictionary<string, object> map)
    {
        builder.Append('{');
        var first = true;
        foreach (var key in map.Keys.OrderBy(key => key, StringComparer.Ordinal))
        {
            if (!first)
                builder.Append(',');
            first = false;
            WriteString(builder, key);
            builder.Append(':');
            Write(builder, map[key]);
        }
        builder.Append('}');
    }

    private static void WriteString(StringBuilder builder, string text)
    {
        builder.Append('"');
        foreach (var character in text)
        {
            switch (character)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (character < 0x20)
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        builder.Append(character);
                    break;
            }
        }
        builder.Append('"');
    }
}
