using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Images;
using Assembly.Application.Common.Machines;
using Assembly.Engine.Workflows.Definitions;

namespace Assembly.Infrastructure.Engine.Workflows;

public sealed record WorkflowReadProofImageArgs(string Path, string? Machine = null);

public sealed record WorkflowProofImageResult(string MimeType, string DataBase64, long ByteLength);

internal sealed partial class WorkflowCalls
{
    internal const int MaxProofImageBytes = 2 * 1024 * 1024;

    private void RegisterProofImage(ICallRegistry calls) =>
        calls.Read(
            "workflow",
            "readProofImage",
            WorkflowReadCallsJson.Default.WorkflowReadProofImageArgs,
            WorkflowReadCallsJson.Default.WorkflowProofImageResult,
            ReadProofImageAsync,
            bulk: true);

    internal async Task<WorkflowProofImageResult> ReadProofImageAsync(WorkflowReadProofImageArgs args, CallContext call)
    {
        Owner(call);
        if (string.IsNullOrWhiteSpace(args.Path))
            throw new CallBadArguments("A proof image path is required.");

        var requestedMachine = string.IsNullOrWhiteSpace(args.Machine) ? null : args.Machine.Trim();
        if (requestedMachine is not null &&
            !string.Equals(requestedMachine, "local", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(requestedMachine, runtime.Machine, StringComparison.Ordinal))
        {
            var remote = ResolveRemoteMachine(requestedMachine)
                ?? throw new MachineUnreachable(requestedMachine, "Remote machine is disconnected.");
            var payload = JsonSerializer.SerializeToElement(
                new WorkflowReadProofImageArgs(args.Path, null),
                WorkflowReadCallsJson.Default.WorkflowReadProofImageArgs);
            var raw = await remote.CallAsync("workflow", "readProofImage", payload, bulk: true, call.Cancellation)
                .ConfigureAwait(false);
            return raw.Deserialize(WorkflowReadCallsJson.Default.WorkflowProofImageResult)
                ?? throw new CallFailed("Remote machine returned an invalid proof image response.");
        }

        var rawPath = args.Path;
        if (rawPath.Length > 4096 || rawPath.Contains('\0') || rawPath.Any(char.IsControl))
            throw new CallBadArguments("Invalid proof image path.");
        if (!Path.IsPathFullyQualified(rawPath))
            throw new CallBadArguments("Proof image path must be absolute.");
        if (rawPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(part => part is "." or ".."))
            throw new CallBadArguments("Path traversal segments are not allowed.");

        string canonical;
        try { canonical = WorkflowPaths.Canonical(rawPath, "path"); }
        catch (WorkflowFieldException error) { throw new CallBadArguments(error.Message); }

        var allowedRoots = CollectAllowedProofRoots(call.Cancellation);
        if (!allowedRoots.Any(root => ReceiptFiles.Inside(root, canonical)))
            throw new CallFailed("Proof image path is outside allowed workflow or workspace roots.", "path_outside_root");

        if (!File.Exists(canonical))
            throw new CallFailed("Proof image was not found.", "not_found");

        var ext = Path.GetExtension(canonical).TrimStart('.');
        var imageType = ImageType.ForExtension(ext)
            ?? throw new CallBadArguments("Proof image must be a PNG, JPEG, GIF, or WebP file.");

        var fileInfo = new FileInfo(canonical);
        if (fileInfo.Length <= 0)
            throw new CallBadArguments("Proof image is empty.");
        if (fileInfo.Length > MaxProofImageBytes)
            throw new CallFailed("Proof image exceeds the 2 MB size limit.", "too_large");

        var bytes = await ReadBoundedBytesAsync(canonical, MaxProofImageBytes, call.Cancellation).ConfigureAwait(false);
        if (!imageType.Matches(bytes))
            throw new CallBadArguments("Proof image bytes do not match its file extension.");

        return new WorkflowProofImageResult(imageType.ContentType, Convert.ToBase64String(bytes), bytes.Length);
    }

    private List<string> CollectAllowedProofRoots(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var roots = new HashSet<string>(StringComparer.Ordinal);

        void TryAdd(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate)) return;
            try
            {
                if (Directory.Exists(candidate))
                    roots.Add(WorkflowPaths.Canonical(candidate, "root"));
            }
            catch (WorkflowFieldException) { }
        }

        TryAdd(proofRoot);
        if (extraProofRoots is not null)
        {
            foreach (var extra in extraProofRoots) TryAdd(extra);
        }

        if (db is not null)
        {
            using var scope = db.OpenSnapshot(ct);
            bool HasTable(string name) =>
                scope.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name",
                    r => r.Long(0), new SqlArg("$name", name)) > 0;

            if (HasTable("projects"))
            {
                foreach (var path in scope.Query(
                    "SELECT root_path FROM projects WHERE machine IN ($machine,'local') AND removed_at IS NULL",
                    r => r.Text(0), new SqlArg("$machine", runtime.Machine)))
                    TryAdd(path);
            }

            if (HasTable("engine_run"))
            {
                foreach (var pair in scope.Query(
                    "SELECT project_root, worktree FROM engine_run WHERE machine=$machine",
                    r => (Root: r.IsNull(0) ? null : r.Text(0), Worktree: r.IsNull(1) ? null : r.Text(1)),
                    new SqlArg("$machine", runtime.Machine)))
                {
                    TryAdd(pair.Root);
                    TryAdd(pair.Worktree);
                }
            }

            if (HasTable("session_info"))
            {
                foreach (var pair in scope.Query(
                    "SELECT checkout_root, working_folder FROM session_info WHERE COALESCE(machine,'')=''",
                    r => (Checkout: r.IsNull(0) ? null : r.Text(0), Folder: r.IsNull(1) ? null : r.Text(1))))
                {
                    TryAdd(pair.Checkout);
                    TryAdd(pair.Folder);
                }
            }
        }

        return [.. roots];
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(string path, int maxBytes, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > maxBytes)
            throw new CallFailed("Proof image exceeds the 2 MB size limit.", "too_large");

        using var buffer = new MemoryStream((int)Math.Min(stream.Length, maxBytes));
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > maxBytes)
                throw new CallFailed("Proof image exceeds the 2 MB size limit.", "too_large");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
