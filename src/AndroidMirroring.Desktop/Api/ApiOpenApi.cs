using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AndroidMirroring.Desktop;

internal sealed record ApiInterfacePermission(ApiPermission Permission, string Category, string Label);
internal sealed record ApiDocumentServer(string Url, string Description);
internal sealed record ApiDocumentParameter(string Name, string Location, bool Required, string Type, string Description,
    string Example, string Constraints = "");
internal sealed record ApiDocumentExample(string Label, string Text, string Key = "");
internal sealed record ApiDocumentContent(string MediaType, IReadOnlyList<ApiDocumentParameter> Fields,
    IReadOnlyList<ApiDocumentExample> Examples, string Schema);
internal sealed record ApiDocumentResponse(string Status, string Description, IReadOnlyList<ApiDocumentParameter> Headers,
    IReadOnlyList<ApiDocumentContent> Content);
internal sealed record ApiDocumentEndpoint(string Category, string Title, string Method, string Path, string Description,
    IReadOnlyList<ApiDocumentParameter> Parameters, IReadOnlyList<ApiDocumentContent> RequestContent,
    IReadOnlyList<ApiDocumentResponse> Responses, bool BodyRequired, string BodyDescription);

internal static class ApiOpenApi
{
    private static readonly JsonSerializerOptions DisplayJson = new()
        { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static IReadOnlyList<ApiInterfacePermission> Permissions { get; } = ReadPermissions();

    private static JsonObject ReadTemplate()
    {
        using var template = typeof(ApiOpenApi).Assembly.GetManifestResourceStream("AndroidMirroring.Desktop.OpenApi.json")
            ?? throw new InvalidOperationException("找不到 OpenAPI 文档模板。");
        return JsonNode.Parse(template)!.AsObject();
    }

    private static IReadOnlyList<ApiInterfacePermission> ReadPermissions()
    {
        var operations = ReadOperations(ReadTemplate()).ToArray();
        var entries = new List<ApiInterfacePermission>(operations.Length);
        var seen = new HashSet<ApiPermission>();
        foreach (var (category, _, _, operation) in operations)
        {
            string operationId = operation["operationId"]!.GetValue<string>();
            if (!Enum.TryParse(operationId, ignoreCase: true, out ApiPermission permission) ||
                permission == ApiPermission.None || !Enum.IsDefined(permission) || !seen.Add(permission))
                throw new InvalidOperationException($"OpenAPI 接口权限无效：{operationId}");
            entries.Add(new(permission, category, operation["summary"]!.GetValue<string>()));
        }
        if (entries.Count != Enum.GetValues<ApiPermission>().Length - 1)
            throw new InvalidOperationException("OpenAPI 接口与权限目录不一致。");
        return entries.AsReadOnly();
    }

    private static IEnumerable<(string Category, string Method, string Path, JsonNode Operation)> ReadOperations(JsonObject document)
    {
        var categories = document["tags"]!.AsArray().Select(tag => Text(tag?["name"])).ToArray();
        return from path in document["paths"]!.AsObject()
               from method in path.Value!.AsObject()
               where method.Key is "get" or "post"
               let operation = method.Value!
               let category = Text((operation["tags"] as JsonArray)?.FirstOrDefault())
               let index = Array.IndexOf(categories, category)
               orderby index >= 0 ? index : throw new InvalidOperationException($"OpenAPI 接口分类无效：{path.Key}")
               select (category, method.Key.ToUpperInvariant(), path.Key, operation);
    }

    internal static (IReadOnlyList<ApiDocumentEndpoint> Endpoints, IReadOnlyList<ApiDocumentEndpoint> Callbacks) ReadDocumentation(ApiServerSettings settings)
    {
        var document = ReadConfiguredDocument(settings);
        var endpoints = ReadOperations(document).Select(entry => ReadEndpoint(document, entry.Category, entry.Method, entry.Path, entry.Operation)).ToArray();
        var callbacks = Properties(document["x-webhooks"]).SelectMany(webhook => Properties(webhook.Value)
            .Select(method => ReadEndpoint(document, "回调", method.Key.ToUpperInvariant(), webhook.Key, method.Value!))).ToArray();
        return (endpoints, callbacks);
    }

    private static ApiDocumentEndpoint ReadEndpoint(JsonObject document, string category, string method, string path, JsonNode operation)
    {
        var parameters = new List<ApiDocumentParameter>();
        if ((operation["security"] ?? document["security"]) is JsonArray security)
        {
            var requirements = security.OfType<JsonObject>().ToArray();
            if (requirements.Any(requirement => requirement.ContainsKey("BearerApiKey")))
            {
                var scheme = document["components"]?["securitySchemes"]?["BearerApiKey"];
                parameters.Add(new("Authorization", "header", requirements.All(requirement => requirement.ContainsKey("BearerApiKey")),
                    "string", Text(scheme?["description"]), "Bearer <API Key>"));
            }
        }
        if (operation["parameters"] is JsonArray declaredParameters)
        {
            foreach (var parameter in declaredParameters)
            {
                var definition = Resolve(document, parameter);
                parameters.Add(ReadParameter(Text(definition?["name"]), Text(definition?["in"]), Required(definition), definition, definition?["schema"]));
            }
        }

        var body = Resolve(document, operation["requestBody"]);
        var responses = Properties(operation["responses"]).Select(response =>
        {
            var definition = Resolve(document, response.Value);
            var headers = Properties(definition?["headers"]).Select(header =>
            {
                var details = Resolve(document, header.Value);
                var parameter = ReadParameter(header.Key, "header", Required(details), details, details?["schema"]);
                var description = Text(header.Value?["description"]);
                return description.Length == 0 ? parameter : parameter with { Description = description };
            }).ToArray();
            return new ApiDocumentResponse(response.Key, Text(definition?["description"]), headers, ReadContent(document, definition?["content"]));
        }).ToArray();
        return new(category, Text(operation["summary"]), method, path, Text(operation["description"]), parameters,
            ReadContent(document, body?["content"]), responses, Required(body), Text(body?["description"]));
    }

    private static ApiDocumentContent[] ReadContent(JsonObject document, JsonNode? content) => Properties(content).Select(media =>
    {
        var schema = ExpandSchema(document, media.Value?["schema"], new(ReferenceEqualityComparer.Instance));
        var examples = new List<ApiDocumentExample>();
        if ((media.Value?["example"] ?? schema?["example"]) is { } example)
            examples.Add(new("示例", FormatExample(example, media.Key)));
        foreach (var namedExample in Properties(media.Value?["examples"]))
        {
            var definition = Resolve(document, namedExample.Value);
            if (definition?["value"] is not { } value)
                continue;
            var label = Text(definition["summary"]);
            examples.Add(new(label.Length == 0 ? namedExample.Key : label, FormatExample(value, media.Key), namedExample.Key));
        }
        return new ApiDocumentContent(media.Key, ReadFields(schema), examples, schema?.ToJsonString(DisplayJson) ?? "");
    }).ToArray();

    private static ApiDocumentParameter[] ReadFields(JsonNode? schema)
    {
        var fields = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var required = new HashSet<string>(StringComparer.Ordinal);
        AddFields(schema);
        return fields.Select(field => ReadParameter(field.Key, "body", required.Contains(field.Key), field.Value, field.Value)).ToArray();

        void AddFields(JsonNode? section)
        {
            if (section is not JsonObject definition)
                return;
            if (definition["allOf"] is JsonArray parts)
            {
                foreach (var part in parts)
                    AddFields(part);
            }
            if (definition["required"] is JsonArray names)
                required.UnionWith(names.Select(Text));
            foreach (var field in Properties(definition["properties"]))
            {
                if (fields.GetValueOrDefault(field.Key) is JsonObject prior && field.Value is JsonObject overrides)
                {
                    var merged = (JsonObject)prior.DeepClone();
                    foreach (var property in overrides)
                        merged[property.Key] = property.Value?.DeepClone();
                    fields[field.Key] = merged;
                }
                else
                    fields[field.Key] = field.Value;
            }
        }
    }

    private static ApiDocumentParameter ReadParameter(string name, string location, bool required, JsonNode? definition, JsonNode? schema)
    {
        var sample = definition?["example"] ?? schema?["example"] ?? schema?["default"];
        var description = Text(definition?["description"] ?? schema?["description"] ?? schema?["title"]);
        return new(name, location, required, SchemaType(schema), description,
            sample is null ? "" : FormatExample(sample, ""), FormatConstraints(schema));
    }

    private static string SchemaType(JsonNode? schema)
    {
        if (schema is not JsonObject definition)
            return "";
        var type = Text(definition["type"]);
        if (type == "array" && SchemaType(definition["items"]) is { Length: > 0 } itemType)
            return $"array<{itemType}>";
        var format = Text(definition["format"]);
        return format.Length == 0 ? type : $"{type} ({format})";
    }

    private static string FormatConstraints(JsonNode? schema)
    {
        if (schema is not JsonObject definition)
            return "";
        var parts = new List<string>();
        AddRange("数值", "minimum", "maximum");
        AddRange("长度", "minLength", "maxLength");
        AddRange("项数", "minItems", "maxItems");
        if (definition["enum"] is JsonArray values)
            parts.Add($"可选值：{string.Join("、", values.Select(value => value is null ? "null" : FormatExample(value, "")))}");
        if (definition["default"] is { } defaultValue)
            parts.Add($"默认：{FormatExample(defaultValue, "")}");
        if (Text(definition["pattern"]) is { Length: > 0 } pattern)
            parts.Add($"格式：{pattern}");
        if (definition["x-max-file-size-bytes"] is { } bytes)
            parts.Add($"文件上限：{bytes.ToJsonString()} 字节");
        return string.Join(" · ", parts);

        void AddRange(string name, string lower, string upper)
        {
            if (definition[lower] is { } min && definition[upper] is { } max)
                parts.Add($"{name} {min} 至 {max}");
            else if (definition[lower] is { } minimum)
                parts.Add($"{name}至少 {minimum}");
            else if (definition[upper] is { } maximum)
                parts.Add($"{name}至多 {maximum}");
        }
    }

    private static JsonNode? ExpandSchema(JsonObject document, JsonNode? input, HashSet<JsonNode> ancestors)
    {
        var resolved = Resolve(document, input);
        if (resolved is JsonObject node)
        {
            if (!ancestors.Add(node))
                return input?.DeepClone();
            var copy = new JsonObject();
            foreach (var property in node)
                copy[property.Key] = ExpandSchema(document, property.Value, ancestors);
            ancestors.Remove(node);
            return copy;
        }
        if (resolved is JsonArray items)
            return new JsonArray(items.Select(item => ExpandSchema(document, item, ancestors)).ToArray());
        return resolved?.DeepClone();
    }

    private static JsonNode? Resolve(JsonObject document, JsonNode? input)
    {
        if (input is not JsonObject node || !Text(node["$ref"]).StartsWith("#/", StringComparison.Ordinal))
            return input;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (input is JsonObject reference && Text(reference["$ref"]) is { Length: > 2 } path &&
            path.StartsWith("#/", StringComparison.Ordinal) && visited.Add(path))
        {
            JsonNode? target = document;
            foreach (var part in path[2..].Split('/'))
                target = (target as JsonObject)?[part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)];
            if (target is null)
                break;
            input = target;
        }
        return input;
    }

