using System.Text.RegularExpressions;
namespace Vexora.Core;

/// <summary>Removes secrets from diagnostic text. IPTV and guide addresses often carry a password in the path or query,
/// so only the scheme and host of an address are kept.</summary>
public static class Redactor
{
    private static readonly Regex Address = new(@"\b([a-z][a-z0-9+.\-]*)://([^\s""'<>/?#]*)([/?#][^\s""'<>]*)?", RegexOptions.IgnoreCase);
    private static readonly Regex Secret = new(@"\b(Bearer\s+|(?:api[-_]?key|authorization|token|password)[""']?\s*[:=]\s*[""']?(?:Bearer\s+)?)[^\s""'&,;]+", RegexOptions.IgnoreCase);

    public static string Clean(string text)
    {
        text = Address.Replace(text, m =>
        {
            if (m.Groups[1].Value.Equals("file", StringComparison.OrdinalIgnoreCase)) return m.Value;
            var host = m.Groups[2].Value;
            host = host[(host.LastIndexOf('@') + 1)..];
            return m.Groups[1].Value + "://" + host + (m.Groups[3].Success ? "/..." : "");
        });
        return Secret.Replace(text, "$1***");
    }
}
