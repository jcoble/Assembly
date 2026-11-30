using System.Globalization;
using System.Net;

namespace Assembly.Infrastructure.Phone;

/// <summary>Optional phone listener configuration from process env with fallback to <c>~/.config/assembly/phone.env</c>.</summary>
public sealed record PhoneConfig(string? Bind, string? PublicUrl, string? FcmServiceAccountPath)
{
    public const string NotSetUpError =
        "Phone access is not set up on this machine: set ASSEMBLY_PHONE_URL in ~/.config/assembly/phone.env";

    public static string DefaultEnvPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "assembly", "phone.env");

    public static PhoneConfig Load(string? envFilePath = null)
    {
        var fileValues = ReadEnvFile(envFilePath ?? DefaultEnvPath);
        string? Pick(string key)
        {
            var fromEnv = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv.Trim();
            return fileValues.TryGetValue(key, out var fromFile) && !string.IsNullOrWhiteSpace(fromFile)
                ? fromFile.Trim()
                : null;
        }
        return new PhoneConfig(
            Pick("ASSEMBLY_PHONE_BIND"),
            Pick("ASSEMBLY_PHONE_URL")?.TrimEnd('/'),
            Pick("ASSEMBLY_FCM_SERVICE_ACCOUNT"));
    }

    internal static Dictionary<string, string> ReadEnvFile(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return values;
        try
        {
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                    value = value[1..^1];
                if (key.Length > 0) values[key] = value;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Missing or unreadable optional phone.env leaves phone listener off.
        }
        return values;
    }

    /// <summary>Parses a bind address such as <c>127.0.0.1:8778</c>, <c>[::1]:8778</c>, or <c>http://127.0.0.1:8778</c>.</summary>
    public static bool TryParseBind(string? bind, out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (string.IsNullOrWhiteSpace(bind)) return false;
        var text = bind.Trim();
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = text[7..].TrimEnd('/');
        else if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;

        if (IPEndPoint.TryParse(text, out var parsed) && parsed.Port is >= 0 and <= 65535)
        {
            endpoint = parsed;
            return true;
        }
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 0 or > 65535)
            return false;
        var host = text[..colon].Trim();
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            endpoint = new IPEndPoint(IPAddress.Loopback, port);
            return true;
        }
        return false;
    }
}
