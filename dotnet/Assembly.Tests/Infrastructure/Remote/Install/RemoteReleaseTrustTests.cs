using System.Diagnostics;
using System.Text;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Remote.Install;

namespace Assembly.Tests.Infrastructure.Remote;

public sealed class RemoteReleaseTrustTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Infrastructure/Remote/Install/Fixtures", name));

    [Fact]
    public void Accepts_a_real_signature_the_old_pipeline_published_with_the_pinned_key()
    {
        RemoteReleaseTrust.Verify(Fixture("old-release.download.json"), Fixture("old-release.download.json.sig"));
    }

    [Fact]
    public void Refuses_changed_bytes()
    {
        var data = Fixture("old-release.download.json");
        data[20] ^= 1;
        var failed = Assert.Throws<CallFailed>(() => RemoteReleaseTrust.Verify(data, Fixture("old-release.download.json.sig")));
        Assert.Equal("release_untrusted", failed.Reason);
    }

    [Fact]
    public void Refuses_another_key()
    {
        var signer = new ReleaseSigner();
        var failed = Assert.Throws<CallFailed>(() => RemoteReleaseTrust.Verify(Fixture("old-release.download.json"), Fixture("old-release.download.json.sig"), signer.PublicKey));
        Assert.Equal("release_untrusted", failed.Reason);
    }

    [Fact]
    public void Refuses_a_changed_trusted_comment()
    {
        var signer = new ReleaseSigner();
        var data = Encoding.UTF8.GetBytes("record");
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(Encoding.UTF8.GetString(signer.Sign(data))));
        var changed = Convert.ToBase64String(Encoding.UTF8.GetBytes(text.Replace("trusted comment: file:x", "trusted comment: file:y", StringComparison.Ordinal)));
        RemoteReleaseTrust.Verify(data, signer.Sign(data), signer.PublicKey);
        Assert.Throws<CallFailed>(() => RemoteReleaseTrust.Verify(data, Encoding.UTF8.GetBytes(changed), signer.PublicKey));
    }

    [Theory]
    [InlineData("not base64 at all")]
    [InlineData("")]
    public void Refuses_a_malformed_signature(string signature)
    {
        Assert.Throws<CallFailed>(() => RemoteReleaseTrust.Verify(Fixture("old-release.download.json"), Encoding.UTF8.GetBytes(signature)));
    }

    // The app's archive is checked as it downloads, so nothing reads the whole of it into memory.
    [Fact]
    public void A_signature_checked_piece_by_piece_as_it_arrives_answers_the_same()
    {
        var signer = new ReleaseSigner();
        var data = new byte[200_000];
        Random.Shared.NextBytes(data);
        var signature = signer.Sign(data);

        var whole = new ReleaseDigest();
        foreach (var piece in data.Chunk(65_536)) whole.Add(piece);
        RemoteReleaseTrust.Verify(whole, (ReadOnlySpan<byte>)signature, signer.PublicKey);

        var changed = new ReleaseDigest();
        foreach (var piece in data.Chunk(65_536)) changed.Add(piece);
        changed.Add([0]);
        Assert.Equal("release_untrusted", Assert.Throws<CallFailed>(() => RemoteReleaseTrust.Verify(changed, (ReadOnlySpan<byte>)signature, signer.PublicKey)).Reason);
    }

    [Fact]
    public async Task Accepts_a_signature_produced_by_sign_release_script_with_an_encrypted_key()
    {
        var script = SignReleaseScript();
        var root = Directory.CreateTempSubdirectory("sign-release-interop-").FullName;
        try
        {
            var secretPath = Path.Combine(root, "throwaway.key");
            var publicPath = Path.Combine(root, "throwaway.pub");
            var payloadPath = Path.Combine(root, "assembly-release.tar.gz");
            var payload = new byte[80_000];
            Random.Shared.NextBytes(payload);
            await File.WriteAllBytesAsync(payloadPath, payload);

            const string passphrase = "interop-throwaway-passphrase";
            await RunNodeAsync(
                [script, "keygen", "--out-secret", secretPath, "--out-public", publicPath],
                new Dictionary<string, string> { ["ASSEMBLY_SIGNING_PRIVATE_KEY_PASSWORD"] = passphrase },
                CancellationToken.None);

            await RunNodeAsync(
                [script, "sign", payloadPath],
                new Dictionary<string, string>
                {
                    ["ASSEMBLY_SIGNING_PRIVATE_KEY"] = await File.ReadAllTextAsync(secretPath),
                    ["ASSEMBLY_SIGNING_PRIVATE_KEY_PASSWORD"] = passphrase,
                },
                CancellationToken.None);

            var publicKey = (await File.ReadAllTextAsync(publicPath)).Trim();
            var signature = await File.ReadAllBytesAsync(payloadPath + ".sig");
            RemoteReleaseTrust.Verify(payload, signature, publicKey);

            payload[42] ^= 1;
            var failed = Assert.Throws<CallFailed>(() => RemoteReleaseTrust.Verify(payload, signature, publicKey));
            Assert.Equal("release_untrusted", failed.Reason);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string SignReleaseScript()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "scripts", "sign-release.ts");
            if (File.Exists(candidate)) return candidate;
        }
        throw new InvalidOperationException("Could not locate scripts/sign-release.ts above test output directory.");
    }

    private static async Task RunNodeAsync(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var start = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (key, value) in env) start.Environment[key] = value;

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start node.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await Task.WhenAll(stdoutTask, stderrTask);
        Assert.True(process.ExitCode == 0, $"node sign-release.ts failed ({process.ExitCode}): {stderrTask.Result}");
    }
}
