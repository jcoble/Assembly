using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.GitHub;

namespace Assembly.Infrastructure.GitHub;

/// <summary>Desktop-only GitHub OAuth and account routes. The socket writer owns each persisted transition.</summary>
public sealed class GitHubCalls : IFeature, IAsyncDisposable
{
    private readonly GitHubSettings _settings;
    private readonly GitHubOAuth _oauth;
    private readonly ConcurrentDictionary<string, IDisposable> _pending = new();
    private readonly Channel<bool> _cleanup = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Task _worker;

    public GitHubCalls(GitHubSettings settings, GitHubOAuth oauth)
    {
        _settings = settings;
        _oauth = oauth;
        _worker = CleanupAsync();
        _cleanup.Writer.TryWrite(true);
    }

    private async Task CleanupAsync()
    {
        await foreach (var _ in _cleanup.Reader.ReadAllAsync())
            await _settings.ReconcileAsync(CancellationToken.None);
    }

    public void Register(ICallRegistry calls)
    {
        var j = GitHubJson.Default;
        Topic(calls, "github-settings", j.GitHubSettingsView, _ => "connection", (_, _) => [_settings.Read()]);
        Read(calls, "github", "settings", j.GitHubEmpty, j.GitHubSettingsView, (_, _) => Task.FromResult(_settings.Read()));
        Write(calls, "github", "oauthBegin", j.GitHubEmpty, j.GitHubOAuthStart, async (_, call) =>
        {
            var start = await _oauth.BeginAsync(call.Cancellation);
            return _ => start;
        });
        Write(calls, "github", "oauthClaim", j.GitHubClaim, j.GitHubSettingsView, async (args, call) =>
        {
            var staged = await _oauth.StageClaimAsync(args.OperationId, args.State, args.ClaimCode, call.Cancellation);
            Hold(call.Connection, staged);
            return scope => Finish(scope, call.Connection, () => staged.Commit(scope));
        }, failed: (_, call) => Release(call.Connection));
        Write(calls, "github", "oauthCancel", j.GitHubOperation, j.GitHubEmpty, (args, _) =>
        {
            _oauth.Cancel(args.OperationId);
            return Task.FromResult<Func<IWriteScope, GitHubEmpty>>(_ => new());
        });
        Write(calls, "github", "signOut", j.GitHubEmpty, j.GitHubSettingsView, async (_, call) =>
        {
            Hold(call.Connection, await _settings.LeaseAsync(call.Cancellation));
            return scope => Finish(scope, call.Connection, () => _settings.Clear(scope));
        }, failed: (_, call) => Release(call.Connection));
        calls.Closed(Release);
    }

    private void Hold(string connection, IDisposable pending)
    {
        if (!_pending.TryAdd(connection, pending))
        {
            pending.Dispose();
            throw new GitHubException("github_busy");
        }
    }

    private T Finish<T>(IWriteScope scope, string connection, Func<T> commit)
    {
        var result = commit();
        scope.AfterCommit(() => Release(connection));
        return result;
    }

    private void Release(string connection)
    {
        if (_pending.TryRemove(connection, out var pending)) pending.Dispose();
        _cleanup.Writer.TryWrite(true);
    }

    public async ValueTask DisposeAsync()
    {
        await _oauth.DisposeAsync();
        foreach (var connection in _pending.Keys) Release(connection);
        _cleanup.Writer.TryComplete();
        await _worker;
    }

    private static void Owner(CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("GitHub is desktop-only", "forbidden");
    }

    private static void Read<TArgs, TResult>(ICallRegistry calls, string feature, string method, JsonTypeInfo<TArgs> args, JsonTypeInfo<TResult> result,
        Func<TArgs, CallContext, Task<TResult>> handler) => calls.Read(feature, method, args, result, async (value, call) =>
        {
            Owner(call);
            try { return await handler(value, call); }
            catch (GitHubException e) { throw new CallFailed(e.Code, e.Code); }
        });

    private static void Write<TArgs, TResult>(ICallRegistry calls, string feature, string method, JsonTypeInfo<TArgs> args, JsonTypeInfo<TResult> result,
        Func<TArgs, CallContext, Task<Func<IWriteScope, TResult>>> handler, Action<TArgs, CallContext>? failed = null) => calls.Write(feature, method, args, result, async (value, call) =>
        {
            Owner(call);
            try
            {
                var commit = await handler(value, call);
                return scope => { try { return commit(scope); } catch (GitHubException e) { throw new CallFailed(e.Code, e.Code); } };
            }
            catch (GitHubException e) { throw new CallFailed(e.Code, e.Code); }
        }, failed: failed);

    private static void Topic<T>(ICallRegistry calls, string topic, JsonTypeInfo<T> type, Func<T, string> key, Func<string?, CallContext, IReadOnlyList<T>> state) =>
        calls.Topic(topic, type, key, (value, call) => { Owner(call); return state(value, call); });
}
