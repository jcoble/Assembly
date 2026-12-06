using System.Text.Json;
using System.Text.RegularExpressions;

namespace Assembly.Infrastructure.Agents.OpenAi;

/// <summary>
/// Persists OpenAI-compatible session transcripts and selected models atomically (<c>0600</c>) under
/// <c>&lt;home&gt;/openai-sessions/&lt;sessionId&gt;.json</c>. Validates session IDs strictly to prevent path traversal
/// and never stores API keys.
/// </summary>
internal sealed partial class OpenAiSessionStore
{
    private readonly string _directory;
    private readonly Lock _gate = new();

    internal OpenAiSessionStore(string home)
    {
        _directory = Path.Combine(home, "openai-sessions");
    }

    internal static bool IsValidSessionId(string? sessionId) =>
        !string.IsNullOrEmpty(sessionId) && SessionIdPattern().IsMatch(sessionId);

    internal OpenAiSessionRecord? Load(string sessionId, string expectedProviderId)
    {
        if (!IsValidSessionId(sessionId)) return null;
        var path = PathFor(sessionId);
        lock (_gate)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var bytes = File.ReadAllBytes(path);
                var record = JsonSerializer.Deserialize(bytes, OpenAiJson.Default.OpenAiSessionRecord);
                if (record is null || record.SessionId != sessionId || record.ProviderId != expectedProviderId || record.Messages is null)
                    return null;
                return record;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }
    }

    internal void Save(OpenAiSessionRecord record)
    {
        if (!IsValidSessionId(record.SessionId))
            throw new ArgumentException("Invalid OpenAI session id.", nameof(record));
        var path = PathFor(record.SessionId);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, OpenAiJson.Default.OpenAiSessionRecord);
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(temporary, options))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    internal void DeleteForProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        lock (_gate)
        {
            if (!Directory.Exists(_directory)) return;
            foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
            {
                try
                {
                    var bytes = File.ReadAllBytes(file);
                    var record = JsonSerializer.Deserialize(bytes, OpenAiJson.Default.OpenAiSessionRecord);
                    if (record?.ProviderId == providerId) File.Delete(file);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    // Skip unreadable or racing files without breaking provider removal.
                }
            }
        }
    }

    private string PathFor(string sessionId) => Path.Combine(_directory, $"{sessionId}.json");

    [GeneratedRegex(@"^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex SessionIdPattern();
}
