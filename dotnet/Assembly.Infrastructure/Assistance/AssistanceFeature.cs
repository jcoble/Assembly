using System.Globalization;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;

namespace Assembly.Infrastructure.Assistance;

/// <summary>
/// Owner-only Structured Assistance (<c>assistance/*</c>) RPCs backed by Backend 1B's <see cref="IUtilityModel"/>
/// (Utility Model / Helper), with server-side JSON schema validation, redacted audit logging, and proposal feed storage.
/// </summary>
internal sealed class AssistanceFeature : IFeature
{
    internal const string FeatureName = "assistance";
    private const long ProposalTtlMs = 5 * 60 * 1000;
    private const int MaxFeedItems = 50;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS assistance_proposals (
            request_id TEXT PRIMARY KEY,
            recipe_id TEXT NOT NULL,
            recipe_version INTEGER NOT NULL,
            owned_id TEXT NOT NULL,
            generation INTEGER NOT NULL,
            surface TEXT NOT NULL,
            context_json TEXT NOT NULL,
            output_hash TEXT NOT NULL,
            provenance TEXT NOT NULL,
            confidence REAL NOT NULL,
            patches_json TEXT NOT NULL,
            created_at_ms INTEGER NOT NULL,
            expires_at_ms INTEGER NOT NULL,
            status TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS assistance_proposals_owned_time
            ON assistance_proposals(owned_id, created_at_ms DESC);

        CREATE TABLE IF NOT EXISTS assistance_audit (
            sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            at_ms INTEGER NOT NULL,
            request_id TEXT NOT NULL,
            recipe_id TEXT NOT NULL,
            status TEXT NOT NULL,
            owned_id TEXT NOT NULL,
            generation INTEGER NOT NULL,
            surface TEXT NOT NULL,
            detail TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS assistance_audit_request
            ON assistance_audit(request_id, sequence);
        """;

    private readonly IAppDatabase _db;
    private readonly IUtilityModel _utility;
    private readonly TimeProvider _time;
    private readonly CancellationToken _hostStop;

    public AssistanceFeature(
        IAppDatabase db,
        IUtilityModel utility,
        TimeProvider time,
        CancellationToken hostStop)
    {
        _db = db;
        _utility = utility;
        _time = time;
        _hostStop = hostStop;
        _db.Writer.Write("assistance.schema", scope => scope.Execute(SchemaSql));
    }

    public void Register(ICallRegistry calls)
    {
        calls.Write(
            FeatureName,
            "requestStructuredOutput",
            AssistanceJson.Default.AssistanceStructuredOutputRequestArgs,
            AssistanceJson.Default.AssistanceStructuredOutputResponseDto,
            RequestStructuredOutputAsync,
            order: args => $"assistance:{args.RequestId}");

        calls.Read(
            FeatureName,
            "readFeed",
            AssistanceJson.Default.ReadAssistanceFeedArgs,
            AssistanceJson.Default.IReadOnlyListAssistanceProposalDto,
            ReadFeedAsync);
    }

    internal async Task<Func<IWriteScope, AssistanceStructuredOutputResponseDto>> RequestStructuredOutputAsync(
        AssistanceStructuredOutputRequestArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var startedMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var recipe = AssistanceSchemaValidator.ValidateRequest(args, startedMs);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, call.Closed, _hostStop);
        var prompt = AssistanceSchemaValidator.BuildPrompt(recipe, args);

        UtilityResult utilityResult;
        try
        {
            utilityResult = await _utility.CompleteAsync(prompt, stop.Token);
        }
        catch (OperationCanceledException)
        {
            RecordAuditStandalone(args, "dismissed", "Cancelled before completion");
            throw;
        }

        stop.Token.ThrowIfCancellationRequested();

        if (utilityResult.Status == UtilityStatus.Unavailable)
        {
            var reason = utilityResult.Reason ?? "utility_unavailable";
            RecordAuditStandalone(args, "failed", $"Utility model unavailable: {reason}");
            throw new CallFailed(
                "No utility model provider is configured or signed in. Configure one in Settings → Utility model.",
                reason);
        }

        if (utilityResult.Status != UtilityStatus.Succeeded || string.IsNullOrWhiteSpace(utilityResult.Text))
        {
            var reason = utilityResult.Reason ?? "utility_failed";
            RecordAuditStandalone(args, "failed", $"Utility model failed: {reason}");
            throw new CallFailed($"Structured assistance failed ({reason}).", reason);
        }

        AssistanceStructuredOutputResponseDto validated;
        try
        {
            validated = AssistanceSchemaValidator.ParseAndValidateOutput(utilityResult.Text, recipe, args.Context);
        }
        catch (CallFailed error)
        {
            RecordAuditStandalone(args, "failed", error.Message);
            throw;
        }

        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var expiresAtMs = Math.Min(args.Context.ExpiresAt, nowMs + ProposalTtlMs);
        var contextJson = JsonSerializer.Serialize(args.Context, AssistanceJson.Default.AssistanceContextDto);
        var patchesJson = JsonSerializer.Serialize(validated.Patches, AssistanceJson.Default.IReadOnlyListAssistanceFieldPatchDto);

        return scope =>
        {
            InsertAudit(scope, startedMs, args, "requested", null);
            InsertAudit(scope, nowMs, args, "proposed", null);
            scope.Execute(
                """
                INSERT INTO assistance_proposals(
                    request_id, recipe_id, recipe_version, owned_id, generation, surface,
                    context_json, output_hash, provenance, confidence, patches_json,
                    created_at_ms, expires_at_ms, status)
                VALUES (
                    $requestId, $recipeId, $recipeVersion, $ownedId, $generation, $surface,
                    $contextJson, $outputHash, $provenance, $confidence, $patchesJson,
                    $createdAt, $expiresAt, 'proposed')
                ON CONFLICT(request_id) DO UPDATE SET
                    output_hash = excluded.output_hash,
                    provenance = excluded.provenance,
                    confidence = excluded.confidence,
                    patches_json = excluded.patches_json,
                    created_at_ms = excluded.created_at_ms,
                    expires_at_ms = excluded.expires_at_ms,
                    status = excluded.status;
                """,
                new SqlArg("$requestId", args.RequestId),
                new SqlArg("$recipeId", args.RecipeId),
                new SqlArg("$recipeVersion", args.RecipeVersion),
                new SqlArg("$ownedId", args.Context.OwnedId),
                new SqlArg("$generation", args.Context.Generation),
                new SqlArg("$surface", args.Context.Surface),
                new SqlArg("$contextJson", contextJson),
                new SqlArg("$outputHash", validated.OutputHash),
                new SqlArg("$provenance", validated.Provenance),
                new SqlArg("$confidence", validated.Confidence),
                new SqlArg("$patchesJson", patchesJson),
                new SqlArg("$createdAt", nowMs),
                new SqlArg("$expiresAt", expiresAtMs));
            return validated;
        };
    }

    internal Task<IReadOnlyList<AssistanceProposalDto>> ReadFeedAsync(
        ReadAssistanceFeedArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var ownedId = string.IsNullOrWhiteSpace(args.OwnedId) ? null : args.OwnedId.Trim();

        var sql = ownedId is null
            ? """
              SELECT request_id, recipe_id, recipe_version, owned_id, generation,
                     context_json, output_hash, provenance, CAST(confidence AS TEXT), patches_json,
                     created_at_ms, expires_at_ms, status
              FROM assistance_proposals
              WHERE expires_at_ms > $nowMs
              ORDER BY created_at_ms DESC
              LIMIT $limit
              """
            : """
              SELECT request_id, recipe_id, recipe_version, owned_id, generation,
                     context_json, output_hash, provenance, CAST(confidence AS TEXT), patches_json,
                     created_at_ms, expires_at_ms, status
              FROM assistance_proposals
              WHERE owned_id = $ownedId AND expires_at_ms > $nowMs
              ORDER BY created_at_ms DESC
              LIMIT $limit
              """;

        SqlArg[] sqlArgs = ownedId is null
            ? [new SqlArg("$nowMs", nowMs), new SqlArg("$limit", MaxFeedItems)]
            : [new SqlArg("$ownedId", ownedId), new SqlArg("$nowMs", nowMs), new SqlArg("$limit", MaxFeedItems)];

        var rows = _db.Query(sql, row =>
        {
            var context = JsonSerializer.Deserialize(row.Text(5), AssistanceJson.Default.AssistanceContextDto);
            var patches = JsonSerializer.Deserialize(row.Text(9), AssistanceJson.Default.IReadOnlyListAssistanceFieldPatchDto);
            if (context is null || patches is null) return null;
            var confidence = double.TryParse(row.Text(8), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed : 0.0;
            return new AssistanceProposalDto(
                RequestId: row.Text(0),
                RecipeId: row.Text(1),
                RecipeVersion: checked((int)row.Long(2)),
                OwnedId: row.Text(3),
                Generation: checked((int)row.Long(4)),
                Context: context,
                OutputHash: row.Text(6),
                Provenance: row.Text(7),
                Confidence: confidence,
                Patches: patches,
                SelectedPatchIds: [],
                CreatedAt: row.Long(10),
                ExpiresAt: row.Long(11),
                Status: row.Text(12));
        }, call.Cancellation, sqlArgs);

        IReadOnlyList<AssistanceProposalDto> valid = rows.Where(item => item is not null).Cast<AssistanceProposalDto>().ToArray();
        return Task.FromResult(valid);
    }

    private void RecordAuditStandalone(AssistanceStructuredOutputRequestArgs args, string status, string? detail)
    {
        try
        {
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            _db.Writer.Write("assistance.audit", scope =>
            {
                InsertAudit(scope, nowMs, args, status, detail);
                return 0;
            });
        }
        catch (Exception)
        {
            // Best-effort audit write when already failing or shutting down.
        }
    }

    private static void InsertAudit(
        IWriteScope scope,
        long atMs,
        AssistanceStructuredOutputRequestArgs args,
        string status,
        string? detail)
    {
        var cleanDetail = detail is null ? null : AssistanceSchemaValidator.RedactAuditText(detail);
        scope.Execute(
            """
            INSERT INTO assistance_audit(at_ms, request_id, recipe_id, status, owned_id, generation, surface, detail)
            VALUES ($atMs, $requestId, $recipeId, $status, $ownedId, $generation, $surface, $detail);
            """,
            new SqlArg("$atMs", atMs),
            new SqlArg("$requestId", args.RequestId),
            new SqlArg("$recipeId", args.RecipeId),
            new SqlArg("$status", status),
            new SqlArg("$ownedId", args.Context.OwnedId),
            new SqlArg("$generation", args.Context.Generation),
            new SqlArg("$surface", args.Context.Surface),
            new SqlArg("$detail", cleanDetail));
    }

    private static void RequireOwner(CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
        call.Cancellation.ThrowIfCancellationRequested();
        call.Closed.ThrowIfCancellationRequested();
    }
}
