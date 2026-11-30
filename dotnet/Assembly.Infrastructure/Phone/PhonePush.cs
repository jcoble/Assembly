using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Assembly.Application.Common.Database;
using Assembly.Engine.Contracts;
using Assembly.Engine.Hosting;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Http;

namespace Assembly.Infrastructure.Phone;

/// <summary>Sliding-window phone push quota (TSK-1557): at most 3 pushes in 30 minutes and 5 pushes in 60 minutes.</summary>
internal sealed class PhonePushQuota(TimeProvider time)
{
    public const int MaxPerHalfHour = 3;
    public const int MaxPerHour = 5;
    private static readonly long HalfHourMs = 30L * 60 * 1000;
    private static readonly long HourMs = 60L * 60 * 1000;

    private readonly Lock _gate = new();
    private readonly List<long> _sentMs = [];

    public bool TryTake() => TryTakeAt(time.GetUtcNow().ToUnixTimeMilliseconds());

    internal bool TryTakeAt(long nowMs)
    {
        lock (_gate)
        {
            _sentMs.RemoveAll(at => nowMs - at >= HourMs);
            if (_sentMs.Count >= MaxPerHour) return false;
            var recentHalfHour = 0;
            foreach (var at in _sentMs)
                if (nowMs - at < HalfHourMs) recentHalfHour++;
            if (recentHalfHour >= MaxPerHalfHour) return false;
            _sentMs.Add(nowMs);
            return true;
        }
    }
}

/// <summary>
/// Firebase Cloud Messaging HTTP v1 sender + background watcher for new inbox items and 30-minute unanswered
/// Build Board reminders. Fail-soft when credentials are absent; cancels cleanly on <see cref="DisposeAsync"/>.
/// </summary>
internal sealed class PhonePush : IAsyncDisposable
{
    private const string Scope = "https://www.googleapis.com/auth/firebase.messaging";
    private const string DefaultFcmBase = "https://fcm.googleapis.com";
    internal const long RemindAfterMs = 30L * 60 * 1000;

    private readonly ServiceAccount _account;
    private readonly RSA _rsa;
    private readonly string _fcmBase;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TimeProvider _time;
    private readonly TextWriter _log;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _cachedToken;
    private long _cachedUntilMs;

    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private IDisposable? _engineSub;
    private Task _worker = Task.CompletedTask;

    internal sealed record ServiceAccount(string ClientEmail, string PrivateKey, string ProjectId, string TokenUri);

    internal PhonePush(ServiceAccount account, RSA rsa, HttpClient http, bool ownsHttp, TimeProvider time, TextWriter log, string fcmBase = DefaultFcmBase)
    {
        _account = account;
        _rsa = rsa;
        _http = http;
        _ownsHttp = ownsHttp;
        _time = time;
        _log = log;
        _fcmBase = fcmBase.TrimEnd('/');
    }

