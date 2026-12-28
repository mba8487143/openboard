using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenBoard.Core;

/// A Claude Code session kept on this computer, as far as the board shows it: its title, the start of
/// the prompt it began with, the Git branch it was last on, and when it last wrote (Unix
/// milliseconds, to the minute, so a session at work changes this once a minute and not on every read).
public sealed record ClaudeSessionInfo(string Id, string Title, string Prompt, string Branch, long LastActive);

/// Reads the Claude Code sessions kept on this computer for a working tree, with no MCP server and no
/// command line: the transcripts in `~/.claude/projects/<folder>/<session id>.jsonl`. It only reads.
///
/// Where the files are kept is documented. What is inside them is not, and changes between versions,
/// so this looks for a few fields and passes over the rest: a file it can't make sense of gives a
/// session with less to show, or none, and never an error.
///
/// A transcript runs to tens of megabytes, so only its start (up to the first prompt, which never
/// changes) and its end (the latest title and branch) are read, and a file that hasn't changed isn't
/// read again.
public sealed class ClaudeSessionReader
{
    /// How much of a file's end is read for its latest title and branch.
    public const int TailBytes = 128 * 1024;
    /// How far into a file its first prompt is looked for.
    public const int HeadBytes = 4 * 1024 * 1024;
    /// A longer line holds no title, branch, or typed prompt: it is passed over unread.
    public const int LineBytes = 512 * 1024;
    /// How much of the first prompt is kept: enough to name a work item and to stand in for a title.
    public const int PromptLength = 600;
    public const int TitleLength = 120;
    public const string Untitled = "Untitled session";

    /// Claude Code cuts a longer folder name short and adds a hash of the whole path.
    private const int LongName = 200;

    private sealed class Entry
    {
        public long Length;
        public DateTime Written;
        public long HeadOffset;
        public bool HeadDone;
        public string? Folder;
        public string? Prompt;
        public string? Titled;
        public string? Branch;
    }

    private readonly string root;
    private readonly Dictionary<string, Entry> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();

    public ClaudeSessionReader(string? root = null) => this.root = root ?? DefaultRoot();

    /// `projects` in Claude Code's own folder: `~/.claude`, or where `CLAUDE_CONFIG_DIR` says.
    public static string DefaultRoot()
    {
        var configured = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var home = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude")
            : configured.Trim();
        return Path.Combine(home, "projects");
    }

    /// The folder Claude Code keeps a working directory's sessions in: the path with every character
    /// that isn't an ASCII letter or digit turned into a dash (`D:\projects\app` is `D--projects-app`).
    /// Two paths can share a name, so a session is checked against the folder it says it began in.
    public static string FolderName(string path)
    {
        var trimmed = path.Trim().TrimEnd('/', '\\');
        return string.Create(trimmed.Length, trimmed, static (name, source) =>
        {
            for (var i = 0; i < source.Length; i++) name[i] = char.IsAsciiLetterOrDigit(source[i]) ? source[i] : '-';
        });
    }

    /// The numbers of the work items a text names with a project's key (`WEB-12`), in the order they
    /// come, each once. A whole word only: `WEB-1` is not in `WEB-12`, nor `WEB-12` in `MYWEB-12`.
    public static IReadOnlyList<long> Named(string text, string key)
    {
        var numbers = new List<long>();
        if (key.Length == 0) return numbers;
        var prefix = key + "-";
        for (var at = text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase); at >= 0;
             at = text.IndexOf(prefix, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            if (at > 0 && char.IsLetterOrDigit(text[at - 1])) continue;
            var end = at + prefix.Length;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            if (end == at + prefix.Length || (end < text.Length && char.IsLetterOrDigit(text[end]))) continue;
            if (long.TryParse(text.AsSpan(at + prefix.Length, end - at - prefix.Length), out var number) && !numbers.Contains(number))
                numbers.Add(number);
        }
        return numbers;
    }

