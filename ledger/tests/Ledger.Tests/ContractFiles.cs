using System.Text.Json.Nodes;
using Json.Schema;
using YamlDotNet.RepresentationModel;

namespace Ledger.Tests;

/// <summary>Finds and reads files of the umbrella contracts/ folder (the service reads them, never edits them).</summary>
public static class ContractFiles
{
    public static string Find(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            var umbrella = Path.Combine(dir.FullName, "..", relative); // the repo is cloned inside the umbrella
            if (File.Exists(umbrella)) return Path.GetFullPath(umbrella);
        }
        throw new FileNotFoundException("contract file not found: " + relative);
    }

    private static readonly Dictionary<string, JsonNode> Documents = [];

    private static JsonNode Load(string yamlPath)
    {
        if (!Documents.TryGetValue(yamlPath, out var doc))
        {
            var stream = new YamlStream();
            using (var reader = new StringReader(File.ReadAllText(yamlPath))) stream.Load(reader);
            doc = FromYaml(stream.Documents[0].RootNode)!;
            Documents[yamlPath] = doc;
        }
        return doc;
    }

    // Plain YAML scalars keep their type (false is a boolean, 5 a number); quoted ones stay strings.
    private static JsonNode? FromYaml(YamlNode node) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Select(c => KeyValuePair.Create(((YamlScalarNode)c.Key).Value!, FromYaml(c.Value)))),
        YamlSequenceNode seq => new JsonArray(seq.Children.Select(FromYaml).ToArray()),
        YamlScalarNode { Style: YamlDotNet.Core.ScalarStyle.Plain } sc => sc.Value switch
        {
            "true" => JsonValue.Create(true),
            "false" => JsonValue.Create(false),
            "null" or "~" or "" or null => null,
            var v when long.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) => JsonValue.Create(n),
            var v when double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) => JsonValue.Create(d),
            var v => JsonValue.Create(v),
        },
        YamlScalarNode sc => JsonValue.Create(sc.Value),
        _ => throw new InvalidOperationException("unsupported YAML node"),
    };

    /// <summary>The schema `#/components/schemas/{name}` of an OpenAPI file, with every $ref (also into common.yaml) inlined.</summary>
    public static JsonSchema Schema(string openApiRelative, string name)
    {
        var path = Find(openApiRelative);
        var resolved = Resolve(Load(path)["components"]!["schemas"]![name]!, path);
        return JsonSchema.FromText(resolved.ToJsonString());
    }

    private static JsonNode Resolve(JsonNode node, string file)
    {
        switch (node)
        {
            case JsonObject obj when obj["$ref"] is JsonValue r:
                {
                    var reference = r.GetValue<string>();
                    var split = reference.Split('#');
                    var target = split[0] == "" ? file : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, split[0]));
                    JsonNode? at = Load(target);
                    foreach (var part in split[1].Trim('/').Split('/')) at = at![part];
                    return Resolve(at!, target);
                }
            case JsonObject obj:
                {
                    var copy = new JsonObject();
                    foreach (var (key, value) in obj)
                    {
                        if (key is "example" or "examples") continue; // OpenAPI documentation keywords, not validation
                        copy[key] = value is null ? null : Resolve(value, file);
                    }
                    return copy;
                }
            case JsonArray arr:
                {
                    var copy = new JsonArray();
                    foreach (var value in arr) copy.Add(value is null ? null : Resolve(value, file));
                    return copy;
                }
            default:
                return node.DeepClone();
        }
    }
}

