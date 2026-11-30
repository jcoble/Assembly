using System.Security.Cryptography;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Chat.Files;

namespace Assembly.Tests.Draft.Files;

/// <summary>
/// Kind 1 (size cap, path traversal, symlink escape, expectedOwner/expectedSource mismatch)
/// and Kind 3 (/socket/bulk round-trip) tests for <c>files/readBinary</c>.
/// </summary>
public sealed partial class FilesSocketTests
{
    private static readonly byte[] MinimalPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    [Fact]
    public async Task ReadBinary_round_trips_png_over_bulk_socket_with_mime_size_revision_and_base64()
    {
        var session = _sessions.Create("codex", "https://github.com/o/r");
        var root = _sessions.Item(session).Root!;
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        await File.WriteAllBytesAsync(Path.Combine(root, "assets", "pixel.png"), MinimalPng);
        var machine = _db.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0), default)!;

        using var normal = await OpenAsync();
        using var bulk = await OpenAsync(bulk: true);

        await CallAsync(normal, 1, "owner", $$"""{"session":"{{session.SessionId}}"}""");
        var ownerJson = JsonDocument.Parse(await ReadAsync(normal)).RootElement.GetProperty("result").GetRawText();

        await CallAsync(bulk, 2, "readBinary",
            $$$"""{"session":"{{{session.SessionId}}}","path":"assets/pixel.png","expectedOwner":{{{ownerJson}}},"expectedSource":{"machine":"{{{machine}}}","generation":0,"routeMachine":null}}""");
        var reply = JsonDocument.Parse(await ReadAsync(bulk)).RootElement;
        Assert.Equal("result", reply.GetProperty("t").GetString());
        var result = reply.GetProperty("result");
        Assert.Equal("image/png", result.GetProperty("mimeType").GetString());
        Assert.Equal(MinimalPng.Length, result.GetProperty("size").GetInt64());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(MinimalPng)), result.GetProperty("revision").GetString());
        Assert.Equal(MinimalPng, Convert.FromBase64String(result.GetProperty("base64").GetString()!));
    }

    [Fact]
    public async Task ReadBinary_refuses_oversized_traversal_symlink_and_owner_or_source_mismatches()
    {
        var session = _sessions.Create("codex", "https://github.com/o/r");
        var root = _sessions.Item(session).Root!;
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        await File.WriteAllBytesAsync(Path.Combine(root, "sub", "ok.png"), MinimalPng);
        await File.WriteAllBytesAsync(Path.Combine(root, "huge.png"), new byte[FileRead.MaxBinaryBytes + 1]);
        var outsideFile = Path.Combine(_checkouts.FullName, "secret-outside.png");
        await File.WriteAllBytesAsync(outsideFile, MinimalPng);
        File.CreateSymbolicLink(Path.Combine(root, "escape.png"), outsideFile);

        // Kind 1: direct size cap, traversal, symlink, directory refusal
        var tooLarge = await Assert.ThrowsAsync<CallFailed>(() => FileRead.ReadBinaryAsync(root, "huge.png", CancellationToken.None));
        Assert.Contains("2 MiB", tooLarge.Message);
        await Assert.ThrowsAsync<CallFailed>(() => FileRead.ReadBinaryAsync(root, "../secret-outside.png", CancellationToken.None));
        await Assert.ThrowsAsync<CallFailed>(() => FileRead.ReadBinaryAsync(root, "escape.png", CancellationToken.None));
        await Assert.ThrowsAsync<CallFailed>(() => FileRead.ReadBinaryAsync(root, "sub", CancellationToken.None));

        // Kind 1: expectedSource & expectedOwner mismatch refusal over /socket/bulk before disclosing bytes
        var machine = _db.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0), default)!;
        using var bulk = await OpenAsync(bulk: true);

        await CallAsync(bulk, 10, "readBinary",
            $$$"""{"session":"{{{session.SessionId}}}","path":"sub/ok.png","expectedSource":{"machine":"wrong-machine","generation":0,"routeMachine":null}}""");
        var badSource = await ReadAsync(bulk);
        Assert.Equal("error", JsonDocument.Parse(badSource).RootElement.GetProperty("t").GetString());
        Assert.DoesNotContain(Convert.ToBase64String(MinimalPng), badSource);

        await CallAsync(bulk, 11, "readBinary",
            $$$"""{"session":"{{{session.SessionId}}}","path":"sub/ok.png","expectedOwner":{"machine":"{{{machine}}}","checkoutRoot":"/wrong/checkout","remoteSessionId":"{{{session.SessionId}}}"}}""");
        var badOwner = await ReadAsync(bulk);
        Assert.Equal("error", JsonDocument.Parse(badOwner).RootElement.GetProperty("t").GetString());
        Assert.Contains("checkout changed", badOwner);
        Assert.DoesNotContain(Convert.ToBase64String(MinimalPng), badOwner);
    }
}