    /// The sessions that began in a working tree or in a folder inside it, the latest first.
    public IReadOnlyList<ClaudeSessionInfo> For(string repository, int limit = 50)
    {
        var tree = repository.Trim().TrimEnd('/', '\\');
        if (tree.Length == 0) return Array.Empty<ClaudeSessionInfo>();
        lock (gate)
        {
            var found = new List<(ClaudeSessionInfo Session, DateTime Written)>();
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folders = Folders(tree);
            foreach (var (folder, exact) in folders)
            {
                FileInfo[] files;
                try { files = new DirectoryInfo(folder).GetFiles("*.jsonl"); }
                catch (Exception error) when (IsExpected(error)) { continue; }
                foreach (var file in files)
                {
                    present.Add(file.FullName);
                    if (Read(file) is not { } entry) continue;
                    // A session that says where it began must have begun in this tree. One that doesn't say
                    // is taken on the folder's name alone, and only when the name is this tree's own.
                    if (entry.Folder is null ? !exact : !Within(entry.Folder, tree)) continue;
                    var minute = new DateTimeOffset(entry.Written).ToUnixTimeMilliseconds() / 60_000 * 60_000;
                    found.Add((new ClaudeSessionInfo(Path.GetFileNameWithoutExtension(file.Name), TitleOf(entry),
                        entry.Prompt ?? "", entry.Branch ?? "", minute), entry.Written));
                }
            }
            foreach (var gone in cache.Keys.Where(path => !present.Contains(path)
                         && folders.Any(folder => IsIn(path, folder.Path))).ToList())
            {
                cache.Remove(gone);
            }
            return found.OrderByDescending(item => item.Written)
                .ThenBy(item => item.Session.Id, StringComparer.Ordinal)
                .Take(limit).Select(item => item.Session).ToList();
        }
    }

