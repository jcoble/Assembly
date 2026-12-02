using System.Text;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Remote.Install;

namespace Assembly.Tests.Infrastructure.Remote;

public sealed class RemoteReleaseTrustTests
{
    private const string LegacyTauriPublicKey = "RWQZvQJuc5RPnp9xO8+V9ppE3cCiodEFHPYqJpIMMVRhAnaxo0udp8xh";

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Infrastructure/Remote/Install/Fixtures", name));

    [Fact]
    public void Accepts_a_real_signature_the_old_pipeline_published_with_the_pinned_key()
    {
        RemoteReleaseTrust.Verify(Fixture("old-release.download.json"), Fixture("old-release.download.json.sig"), LegacyTauriPublicKey);
    }

    [Fact]
    public void Refuses_changed_bytes()
    {
        var data = Fixture("old-release.download.json");
        data[20] ^= 1;
        var failed = Assert.Throws<CallFailed>(() => RemoteReleaseTrust.Verify(data, Fixture("old-release.download.json.sig"), LegacyTauriPublicKey));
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

    // Shared deterministic throwaway encrypted-key vector produced by scripts/sign-release.ts
    // (also re-derived byte-for-byte in scripts/sign-release.test.ts), so ci/dotnet stays Node-free.
    [Fact]
    public void Accepts_a_signature_produced_by_sign_release_script_with_an_encrypted_key()
    {
        const string publicKey = "RWSfimCQhqx87w6uLP29heKKd/5ZYpHrObCckZJX3HF46fDlMAKXq0/X";
        var payload = Encoding.UTF8.GetBytes("assembly-sign-release-interop-vector\n");
        var signature = Encoding.UTF8.GetBytes(
            "dW50cnVzdGVkIGNvbW1lbnQ6IHNpZ25hdHVyZSBmcm9tIGFzc2VtYmx5IHNlY3JldCBrZXkKUlVTZmltQ1FocXg4N3c1QlhQbXEyaUt4VnFUVzc3UytCQlcxY2tsTzl6UVhRSjBEalBwMmY3dnZoNko4RE5DYmtzYnQ2Rk12WWNHTWVpQlg3a3psbVlZZ0cvUGZPYWptMUFzPQp0cnVzdGVkIGNvbW1lbnQ6IHRpbWVzdGFtcDoxNzk2MTUzMDAwCWZpbGU6YXNzZW1ibHktcmVsZWFzZS50YXIuZ3oKNGQ4OEFseFM4THJ1WnQvQVl5TGc4aWxVVUE2enlFL1NSUmxYMkwvYTJUWDJtUWNQOUFHNTBNMkhvVk82U3hjSkwwQ1BNOXZjN3FIc2wvdDRIeGF1Q1E9PQo=");

        RemoteReleaseTrust.Verify(payload, signature, publicKey);

        payload[0] ^= 1;
        var failed = Assert.Throws<CallFailed>(() => RemoteReleaseTrust.Verify(payload, signature, publicKey));
        Assert.Equal("release_untrusted", failed.Reason);
    }

    [Fact]
    public void Accepts_a_real_signature_made_with_the_current_pinned_signing_key()
    {
        var payload = Encoding.UTF8.GetBytes("assembly-pinned-signing-key-check\n");
        var signature = Encoding.UTF8.GetBytes(
            "dW50cnVzdGVkIGNvbW1lbnQ6IHNpZ25hdHVyZSBmcm9tIGFzc2VtYmx5IHNlY3JldCBrZXkKUlVSKzRSZWtCN1czdSthQkZ2K2poaWhMdUZScjhERUdnQkxoV3VWOVlmZWVIeXIrQjdCTHhGY2I2M2xxdy9vUmdFVjB2OXk2OThDKzIrcXpsdk95dHgrdFAweEJONHJnVGc0PQp0cnVzdGVkIGNvbW1lbnQ6IHRpbWVzdGFtcDoxNzk2MTU4NTMzCWZpbGU6a2V5LWNoZWNrLnR4dAp6dXBvcUZkckoydk94ZmpsemJDdnlLUFRXeDk2VjdTbjBrUG4wblFXVWJPUi9mazUzMDJXNEVhcnFyS29kdExLQzZpbFlGbk5CVCtycnl0MzJHV3VCQT09Cg==");

        RemoteReleaseTrust.Verify(payload, signature);

        payload[0] ^= 1;
        var failed = Assert.Throws<CallFailed>(() => RemoteReleaseTrust.Verify(payload, signature));
        Assert.Equal("release_untrusted", failed.Reason);
    }
}
