using YamlDotNet.Core;
using YamlDotNet.Core.Events;
namespace Pragma.Accounts.Tests.Profiles.Bian;
/// <summary>
/// Minimal YAML reader over the YamlDotNet event stream: maps become dictionaries (the last duplicate key wins,
/// the official BIAN files are not guaranteed to be duplicate-free), sequences lists and scalars strings.
/// </summary>
internal static class YamlTree
{
    public static Dictionary<string, object?> Load(string yaml)
    {
        var parser = new Parser(new StringReader(yaml));
        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        var root = ReadNode(parser);
        return root as Dictionary<string, object?> ?? throw new InvalidOperationException("The YAML root is not a mapping");
    }
    public static Dictionary<string, object?> Map(object? node, params string[] path)
    {
        var current = node;
        foreach (var key in path)
        {
            current = (current as Dictionary<string, object?> ?? throw new InvalidOperationException($"'{key}' is not under a mapping"))[key];
        }
        return current as Dictionary<string, object?> ?? throw new InvalidOperationException($"'{string.Join('/', path)}' is not a mapping");
    }
    private static object? ReadNode(Parser parser)
    {
        if (parser.TryConsume<Scalar>(out var scalar))
        {
            return scalar.Value;
        }
        if (parser.TryConsume<MappingStart>(out _))
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var key = parser.Consume<Scalar>().Value;
                map[key] = ReadNode(parser);
            }
            return map;
        }
        if (parser.TryConsume<SequenceStart>(out _))
        {
            var list = new List<object?>();
            while (!parser.TryConsume<SequenceEnd>(out _))
            {
                list.Add(ReadNode(parser));
            }
            return list;
        }
        if (parser.TryConsume<AnchorAlias>(out _))
        {
            return null;
        }
        throw new InvalidOperationException($"Unexpected YAML event {parser.Current}");
    }
}