    private static IEnumerable<KeyValuePair<string, JsonNode?>> Properties(JsonNode? node) => node is JsonObject value ? value : [];

    private static bool Required(JsonNode? definition) => definition?["required"] is JsonValue value && value.TryGetValue<bool>(out bool required) && required;

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static string FormatExample(JsonNode node, string mediaType) =>
        !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) && node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text : node.ToJsonString(DisplayJson);

    internal static IReadOnlyList<ApiDocumentServer> ReadServers(ApiServerSettings settings)
    {
        var servers = new List<ApiDocumentServer>();
        if (!string.IsNullOrWhiteSpace(settings.PublicUrl))
            servers.Add(new(settings.PublicUrl, "公网 HTTPS 地址。"));
        if (settings.HttpsPort is int httpsPort)
            servers.Add(new(new UriBuilder("https", string.IsNullOrWhiteSpace(settings.CertificateHost)
                ? settings.ListenAddress : settings.CertificateHost, httpsPort).Uri.GetLeftPart(UriPartial.Authority),
                "HTTPS 地址。客户端须信任证书。"));
        if (settings.HttpPort is int httpPort)
            servers.Add(new(new UriBuilder("http", settings.ListenAddress, httpPort).Uri.GetLeftPart(UriPartial.Authority),
                "HTTP 地址。密钥须允许 HTTP。"));
        return servers;
    }

    private static JsonObject ReadConfiguredDocument(ApiServerSettings settings)
    {
        var document = ReadTemplate();
        document["servers"] = new JsonArray(ReadServers(settings).Select(server =>
            (JsonNode)new JsonObject { ["url"] = server.Url, ["description"] = server.Description }).ToArray());
        var upload = document["paths"]![ApiHost.V3 + "/apks"]!["post"]!;
        var request = upload["requestBody"]!;
        request["description"] = $"仅接受 file 文件字段，大小 1 字节至 {settings.MaxApkSizeMiB} MiB。";
        request["content"]!["multipart/form-data"]!["schema"]!["properties"]!["file"]!["x-max-file-size-bytes"] = settings.MaxApkBytes;
        var responses = upload["responses"]!;
        var uploadResult = responses["201"]!["content"]!["application/json"]!["schema"]!["allOf"]![1]!;
        uploadResult["properties"]!["sizeBytes"]!["maximum"] = settings.MaxApkBytes;
        var tooLarge = responses["413"]!["content"]!["application/json"]!["examples"]!["APK_TOO_LARGE"]!;
        tooLarge["summary"] = $"APK 超过 {settings.MaxApkSizeMiB} MiB";
        tooLarge["value"]!["message"] = $"APK 不得超过 {settings.MaxApkSizeMiB} MiB。";
        document["paths"]![ApiHost.V3 + "/apk-install-tasks"]!["post"]!["responses"]!["413"]!["description"] =
            $"JSON 请求体超过 {settings.MaxJsonBodyKiB} KiB。";
        return document;
    }

    internal static void Export(Stream destination, ApiServerSettings settings)
    {
        var document = ReadConfiguredDocument(settings);
        using (var writer = new Utf8JsonWriter(destination, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            document.WriteTo(writer);
        }
        destination.WriteByte((byte)'\n');
    }
}
