using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Rows.Markdown;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Rows;
using Assembly.Domain.Sessions;
using Assembly.Engine.Contracts;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Workflows;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Transcript;

internal sealed record ImportProviderConversationArgs(
    [property: JsonRequired] string Provider,
    [property: JsonRequired] string NativeSessionId,
    [property: JsonRequired] string TranscriptPath,
    [property: JsonRequired] string Cwd,
    string? Title = null,
    string? Machine = null);

internal sealed record ImportProviderConversationResult(
    string SessionId,
    int ImportedRows,
    bool AlreadyExisted,
    string? Title = null,
    string? Machine = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ImportProviderConversationArgs))]
[JsonSerializable(typeof(ImportProviderConversationResult))]
internal sealed partial class ProviderImportJson : JsonSerializerContext;

/// <summary>
/// Imports an external provider CLI transcript into Assembly's session store via <c>sessions/importProviderConversation</c>.
/// Provider-specific parsing stays strictly inside <see cref="ProviderTranscriptRegistry"/>.
/// </summary>
internal sealed class ProviderImportFeature(
    IAppDatabase db,
    EngineRuntime engine,
    SessionStore sessions,
    IAgentLauncher launcher,
    TimeProvider time,
    RemoteConnections? connections = null,
    IReadOnlyList<string>? extraAllowedTranscriptRoots = null) : IFeature
{
    internal const long MaxTranscriptFileBytes = 64L * 1024 * 1024;
    internal const long MaxReadTailBytes = 4L * 1024 * 1024;
    internal const int MaxImportedEntries = 200;
    internal const int MaxEntryTextChars = 16 * 1024;
    internal static readonly TimeSpan MirrorWaitTimeout = TimeSpan.FromSeconds(5);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public void Register(ICallRegistry calls) =>
        calls.Write(
            SessionsFeature.Topic,
            "importProviderConversation",
            ProviderImportJson.Default.ImportProviderConversationArgs,
            ProviderImportJson.Default.ImportProviderConversationResult,
            PrepareImportAsync,
            order: args => $"session-import:{args.Machine ?? "local"}:{args.Provider}:{args.NativeSessionId}");

    internal async Task<Func<IWriteScope, ImportProviderConversationResult>> PrepareImportAsync(
        ImportProviderConversationArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(args.Machine) &&
            !string.Equals(args.Machine.Trim(), "local", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(args.Machine.Trim(), engine.Machine, StringComparison.Ordinal))
        {
            var remoteResult = await ForwardToRemoteAsync(args, call.Cancellation).ConfigureAwait(false);
            return _ => remoteResult;
        }

        var descriptor = ResolveConfiguredProvider(args.Provider);
        ProviderTranscriptRegistry.ValidateSafeSessionId(args.NativeSessionId, "nativeSessionId");
        var cwd = ValidateExistingDirectory(args.Cwd);
        launcher.ValidateFolder(cwd);
        var transcriptPath = ValidateContainedTranscriptFile(args.TranscriptPath, descriptor);

        var fileInfo = new FileInfo(transcriptPath);
        if (fileInfo.Length > MaxTranscriptFileBytes)
            throw new CallFailed("Transcript file exceeds the maximum import size.", "too_large");

        var family = string.IsNullOrWhiteSpace(descriptor.VendorFamily) ? descriptor.Id : descriptor.VendorFamily;
        var adapter = ProviderTranscriptRegistry.ForVendorFamily(family);
        var parsed = adapter.ReadEntries(transcriptPath, args.NativeSessionId, MaxImportedEntries, MaxReadTailBytes, MaxEntryTextChars, call.Cancellation);
        call.Cancellation.ThrowIfCancellationRequested();

        var fileUpdatedMs = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var latestActivityMs = parsed.Entries.Count > 0
            ? Math.Max(fileUpdatedMs, parsed.Entries[^1].TimestampMs)
            : fileUpdatedMs;
        var resolvedTitle = NormalizeTitle(args.Title) ?? parsed.DerivedTitle ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(cwd));
        var clientId = DeterministicClientId(descriptor.Id, args.NativeSessionId);
        var siblingAgents = ProviderConversationDiscoveryFeature.SiblingAgentIds(launcher.Agents, descriptor);

        return scope => CommitImport(scope, descriptor, siblingAgents, args.NativeSessionId, cwd, resolvedTitle, clientId, parsed, latestActivityMs, call.Cancellation);
    }

    private ImportProviderConversationResult CommitImport(
        IWriteScope scope,
        AgentDescriptor descriptor,
        HashSet<string> siblingAgents,
        string nativeSessionId,
        string cwd,
        string? title,
        string clientId,
        TranscriptReadResult parsed,
        long latestActivityMs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var existingRows = scope.Query("""
            SELECT session_id, agent, CAST(title AS BLOB) FROM session_info
            WHERE COALESCE(machine,'')='' AND acp_session_id=$native
            ORDER BY updated_at DESC
            """, r => (Id: r.Text(0), Agent: r.Text(1), Title: r.IsNull(2) ? null : StrictUtf8.GetString(r.Blob(2))),
            new SqlArg("$native", nativeSessionId));
        foreach (var existing in existingRows)
        {
            if (siblingAgents.Contains(existing.Agent.Trim()))
                return new ImportProviderConversationResult(existing.Id, 0, AlreadyExisted: true, existing.Title, "local");
        }

        foreach (var agentId in siblingAgents)
        {
            var candidateClientId = string.Equals(agentId, descriptor.Id, StringComparison.Ordinal)
                ? clientId
                : DeterministicClientId(agentId, nativeSessionId);
            if (sessions.ByClient(scope, candidateClientId, engine.Machine) is { } byClient)
                return new ImportProviderConversationResult(byClient.SessionId, 0, AlreadyExisted: true, byClient.Title, "local");
        }

        var matchedProject = FindMatchingLocalProject(scope, cwd);
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var updatedAt = latestActivityMs > 0 ? latestActivityMs : nowMs;
        var sessionId = Guid.NewGuid().ToString();

        var importContext = new CommandContext(
            Guid.NewGuid(),
            engine.Machine,
            new EngineActor(ActorKind.Window, "owner"),
            sessionId,
            0,
            0,
            nowMs);
        var importResult = engine.Commands.Apply(
            scope,
            importContext,
            new ImportProviderSession(
                descriptor.Id,
                parsed.DerivedModel,
                cwd,
                title ?? "",
                nativeSessionId,
                matchedProject?.Id));
        if (!importResult.Applied)
            throw new CallFailed($"The imported session was refused: {importResult.Error ?? "unknown"}.", importResult.Error);

        // Project session_info and session_config atomically from the Engine session while preserving exact cwd.
        sessions.ProjectEngineSession(
            scope,
            new SessionInfo(
                sessionId,
                descriptor.Id,
                cwd,
                title,
                nativeSessionId,
                updatedAt,
                WorkingFolder: cwd,
                ProjectId: matchedProject?.Id,
                CheckoutRoot: cwd),
            parsed.DerivedModel,
            cwd);

        scope.Execute("""
            UPDATE session_info
            SET working_folder=$cwd, checkout_root=$cwd, client_id=$client, updated_at=$updated
            WHERE session_id=$id
            """, new SqlArg("$cwd", cwd), new("$client", clientId), new("$updated", updatedAt), new("$id", sessionId));

        if (matchedProject is { } project)
            sessions.Assigned(scope, sessionId, project.Id);
        else
            sessions.ProjectBare(scope, sessionId);
        sessions.SetCheckout(scope, sessionId, cwd, null);

        var insertedRows = InsertImportedRows(scope, sessionId, parsed.Entries, updatedAt, ct);
        scope.Publish(SessionsFeature.RailTopic, sessionId,
            new SessionsFeature.RailChange(sessionId), SessionsJson.Default.RailChange);
        return new ImportProviderConversationResult(sessionId, insertedRows, AlreadyExisted: false, title, "local");
    }

    private static int InsertImportedRows(
        IWriteScope scope,
        string sessionId,
        IReadOnlyList<ImportedTranscriptEntry> entries,
        long fallbackMs,
        CancellationToken ct)
    {
        if (entries.Count == 0) return 0;

        scope.Execute("INSERT INTO sessions(session_id, next_seq) VALUES ($session, 1) ON CONFLICT DO NOTHING;",
            new SqlArg("$session", sessionId));
        var seq = scope.QueryFirst("SELECT next_seq FROM sessions WHERE session_id=$session;",
            r => r.Long(0), new SqlArg("$session", sessionId));
        var inserted = 0;

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(entry.Text))
                continue;

            var at = entry.TimestampMs > 0 ? entry.TimestampMs : fallbackMs;
            string kind;
            string? itemId;
            string payloadJson;

            if (entry.Role == "user")
            {
                kind = RowKind.User;
                itemId = null;
                payloadJson = JsonSerializer.Serialize(new UserPayload(entry.Text), RowJsonContext.Rows.UserPayload);
            }
            else
            {
                kind = RowKind.Message;
                itemId = $"import-{seq}";
                var message = new MessagePayload(SafeMarkdown.Parse(entry.Text), entry.Text);
                payloadJson = JsonSerializer.Serialize(message, RowJsonContext.Rows.MessagePayload);
            }

            scope.Execute("""
                INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at)
                VALUES($session, $seq, NULL, $item, $kind, $payload, $at)
                """, new SqlArg("$session", sessionId), new("$seq", seq), new("$item", itemId),
                new("$kind", kind), new("$payload", payloadJson), new("$at", at));
            seq++;
            inserted++;
        }

        scope.Execute("UPDATE sessions SET next_seq=$seq WHERE session_id=$session;",
            new SqlArg("$seq", seq), new("$session", sessionId));
        return inserted;
    }

    private async Task<ImportProviderConversationResult> ForwardToRemoteAsync(
        ImportProviderConversationArgs args, CancellationToken ct)
    {
        if (connections is null)
            throw new MachineUnreachable(args.Machine!, "Remote connections are unavailable.");

        var target = args.Machine!.Trim();
        var remote = connections.ByName(target) ?? TryByEngineMachine(target)
            ?? throw new MachineUnreachable(target, "Remote machine is disconnected.");
        var remoteArgs = JsonSerializer.SerializeToElement(
            args with { Machine = "local" },
            ProviderImportJson.Default.ImportProviderConversationArgs);
        var raw = await remote.CallAsync(SessionsFeature.Topic, "importProviderConversation", remoteArgs, false, ct)
            .ConfigureAwait(false);
        var result = raw.Deserialize(ProviderImportJson.Default.ImportProviderConversationResult)
            ?? throw new CallFailed("Remote machine returned an invalid import result.");
        var remoteName = remote.Name ?? target;
        if (!string.IsNullOrWhiteSpace(result.SessionId))
        {
            await connections.WaitForMirroredSessionAsync(db, remoteName, result.SessionId, MirrorWaitTimeout, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        return result with { Machine = remoteName };
    }

    private RemoteMachine? TryByEngineMachine(string machine)
    {
        try { return connections?.ByEngineMachine(db, machine); }
        catch (KeyNotFoundException) { return null; }
    }

    private AgentDescriptor ResolveConfiguredProvider(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
            throw new CallBadArguments("A provider identifier is required.");

        var trimmed = provider.Trim();
        var match = launcher.Agents.FirstOrDefault(agent =>
            string.Equals(agent.Id, trimmed, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(agent.VendorFamily, trimmed, StringComparison.OrdinalIgnoreCase));
        return match ?? throw new CallFailed($"Provider '{trimmed}' is not configured on this machine.", "provider_unavailable");
    }

    private static string ValidateExistingDirectory(string cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd) || cwd.Length > 4096 || cwd.Contains('\0') || cwd.Any(char.IsControl))
            throw new CallBadArguments("A valid working directory is required.");
        if (!Path.IsPathFullyQualified(cwd))
            throw new CallBadArguments("Working directory must be an absolute path.");
        if (cwd.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(part => part is "." or ".."))
            throw new CallBadArguments("Path traversal segments are not allowed.");
        string canonical;
        try { canonical = WorkflowPaths.Canonical(cwd, "cwd"); }
        catch (Assembly.Engine.Workflows.Definitions.WorkflowFieldException error) { throw new CallBadArguments(error.Message); }
        if (!Directory.Exists(canonical))
            throw new CallFailed("The session working directory does not exist on this machine.", "not_found");
        return canonical;
    }

    private string ValidateContainedTranscriptFile(string transcriptPath, AgentDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath) || transcriptPath.Length > 4096 ||
            transcriptPath.Contains('\0') || transcriptPath.Any(char.IsControl))
            throw new CallBadArguments("A valid transcript path is required.");
        if (!Path.IsPathFullyQualified(transcriptPath))
            throw new CallBadArguments("Transcript path must be an absolute path.");
        if (transcriptPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(part => part is "." or ".."))
            throw new CallBadArguments("Path traversal segments are not allowed.");

        string canonical;
        try { canonical = WorkflowPaths.Canonical(transcriptPath, "transcriptPath"); }
        catch (Assembly.Engine.Workflows.Definitions.WorkflowFieldException error) { throw new CallBadArguments(error.Message); }
        if (!File.Exists(canonical))
            throw new CallFailed("Transcript file does not exist.", "not_found");

        var allowedRoots = CollectAllowedTranscriptRoots(descriptor);
        if (!allowedRoots.Any(root => ReceiptFiles.Inside(root, canonical)))
            throw new CallFailed("Transcript path is outside the configured provider storage directory.", "path_outside_root");

        return canonical;
    }

    private List<string> CollectAllowedTranscriptRoots(AgentDescriptor descriptor)
    {
        var roots = new List<string>();
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                env[key] = value;
        }
        if (descriptor.Env is not null)
        {
            foreach (var pair in descriptor.Env)
                env[pair.Key] = pair.Value;
        }

        var family = string.IsNullOrWhiteSpace(descriptor.VendorFamily) ? descriptor.Id : descriptor.VendorFamily;
        if (AccountContext.ConfigHome(family, env) is { } configHome && Directory.Exists(configHome))
            roots.Add(WorkflowPaths.Canonical(configHome, "providerHome"));

        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userHome) && !string.IsNullOrWhiteSpace(family))
        {
            var defaultFolder = Path.Combine(userHome, AccountContext.DefaultHomeFolder(family));
            if (Directory.Exists(defaultFolder))
                roots.Add(WorkflowPaths.Canonical(defaultFolder, "providerHome"));
        }

        if (extraAllowedTranscriptRoots is not null)
        {
            foreach (var extra in extraAllowedTranscriptRoots)
            {
                if (!string.IsNullOrWhiteSpace(extra) && Directory.Exists(extra))
                    roots.Add(WorkflowPaths.Canonical(extra, "transcriptRoot"));
            }
        }
        return roots;
    }

    private static (string Id, string RootPath)? FindMatchingLocalProject(IWriteScope scope, string cwd)
    {
        var projects = scope.Query(
            "SELECT id, root_path FROM projects WHERE machine='local' AND removed_at IS NULL",
            r => (Id: r.Text(0), Root: r.Text(1)));
        (string Id, string RootPath)? best = null;
        var bestLength = -1;
        foreach (var (id, root) in projects)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string canonicalRoot;
            try { canonicalRoot = WorkflowPaths.Canonical(root, "projectRoot"); }
            catch (Assembly.Engine.Workflows.Definitions.WorkflowFieldException) { canonicalRoot = root; }
            var trimmedRoot = Path.TrimEndingDirectorySeparator(canonicalRoot);
            if (string.Equals(cwd, trimmedRoot, StringComparison.Ordinal) ||
                cwd.StartsWith(trimmedRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                if (trimmedRoot.Length > bestLength)
                {
                    bestLength = trimmedRoot.Length;
                    best = (id, canonicalRoot);
                }
            }
        }
        return best;
    }

    private static string? NormalizeTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var oneLine = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length <= 120 ? oneLine : oneLine[..120].TrimEnd();
    }

    private static string DeterministicClientId(string provider, string nativeSessionId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"import:{provider}:{nativeSessionId}"));
        return "import-" + Convert.ToHexStringLower(hash)[..40];
    }
}
