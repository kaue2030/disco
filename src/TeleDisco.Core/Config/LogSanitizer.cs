using System.Text.RegularExpressions;

namespace TeleDisco.Core.Config;

public static partial class LogSanitizer
{
    public static string Sanitize(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var result = input;

        // 1. Authorization headers (Basic / Bearer)
        result = AuthHeaderRegex().Replace(result, "$1 [REDACTED]");

        // 2. Telegram QR login URL token
        result = TgLoginTokenRegex().Replace(result, "tg://login?token=[REDACTED]");

        // 3. Key-value secrets (api_hash, password, pass, otp, verification_code, token, secret, RCLONE_WEBDAV_PASS)
        result = SecretKeyValueRegex().Replace(result, "$1=[REDACTED]");

        // 4. Standalone 32-char hex strings (typical Telegram api_hash)
        result = Hex32Regex().Replace(result, "[HASH_REDACTED]");

        // 5. Email addresses (mask local part)
        result = EmailRegex().Replace(result, match =>
        {
            var local = match.Groups[1].Value;
            var domain = match.Groups[2].Value;
            var prefix = local.Length > 0 ? local[0].ToString() : "*";
            return $"{prefix}***@{domain}";
        });

        // 6. Phone numbers (+55 11 98765-4321, +5511987654321, etc.)
        result = PhoneRegex().Replace(result, match =>
        {
            var digits = DigitsOnlyRegex().Replace(match.Value, "");
            if (digits.Length < 10 || digits.Length > 15)
            {
                return match.Value;
            }

            var hasPlus = match.Value.TrimStart().StartsWith('+');
            var last4 = digits[^4..];
            var country = hasPlus && digits.Length >= 12 ? $"+{digits[..2]}" : (hasPlus ? "+" : "");
            return $"{country}******{last4}";
        });

        return result;
    }

    public static string SanitizeException(Exception ex)
    {
        return Sanitize($"{ex.GetType().Name}: {ex.Message}");
    }

    [GeneratedRegex(@"(?i)(Basic|Bearer)\s+[A-Za-z0-9+/=._\-]+", RegexOptions.Compiled)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(@"(?i)tg://login\?token=[A-Za-z0-9_\-=+/]+", RegexOptions.Compiled)]
    private static partial Regex TgLoginTokenRegex();

    [GeneratedRegex(@"(?i)\b(api_hash|password|passwd|pass|otp|verification_code|phone_code|code|secret|token|rclone_webdav_pass|authorization)\s*[:=]\s*(?:""[^""]*""|'[^']*'|[^\s,'""&;\}]+)", RegexOptions.Compiled)]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"(?i)\b[0-9a-f]{32}\b", RegexOptions.Compiled)]
    private static partial Regex Hex32Regex();

    [GeneratedRegex(@"\b([A-Za-z0-9._%+\-]+)@([A-Za-z0-9.\-]+\.[A-Za-z]{2,})\b", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?<!\w)(?:\+\d{1,3}[\s\-]?)?(?:\(?\d{2,3}\)?[\s\-]?)?\d{4,5}[\s\-]?\d{4}(?!\w)", RegexOptions.Compiled)]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"\D", RegexOptions.Compiled)]
    private static partial Regex DigitsOnlyRegex();
}
