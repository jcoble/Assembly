using System.Text.Json;
using Assembly.Infrastructure.Chat;

namespace Assembly.Tests.Draft.SourceControl;

public sealed partial class GitCheckoutScopeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Branches_and_stashes_honor_checkoutPath_locally_and_remotely_without_mutating_session(bool remote)
    {
        await using var f = await Fixture.Start(remote: remote);
        // Create a stash on the linked worktree so stashes returns a distinct entry when reading the linked checkout.
        await Fixture.Run(f.Linked, "-c", "user.name=Git Test", "-c", "user.email=git@example.invalid", "stash", "push", "-m", "linked-stash");
        using var client = await f.Open();

        var ownBranches = (await f.Call(client, "branches", f.Args())).GetProperty("result");
        Assert.Contains(ownBranches.GetProperty("branches").EnumerateArray(),
            b => b.GetProperty("name").GetString() == "main" && b.GetProperty("current").GetBoolean());

        var linkedBranches = (await f.Call(client, "branches", f.Args(selected: true))).GetProperty("result");
        Assert.Contains(linkedBranches.GetProperty("branches").EnumerateArray(),
            b => b.GetProperty("name").GetString() == "linked" && b.GetProperty("current").GetBoolean());

        var ownStashes = (await f.Call(client, "stashes", f.Args())).GetProperty("result");
        Assert.Contains(ownStashes.EnumerateArray(),
            s => s.GetProperty("message").GetString()!.Contains("linked-stash", StringComparison.Ordinal));

        var linkedStashes = (await f.Call(client, "stashes", f.Args(selected: true))).GetProperty("result");
        Assert.Contains(linkedStashes.EnumerateArray(),
            s => s.GetProperty("message").GetString()!.Contains("linked-stash", StringComparison.Ordinal));

        // Session's own recorded root & branch remain completely untouched.
        Assert.Equal(f.Root, f.Owner.Sessions.Root(f.Owner.Sessions.Get(f.Session)!));
        Assert.Equal("main", (await Fixture.Run(f.Root, "branch", "--show-current")).Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderView_checkouts_and_checkout_scoped_reads_work_without_expectedSource_locally_and_remotely(bool remote)
    {
        await using var f = await Fixture.Start(remote: remote);
        f.Projects["p1"] = (remote ? "workbox-test" : "local", f.Root);
        using var client = await f.Open();
        var view = FolderView.Id("p1", f.Root);

        // git/checkouts on FolderView succeeds WITHOUT expectedSource and lists the sibling linked worktree.
        var checkouts = await f.Call(client, "checkouts", new { session = view });
        Assert.Equal("result", checkouts.GetProperty("t").GetString());
        var result = checkouts.GetProperty("result");
        Assert.Equal(f.Root, result.GetProperty("sessionRoot").GetString());
        var worktree = Assert.Single(result.GetProperty("worktrees").EnumerateArray());
        Assert.Equal(f.Linked, worktree.GetProperty("path").GetString());

        // Checkout-scoped status, branches, and stashes on FolderView succeed WITHOUT expectedSource.
        var scopedArgs = new { session = view, checkoutPath = f.Linked, expectedCheckoutRoot = f.Root };
        var status = await f.Call(client, "status", scopedArgs);
        Assert.Equal("result", status.GetProperty("t").GetString());
        Assert.Equal("linked", status.GetProperty("result").GetProperty("branch").GetString());

        var branches = await f.Call(client, "branches", scopedArgs);
        Assert.Equal("result", branches.GetProperty("t").GetString());
        Assert.Contains(branches.GetProperty("result").GetProperty("branches").EnumerateArray(),
            b => b.GetProperty("name").GetString() == "linked" && b.GetProperty("current").GetBoolean());

        var stashes = await f.Call(client, "stashes", scopedArgs);
        Assert.Equal("result", stashes.GetProperty("t").GetString());
    }
}
