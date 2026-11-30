using System.Security.Cryptography;
using System.Text;

namespace Assembly.Infrastructure.Phone;

/// <summary>The one active in-memory pairing code (12-char base32, 10-min TTL, single-use, 5-attempt lockout).</summary>
public sealed class PhonePairing(TimeProvider time)
{
    public const long LifetimeMs = 10 * 60 * 1000;
    public const int CodeLength = 12;
    public const int MaxWrongTries = 5;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private readonly Lock _gate = new();
    private ActiveCode? _current;

    public (string Code, long ExpiresAtMs) Issue()
    {
        var bytes = RandomNumberGenerator.GetBytes(CodeLength);
        var chars = new char[CodeLength];
        for (var i = 0; i < CodeLength; i++) chars[i] = Alphabet[bytes[i] & 31];
        var code = new string(chars);
        var expiresAt = time.GetUtcNow().ToUnixTimeMilliseconds() + LifetimeMs;
        lock (_gate) _current = new ActiveCode(code, expiresAt);
        return (code, expiresAt);
    }

    /// <summary>Consumes the active code if it matches in time. Five wrong guesses kill the code.</summary>
    public bool Redeem(string? supplied)
    {
        var normalized = Normalize(supplied);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (_current is null) return false;
            if (now >= _current.ExpiresAtMs)
            {
                _current = null;
                return false;
            }
            if (normalized.Length == _current.Code.Length &&
                CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(normalized), Encoding.ASCII.GetBytes(_current.Code)))
            {
                _current = null;
                return true;
            }
            _current.WrongTries++;
            if (_current.WrongTries >= MaxWrongTries) _current = null;
            return false;
        }
    }

    internal static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        var builder = new StringBuilder(code.Length);
        foreach (var ch in code)
            if (!char.IsWhiteSpace(ch) && ch != '-') builder.Append(char.ToUpperInvariant(ch));
        return builder.ToString();
    }

    private sealed class ActiveCode(string code, long expiresAtMs)
    {
        public string Code { get; } = code;
        public long ExpiresAtMs { get; } = expiresAtMs;
        public int WrongTries { get; set; }
    }
}
