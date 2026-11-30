using Assembly.Application.Common.Calls;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Workflows;
using Assembly.Infrastructure.Persistence;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Engine.Workflows;

public sealed class WorkflowProofImageTests
{
    private static readonly byte[] TinyPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE, 0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41,
        0x54, 0x08, 0xD7, 0x63, 0xF8, 0xCF, 0xC0, 0x00,
        0x00, 0x03, 0x01, 0x01, 0x00, 0x18, 0xDD, 0x8D,
        0xB0, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
        0x44, 0xAE, 0x42, 0x60, 0x82
    ];

    [Fact]
    public async Task ReadProofImage_rejects_traversal_symlink_escape_outside_root_bad_magic_bytes_oversized_files_and_cancellation()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-proof-image-");
        try
        {
            var allowedRoot = Path.Combine(temp.FullName, "proofs");
            var outsideRoot = Path.Combine(temp.FullName, "outside");
            Directory.CreateDirectory(allowedRoot);
            Directory.CreateDirectory(outsideRoot);

            var validPng = Path.Combine(allowedRoot, "ok.png");
            await File.WriteAllBytesAsync(validPng, TinyPng);

            var outsidePng = Path.Combine(outsideRoot, "secret.png");
            await File.WriteAllBytesAsync(outsidePng, TinyPng);

            var symlinkEscape = Path.Combine(allowedRoot, "escape.png");
            File.CreateSymbolicLink(symlinkEscape, outsidePng);

            var fakePng = Path.Combine(allowedRoot, "spoofed.png");
            await File.WriteAllTextAsync(fakePng, "not actually a png image");

            var nonImage = Path.Combine(allowedRoot, "notes.txt");
            await File.WriteAllTextAsync(nonImage, "plain text");

            var oversized = Path.Combine(allowedRoot, "huge.png");
            var hugeBytes = new byte[WorkflowCalls.MaxProofImageBytes + 64];
            TinyPng.CopyTo(hugeBytes, 0);
            await File.WriteAllBytesAsync(oversized, hugeBytes);

            var topics = new TopicSet();
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(1000));
            using var db = AppDatabase.Open(Path.Combine(temp.FullName, "proof.db"), time, topics);
            await using var runtime = EngineRuntime.Start(db, topics, time, new SessionLimits(() => 4, () => 8));
            var calls = new WorkflowCalls(runtime, db: db, time: time, proofRoot: allowedRoot);
            var owner = new CallContext(default, "t", Peer: new OwnerPeer());

            await Assert.ThrowsAsync<CallBadArguments>(() => calls.ReadProofImageAsync(new(""), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => calls.ReadProofImageAsync(new("relative.png"), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => calls.ReadProofImageAsync(new(allowedRoot + "/../outside/secret.png"), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => calls.ReadProofImageAsync(new(validPng + "\0"), owner));

            var outsideErr = await Assert.ThrowsAsync<CallFailed>(() => calls.ReadProofImageAsync(new(outsidePng), owner));
            Assert.Equal("path_outside_root", outsideErr.Reason);

            var symlinkErr = await Assert.ThrowsAsync<CallFailed>(() => calls.ReadProofImageAsync(new(symlinkEscape), owner));
            Assert.Equal("path_outside_root", symlinkErr.Reason);

            await Assert.ThrowsAsync<CallBadArguments>(() => calls.ReadProofImageAsync(new(fakePng), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => calls.ReadProofImageAsync(new(nonImage), owner));

            var tooLarge = await Assert.ThrowsAsync<CallFailed>(() => calls.ReadProofImageAsync(new(oversized), owner));
            Assert.Equal("too_large", tooLarge.Reason);

            var forbidden = await Assert.ThrowsAsync<CallFailed>(() =>
                calls.ReadProofImageAsync(new(validPng), new(default, "t", Peer: new PhonePeer("p1"))));
            Assert.Equal("forbidden", forbidden.Reason);

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                calls.ReadProofImageAsync(new(validPng), new(cancelled.Token, "t", Peer: new OwnerPeer())));

            var ok = await calls.ReadProofImageAsync(new(validPng), owner);
            Assert.Equal("image/png", ok.MimeType);
            Assert.Equal(TinyPng.Length, ok.ByteLength);
            Assert.Equal(TinyPng, Convert.FromBase64String(ok.DataBase64));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
