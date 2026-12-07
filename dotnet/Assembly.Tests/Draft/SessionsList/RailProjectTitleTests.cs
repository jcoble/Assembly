using System.Text.Json;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Projects;
using Assembly.Tests.Support;
using Microsoft.Extensions.Time.Testing;
using static Assembly.Application.Features.Chat.Sessions.SessionsFeature;

namespace Assembly.Tests.Draft.SessionsList;

public sealed class RailProjectTitleTests : IDisposable
{
    private readonly TempDatabase _file = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.FromUnixTimeMilliseconds(1_000_000));
    private readonly RecordingTopics _topics = new();
    private readonly AppDatabase _db;
    private readonly ProjectStore _projects;
    private readonly ProjectRoots _roots;
    private readonly SessionStore _sessions;

    public RailProjectTitleTests()
    {
        _db = AppDatabase.Open(_file.Path, _time, _topics);
        RowStore.Open(_db);
        global::Assembly.Engine.Persistence.EngineSchema.Open(_db, _time.GetUtcNow().ToUnixTimeMilliseconds());
        _projects = new ProjectStore(_db, _time);
        _roots = new ProjectRoots(_projects);
        _sessions = SessionStore.Open(_db, _time, "checkouts");
        _sessions.BindProjects(_roots);
        _projects.BindChanged(_sessions.ProjectChanged);
    }

    [Fact]
    public void Rail_uses_project_title_keeps_one_to_one_group_keys_preserves_folding_and_matches_project_title_in_filter()
    {
        var localProject = _db.Writer.Write("test.add", s => _projects.AddOrRestore(s, "local", "/work/alpha", "Harbor Core", null, explicitTitle: true).Project);
        var remoteProject = _db.Writer.Write("test.add", s => _projects.AddOrRestore(s, "workbox-test", "/work/alpha", "Remote Alpha", null, explicitTitle: true).Project);

        // Linked session + unlinked legacy session on the exact same repo_url AND same path on a second machine.
        var linkedId = _sessions.Create("claude", "/work/alpha", workingFolder: "/work/alpha").SessionId;
        _sessions.SetTitle(linkedId, "Chat One", "user");
        _db.Writer.Write("test.link_local", s => s.Execute(
            "UPDATE session_info SET project_id=$pid, is_bare=0 WHERE session_id=$sid",
            new SqlArg("$pid", localProject.Id), new SqlArg("$sid", linkedId)));
        var unlinkedId = _sessions.Create("claude", "/work/alpha").SessionId;
        _sessions.SetTitle(unlinkedId, "Legacy Chat", "user");
        var remoteId = _sessions.Add(Guid.NewGuid().ToString("N"), "codex", "/work/alpha", "workbox-test").SessionId;
        _sessions.SetTitle(remoteId, "Remote Chat", "user");
        _db.Writer.Write("test.link_remote", s => s.Execute(
            "UPDATE session_info SET project_id=$pid, is_bare=0 WHERE session_id=$sid",
            new SqlArg("$pid", remoteProject.Id), new SqlArg("$sid", remoteId)));

        var rail = _sessions.Rail(new RailArgs(GroupBy: new(false, true), Sort: "recent", Dir: "desc", Limit: 50));
        var headers = rail.Sessions.Where(item => item.Kind == "project").ToArray();

        // Strictly zero duplicate project: session_id rows across linked + unlinked + multi-machine sessions sharing /work/alpha!
        Assert.Equal(headers.Length, headers.Select(h => h.SessionId).Distinct(StringComparer.Ordinal).Count());
        var sharedHeader = Assert.Single(headers, h => h.RepoUrl == "/work/alpha");
        Assert.Equal("Harbor Core", sharedHeader.Group);
        Assert.Equal(3, sharedHeader.Count);
        Assert.Equal("project:::/work/alpha", sharedHeader.SessionId);

        // Filtering by remote location surfaces the remote project's own custom title ("Remote Alpha").
        var remoteRail = _sessions.Rail(new RailArgs(Locations: ["remote"], GroupBy: new(false, true), Limit: 50));
        var remoteHeader = Assert.Single(remoteRail.Sessions, item => item.Kind == "project" && item.RepoUrl == "/work/alpha");
        Assert.Equal("Remote Alpha", remoteHeader.Group);
        Assert.Equal(1, remoteHeader.Count);

        // Folding uses the preserved repo_url fold key and still shows the canonical project title.
        var folded = _sessions.Rail(new RailArgs(GroupBy: new(false, true), Folded: ["::/work/alpha"], Anchor: "project:::/work/alpha", Limit: 50));
        var foldedHeader = folded.Sessions[0];
        Assert.Equal("Harbor Core", foldedHeader.Group);
        Assert.Equal(3, foldedHeader.Count);
        Assert.DoesNotContain(folded.Sessions, entry => entry.SessionId == linkedId || entry.SessionId == unlinkedId || entry.SessionId == remoteId);

        // Filter searches projects.title even when neither session title nor folder path contains the query.
        var filtered = _sessions.Rail(new RailArgs(Filter: "Harbor", GroupBy: new(false, true), Limit: 50));
        Assert.Contains(filtered.Sessions, entry => entry.SessionId == linkedId);
        Assert.DoesNotContain(filtered.Sessions, entry => entry.SessionId == remoteId);
    }

    [Fact]
    public void Project_rename_and_explicit_retitle_publish_sessionRail_and_republish_linked_sessions_with_updated_projectTitle()
    {
        var project = _db.Writer.Write("test.add", s => _projects.AddOrRestore(s, "local", "/work/beta", "Beta One", null, explicitTitle: true).Project);
        var sessionId = _sessions.Create("claude", "/work/beta", workingFolder: "/work/beta").SessionId;
        _sessions.SetTitle(sessionId, "S1", "user");
        _db.Writer.Write("test.link_beta", s => s.Execute(
            "UPDATE session_info SET project_id=$pid, is_bare=0 WHERE session_id=$sid",
            new SqlArg("$pid", project.Id), new SqlArg("$sid", sessionId)));
        Assert.Equal("Beta One", _sessions.Item(_sessions.Get(sessionId)!).ProjectTitle);

        _topics.Published.Clear();
        _db.Writer.Write("test.rename", s => _projects.Rename(s, project.Id, "Beta Renamed"));

        Assert.Contains(_topics.Published, row => row.Topic == "sessionRail" && row.Key == $"project:{project.Id}");
        var sessionEvent = Assert.Single(_topics.Published, row => row.Topic == "sessions" && row.Key == sessionId);
        using var doc = JsonDocument.Parse(sessionEvent.Json);
        Assert.Equal("Beta Renamed", doc.RootElement.GetProperty("projectTitle").GetString());
        Assert.Equal("Beta Renamed", _sessions.Item(_sessions.Get(sessionId)!).ProjectTitle);

        _topics.Published.Clear();
        _db.Writer.Write("test.retitle", s => _projects.AddOrRestore(s, "local", "/work/beta", "Beta Retitled", null, explicitTitle: true));
        Assert.Contains(_topics.Published, row => row.Topic == "sessionRail" && row.Key == $"project:{project.Id}");
        Assert.Contains(_topics.Published, row => row.Topic == "sessions" && row.Key == sessionId && row.Json.Contains("\"projectTitle\":\"Beta Retitled\""));
    }

    [Fact]
    public void Desktop_hydrates_remote_SessionItem_ProjectTitle_from_local_IProjectRoots_when_remote_sends_null()
    {
        var remoteProject = _db.Writer.Write("test.add", s => _projects.AddOrRestore(s, "workbox-test", "/remote/harbor", "Workbox Harbor", null, explicitTitle: true).Project);
        var remoteSessionId = Guid.NewGuid().ToString("N");
        _sessions.Add(remoteSessionId, "codex", "/remote/harbor", "workbox-test");
        _sessions.SetTitle(remoteSessionId, "Remote Task", "user");
        _db.Writer.Write("test.link", s => s.Execute(
            "UPDATE session_info SET project_id=$pid, is_bare=0 WHERE session_id=$sid",
            new SqlArg("$pid", remoteProject.Id), new SqlArg("$sid", remoteSessionId)));

        // Simulate remote host pushing a SessionItem where ProjectTitle is null (ServeRun has an empty ProjectStore).
        var incoming = new SessionItem(remoteSessionId, "codex", "/remote/harbor", "Remote Task", "workbox-test", null, null,
            _time.GetUtcNow().ToUnixTimeMilliseconds(), "idle", null, false, 0, false, false, null, null, null,
            ProjectId: remoteProject.Id, CheckoutRoot: "/remote/harbor")
        { ProjectTitle = null };
        _topics.Published.Clear();
        _sessions.ApplyRemote(incoming);

        var hydrated = _sessions.Item(_sessions.Get(remoteSessionId)!);
        Assert.Equal("Workbox Harbor", hydrated.ProjectTitle);
        var published = Assert.Single(_topics.Published, row => row.Topic == "sessions" && row.Key == remoteSessionId);
        using var doc = JsonDocument.Parse(published.Json);
        Assert.Equal("Workbox Harbor", doc.RootElement.GetProperty("projectTitle").GetString());
    }

    public void Dispose()
    {
        _db.Dispose();
        _file.Dispose();
    }
}
