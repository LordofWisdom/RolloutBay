using System.Text.RegularExpressions;

namespace RolloutBay.Infrastructure.Diagnostics;

/// <summary>
/// Masks sensitive credentials, tokens, passwords, and secrets before
/// log entries or reports are persisted to disk.
/// </summary>
public static partial class SecretRedactor
{
    private const string RedactedPlaceholder = "[REDACTED]";

    // The class [iİı] is needed because invariant matching does not treat the Turkish letters as one.
    private const string SecretName = "(password|passwd|pwd|passphrase|parola|[şs][iİı]fre|secret|token|apikey|api_key|access_key)";
    private const string Value = @"(""(?:\\.|[^""\\])*""?|'[^']*'?|[^\s;,""']+)";

    [GeneratedRegex("(?i)" + SecretName + @"\s*([=:])\s*" + Value, RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();

    // Also JSON inside a JSON string, where every quote has a backslash before it.
    [GeneratedRegex("(?i)" + SecretName + @"(\\*[""'])\s*:\s*(?:(\\*[""']).*?(?:(?<!\\)\3|$)|[^\s,}\]""'\\]+)", RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretRegex();

    [GeneratedRegex(@"(?i)(?<=^|\s)((?:/|--?)" + SecretName + @"\s+)" + Value, RegexOptions.CultureInvariant)]
    private static partial Regex SwitchSecretRegex();

    [GeneratedRegex(@"(?i)(Authorization\s*:\s*(?:Bearer|Basic)\s+)([^\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeaderRegex();

    [GeneratedRegex(@"(?i)(https?://[^/\s:@]+:)([^/\s@]+)(@)", RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentialsRegex();

    [GeneratedRegex(@"\bRBK-[0-9A-Za-z]{4}(?:-[0-9A-Za-z]{4}){4,8}\b", RegexOptions.CultureInvariant)]
    private static partial Regex RecoveryKeyRegex();

    public static string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var result = AuthorizationHeaderRegex().Replace(input, $"$1{RedactedPlaceholder}");
        result = UrlCredentialsRegex().Replace(result, $"$1{RedactedPlaceholder}$3");
        result = JsonSecretRegex().Replace(result, $"$1$2:$2{RedactedPlaceholder}$2");
        result = SwitchSecretRegex().Replace(result, $"$1{RedactedPlaceholder}");
        result = KeyValueSecretRegex().Replace(result, $"$1$2{RedactedPlaceholder}");
        result = RecoveryKeyRegex().Replace(result, "[REDACTED-RECOVERY-KEY]");
        return result;
    }
}
