using System.Security.Cryptography;
using System.Text;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Common.Security;

namespace Assembly.Application.Features.GitHub;

/// <summary>Stores the GitHub OAuth token in OS Keychain/secret store and account metadata atomically in SQLite.</summary>
public sealed class GitHubSettings
{
    public const string Service = "Assembly GitHub";
    private readonly IAppDatabase _db;
    private readonly ISecretStore _secrets;
    private readonly IGitHubAccountHttp _http;
    private readonly SemaphoreSlim _lease = new(1);
    private readonly Lock _oauthStateLock = new();
    private string? _pendingAttemptId;
    private string? _oauthError;

    public GitHubSettings(IAppDatabase db, ISecretStore secrets, IGitHubAccountHttp http)
    {
        _db = db;
        _secrets = secrets;
        _http = http;
        db.Writer.Write("github.schema", s => s.Execute("""
            CREATE TABLE IF NOT EXISTS github_connection(
                singleton INTEGER PRIMARY KEY CHECK(singleton=1),
                login TEXT NOT NULL,
                secret_account TEXT,
                generation INTEGER NOT NULL,
                state TEXT NOT NULL,
                error TEXT
            );
            INSERT OR IGNORE INTO github_connection(singleton,login,secret_account,generation,state,error)
                VALUES(1,'',NULL,0,'unconfigured',NULL);
            CREATE TABLE IF NOT EXISTS github_secret_cleanup(account TEXT PRIMARY KEY);
            """));
    }

    public GitHubSettingsView Read()
    {
        var row = _db.QueryFirst(
            "SELECT login,secret_account,generation,state,error FROM github_connection WHERE singleton=1",
            r => (Login: r.Text(0), HasToken: !r.IsNull(1), Generation: r.Long(2), State: r.Text(3), Error: r.IsNull(4) ? null : r.Text(4)),
            default);
        return BuildView(row.Login, row.HasToken, row.Generation, row.State, row.Error);
    }

    public GitHubSettingsView Commit(Change change) => _db.Writer.Write("github.oauthCommit", change.Commit);

    public GitHubSettingsView PublishOAuthState(string? pendingAttemptId, string? oauthError) =>
        _db.Writer.Write("github.oauthState", s =>
        {
            lock (_oauthStateLock)
            {
                _pendingAttemptId = pendingAttemptId;
                _oauthError = oauthError;
            }
            return Publish(s);
        });

    public async Task<Change> StageAsync(string? token, CancellationToken ct)
    {
        await _lease.WaitAsync(ct);
        var account = "oauth-token/" + Guid.NewGuid().ToString("D");
        byte[]? bytes = null;
        try
        {
            if (string.IsNullOrEmpty(token)) throw new GitHubException("missing_token");
            bytes = Encoding.UTF8.GetBytes(token);
            if (bytes.Length == 0 || bytes.Length > 65536 || bytes.Any(b => b is < 0x21 or > 0x7e))
                throw new GitHubException("invalid_token");
            _db.Writer.Write("github.stageSecret", s => s.Execute(
                "INSERT INTO github_secret_cleanup(account) VALUES($a)",
                new SqlArg("$a", account)));
            try
            {
                await _secrets.PutAsync(Service, account, bytes, ct);
                var read = await _secrets.GetAsync(Service, account, ct);
                try
                {
                    if (read is null || !CryptographicOperations.FixedTimeEquals(bytes, read))
                        throw new GitHubException("keychain_verification_failed");
                }
                finally { if (read is not null) CryptographicOperations.ZeroMemory(read); }
            }
            catch (Exception error) when (error is not OperationCanceledException and not GitHubException)
            {
                throw new GitHubException("keychain_unavailable");
            }
            var login = await _http.ReadLoginAsync(bytes, ct);
            ct.ThrowIfCancellationRequested();
            return new Change(this, login, account, Read().Generation);
        }
        catch
        {
            try { await _secrets.DeleteAsync(Service, account, CancellationToken.None); }
            catch { /* No active pointer was changed. */ }
            _lease.Release();
            throw;
        }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    public async Task<IDisposable> LeaseAsync(CancellationToken ct)
    {
        await _lease.WaitAsync(ct);
        return new Lease(_lease);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;
        public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release(); }
    }

    public async Task<GitHubSettingsView> ClearAsync(CancellationToken ct)
    {
        await _lease.WaitAsync(ct);
        try { _db.Writer.Write("github.signOut", Clear); }
        finally { _lease.Release(); }
        await ReconcileAsync(ct);
        return Read();
    }

    public GitHubSettingsView Clear(IWriteScope scope)
    {
        EnqueueOld(scope);
        scope.Execute(
            "UPDATE github_connection SET login='',secret_account=NULL,generation=generation+1,state='clearing',error=NULL WHERE singleton=1");
        lock (_oauthStateLock)
        {
            _pendingAttemptId = null;
            _oauthError = null;
        }
        return Publish(scope);
    }

