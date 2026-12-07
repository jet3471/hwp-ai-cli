using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace HwpAiAssistant
{
    internal static class HwpxXmlHelpers
    {
        public static IEnumerable<XElement> Kids(XElement e, string localName)
        {
            return e == null ? Enumerable.Empty<XElement>() : e.Elements().Where(c => c.Name.LocalName == localName);
        }

        public static XElement Kid(XElement e, string localName)
        {
            return e == null ? null : e.Elements().FirstOrDefault(c => c.Name.LocalName == localName);
        }

        public static int Int(XElement e, string attr, int def = 0)
        {
            if (e == null) return def;
            var a = e.Attribute(attr);
            int v;
            return a != null && int.TryParse(a.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public static long Long(XElement e, string attr, long def = 0)
        {
            if (e == null) return def;
            var a = e.Attribute(attr);
            long v;
            return a != null && long.TryParse(a.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public static string Str(XElement e, string attr, string def = null)
        {
            if (e == null) return def;
            var a = e.Attribute(attr);
            return a != null ? a.Value : def;
        }

        public static string XmlEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = HwpSecurity.StripInvalidXmlChars(s);
            return s.Replace("&", "&amp;")
                    .Replace("<", "&lt;")
                    .Replace(">", "&gt;")
                    .Replace("\"", "&quot;")
                    .Replace("'", "&apos;");
        }
    }
}
