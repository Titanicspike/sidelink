using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Sidelink.Core;

/// <summary>Just enough XML property-list support for the usbmux protocol.</summary>
internal static class Plist
{
    public static byte[] Serialize(IReadOnlyDictionary<string, object> dict)
    {
        var root = new XElement("dict");
        foreach (var (key, value) in dict)
        {
            root.Add(new XElement("key", key));
            root.Add(value switch
            {
                int i => new XElement("integer", i.ToString(CultureInfo.InvariantCulture)),
                string s => new XElement("string", s),
                _ => throw new ArgumentException($"Unsupported plist type {value.GetType()}"),
            });
        }
        var xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                  new XElement("plist", new XAttribute("version", "1.0"), root);
        return Encoding.UTF8.GetBytes(xml);
    }

    public static Dictionary<string, object> Deserialize(byte[] data)
    {
        // Apple's plists carry a DOCTYPE pointing at apple.com. Skip it, never fetch it.
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(new MemoryStream(data), settings);
        var top = XDocument.Load(reader).Root?.Elements().FirstOrDefault();
        return top is not null && Parse(top) is Dictionary<string, object> d
            ? d
            : throw new InvalidDataException("usbmux reply was not a dictionary");
    }

    private static object Parse(XElement e) => e.Name.LocalName switch
    {
        "dict" => ParseDict(e),
        "array" => e.Elements().Select(Parse).ToList(),
        "integer" => long.Parse(e.Value, CultureInfo.InvariantCulture),
        "true" => true,
        "false" => false,
        _ => e.Value,
    };

    private static Dictionary<string, object> ParseDict(XElement e)
    {
        var result = new Dictionary<string, object>();
        string? key = null;
        foreach (var child in e.Elements())
        {
            if (child.Name.LocalName == "key") key = child.Value;
            else if (key is not null) { result[key] = Parse(child); key = null; }
        }
        return result;
    }
}
