using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace AndroidCamera.Core.Net;

/// <summary>
/// XML property lists, as far as usbmuxd needs them. Values: string, long (and int),
/// bool, byte[], List&lt;object?&gt; and Dictionary&lt;string, object?&gt;; &lt;real&gt; and &lt;date&gt; decode to string.
/// </summary>
public static class Plist
{
    public static byte[] Encode(IDictionary<string, object?> value)
    {
        var sb = new StringBuilder();
        var settings = new XmlWriterSettings { OmitXmlDeclaration = true, Indent = false, ConformanceLevel = ConformanceLevel.Fragment };
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n")
          .Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n")
          .Append("<plist version=\"1.0\">");
        using (var w = XmlWriter.Create(sb, settings))
        {
            Write(w, value);
        }
        sb.Append("</plist>\n");
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    private static void Write(XmlWriter w, object? v)
    {
        switch (v)
        {
            case IDictionary<string, object?> d:
                w.WriteStartElement("dict");
                foreach (var k in d.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    w.WriteElementString("key", k);
                    Write(w, d[k]);
                }
                w.WriteEndElement();
                break;
            case IEnumerable<object?> list when v is not string:
                w.WriteStartElement("array");
                foreach (var item in list) Write(w, item);
                w.WriteEndElement();
                break;
            case string s: w.WriteElementString("string", s); break;
            case int i: w.WriteElementString("integer", i.ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
            case long l: w.WriteElementString("integer", l.ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
            case bool b: w.WriteStartElement(b ? "true" : "false"); w.WriteEndElement(); break;
            default: throw new NotSupportedException($"plist: unsupported type {v?.GetType().Name ?? "null"}");
        }
    }

    public static object? Decode(byte[] data)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        XDocument doc;
        try
        {
            using var r = XmlReader.Create(new MemoryStream(data), settings);
            doc = XDocument.Load(r);
        }
        catch (XmlException e)
        {
            throw new FormatException("plist: " + e.Message, e);
        }
        var root = doc.Root ?? throw new FormatException("plist: no root element");
        if (root.Name.LocalName != "plist") throw new FormatException($"plist: unexpected root <{root.Name.LocalName}>");
        var first = root.Elements().FirstOrDefault() ?? throw new FormatException("plist: empty document");
        return ReadElement(first);
    }

    private static object? ReadElement(XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "dict":
            {
                var d = new Dictionary<string, object?>();
                var items = e.Elements().ToList();
                for (var i = 0; i < items.Count; i += 2)
                {
                    if (items[i].Name.LocalName != "key") throw new FormatException("plist: dict entry without <key>");
                    if (i + 1 >= items.Count) throw new FormatException($"plist: key \"{items[i].Value}\" has no value");
                    d[items[i].Value] = ReadElement(items[i + 1]);
                }
                return d;
            }
            case "array": return e.Elements().Select(ReadElement).ToList();
            case "string": case "real": case "date": return e.Value;
            case "integer": return long.Parse(e.Value.Trim(), System.Globalization.CultureInfo.InvariantCulture);
            case "true": return true;
            case "false": return false;
            case "data": return Convert.FromBase64String(string.Concat(e.Value.Where(c => !char.IsWhiteSpace(c))));
        }
        throw new FormatException($"plist: unsupported element <{e.Name.LocalName}>");
    }
}