    /// The folders that can hold the tree's sessions: the one named for it, the ones named for
    /// folders inside it, and, for a path long enough to be cut short, the ones that start like it.
    private List<(string Path, bool Exact)> Folders(string tree)
    {
        var folders = new List<(string, bool)>();
        var name = FolderName(tree);
        string[] all;
        try { all = Directory.GetDirectories(root); }
        catch (Exception error) when (IsExpected(error)) { return folders; }
        foreach (var path in all)
        {
            var folder = Path.GetFileName(path);
            var exact = folder.Equals(name, StringComparison.OrdinalIgnoreCase);
            if (exact || folder.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase)
                || (name.Length > LongName && folder.StartsWith(name[..LongName], StringComparison.OrdinalIgnoreCase)))
            {
                folders.Add((path, exact));
            }
        }
        return folders;
    }

    private static bool IsIn(string file, string folder) =>
        string.Equals(Path.GetDirectoryName(file), folder, StringComparison.OrdinalIgnoreCase);

    private static bool IsExpected(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or NotSupportedException or ArgumentException;

    /// Whether a session's folder is the tree or lies inside it, whichever way the slashes lean.
    private static bool Within(string folder, string tree)
    {
        static string Slashed(string path) => path.Trim().Replace('\\', '/').TrimEnd('/');
        var inner = Slashed(folder);
        var outer = Slashed(tree);
        return inner.Equals(outer, StringComparison.OrdinalIgnoreCase)
            || (inner.Length > outer.Length && inner[outer.Length] == '/'
                && inner.StartsWith(outer, StringComparison.OrdinalIgnoreCase));
    }

    /// What is known of a file, read again only when its size or time changed. A transcript only
    /// grows, so a shorter file is another file: what was read of the old one is dropped.
    private Entry? Read(FileInfo file)
    {
        cache.TryGetValue(file.FullName, out var known);
        if (known is not null && known.Length == file.Length && known.Written == file.LastWriteTimeUtc) return known;
        var entry = known is null || file.Length < known.Length ? new Entry() : known;
        try
        {
            // Claude writes to the file while it is read here, so it is opened sharing everything.
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            var length = stream.Length;
            if (!entry.HeadDone) ReadHead(stream, length, entry);
            ReadTail(stream, length, entry);
        }
        catch (Exception error) when (IsExpected(error))
        {
            cache.Remove(file.FullName);
            return null;
        }
        entry.Length = file.Length;
        entry.Written = file.LastWriteTimeUtc;
        cache[file.FullName] = entry;
        return entry;
    }

    /// From where the last read stopped: the folder the session began in, and its first prompt.
    private static void ReadHead(Stream stream, long length, Entry entry)
    {
        var until = Math.Min(length, HeadBytes);
        entry.HeadOffset = Lines(stream, entry.HeadOffset, until, line =>
        {
            if (Parse(line) is not { } document) return true;
            using (document)
            {
                var record = document.RootElement;
                entry.Folder ??= Text(record, "cwd");
                entry.Prompt ??= FirstPrompt(record);
            }
            return entry.Folder is null || entry.Prompt is null;
        });
        entry.HeadDone = (entry.Folder is not null && entry.Prompt is not null) || length >= HeadBytes;
    }

    /// From the end backwards: the latest title and the latest branch. A title someone gave wins over
    /// one Claude made up, and that over a summary.
    private static void ReadTail(Stream stream, long length, Entry entry)
    {
        var start = Math.Max(0, length - TailBytes);
        var buffer = new byte[(int)(length - start)];
        stream.Seek(start, SeekOrigin.Begin);
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = stream.Read(buffer, filled, buffer.Length - filled);
            if (read <= 0) break;
            filled += read;
        }
        string? given = null, made = null, summary = null, branch = null;
        var end = filled;
        while (end > 0 && (given is null || branch is null))
        {
            var newline = Array.LastIndexOf(buffer, (byte)'\n', end - 1);
            // Without a line break before it, the first line here is the rest of a longer one.
            if (newline < 0 && start > 0) break;
            var line = new ReadOnlyMemory<byte>(buffer, newline + 1, end - newline - 1);
            end = Math.Max(newline, 0);
            if (line.Length == 0 || Parse(line) is not { } document) continue;
            using (document)
            {
                var record = document.RootElement;
                switch (Text(record, "type"))
                {
                    case "custom-title": given ??= Text(record, "customTitle"); break;
                    case "ai-title": made ??= Text(record, "aiTitle"); break;
                    case "summary": summary ??= Text(record, "summary"); break;
                }
                branch ??= Text(record, "gitBranch");
            }
        }
        // A title that has moved out of the part read is kept: titles are written again as a session goes on.
        entry.Titled = given ?? made ?? summary ?? entry.Titled;
        entry.Branch = branch ?? entry.Branch;
    }

    /// Hands each whole line from `from` up to `until` to `visit`, until it returns false. Returns
    /// where the first line it didn't finish starts, to go on from when the file has grown. A line
    /// longer than `LineBytes` is passed over without being kept.
    private static long Lines(Stream stream, long from, long until, Func<ReadOnlyMemory<byte>, bool> visit)
    {
        if (from >= until) return from;
        stream.Seek(from, SeekOrigin.Begin);
        var chunk = new byte[64 * 1024];
        using var line = new MemoryStream();
        var skipping = false;
        var position = from;
        var next = from;
        while (position < until)
        {
            var read = stream.Read(chunk, 0, (int)Math.Min(chunk.Length, until - position));
            if (read <= 0) break;
            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (chunk[i] != (byte)'\n') continue;
                if (!skipping) line.Write(chunk, start, i - start);
                var goOn = skipping || line.Length == 0
                    || visit(new ReadOnlyMemory<byte>(line.GetBuffer(), 0, (int)line.Length));
                line.SetLength(0);
                skipping = false;
                start = i + 1;
                next = position + i + 1;
                if (!goOn) return next;
            }
            if (!skipping)
            {
                line.Write(chunk, start, read - start);
                if (line.Length > LineBytes)
                {
                    skipping = true;
                    line.SetLength(0);
                }
            }
            position += read;
        }
        return next;
    }

    private static JsonDocument? Parse(ReadOnlyMemory<byte> line)
    {
        try
        {
            var document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
            return null;
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement record, string name) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String && value.GetString() is { } text
            && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static bool Flag(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// The text of a prompt someone typed: not a subagent's turn, a note the app added, a summary of
    /// an earlier conversation, or a tool's answer, which are stored as user turns too.
    private static string? FirstPrompt(JsonElement record)
    {
        if (Text(record, "type") != "user" || Flag(record, "isSidechain") || Flag(record, "isMeta")
            || Flag(record, "isCompactSummary")) return null;
        if (!record.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content)) return null;
        string text;
        if (content.ValueKind == JsonValueKind.String) text = content.GetString() ?? "";
        else if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                var kind = Text(part, "type");
                if (kind == "tool_result") return null;
                if (kind == "text" && Text(part, "text") is { } words) parts.Add(words);
            }
            text = string.Join("\n", parts);
        }
        else return null;
        text = text.Trim();
        return text.Length == 0 ? null : Clip(text, PromptLength, "");
    }

    private static readonly Regex Tag = new("</?[A-Za-z][^<>]{0,200}>", RegexOptions.Compiled);
    private static readonly Regex Space = new(@"\s+", RegexOptions.Compiled);

    /// The session's title, or without one the first line of its first prompt, with the markup Claude
    /// Code wraps around commands and pasted text taken out.
    private static string TitleOf(Entry entry)
    {
        if (entry.Titled is { } titled && Space.Replace(titled, " ").Trim() is { Length: > 0 } title)
            return Clip(title, TitleLength, "…");
        var line = Tag.Replace(entry.Prompt ?? "", " ").Split('\n')
            .Select(text => Space.Replace(text, " ").Trim()).FirstOrDefault(text => text.Length > 0);
        return line is null ? Untitled : Clip(line, 80, "…");
    }

    /// Cut to a length, never between the two halves of one character.
    private static string Clip(string text, int length, string mark)
    {
        if (text.Length <= length) return text;
        var cut = char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
        return text[..cut].TrimEnd() + mark;
    }
}
