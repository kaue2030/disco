// ============================================================
// LogSanitizer — porte de TeleDisco.Core/Config/LogSanitizer.cs
// Mascara Basic/Bearer, tg://login, segredos chave=valor, hashes hex32,
// e-mails e telefones antes de gravar no Registro.
// ============================================================

export function sanitizeLog(input) {
  if (!input) return '';
  let result = String(input);

  // 1. Authorization headers (Basic / Bearer)
  result = result.replace(/\b(Basic|Bearer)\s+[A-Za-z0-9+/=._-]+/gi, '$1 [REDACTED]');

  // 2. Telegram QR login URL token
  result = result.replace(/tg:\/\/login\?token=[A-Za-z0-9_\-=+/]+/gi, 'tg://login?token=[REDACTED]');

  // 3. Key-value secrets (api_hash, password, otp, code, token, ...)
  result = result.replace(
    /\b(api_hash|password|passwd|pass|otp|verification_code|phone_code|code|secret|token|rclone_webdav_pass|authorization)\s*[:=]\s*(?:"[^"]*"|'[^']*'|[^\s,'"&;}]+)/gi,
    '$1=[REDACTED]',
  );

  // 4. Standalone 32-char hex strings (api_hash típico)
  result = result.replace(/\b[0-9a-f]{32}\b/gi, '[HASH_REDACTED]');

  // 5. E-mails (mascara a parte local)
  result = result.replace(/\b([A-Za-z0-9._%+-]+)@([A-Za-z0-9.-]+\.[A-Za-z]{2,})\b/g, (_m, local, domain) => {
    const prefix = local.length > 0 ? local[0] : '*';
    return `${prefix}***@${domain}`;
  });

  // 6. Telefones (+55 11 98765-4321, +5511987654321, ...)
  result = result.replace(
    /(?<!\w)(?:\+\d{1,3}[\s-]?)?(?:\(?\d{2,3}\)?[\s-]?)?\d{4,5}[\s-]?\d{4}(?!\w)/g,
    (match) => {
      const digits = match.replace(/\D/g, '');
      if (digits.length < 10 || digits.length > 15) return match;
      const hasPlus = match.trimStart().startsWith('+');
      const last4 = digits.slice(-4);
      const country = hasPlus && digits.length >= 12 ? `+${digits.slice(0, 2)}` : hasPlus ? '+' : '';
      return `${country}******${last4}`;
    },
  );

  return result;
}
