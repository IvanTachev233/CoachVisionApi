using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CoachVision.Api.Webhooks;

/// <summary>The contract's <c>Vision-Signature</c> header: the time of signing and one <c>v1=</c> per secret.</summary>
public static class WebhookSignature
{
    /// <summary>
    /// Signs "&lt;t&gt;.&lt;body&gt;" with each secret. The HMAC's key is the UTF-8 bytes of the whole
    /// secret as the tenant was given it, <c>whsec_</c> included.
    /// </summary>
    public static string Header(long unixSeconds, string body, params IEnumerable<string> secrets)
    {
        var time = unixSeconds.ToString(CultureInfo.InvariantCulture);
        var signed = Encoding.UTF8.GetBytes($"{time}.{body}");
        var signatures = secrets.Select(secret => ",v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed)));
        return $"t={time}{string.Concat(signatures)}";
    }
}