    public void MarkUnauthorized(long generation)
    {
        _db.Writer.Write("github.unauthorized", s =>
        {
            var changed = s.Execute(
                "UPDATE github_connection SET state='unauthorized',error=$e WHERE singleton=1 AND generation=$g AND secret_account IS NOT NULL",
                new SqlArg("$e", GitHubApiErrors.NotSignedIn),
                new SqlArg("$g", generation));
            return changed != 0 ? Publish(s) : null;
        });
    }

    private static void EnqueueOld(IWriteScope s) => s.Execute(
        "INSERT OR IGNORE INTO github_secret_cleanup(account) SELECT secret_account FROM github_connection WHERE singleton=1 AND secret_account IS NOT NULL");

    private GitHubSettingsView Publish(IWriteScope s)
    {
        var row = s.QueryFirst(
            "SELECT login,secret_account,generation,state,error FROM github_connection WHERE singleton=1",
            r => (Login: r.Text(0), HasToken: !r.IsNull(1), Generation: r.Long(2), State: r.Text(3), Error: r.IsNull(4) ? null : r.Text(4)));
        var view = BuildView(row.Login, row.HasToken, row.Generation, row.State, row.Error);
        s.Publish("github-settings", null, view, GitHubJson.Default.GitHubSettingsView);
        return view;
    }

    private GitHubSettingsView BuildView(string login, bool hasToken, long generation, string state, string? dbError)
    {
        string? pending;
        string? oauthError;
        lock (_oauthStateLock)
        {
            pending = _pendingAttemptId;
            oauthError = _oauthError;
        }
        return new GitHubSettingsView(login, hasToken, generation, state, oauthError ?? dbError, pending);
    }

    public async Task ReconcileAsync(CancellationToken ct)
    {
        await _lease.WaitAsync(ct);
        try
        {
            foreach (var account in _db.Query("SELECT account FROM github_secret_cleanup ORDER BY account", r => r.Text(0), ct))
            {
                try { await _secrets.DeleteAsync(Service, account, ct); }
                catch (Exception error) when (error is not OperationCanceledException) { return; }
                _db.Writer.Write("github.secretCleanup", s => s.Execute(
                    "DELETE FROM github_secret_cleanup WHERE account=$a",
                    new SqlArg("$a", account)));
            }
            _db.Writer.Write("github.cleanupComplete", s =>
            {
                var changed = s.Execute(
                    "UPDATE github_connection SET state='unconfigured',error=NULL WHERE state='clearing' AND NOT EXISTS(SELECT 1 FROM github_secret_cleanup)");
                return changed != 0 ? Publish(s) : null;
            });
        }
        finally { _lease.Release(); }
    }

    public async Task<byte[]> TokenAsync(long generation, CancellationToken ct)
    {
        var current = Read();
        if (current.Generation != generation) throw new GitHubException("github_connection_changed");
        if (!current.HasToken || current.State != "connected") throw new GitHubException(GitHubApiErrors.NotSignedIn);
        var account = _db.QueryFirst(
            "SELECT secret_account FROM github_connection WHERE singleton=1",
            r => r.IsNull(0) ? null : r.Text(0),
            ct);
        if (account is null) throw new GitHubException(GitHubApiErrors.NotSignedIn);
        byte[]? token;
        try { token = await _secrets.GetAsync(Service, account, ct); }
        catch (Exception error) when (error is not OperationCanceledException) { throw new GitHubException("keychain_unavailable"); }
        if (token is null || token.Length == 0) throw new GitHubException(GitHubApiErrors.NotSignedIn);
        try { Check(generation); return token; }
        catch { CryptographicOperations.ZeroMemory(token); throw; }
    }

    public void Check(long generation)
    {
        if (Read().Generation != generation) throw new GitHubException("github_connection_changed");
    }

    public sealed class Change(GitHubSettings owner, string login, string account, long generation) : IDisposable
    {
        private bool _disposed;
        public GitHubSettingsView Commit(IWriteScope s)
        {
            var current = s.QueryFirst("SELECT generation FROM github_connection WHERE singleton=1", r => r.Long(0));
            if (current != generation) throw new GitHubException("github_connection_changed");
            EnqueueOld(s);
            s.Execute(
                "UPDATE github_connection SET login=$l,secret_account=$a,generation=generation+1,state='connected',error=NULL WHERE singleton=1",
                new SqlArg("$l", login),
                new SqlArg("$a", account));
            s.Execute("DELETE FROM github_secret_cleanup WHERE account=$a", new SqlArg("$a", account));
            lock (owner._oauthStateLock)
            {
                owner._pendingAttemptId = null;
                owner._oauthError = null;
            }
            return owner.Publish(s);
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._lease.Release();
        }
    }
}
