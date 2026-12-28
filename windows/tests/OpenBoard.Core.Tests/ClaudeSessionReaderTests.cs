using System.Diagnostics;
using System.Text.Json;
using OpenBoard.Core;
using Xunit;

namespace OpenBoard.Core.Tests;

/// Session files as Claude Code writes them, made here by hand: one JSON record per line, of which
/// the reader knows a few and passes over the rest.
public class ClaudeSessionReaderTests : IDisposable
{
    private static readonly DateTime Noon = new(2026, 12, 28, 12, 0, 45, DateTimeKind.Utc);

    private readonly string root = Path.Combine(Path.GetTempPath(), "openboard-claude-" + Guid.NewGuid().ToString("N"));
    private readonly string projects;
    private readonly string tree;
    private readonly string folder;

    public ClaudeSessionReaderTests()
    {
        projects = Path.Combine(root, "claude", "projects");
        tree = Path.Combine(root, "work", "my app");
        folder = ClaudeSessionReader.FolderName(tree);
        Directory.CreateDirectory(projects);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
    }

    private ClaudeSessionReader Reader() => new(projects);

    private static string Json(Dictionary<string, object?> record) => JsonSerializer.Serialize(record);

    private string User(object content, string? cwd = "", string? branch = null, string? flag = null)
    {
        var record = new Dictionary<string, object?>
        {
            ["parentUuid"] = null, ["isSidechain"] = false, ["type"] = "user",
            ["message"] = new Dictionary<string, object?> { ["role"] = "user", ["content"] = content },
            ["cwd"] = cwd == "" ? tree : cwd, ["gitBranch"] = branch, ["sessionId"] = "s",
        };
        if (flag is not null) record[flag] = true;
        return Json(record);
    }

    private static string Titled(string title, string kind = "custom-title", string field = "customTitle") =>
        Json(new() { ["type"] = kind, [field] = title, ["sessionId"] = "s" });

    private static string Assistant(string text, string? branch = null) =>
        Json(new() { ["type"] = "assistant", ["message"] = new Dictionary<string, object?> { ["content"] = text }, ["gitBranch"] = branch });

    private string Write(string id, DateTime written, params string[] lines) => WriteIn(folder, id, written, lines);

    private string WriteIn(string name, string id, DateTime written, params string[] lines)
    {
        var directory = Directory.CreateDirectory(Path.Combine(projects, name)).FullName;
        var path = Path.Combine(directory, id + ".jsonl");
        File.WriteAllText(path, string.Concat(lines.Select(line => line + "\n")));
        File.SetLastWriteTimeUtc(path, written);
        return path;
    }

    [Fact]
    public void FolderNameTurnsEveryOtherCharacterIntoADash()
    {
        Assert.Equal("D--projects-openboard", ClaudeSessionReader.FolderName(@"D:\projects\openboard"));
        Assert.Equal("D--projects-openboard", ClaudeSessionReader.FolderName("D:/projects/openboard/"));
        Assert.Equal("-home-me-my-app-v2-0", ClaudeSessionReader.FolderName("/home/me/my app_v2.0"));
        Assert.Equal("C--Users---", ClaudeSessionReader.FolderName(@"C:\Users\名前"));
    }

