using System.Security.Cryptography;
using System.Text;

namespace TeleDisco.Core.Mount;

/// <summary>
/// Implementa obscurecimento AES-256-CTR + base64url (sem padding) 100% compatível com `rclone obscure`
/// (fs/config/obscure/obscure.go). Usado apenas em memória para alimentar RCLONE_WEBDAV_PASS via Environment.
/// </summary>
public static class RcloneObscure
{
    // Chave pública padrão documentada no código-fonte oficial do rclone
    private static readonly byte[] RcloneCryptKey =
    [
        0x9c, 0x93, 0x5b, 0x48, 0x73, 0x0a, 0x55, 0x4d,
        0x6b, 0xfd, 0x7c, 0x63, 0xc8, 0x86, 0xa9, 0x2b,
        0xd3, 0x90, 0x19, 0x8e, 0xb8, 0x12, 0x8a, 0xfb,
        0xf4, 0xde, 0x16, 0x2b, 0x8b, 0x95, 0xf6, 0x38
    ];

    private const int BlockSize = 16;

    public static string Obscure(string plainText)
    {
        ArgumentNullException.ThrowIfNull(plainText);

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var output = new byte[BlockSize + plainBytes.Length];

        // Primeiros 16 bytes: IV aleatório
        RandomNumberGenerator.Fill(output.AsSpan(0, BlockSize));

        // Cifra com AES-256-CTR
        AesCtrTransform(
            key: RcloneCryptKey,
            iv: output.AsSpan(0, BlockSize),
            input: plainBytes,
            output: output.AsSpan(BlockSize));

        return ToBase64UrlNoPadding(output);
    }

    public static string Reveal(string obscuredText)
    {
        if (string.IsNullOrWhiteSpace(obscuredText))
        {
            throw new ArgumentException("Texto obscurecido não pode ser vazio.", nameof(obscuredText));
        }

        var raw = FromBase64UrlNoPadding(obscuredText);
        if (raw.Length < BlockSize)
        {
            throw new FormatException("Payload obscurecido inválido (menor que o tamanho do IV).");
        }

        var iv = raw.AsSpan(0, BlockSize);
        var cipherText = raw.AsSpan(BlockSize);
        var plainBytes = new byte[cipherText.Length];

        AesCtrTransform(RcloneCryptKey, iv, cipherText, plainBytes);
        return Encoding.UTF8.GetString(plainBytes);
    }

    private static void AesCtrTransform(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> iv,
        ReadOnlySpan<byte> input,
        Span<byte> output)
    {
        using var aes = Aes.Create();
        aes.Key = key.ToArray();

        Span<byte> counter = stackalloc byte[BlockSize];
        iv.CopyTo(counter);

        Span<byte> keystream = stackalloc byte[BlockSize];
        var offset = 0;

        while (offset < input.Length)
        {
            aes.EncryptEcb(counter, keystream, PaddingMode.None);

            var chunkLen = Math.Min(BlockSize, input.Length - offset);
            for (var i = 0; i < chunkLen; i++)
            {
                output[offset + i] = (byte)(input[offset + i] ^ keystream[i]);
            }

            IncrementBigEndianCounter(counter);
            offset += chunkLen;
        }
    }

    private static void IncrementBigEndianCounter(Span<byte> counter)
    {
        for (var i = counter.Length - 1; i >= 0; i--)
        {
            counter[i]++;
            if (counter[i] != 0)
            {
                break;
            }
        }
    }

    private static string ToBase64UrlNoPadding(byte[] data)
    {
        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static byte[] FromBase64UrlNoPadding(string input)
    {
        var base64 = input.Replace('-', '+').Replace('_', '/');
        var mod = base64.Length % 4;
        if (mod == 2) base64 += "==";
        else if (mod == 3) base64 += "=";
        else if (mod == 1) throw new FormatException("Comprimento Base64URL inválido.");

        return Convert.FromBase64String(base64);
    }
}
