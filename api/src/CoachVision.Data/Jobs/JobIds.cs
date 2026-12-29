using System.Security.Cryptography;

namespace CoachVision.Data.Jobs;

/// <summary>
/// New ids of jobs ("job_") and webhook events ("evt_"): the prefix and a ULID, which is 48 bits of
/// Unix milliseconds and 80 random bits in Crockford's base 32, so ids sort by when they were made
/// and can't be guessed.
/// </summary>
public static class JobIds
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string New(DateTimeOffset now) => "job_" + Ulid(now);

    public static string NewEvent(DateTimeOffset now) => "evt_" + Ulid(now);

    private static string Ulid(DateTimeOffset now)
    {
        var bits = new UInt128(0, (ulong)now.ToUnixTimeMilliseconds()) << 80;
        Span<byte> random = stackalloc byte[10];
        RandomNumberGenerator.Fill(random);
        foreach (var (index, value) in random.ToArray().Index())
        {
            bits |= (UInt128)value << (8 * index);
        }

        return string.Create(26, bits, static (text, rest) =>
        {
            for (var i = text.Length - 1; i >= 0; i--)
            {
                text[i] = Alphabet[(int)(rest & 31)];
                rest >>= 5;
            }
        });
    }
}
