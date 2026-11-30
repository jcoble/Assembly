using System.Security.Cryptography;
using System.Text;
using Assembly.Application.Common.Git;
using Assembly.Application.Features.Chat.SourceControl;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Engine.Checkouts;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Http;
using Microsoft.AspNetCore.Http;
using CallFailed = Assembly.Application.Common.Calls.CallFailed;

namespace Assembly.Infrastructure.Phone;

/// <summary>Files (3) and Git (8) phone HTTP endpoints scoped strictly to local sessions on this host.</summary>
internal sealed class PhoneFilesGitHandlers(
    PhoneReadHandlers reads,
    IGit git,
    CheckoutWrites checkoutWrites,
    PullRequestReader pullRequests,
    SessionBranches? branches = null)
{
    private const string NoFile = "No such file or folder in this session";
    private const int MaxFolderEntries = 2000;
    internal const int MaxFileBytes = 1024 * 1024;
    internal const int MaxSaveBodyBytes = 6 * MaxFileBytes + PhonePairRoutes.MaxBodyBytes;
    private const int MaxDiffBytes = 256 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly Lock _fileLocksGate = new();
    private readonly Dictionary<string, RefCountedLock> _fileLocks =
        new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    internal Func<CancellationToken, Task>? BeforeSaveMoveForTest { get; set; }

    public async Task ListFilesAsync(HttpContext context)
    {
        var dir = context.Request.Query.TryGetValue("dir", out var rawDir) ? rawDir.ToString() : "";
        var resolved = ResolveSessionPath(context, dir, out var errorStatus, out var errorMessage);
        if (resolved is null) { await JsonReply.ErrorAsync(context, errorStatus, errorMessage); return; }
        var (_, target) = resolved.Value;
        if (!Directory.Exists(target))
        {
            await JsonReply.ErrorAsync(context, File.Exists(target) ? StatusCodes.Status400BadRequest : StatusCodes.Status404NotFound,
                File.Exists(target) ? "Not a folder" : NoFile);
            return;
        }
        var entries = new List<(string Name, bool IsDir, long Size)>();
        foreach (var info in new DirectoryInfo(target).EnumerateFileSystemInfos())
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            if (info.Name == ".git" || info.LinkTarget is not null) continue;
            if (info is DirectoryInfo) entries.Add((info.Name, true, 0));
            else if (info is FileInfo file) entries.Add((info.Name, false, file.Length));
        }
        entries.Sort((a, b) =>
        {
            if (a.IsDir != b.IsDir) return a.IsDir ? -1 : 1;
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Name, b.Name);
        });
        var truncated = entries.Count > MaxFolderEntries;
        if (truncated) entries.RemoveRange(MaxFolderEntries, entries.Count - MaxFolderEntries);
        await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteString("dir", dir);
            json.WriteStartArray("entries");
            foreach (var entry in entries)
            {
                json.WriteStartObject();
                json.WriteString("name", entry.Name);
                json.WriteString("kind", entry.IsDir ? "dir" : "file");
                if (!entry.IsDir) json.WriteNumber("size", entry.Size);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteBoolean("truncated", truncated);
            json.WriteEndObject();
        });
    }

    public async Task ReadFileAsync(HttpContext context)
    {
        var relative = context.Request.Query.TryGetValue("path", out var rawPath) ? rawPath.ToString() : "";
        var resolved = ResolveSessionPath(context, relative, out var errorStatus, out var errorMessage);
        if (resolved is null) { await JsonReply.ErrorAsync(context, errorStatus, errorMessage); return; }
        var (_, target) = resolved.Value;
        if (Directory.Exists(target)) { await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "Not a file"); return; }
        var info = new FileInfo(target);
        if (!info.Exists) { await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoFile); return; }
        if (info.Length > MaxFileBytes)
        {
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartObject();
                json.WriteString("path", relative);
                json.WriteNumber("size", info.Length);
                json.WriteBoolean("tooLarge", true);
                json.WriteEndObject();
            });
            return;
        }
        var bytes = await File.ReadAllBytesAsync(target, context.RequestAborted);
        if (bytes.Length > MaxFileBytes)
        {
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartObject();
                json.WriteString("path", relative);
                json.WriteNumber("size", bytes.Length);
                json.WriteBoolean("tooLarge", true);
                json.WriteEndObject();
            });
            return;
        }
        string? text = null;
        try { text = StrictUtf8.GetString(bytes); } catch (DecoderFallbackException) { text = null; }
        if (text is null)
        {
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartObject();
                json.WriteString("path", relative);
                json.WriteNumber("size", bytes.Length);
                json.WriteBoolean("binary", true);
                json.WriteEndObject();
            });
            return;
        }
        var version = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteString("path", relative);
            json.WriteString("text", text);
            json.WriteNumber("size", bytes.Length);
            json.WriteString("version", version);
            json.WriteEndObject();
        });
    }

    public async Task SaveFileAsync(HttpContext context)
    {
        var (body, tooLarge) = await PhonePairRoutes.ReadBoundedJsonAsync(context, MaxSaveBodyBytes);
        if (tooLarge) { await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The phone saves files up to 1 MB"); return; }
        if (body is null) { await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The request body is not valid"); return; }
        var relative = JsonReply.String(body.Value, "path");
        var text = JsonReply.String(body.Value, "text");
        var version = JsonReply.String(body.Value, "version");
        if (relative is null || text is null || version is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The request body is not valid");
            return;
        }
        var newBytes = Encoding.UTF8.GetBytes(text);
        if (newBytes.Length > MaxFileBytes)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The phone saves files up to 1 MB");
            return;
        }
        var resolved = ResolveSessionPath(context, relative, out var errorStatus, out var errorMessage);
        if (resolved is null) { await JsonReply.ErrorAsync(context, errorStatus, errorMessage); return; }
        var (_, target) = resolved.Value;
        using var fileLock = await AcquireFileLockAsync(target, context.RequestAborted);
        if (Directory.Exists(target)) { await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "Not a file"); return; }
        if (!File.Exists(target)) { await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoFile); return; }

        var existing = await File.ReadAllBytesAsync(target, context.RequestAborted);
        if (existing.Length > MaxFileBytes || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(existing)), version, StringComparison.Ordinal))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, "changed");
            return;
        }
        var folder = Path.GetDirectoryName(target)!;
        var mode = OperatingSystem.IsWindows() ? (UnixFileMode?)null : File.GetUnixFileMode(target);
        var temp = Path.Combine(folder, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, newBytes, context.RequestAborted);
            if (mode is { } unixMode && !OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, unixMode);
            if (BeforeSaveMoveForTest is { } beforeMove) await beforeMove(context.RequestAborted);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    public async Task GitStatusAsync(HttpContext context)
    {
        var root = ResolveGitRoot(context, out var status, out var error);
        if (root is null) { await JsonReply.ErrorAsync(context, status, error); return; }
        try
        {
            var gitStatus = await new GitStatusReader(git).ReadAsync(root, context.RequestAborted);
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartObject();
                if (gitStatus.Branch is null) json.WriteNull("branch"); else json.WriteString("branch", gitStatus.Branch);
                json.WriteBoolean("hasUpstream", gitStatus.HasUpstream);
                json.WriteNumber("ahead", gitStatus.Ahead);
                json.WriteNumber("behind", gitStatus.Behind);
                json.WriteStartArray("files");
                foreach (var file in gitStatus.Files)
                {
                    var badge = file.Index == '?' ? "?" : file.Index != '.' ? file.Index.ToString() : file.Worktree.ToString();
                    var staged = file.Index is not ('.' or '?');
                    var unstaged = file.Worktree != '.' || file.Index == '?';
                    json.WriteStartObject();
                    json.WriteString("path", file.Path);
                    json.WriteString("status", badge);
                    json.WriteBoolean("staged", staged);
                    json.WriteBoolean("unstaged", unstaged);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            });
        }
        catch (CallFailed failed) { await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, failed.Message); }
    }

    public async Task GitDiffAsync(HttpContext context)
    {
        var root = ResolveGitRoot(context, out var status, out var error);
        if (root is null) { await JsonReply.ErrorAsync(context, status, error); return; }
        var relative = context.Request.Query.TryGetValue("path", out var rawPath) ? rawPath.ToString() : "";
        try
        {
            var gitStatus = await new GitStatusReader(git).ReadAsync(root, context.RequestAborted);
            var matched = gitStatus.Files.FirstOrDefault(f => f.Path == relative);
            if (matched is null)
            {
                await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "That file has no changes in this session");
                return;
            }
            var diff = await new GitDiffReader(git).ReadAsync(root, matched.Path, matched.OriginalPath, context.RequestAborted);
            var combined = (diff.Staged, diff.Unstaged) switch
            {
                ({ Length: > 0 } s, { Length: > 0 } u) => s + "\n" + u,
                ({ Length: > 0 } s, _) => s,
                (_, { Length: > 0 } u) => u,
                _ => diff.Binary ? $"Binary files a/{matched.Path} and b/{matched.Path} differ\n" : "",
            };
            var (text, capped) = PhoneChatProjection.CapUtf8(combined, MaxDiffBytes, diff.Truncated);
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartObject();
                json.WriteString("diff", text ?? "");
                json.WriteBoolean("capped", capped);
                json.WriteEndObject();
            });
        }
        catch (CallFailed failed) { await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, failed.Message); }
    }

    public async Task GitStageAllAsync(HttpContext context)
    {
        var root = ResolveGitRoot(context, out var status, out var error);
        if (root is null) { await JsonReply.ErrorAsync(context, status, error); return; }
        try
        {
            await checkoutWrites.RunAsync(root, async () =>
            {
                var current = await new GitStatusReader(git).ReadAsync(root, context.RequestAborted);
                if (current.Files.Any(f => f.Worktree != '.' || f.Index == '?'))
                    await new GitWriter(git).StageAllAsync(root, current.Fingerprint, context.RequestAborted);
                return 0;
            });
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (CallFailed failed) { await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, failed.Message); }
    }

    public async Task GitCommitAsync(HttpContext context)
    {
        var root = ResolveGitRoot(context, out var status, out var error);
        if (root is null) { await JsonReply.ErrorAsync(context, status, error); return; }
        var (body, tooLarge) = await PhonePairRoutes.ReadBoundedJsonAsync(context, PhonePairRoutes.MaxBodyBytes);
        if (tooLarge) { await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The request body is over 64 KiB"); return; }
        var message = body is { } obj ? JsonReply.String(obj, "message") : null;
        if (string.IsNullOrWhiteSpace(message))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "Type a commit message");
            return;
        }
        try
        {
            var commit = await checkoutWrites.RunAsync(root, async () =>
            {
                var current = await new GitStatusReader(git).ReadAsync(root, context.RequestAborted);
                await new GitWriter(git).CommitAsync(root, message, amend: false, current.Head, context.RequestAborted);
                var head = await git.RunAsync(root, ["rev-parse", "--short", "HEAD"], null, null, context.RequestAborted);
                if (head.ExitCode != 0) throw GitErrors.From("rev-parse", head);
                return head.Output.Trim();
            });
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartObject();
                json.WriteString("commit", commit);
                json.WriteEndObject();
            });
        }
        catch (CallFailed failed) { await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, failed.Message); }
    }

    public async Task GitSyncAsync(HttpContext context)
    {
        var root = ResolveGitRoot(context, out var status, out var error);
        if (root is null) { await JsonReply.ErrorAsync(context, status, error); return; }
        var (body, tooLarge) = await PhonePairRoutes.ReadBoundedJsonAsync(context, PhonePairRoutes.MaxBodyBytes);
        if (tooLarge) { await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The request body is over 64 KiB"); return; }
        var action = body is { } obj ? JsonReply.String(obj, "action") : null;
        if (action is not ("fetch" or "pull" or "push"))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The action must be fetch, pull or push");
            return;
        }
        try
        {
            await checkoutWrites.RunAsync(root, async () =>
            {
                var sync = new GitSync(git);
                if (action == "fetch") { await sync.FetchAsync(root, context.RequestAborted); return 0; }
                var current = await new GitStatusReader(git).ReadAsync(root, context.RequestAborted);
                if (string.IsNullOrEmpty(current.Branch)) throw new CallFailed("HEAD is detached; switch to a branch first.");
                if (action == "pull") await sync.PullAsync(root, current.Branch, context.RequestAborted);
                else await sync.PushAsync(root, current.Branch, context.RequestAborted);
                return 0;
            });
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (CallFailed failed) { await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, failed.Message); }
    }

    public async Task GitBranchesAsync(HttpContext context)
    {
        var root = ResolveGitRoot(context, out var status, out var error);
        if (root is null) { await JsonReply.ErrorAsync(context, status, error); return; }
        try
        {
            var list = await new GitBranches(git).ListAsync(root, context.RequestAborted);
            var current = list.Branches.FirstOrDefault(b => b.Current)?.Name ?? "";
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartObject();
                json.WriteString("current", current);
                json.WriteStartArray("branches");
                foreach (var branch in list.Branches)
                {
                    json.WriteStartObject();
                    json.WriteString("name", branch.Name);
                    json.WriteBoolean("current", branch.Current);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            });
        }
        catch (CallFailed failed) { await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, failed.Message); }
    }

    public async Task GitSwitchAsync(HttpContext context)
    {
        var root = ResolveGitRoot(context, out var status, out var error);
        if (root is null) { await JsonReply.ErrorAsync(context, status, error); return; }
        var (body, tooLarge) = await PhonePairRoutes.ReadBoundedJsonAsync(context, PhonePairRoutes.MaxBodyBytes);
        if (tooLarge) { await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The request body is over 64 KiB"); return; }
        var name = body is { } obj ? JsonReply.String(obj, "name") : null;
        if (string.IsNullOrWhiteSpace(name))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "No such branch in this session's folder");
            return;
        }
        try
        {
            var list = await new GitBranches(git).ListAsync(root, context.RequestAborted);
            if (!list.Branches.Any(b => b.Name == name))
            {
                await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "No such branch in this session's folder");
                return;
            }
            await checkoutWrites.RunAsync(root, async () =>
            {
                await new GitBranches(git).SwitchAsync(root, name, create: false, expectedHead: null, context.RequestAborted);
                branches?.FolderChanged(root);
                return 0;
            });
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (CallFailed failed) { await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, failed.Message); }
    }

    public async Task GitPrsAsync(HttpContext context)
    {
        var root = ResolveGitRoot(context, out var status, out var error);
        if (root is null) { await JsonReply.ErrorAsync(context, status, error); return; }
        try
        {
            var page = await pullRequests.ListForRootAsync(root, "open", null, null, context.RequestAborted);
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartArray();
                foreach (var pr in page.Items)
                {
                    json.WriteStartObject();
                    json.WriteNumber("number", pr.Number);
                    json.WriteString("title", pr.Title);
                    json.WriteString("state", pr.State);
                    json.WriteString("url", pr.Url);
                    json.WriteString("branch", pr.HeadBranch);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            });
        }
        catch (CallFailed failed) { await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, failed.Message); }
    }

    private string? ResolveGitRoot(HttpContext context, out int status, out string error)
    {
        var sessionId = PhoneReadHandlers.RouteId(context, "id");
        if (reads.LocalSession(sessionId) is not { } session)
        {
            status = StatusCodes.Status404NotFound;
            error = PhoneReadHandlers.NoSession;
            return null;
        }
        var root = reads.ResolveRoot(session);
        if (root is null)
        {
            status = StatusCodes.Status409Conflict;
            error = "This session has no folder yet";
            return null;
        }
        status = StatusCodes.Status200OK;
        error = "";
        return root;
    }

    /// <summary>
    /// Validates <paramref name="relative"/> inside the local session's canonical root:
    /// 400 for NUL, rooted paths, or <c>..</c>; 404 for missing paths; 403 when resolving symlinks escapes the root.
    /// </summary>
    private (string Root, string Path)? ResolveSessionPath(HttpContext context, string relative, out int status, out string error)
    {
        var sessionId = PhoneReadHandlers.RouteId(context, "id");
        if (reads.LocalSession(sessionId) is not { } session)
        {
            status = StatusCodes.Status404NotFound;
            error = PhoneReadHandlers.NoSession;
            return null;
        }
        var rawRoot = reads.ResolveRoot(session);
        if (rawRoot is null)
        {
            status = StatusCodes.Status404NotFound;
            error = NoFile;
            return null;
        }
        if (relative.Contains('\0') || Path.IsPathRooted(relative) || relative.Length > 4096)
        {
            status = StatusCodes.Status400BadRequest;
            error = "A path must be relative to the session's folder";
            return null;
        }
        foreach (var segment in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                status = StatusCodes.Status400BadRequest;
                error = "A path must be relative to the session's folder";
                return null;
            }
        }
        var canonicalRoot = RealPath(Path.GetFullPath(rawRoot));
        if (canonicalRoot is null)
        {
            status = StatusCodes.Status404NotFound;
            error = NoFile;
            return null;
        }
        var joined = string.IsNullOrEmpty(relative) ? canonicalRoot : Path.GetFullPath(Path.Combine(canonicalRoot, relative));
        if (!Path.Exists(joined))
        {
            status = StatusCodes.Status404NotFound;
            error = NoFile;
            return null;
        }
        var canonicalTarget = RealPath(joined);
        if (canonicalTarget is null)
        {
            status = StatusCodes.Status404NotFound;
            error = NoFile;
            return null;
        }
        var rootPrefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;
        if (canonicalTarget != canonicalRoot && !canonicalTarget.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            status = StatusCodes.Status403Forbidden;
            error = "That path is outside the session's folder";
            return null;
        }
        status = StatusCodes.Status200OK;
        error = "";
        return (canonicalRoot, canonicalTarget);
    }

    private static string? RealPath(string fullPath, int depth = 0)
    {
        if (depth > 40) return null;
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return null;
        var current = root;
        var rest = fullPath[root.Length..];
        foreach (var part in rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (!info.Exists && info.LinkTarget is null) return null;
            if (info.LinkTarget is { } target)
            {
                var resolved = Path.GetFullPath(target, current);
                var followed = RealPath(resolved, depth + 1);
                if (followed is null) return null;
                current = followed;
            }
            else current = next;
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    private async Task<FileLockLease> AcquireFileLockAsync(string canonicalPath, CancellationToken ct)
    {
        RefCountedLock entry;
        lock (_fileLocksGate)
        {
            if (!_fileLocks.TryGetValue(canonicalPath, out entry!))
                _fileLocks[canonicalPath] = entry = new RefCountedLock();
            entry.Waiters++;
        }
        try
        {
            await entry.Semaphore.WaitAsync(ct);
            return new FileLockLease(this, canonicalPath, entry);
        }
        catch { ReleaseFileLockRef(canonicalPath, entry); throw; }
    }

    private void ReleaseFileLockRef(string canonicalPath, RefCountedLock entry)
    {
        lock (_fileLocksGate)
        {
            if (--entry.Waiters == 0)
            {
                _fileLocks.Remove(canonicalPath);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class RefCountedLock { public SemaphoreSlim Semaphore { get; } = new(1, 1); public int Waiters; }

    private sealed class FileLockLease(PhoneFilesGitHandlers owner, string path, RefCountedLock entry) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            entry.Semaphore.Release();
            owner.ReleaseFileLockRef(path, entry);
        }
    }
}
