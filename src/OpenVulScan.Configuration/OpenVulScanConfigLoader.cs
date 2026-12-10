using System.Text.Json;

namespace OpenVulScan;

/// <summary>Parses <c>.openvulscan.json</c> (the file's presence marks a branch as gate-adopted).</summary>
public static class OpenVulScanConfigLoader
{
    public const string FileName = ".openvulscan.json";
    public const string DefaultBaseline = ".openvulscan/baseline.tsv";

    private static readonly JsonDocumentOptions s_options = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static OpenVulScanConfig Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, s_options);
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"{FileName} is not valid JSON: {ex.Message}", ex);
        }

        using (document)
        {
            return ReadRoot(document.RootElement);
        }
    }

    private static OpenVulScanConfig ReadRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ConfigException($"{FileName}: root must be a JSON object.");
        }

        string? solution = null;
        var baseline = DefaultBaseline;
        IReadOnlyList<string> gateRules = [];
        IReadOnlyList<string> exclude = [];
        var dependencyAudit = DependencyAuditMode.Report;

        foreach (var property in root.EnumerateObject())
        {
            switch (property.Name)
            {
                case "solution":
                    solution = ReadPath(property.Value, "solution");
                    break;
                case "baseline":
                    baseline = ReadPath(property.Value, "baseline");
                    break;
                case "gate":
                    gateRules = ReadGate(property.Value);
                    break;
                case "exclude":
                    exclude = ReadStringArray(property.Value, "exclude", isPath: true);
                    break;
                case "dependencyAudit":
                    dependencyAudit = ReadDependencyAudit(property.Value);
                    break;
                default:
                    throw new ConfigException($"{FileName}: unknown property '{property.Name}'.");
            }
        }

        if (solution is null)
        {
            throw new ConfigException($"{FileName}: required property 'solution' is missing.");
        }

        return new OpenVulScanConfig(solution, baseline, gateRules, exclude) { DependencyAudit = dependencyAudit };
    }

    private static DependencyAuditMode ReadDependencyAudit(JsonElement element) =>
        (element.ValueKind == JsonValueKind.String ? element.GetString() : null) switch
        {
            "off" => DependencyAuditMode.Off,
            "report" => DependencyAuditMode.Report,
            "required" => DependencyAuditMode.Required,
            _ => throw new ConfigException($"{FileName}: 'dependencyAudit' must be one of: off, report, required."),
        };

    private static IReadOnlyList<string> ReadGate(JsonElement gate)
    {
        if (gate.ValueKind != JsonValueKind.Object)
        {
            throw new ConfigException($"{FileName}: 'gate' must be an object.");
        }

        IReadOnlyList<string> rules = [];
        foreach (var property in gate.EnumerateObject())
        {
            if (property.Name != "rules")
            {
                throw new ConfigException($"{FileName}: unknown property 'gate.{property.Name}'.");
            }

            rules = ReadStringArray(property.Value, "gate.rules", isPath: false);
        }

        return rules;
    }

    private static string ReadPath(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ConfigException($"{FileName}: '{name}' must be a string.");
        }

        return NormalizePath(element.GetString() ?? string.Empty, name);
    }

    private static List<string> ReadStringArray(JsonElement element, string name, bool isPath)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new ConfigException($"{FileName}: '{name}' must be an array of strings.");
        }

        var result = new List<string>();
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var itemName = $"{name}[{index++}]";
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new ConfigException($"{FileName}: '{itemName}' must be a string.");
            }

            var value = item.GetString() ?? string.Empty;
            result.Add(isPath ? NormalizePath(value, itemName) : value.Trim());
        }

        return result;
    }

    private static string NormalizePath(string value, string name)
    {
        var path = value.Trim().Replace('\\', '/');
        if (path.Length == 0)
        {
            throw new ConfigException($"{FileName}: '{name}' must not be empty.");
        }

        // Rooted: "/x", "//host/share" (and "\\host\share" after normalisation), "C:/x" and
        // drive-relative "C:x".
        var rooted = path[0] == '/' || (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':');
        if (rooted)
        {
            throw new ConfigException($"{FileName}: '{name}' must be relative to the repository root: '{value}'.");
        }

        if (path.Split('/').Contains("..", StringComparer.Ordinal))
        {
            throw new ConfigException($"{FileName}: '{name}' must not contain '..' segments: '{value}'.");
        }

        return path;
    }
}