    [Fact]
    public void ReadsTitleBranchPromptAndTimeTheLatestFirst()
    {
        Write("older", Noon.AddHours(-3),
            User("Fix the header", branch: "main"),
            Assistant("On it.", "main"),
            Titled("Header fix"));
        Write("newer", Noon,
            Json(new() { ["type"] = "tools-used", ["tools"] = new[] { "Read" } }),
            User("Work on OpenBoard work item WEB-4: Fix the redirect loop\n\nOpenBoard is my local task board.", branch: "main"),
            Titled("Fix redirect loop"),
            Assistant("Claimed.", "web-4-redirect"),
            Titled("Fix the HTTPS redirect loop"),
            Json(new() { ["type"] = "last-prompt", ["lastPrompt"] = "go on" }));

        var sessions = Reader().For(tree);

        Assert.Equal(new[] { "newer", "older" }, sessions.Select(session => session.Id));
        Assert.Equal("Fix the HTTPS redirect loop", sessions[0].Title);
        Assert.Equal("web-4-redirect", sessions[0].Branch);
        Assert.StartsWith("Work on OpenBoard work item WEB-4: Fix the redirect loop\n", sessions[0].Prompt);
        // To the minute, so a session at work doesn't change on every read.
        Assert.Equal(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), sessions[0].LastActive);
        Assert.Equal(new ClaudeSessionInfo("older", "Header fix", "Fix the header", "main",
            new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()), sessions[1]);
        Assert.Single(Reader().For(tree, limit: 1));
    }

    [Fact]
    public void AGivenTitleBeatsClaudesOwnAndWithoutOneThePromptStandsIn()
    {
        Write("given", Noon, User("One"), Titled("Mine"), Titled("Claude's", "ai-title", "aiTitle"));
        Write("made", Noon.AddMinutes(-1), User("Two"), Titled("Claude's", "ai-title", "aiTitle"));
        Write("summed", Noon.AddMinutes(-2), User("Three"), Titled("  A summary\n of it ", "summary", "summary"));
        Write("prompted", Noon.AddMinutes(-3),
            User("<command-name>/review</command-name>\n\nLook at   the board code\nand the tests"));
        Write("long", Noon.AddMinutes(-4), User(new string('x', 70) + " " + new string('y', 70)));
        Write("bare", Noon.AddMinutes(-5), Assistant("Hello"));

        var titles = Reader().For(tree).ToDictionary(session => session.Id, session => session.Title);

        Assert.Equal("Mine", titles["given"]);
        Assert.Equal("Claude's", titles["made"]);
        Assert.Equal("A summary of it", titles["summed"]);
        Assert.Equal("/review", titles["prompted"]);
        Assert.Equal(new string('x', 70) + " " + new string('y', 9) + "…", titles["long"]);
        Assert.Equal(ClaudeSessionReader.Untitled, titles["bare"]);
    }

    [Fact]
    public void TheFirstPromptIsTheFirstOneSomeoneTyped()
    {
        Write("typed", Noon,
            User("A note the app added about WEB-1", flag: "isMeta"),
            User("A subagent's turn about WEB-2", flag: "isSidechain"),
            User("An earlier conversation about WEB-3", flag: "isCompactSummary"),
            User(new object[] { new Dictionary<string, object?> { ["type"] = "tool_result", ["content"] = "WEB-5" } }),
            User("   "),
            User(new object[]
            {
                new Dictionary<string, object?> { ["type"] = "text", ["text"] = "Start on WEB-6" },
                new Dictionary<string, object?> { ["type"] = "image", ["source"] = "…" },
                new Dictionary<string, object?> { ["type"] = "text", ["text"] = "and tell me" },
            }),
            User("Now WEB-7"));
        Write("pasted", Noon.AddMinutes(-1), User(new string('p', 5000)));

        var sessions = Reader().For(tree);

        Assert.Equal("Start on WEB-6\nand tell me", sessions[0].Prompt);
        Assert.Equal(ClaudeSessionReader.PromptLength, sessions[1].Prompt.Length);
    }

    [Fact]
    public void OnlySessionsThatBeganInTheTreeAreListed()
    {
        var sibling = Path.Combine(root, "work", "my app-v2");
        var twin = Path.Combine(root, "work", "my-app");
        Assert.Equal(folder, ClaudeSessionReader.FolderName(twin));
        Assert.Equal(folder + "-v2", ClaudeSessionReader.FolderName(sibling));

        Write("here", Noon, User("One"));
        Write("backslashed", Noon.AddMinutes(-1), User("Two", cwd: tree.Replace('/', '\\').ToUpperInvariant() + "\\"));
        Write("silent", Noon.AddMinutes(-2), User("Three", cwd: null));
        Write("twin", Noon.AddMinutes(-3), User("Four", cwd: twin));
        WriteIn(folder + "-src", "inside", Noon.AddMinutes(-4), User("Five", cwd: Path.Combine(tree, "src")));
        WriteIn(folder + "-src", "inside-silent", Noon.AddMinutes(-5), User("Six", cwd: null));
        WriteIn(folder + "-v2", "sibling", Noon.AddMinutes(-6), User("Seven", cwd: sibling));
        WriteIn("elsewhere", "other", Noon.AddMinutes(-7), User("Eight"));

        Assert.Equal(new[] { "here", "backslashed", "silent", "inside" }, Reader().For(tree).Select(session => session.Id));
        // The same tree, however its path is written.
        Assert.Equal(4, Reader().For(tree + Path.DirectorySeparatorChar).Count);
        Assert.Equal(new[] { "sibling" }, Reader().For(sibling).Select(session => session.Id));
    }

    [Fact]
    public void AFileItCannotMakeSenseOfGivesLessOrNothingAndNeverAnError()
    {
        Assert.Empty(new ClaudeSessionReader(Path.Combine(root, "missing")).For(tree));
        Assert.Empty(Reader().For("  "));
        Assert.Empty(Reader().For(tree));

        Write("empty", Noon);
        Write("garbage", Noon.AddMinutes(-1), "not json", "[1, 2, 3]", "\"text\"", "{\"type\":", "\u0000\u0001\u0002");
        Write("odd", Noon.AddMinutes(-2),
            Json(new() { ["type"] = "user", ["message"] = "not an object", ["cwd"] = 7 }),
            Json(new() { ["type"] = "user", ["message"] = new Dictionary<string, object?> { ["content"] = 5 } }),
            Json(new() { ["type"] = "custom-title", ["customTitle"] = new[] { "a list" } }),
            Json(new() { ["type"] = 12, ["gitBranch"] = false }));
        var cut = Write("cut", Noon.AddMinutes(-3), User("Whole"), Titled("Kept"));
        File.AppendAllText(cut, "{\"type\":\"custom-title\",\"customTitle\":\"Half writ");
        File.SetLastWriteTimeUtc(cut, Noon.AddMinutes(-3));
        Directory.CreateDirectory(Path.Combine(projects, folder, "a-folder.jsonl"));
        File.WriteAllText(Path.Combine(projects, folder, "notes.txt"), "not a session");

        var sessions = Reader().For(tree);

        Assert.Equal(new[] { "empty", "garbage", "odd", "cut" }, sessions.Select(session => session.Id));
        Assert.All(sessions.Take(3), session =>
        {
            Assert.Equal(ClaudeSessionReader.Untitled, session.Title);
            Assert.Equal("", session.Prompt);
            Assert.Equal("", session.Branch);
        });
        Assert.Equal("Kept", sessions[3].Title);
    }

    [Fact]
    public void ALongTranscriptIsReadAtItsStartAndItsEnd()
    {
        var filler = Enumerable.Range(0, 400).Select(i => Assistant(new string('a', 1000))).ToArray();
        Assert.True(filler.Sum(line => line.Length) > ClaudeSessionReader.TailBytes * 2);
        var huge = Assistant(new string('b', ClaudeSessionReader.LineBytes + 1000));

        // The first prompt comes after a line too long to keep; the title and branch are at the very end.
        Write("ends", Noon, new[] { huge, User("Start on WEB-9", branch: "main") }.Concat(filler)
            .Append(Assistant("Done", "web-9")).Append(Titled("Finished WEB-9")).ToArray());
        // A title too far from the end isn't looked for: the prompt stands in.
        Write("early", Noon.AddMinutes(-1), new[] { User("Tidy the tests"), Titled("Out of reach") }.Concat(filler).ToArray());

        var sessions = Reader().For(tree);

        Assert.Equal(new ClaudeSessionInfo("ends", "Finished WEB-9", "Start on WEB-9", "web-9", sessions[0].LastActive), sessions[0]);
        Assert.Equal("Tidy the tests", sessions[1].Title);
        Assert.Equal("", sessions[1].Branch);
    }

    [Fact]
    public void AFileThatChangedIsReadAgain()
    {
        var reader = Reader();
        var path = Write("growing", Noon, User("A note", flag: "isMeta"));
        Assert.Equal((ClaudeSessionReader.Untitled, ""), (reader.For(tree)[0].Title, reader.For(tree)[0].Prompt));

        // The prompt arrives, then a title, then another: each read goes on from where the last stopped.
        File.AppendAllText(path, User("Work on WEB-2", branch: "main") + "\n");
        File.SetLastWriteTimeUtc(path, Noon.AddMinutes(1));
        Assert.Equal(new ClaudeSessionInfo("growing", "Work on WEB-2", "Work on WEB-2", "main",
            new DateTimeOffset(Noon.AddMinutes(1)).ToUnixTimeMilliseconds() / 60_000 * 60_000), reader.For(tree)[0]);

        File.AppendAllText(path, Titled("First title") + "\n" + Assistant("…", "web-2") + "\n" + Titled("Second title") + "\n");
        File.SetLastWriteTimeUtc(path, Noon.AddMinutes(2));
        var grown = reader.For(tree)[0];
        Assert.Equal(("Second title", "Work on WEB-2", "web-2"), (grown.Title, grown.Prompt, grown.Branch));

        // A shorter file under the same name is another session: nothing of the old one is kept.
        File.WriteAllText(path, User("Other work") + "\n");
        File.SetLastWriteTimeUtc(path, Noon.AddMinutes(3));
        var replaced = reader.For(tree)[0];
        Assert.Equal(("Other work", "Other work", ""), (replaced.Title, replaced.Prompt, replaced.Branch));

        File.Delete(path);
        Assert.Empty(reader.For(tree));
    }

    [Fact]
    public void NamedFindsWholeWorkItemIdsOnly()
    {
        Assert.Equal(new long[] { 12, 3 }, ClaudeSessionReader.Named("Work on WEB-12: see web-3, then WEB-12 again", "WEB"));
        Assert.Equal(new long[] { 1 }, ClaudeSessionReader.Named("(WEB-1) but not WEB-12a, MYWEB-13, WEB- or WEB-x", "WEB"));
        Assert.Equal(new long[] { 7 }, ClaudeSessionReader.Named("claim WEB-7 --agent claude", "web"));
        Assert.Empty(ClaudeSessionReader.Named("WEB-1", ""));
        Assert.Empty(ClaudeSessionReader.Named("", "WEB"));
    }

    [Fact]
    public void ModelShowsTheOpenProjectsSessionsAndTheItemsTheyName()
    {
        using var temp = new TempStore();
        var project = temp.Store.CreateProject("Web");
        var other = temp.Store.CreateProject("Docs");
        var lane = temp.Store.Lanes(project.Id).First(lane => lane.Status == TaskStatus.Todo);
        var first = temp.Store.CreateTask(lane.Id, "Fix the header", false);
        var second = temp.Store.CreateTask(lane.Id, "Fix the footer", false);
        var model = temp.Model();
        var reloads = 0;
        model.Reloaded += () => reloads++;

        // No project open, then a project with no working tree: nothing to read.
        Assert.Null(model.ClaudeSessionsSource());
        model.Destination = Destination.Project(project.Id);
        Assert.Null(model.ClaudeSessionsSource());

        var linked = Directory.CreateDirectory(Path.Combine(temp.Folder, "tree")).FullName;
        using (var git = Process.Start(new ProcessStartInfo("git")
        {
            ArgumentList = { "init", "--quiet" }, WorkingDirectory = linked, UseShellExecute = false,
        })!)
        {
            git.WaitForExit();
            Assert.Equal(0, git.ExitCode);
        }
        temp.Store.SetRepository(project.Id, linked);
        var source = model.ClaudeSessionsSource();
        Assert.Equal((project.Id, temp.Store.Repository(project.Id)), source);

        // What Start in Claude opens begins with the prompt that names the item.
        var command = Path.Combine(temp.Folder, "openboard");
        WriteIn(ClaudeSessionReader.FolderName(source!.Value.Repository), "started", Noon,
            User(ClaudeSession.Prompt(model.Identifier(first), first.Title, command), cwd: source.Value.Repository),
            Titled("Header fix"));
        WriteIn(ClaudeSessionReader.FolderName(source.Value.Repository), "loose", Noon.AddHours(-1),
            User("Tidy the repo", cwd: source.Value.Repository));
        var sessions = Reader().For(source.Value.Repository);
        Assert.Equal(new[] { "started", "loose" }, sessions.Select(session => session.Id));

        reloads = 0;
        Assert.False(model.SetClaudeSessions(other.Id, sessions));
        model.IsDragging = true;
        Assert.False(model.SetClaudeSessions(project.Id, sessions));
        model.IsDragging = false;
        Assert.Empty(model.ClaudeSessionsIn(project));
        Assert.Equal(0, reloads);

        Assert.True(model.SetClaudeSessions(project.Id, sessions));
        Assert.False(model.SetClaudeSessions(project.Id, Reader().For(source.Value.Repository)));
        Assert.Equal(1, reloads);
        Assert.Equal(sessions, model.ClaudeSessionsIn(project));
        Assert.Equal(new[] { "started" }, model.ClaudeSessionsFor(first).Select(session => session.Id));
        Assert.Empty(model.ClaudeSessionsFor(second));
        Assert.Equal(first.Id, model.TaskNamedBy(sessions[0])?.Id);
        Assert.Null(model.TaskNamedBy(sessions[1]));

        // Another project open: the first one's sessions aren't its own.
        model.Destination = Destination.Project(other.Id);
        Assert.Empty(model.ClaudeSessionsIn(project));
        Assert.Empty(model.ClaudeSessionsIn(other));
        Assert.Empty(model.ClaudeSessionsFor(first));
        model.Destination = Destination.Project(project.Id);
        Assert.Equal(2, model.ClaudeSessionsIn(project).Count);

        // No working tree any more: the window hands over none.
        temp.Store.SetRepository(project.Id, null);
        Assert.Null(model.ClaudeSessionsSource());
        Assert.True(model.SetClaudeSessions(null, sessions));
        Assert.Empty(model.ClaudeSessionsIn(project));
    }
}
