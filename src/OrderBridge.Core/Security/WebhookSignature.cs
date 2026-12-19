using System.Security.Cryptography;
using System.Text;

namespace OrderBridge.Core.Security;

/// <summary>
/// Shopify-style webhook signature: base64(HMAC-SHA256(secret, raw request body)),
/// sent in the X-Shop-Hmac-Sha256 header.
/// </summary>
public static class WebhookSignature
{
    public const string HeaderName = "X-Shop-Hmac-Sha256";
    private const int HashSize = 32;

    public static string Compute(ReadOnlySpan<byte> body, string secret) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    public static bool Verify(ReadOnlySpan<byte> body, string? headerValue, string? secret)
    {
        if (string.IsNullOrWhiteSpace(headerValue) || string.IsNullOrEmpty(secret))
            return false;

        Span<byte> provided = stackalloc byte[64];
        if (!Convert.TryFromBase64String(headerValue.Trim(), provided, out var written) || written != HashSize)
            return false;

        Span<byte> expected = stackalloc byte[HashSize];
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body, expected);

        // Constant-time comparison so response timing does not leak how many bytes matched.
        return CryptographicOperations.FixedTimeEquals(expected, provided[..written]);
    }
}
