using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Security;
using Assembly.Application.Features.GitHub;
using Assembly.Infrastructure.GitHub;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Topics;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Features.GitHub;

public sealed class GitHubFixture : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "github-test-" + Guid.NewGuid());
    public Topics Topics { get; } = new();
    public AppDatabase Database { get; }
    public FakeSecrets Secrets { get; } = new();
    public FakeHttp Handler { get; } = new();
    public HttpClient Client { get; }
    public GitHubHttpClient Http { get; }
    public GitHubSettings Settings { get; }
    public GitHubOAuth OAuth { get; }
    public CallPeer? Peer { get; set; } = new OwnerPeer();
    private GitHubCalls? _calls;
    private CaptureRegistry? _registry;

    public GitHubFixture(string? baseUrl = null, TimeProvider? time = null)
    {
        var clock = time ?? TimeProvider.System;
        Directory.CreateDirectory(_root);
        Database = AppDatabase.Open(Path.Combine(_root, "test.db"), clock, Topics);
        Client = new HttpClient(Handler);
        Http = new GitHubHttpClient(Client);
        Settings = new GitHubSettings(Database, Secrets, Http);
        Http.Bind(Settings);
        OAuth = new GitHubOAuth(Client, Settings, clock, baseUrl);
    }

    public void Enqueue(string route, string body, int status = 200, string mediaType = "application/json") =>
        Handler.Enqueue(route, (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        }));

    public void EnqueueHandler(string route, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
        Handler.Enqueue(route, responder);

    public async Task<string?> ActiveSecretText()
    {
        var account = Database.QueryFirst("SELECT secret_account FROM github_connection WHERE singleton=1",
            r => r.IsNull(0) ? null : r.Text(0), default);
        if (account is null) return null;
        var bytes = await Secrets.GetAsync(GitHubSettings.Service, account, default);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public async Task<GitHubSettingsView> SignInAsync(string token = "gho_test_token_12345", string login = "octocat")
    {
        var staged = await Settings.StageAsync(token, default);
        try { return Settings.Commit(staged); }
        finally { staged.Dispose(); await Settings.ReconcileAsync(default); }
    }

    public Task<JsonElement> RequestAsync(string method, object args)
    {
        if (_calls is null)
        {
            _calls = new GitHubCalls(Settings, OAuth);
            _registry = new CaptureRegistry(Database);
            _calls.Register(_registry);
        }
        return _registry!.Handlers[method](JsonSerializer.SerializeToElement(args), new(default, "test-connection", Peer: Peer));
    }

    public async ValueTask DisposeAsync()
    {
        if (_calls is not null) await _calls.DisposeAsync();
        await OAuth.DisposeAsync();
        Client.Dispose();
        Database.Dispose();
        Directory.Delete(_root, true);
    }

    public sealed class FakeSecrets : ISecretStore
    {
        public Dictionary<string, byte[]> Items { get; } = [];
        public bool Unavailable { get; set; }
        public bool FailDelete { get; set; }

        public Task<byte[]?> GetAsync(string service, string account, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Unavailable) throw new InvalidOperationException("keychain unavailable");
            return Task.FromResult(Items.TryGetValue(account, out var bytes) ? bytes.ToArray() : null);
        }

        public Task PutAsync(string service, string account, ReadOnlyMemory<byte> value, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Unavailable) throw new InvalidOperationException("keychain unavailable");
            Items[account] = value.ToArray();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string account, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Unavailable || FailDelete) throw new InvalidOperationException("keychain unavailable");
            Items.Remove(account);
            return Task.CompletedTask;
        }
    }

    public sealed class FakeHttp : HttpMessageHandler
    {
        private readonly Lock _lock = new();
        private Queue<(string Route, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Responder)> Queue { get; } = new();
        private readonly List<(int TargetCount, TaskCompletionSource Signal)> _waiters = [];
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
            (string Route, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Responder) next;
            List<TaskCompletionSource>? ready = null;
            lock (_lock)
            {
                Requests.Add(new(request.Method.Method, request.RequestUri!.ToString(), request.RequestUri.PathAndQuery, body, headers));
                Assert.True(Queue.Count > 0, $"Unexpected HTTP request to {request.RequestUri.PathAndQuery}");
                next = Queue.Dequeue();
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (Requests.Count >= _waiters[i].TargetCount)
                    {
                        ready ??= [];
                        ready.Add(_waiters[i].Signal);
                        _waiters.RemoveAt(i);
                    }
                }
            }
            if (ready is not null)
            {
                foreach (var signal in ready) signal.TrySetResult();
            }
            Assert.Equal(next.Route, request.RequestUri.PathAndQuery);
            return await next.Responder(request, ct);
        }

        public void Enqueue(string route, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            lock (_lock) Queue.Enqueue((route, responder));
        }

        public Task WaitForRequestCountAsync(int count, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (Requests.Count >= count) return Task.CompletedTask;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, tcs));
                return tcs.Task.WaitAsync(ct);
            }
        }

        public int RequestCount
        {
            get { lock (_lock) return Requests.Count; }
        }
    }

    public sealed record RecordedRequest(string Method, string FullUri, string PathAndQuery, string Body, Dictionary<string, string> Headers);

    public sealed class PollingClock : FakeTimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<TimeSpan> _createdDelays = [];
        private readonly List<(int TargetCount, TaskCompletionSource Signal)> _waiters = [];

        public IReadOnlyList<TimeSpan> CreatedDelays
        {
            get { lock (_lock) return [.. _createdDelays]; }
        }

        public Task WaitForTimerCountAsync(int count, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (_createdDelays.Count >= count) return Task.CompletedTask;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, tcs));
                return tcs.Task.WaitAsync(ct);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            List<TaskCompletionSource>? ready = null;
            lock (_lock)
            {
                _createdDelays.Add(dueTime);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_createdDelays.Count >= _waiters[i].TargetCount)
                    {
                        ready ??= [];
                        ready.Add(_waiters[i].Signal);
                        _waiters.RemoveAt(i);
                    }
                }
            }
            if (ready is not null)
            {
                foreach (var signal in ready) signal.TrySetResult();
            }
            return timer;
        }
    }

    private sealed class CaptureRegistry(IAppDatabase db) : ICallRegistry
    {
        public Dictionary<string, Func<JsonElement, CallContext, Task<JsonElement>>> Handlers { get; } = [];
        public void Read<TArgs, TResult>(string feature, string method, JsonTypeInfo<TArgs> args, JsonTypeInfo<TResult> result, Func<TArgs, CallContext, Task<TResult>> handler, bool bulk = false) =>
            Handlers[method] = async (value, call) => JsonSerializer.SerializeToElement(await handler(value.Deserialize(args)!, call), result);
        public void Write<TArgs, TResult>(string feature, string method, JsonTypeInfo<TArgs> args, JsonTypeInfo<TResult> result, Func<TArgs, CallContext, Task<Func<IWriteScope, TResult>>> handler, Func<TArgs, string?>? order = null, Action<TArgs, CallContext>? failed = null, bool bulk = false) =>
            Handlers[method] = async (value, call) =>
            {
                var input = value.Deserialize(args)!;
                try { return JsonSerializer.SerializeToElement(db.Writer.Write(feature + "/" + method, await handler(input, call)), result); }
                catch { failed?.Invoke(input, call); throw; }
            };
        public void Topic<T>(string topic, JsonTypeInfo<T> item, Func<T, string> key, Func<string?, CallContext, IReadOnlyList<T>> state, bool terminal = false) { }
        public void Closed(Action<string> closed) { }
        public void Save<T>(string feature, JsonTypeInfo<T> item, Action<string, T, IWriteScope> save) => throw new NotSupportedException();
        public void Rows(string topic, Func<string, long?, CallContext, (long Seq, IReadOnlyList<string> Rows)> state, Action<string, CallContext>? opened = null) => throw new NotSupportedException();
    }
}
