using System.Globalization;
using System.Xml.Linq;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// The XML property lists of macOS (what "diskutil … -plist" prints) as plain values: dict → Dictionary, array → List, string, integer → long,
/// real → double, true/false → bool, data → byte[], date → DateTimeOffset.
/// </summary>
internal static class Plist
{
    public static object? Parse(string xml)
    {
        var document = XDocument.Parse(xml, LoadOptions.None);
        var root = document.Root?.Elements().FirstOrDefault();
        return root is null ? null : Value(root);
    }

    public static Dictionary<string, object?> ParseDictionary(string xml) => Parse(xml) as Dictionary<string, object?> ?? [];

    /// <summary>The dictionaries of a list ("ioreg -a" answers with one).</summary>
    public static IEnumerable<Dictionary<string, object?>> ParseArray(string xml) => (Parse(xml) as List<object?> ?? []).OfType<Dictionary<string, object?>>();

    private static object? Value(XElement element) => element.Name.LocalName switch
    {
        "dict" => Dictionary(element),
        "array" => element.Elements().Select(Value).ToList(),
        "string" => element.Value,
        "integer" => long.TryParse(element.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0L,
        "real" => double.TryParse(element.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) ? real : 0d,
        "true" => true,
        "false" => false,
        "data" => Convert.FromBase64String(string.Concat(element.Value.Where(character => !char.IsWhiteSpace(character)))),
        "date" => DateTimeOffset.TryParse(element.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null,
        _ => null,
    };

    private static Dictionary<string, object?> Dictionary(XElement element)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        string? key = null;
        foreach (var child in element.Elements())
        {
            if (child.Name.LocalName == "key")
            {
                key = child.Value;
                continue;
            }

            if (key is not null)
            {
                result[key] = Value(child);
                key = null;
            }
        }

        return result;
    }

    public static string Text(this Dictionary<string, object?> dictionary, string key) => dictionary.GetValueOrDefault(key) as string ?? "";

    public static long Number(this Dictionary<string, object?> dictionary, string key) => dictionary.GetValueOrDefault(key) switch
    {
        long number => number,
        double real => (long)real,
        _ => 0,
    };

    public static bool Flag(this Dictionary<string, object?> dictionary, string key) => dictionary.GetValueOrDefault(key) is true;

    public static Dictionary<string, object?>? Child(this Dictionary<string, object?> dictionary, string key) => dictionary.GetValueOrDefault(key) as Dictionary<string, object?>;

    public static IEnumerable<Dictionary<string, object?>> Items(this Dictionary<string, object?> dictionary, string key) =>
        (dictionary.GetValueOrDefault(key) as List<object?> ?? []).OfType<Dictionary<string, object?>>();
}