    /// <summary>Loads a Firebase service account JSON file. Missing or invalid files log once and return null.</summary>
    public static PhonePush? TryCreateFromKeyFile(string? path, TimeProvider time, TextWriter log, HttpClient? http = null, string fcmBase = DefaultFcmBase)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            log.WriteLine("Phone push is off: ASSEMBLY_FCM_SERVICE_ACCOUNT is not set");
            return null;
        }
        try
        {
            var raw = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var email = JsonReply.String(root, "client_email");
            var key = JsonReply.String(root, "private_key");
            var project = JsonReply.String(root, "project_id");
            var tokenUri = JsonReply.String(root, "token_uri");
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(key) ||
                string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(tokenUri))
            {
                log.WriteLine($"Phone push is off: incomplete service account JSON at {path}");
                return null;
            }
            var rsa = RSA.Create();
            try
            {
                rsa.ImportFromPem(key);
            }
            catch
            {
                rsa.Dispose();
                throw;
            }
            var owns = http is null;
            var client = http ?? new HttpClient(new SocketsHttpHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(15) };
            return new PhonePush(new ServiceAccount(email, key, project, tokenUri), rsa, client, owns, time, log, fcmBase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or CryptographicException or ArgumentException)
        {
            log.WriteLine($"Phone push is off: could not use the service account at {path}: {error.Message}");
            return null;
        }
    }

    public void Start(IAppDatabase db, PhoneDevices devices, EngineRuntime engine, PhonePushQuota? quota = null)
    {
        quota ??= new PhonePushQuota(_time);
        var startedAt = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var seen = ReadInboxKeys(engine, CancellationToken.None);
        var reminded = new HashSet<(string Key, long AskedAt)>();

        _engineSub = engine.Publisher.Register(ev =>
        {
            if (ev.EntityKind is "needs_me" or "step" or "run") _wake.Writer.TryWrite(true);
        }, out _);

        _worker = RunLoopAsync(db, devices, engine, quota, startedAt, seen, reminded);
    }

    private async Task RunLoopAsync(IAppDatabase db, PhoneDevices devices, EngineRuntime engine,
        PhonePushQuota quota, long startedAt, HashSet<(string Id, long Version)> seen, HashSet<(string Key, long AskedAt)> reminded)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), _time);
        var inboxTask = RunInboxWatchAsync(devices, engine, quota, seen);
        var remindTask = RunReminderWatchAsync(db, devices, quota, startedAt, reminded, timer);
        try { await Task.WhenAll(inboxTask, remindTask); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task RunInboxWatchAsync(PhoneDevices devices, EngineRuntime engine, PhonePushQuota quota, HashSet<(string Id, long Version)> seen)
    {
        try
        {
            while (await _wake.Reader.WaitToReadAsync(_stop.Token))
            {
                while (_wake.Reader.TryRead(out _)) { }
                var items = ReadInboxItems(engine, _stop.Token);
                var machine = devices.Machine();
                var nextSeen = new HashSet<(string Id, long Version)>();
                foreach (var item in items)
                {
                    var key = (item.Id, item.Version);
                    nextSeen.Add(key);
                    if (!seen.Contains(key) && machine is not null && quota.TryTake())
                        await SendInboxPushAsync(devices, machine, item.Id, item.Kind, null, _stop.Token);
                }
                seen.Clear();
                foreach (var key in nextSeen) seen.Add(key);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task RunReminderWatchAsync(IAppDatabase db, PhoneDevices devices, PhonePushQuota quota,
        long startedAt, HashSet<(string Key, long AskedAt)> reminded, PeriodicTimer timer)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
                await RemindUnansweredAsync(db, devices, startedAt, reminded, quota, _stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    /// <summary>Sends a reminder once for each Build Board question posted after <paramref name="startedAtMs"/> and still unanswered after 30 minutes.</summary>
    internal async Task RemindUnansweredAsync(IAppDatabase db, PhoneDevices devices, long startedAtMs,
        HashSet<(string Key, long AskedAt)> reminded, PhonePushQuota quota, CancellationToken ct)
    {
        var machine = devices.Machine();
        if (machine is null) return;
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var cutoff = nowMs - RemindAfterMs;
        var unanswered = db.Query("""
            SELECT q.task_key, q.question_key, q.asked_at, t.title, t.creator_session_id
            FROM board_questions q
            JOIN board_tasks t ON t.machine_id=q.machine_id AND t.task_key=q.task_key
            WHERE q.machine_id='local' AND q.answer_json IS NULL
              AND q.asked_at >= $started AND q.asked_at <= $cutoff
              AND t.state NOT IN ('completed','failed','cancelled')
            ORDER BY q.asked_at ASC
            """, row => (TaskKey: row.Text(0), QuestionKey: row.Text(1), AskedAt: row.Long(2), Title: row.Text(3), SessionId: row.Text(4)),
            ct, new SqlArg("$started", startedAtMs), new("$cutoff", cutoff));

        foreach (var item in unanswered)
        {
            var identity = ($"{item.TaskKey}:{item.QuestionKey}", item.AskedAt);
            if (!reminded.Add(identity)) continue;
            if (!quota.TryTakeAt(nowMs)) continue;
            await SendInboxPushAsync(devices, machine, $"board:{item.TaskKey}:{item.QuestionKey}", "gate", item.TaskKey, ct);
        }
    }

    /// <summary>Sends one kind/task-only inbox push to every paired device with an FCM token (never includes tokens or agent text).</summary>
    internal async Task SendInboxPushAsync(PhoneDevices devices, PhoneMachine machine, string itemId, string kind, string? taskKey, CancellationToken ct)
    {
        var tokens = devices.PushTokens();
        if (tokens.Count == 0) return;
        string accessToken;
        try { accessToken = await GetAccessTokenAsync(ct); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log.WriteLine($"Phone push could not get an access token: {error.Message}");
            return;
        }
        var url = $"{_fcmBase}/v1/projects/{_account.ProjectId}/messages:send";
        foreach (var token in tokens)
        {
            var payload = BuildInboxPayload(token, machine, itemId, kind, taskKey);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new ByteArrayContent(payload.ToArray()),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            try
            {
                using var response = await _http.SendAsync(request, ct);
                if (response.IsSuccessStatusCode) continue;
                var body = await response.Content.ReadAsStringAsync(ct);
                if (IsUnregistered(body)) devices.ClearPushToken(token);
                else _log.WriteLine($"Phone push failed: {(int)response.StatusCode} {body}");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log.WriteLine($"Phone push failed: {error.Message}");
            }
        }
    }

    /// <summary>Kind and taskKey only — never includes title, detail, session name, evidence, command, or agent text.</summary>
    internal static ReadOnlyMemory<byte> BuildInboxPayload(string token, PhoneMachine machine, string itemId, string kind, string? taskKey)
    {
        var label = kind switch
        {
            "gate" => "Approval needed",
            "round_limit" => "Round limit reached",
            "loop_stalled" => "Loop stalled",
            "invalid_review" => "Review report invalid",
            "timeout" => "Step out of time",
            "permission" => "Permission request",
            _ => "Step needs a restart",
        };
        var body = string.IsNullOrWhiteSpace(taskKey) ? label : $"{label} · {taskKey}";
        return JsonReply.Encode(json =>
        {
            json.WriteStartObject();
            json.WriteStartObject("message");
            json.WriteString("token", token);
            json.WriteStartObject("notification");
            json.WriteString("title", $"Assembly — {machine.Name}");
            json.WriteString("body", body);
            json.WriteEndObject();
            json.WriteStartObject("data");
            json.WriteString("machineId", machine.Id);
            json.WriteString("itemId", itemId);
            json.WriteEndObject();
            json.WriteStartObject("android");
            json.WriteStartObject("notification");
            json.WriteString("channel_id", "assembly_inbox");
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        });
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            if (_cachedToken is not null && nowMs < _cachedUntilMs) return _cachedToken;
            var issued = nowMs / 1000;
            var jwt = SignJwt(issued, issued + 3600);
            using var form = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"),
                new KeyValuePair<string, string>("assertion", jwt),
            ]);
            using var response = await _http.PostAsync(_account.TokenUri, form, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"the token endpoint answered {(int)response.StatusCode}");
            var text = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            var access = JsonReply.String(doc.RootElement, "access_token")
                ?? throw new InvalidOperationException("token endpoint returned no access_token");
            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) && exp.TryGetInt64(out var secs) ? secs : 3600;
            _cachedToken = access;
            _cachedUntilMs = nowMs + Math.Max(0, expiresIn - 60) * 1000;
            return access;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private string SignJwt(long issuedSec, long expiresSec)
    {
        var header = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8);
        var claims = Base64Url(JsonReply.Encode(json =>
        {
            json.WriteStartObject();
            json.WriteString("iss", _account.ClientEmail);
            json.WriteString("scope", Scope);
            json.WriteString("aud", _account.TokenUri);
            json.WriteNumber("iat", issuedSec);
            json.WriteNumber("exp", expiresSec);
            json.WriteEndObject();
        }).Span);
        var signingInput = $"{header}.{claims}";
        var sig = _rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{signingInput}.{Base64Url(sig)}";
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool IsUnregistered(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("error", out var err) || err.ValueKind != JsonValueKind.Object) return false;
            if (!err.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Array) return false;
            foreach (var detail in details.EnumerateArray())
                if (JsonReply.String(detail, "errorCode") == "UNREGISTERED") return true;
            return false;
        }
        catch (JsonException) { return false; }
    }

    private static IReadOnlyList<PhoneNeedsRoutes.Item> ReadInboxItems(EngineRuntime engine, CancellationToken ct) =>
        ((IEngineRuntime)engine).Read(scope => PhoneNeedsRoutes.Read(scope, engine.Machine)
            .Concat(PhoneStoppedSteps.Read(scope, engine.Machine)).ToArray(), ct);

    private static HashSet<(string Id, long Version)> ReadInboxKeys(EngineRuntime engine, CancellationToken ct) =>
        ReadInboxItems(engine, ct).Select(item => (item.Id, item.Version)).ToHashSet();

    public async ValueTask DisposeAsync()
    {
        _engineSub?.Dispose();
        await _stop.CancelAsync();
        try { await _worker; } catch (OperationCanceledException) { }
        _stop.Dispose();
        _tokenGate.Dispose();
        _rsa.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
