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

    public GitHubFixture(string? brokerBaseUrl = null, TimeProvider? time = null)
    {
        var clock = time ?? TimeProvider.System;
        Directory.CreateDirectory(_root);
        Database = AppDatabase.Open(Path.Combine(_root, "test.db"), clock, Topics);
        Client = new HttpClient(Handler);
        Http = new GitHubHttpClient(Client);
        Settings = new GitHubSettings(Database, Secrets, Http);
        Http.Bind(Settings);
        OAuth = new GitHubOAuth(Client, Settings, clock, brokerBaseUrl);
    }

    public void Enqueue(string route, string body, int status = 200, string mediaType = "application/json") =>
        Handler.Queue.Enqueue((route, body, status, mediaType));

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
        public Queue<(string Route, string Body, int Status, string MediaType)> Queue { get; } = new();
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
            Requests.Add(new(request.Method.Method, request.RequestUri!.ToString(), request.RequestUri.PathAndQuery, body, headers));
            Assert.True(Queue.Count > 0, $"Unexpected HTTP request to {request.RequestUri.PathAndQuery}");
            var next = Queue.Dequeue();
            Assert.Equal(next.Route, request.RequestUri.PathAndQuery);
            return new HttpResponseMessage((HttpStatusCode)next.Status)
            {
                Content = new StringContent(next.Body, Encoding.UTF8, next.MediaType)
            };
        }
    }

    public sealed record RecordedRequest(string Method, string FullUri, string PathAndQuery, string Body, Dictionary<string, string> Headers);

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
