using System.Text.RegularExpressions;
namespace Vexora.Core;

/// <summary>How a network address looks when it is stored encrypted. An address this Windows account cannot decrypt
/// stays in this form in memory too, so that saving writes it back unchanged instead of losing it.</summary>
public static class ProtectedUrl
{
    public const string Prefix = "vxp1:";
    public const string LockedName = "Locked address (encrypted for another Windows account or PC)";
    public const string Help = "This address was encrypted for another Windows account or PC. Use that account, or add the address again.";

    private static readonly Regex Scheme = new(@"^\s*[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase);

    public static bool IsLocked(string? value) => value != null && value.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Any address with a scheme, except file://. Local paths are never touched.</summary>
    public static bool IsSensitive(string? value) =>
        value != null && Scheme.IsMatch(value) && !value.TrimStart().StartsWith("file:", StringComparison.OrdinalIgnoreCase);
}
