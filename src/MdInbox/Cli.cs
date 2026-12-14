using System.Globalization;
using System.Reflection;
using System.Text;
using WinBackground;

namespace MdInbox;

/// <summary>Everything the command line touches outside itself, so tests can give it fakes.</summary>
public sealed class CliHost
{
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
    public Func<string, string?> Env { get; init; } = Config.Environment;
    public Func<DateOnly> Today { get; init; } = () => DateOnly.FromDateTime(DateTime.Now);

    /// <summary>The local time now, for [schedule] hours, days and end_date on a scheduled run.</summary>
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;
    public Func<ITask> Task { get; init; } = () => new ScheduledTask(Cli.TaskName, "Moves closed inbox items to the monthly archive (md-inbox archive).");
    public string ProgramDir { get; init; } = AppContext.BaseDirectory;
}

/// <summary>md-inbox: lists of items in markdown files. Exit codes: 0 done (also when git isn't installed or the folder
/// isn't a repository: saved, nothing to commit into); 1 failed; 2 settings or arguments; 3 an add, close, reopen, redate or
/// move saved in its list but not committed (don't run it again).</summary>
public static class Cli
{
    public const string Prog = "md-inbox";
    public const string TaskName = "md-inbox archive";
    public const string BackgroundExe = "md-inbox-background.exe";

    private const string Usage =
        "usage: md-inbox [-h] [--version] [--config CONFIG] {config,list,show,due,add,close,reopen,redate,move,archive,autostart} ...";

    // Explicit "\n" throughout (a raw literal would take the .cs file's line endings).
    public const string Help =
        Usage + "\n\n" +
        "md-inbox: lists of items kept in markdown files: what's open, what's due, adding and closing items, and closed\n" +
        "items archived by month.\n\n" +
        "    md-inbox list [LIST...]          the open items, numbered, under their sections (all lists if none named)\n" +
        "        --section S                  only sections whose heading contains S\n" +
        "        --tag T                      only items whose [tag] contains T\n" +
        "        --closed                     the closed items waiting for the archive instead\n" +
        "        --since DATE                 with --closed: and the archive's items closed on or after DATE\n" +
        "        --json                       as JSON, for another program (numbered the same way)\n" +
        "    md-inbox show LIST N             an item in full (N from `list`; cN for a closed one)\n" +
        "    md-inbox due [--days N]          dated items due within N days (default: the settings' due_ahead_days)\n" +
        "        --json                       as JSON, for another program\n" +
        "    md-inbox add [LIST] TEXT         add an item at the top of its section, dated today: \"[Tag] Headline. Detail\"\n" +
        "        --file F                     the item from a markdown file instead (later lines go under it)\n" +
        "        --section S                  the section (a few letters of it); else the tag's, from [tags]\n" +
        "        --date DATE                  the date it was raised (default today)\n" +
        "    md-inbox close LIST N --reason R move an item to the closed section: \"Closed (date): R.\" in front\n" +
        "    md-inbox reopen LIST cN          put a closed item back as it was, at the top of a section (cN from list --closed)\n" +
        "        --section S                  the section; else its tag's, from [tags]; else the list's first\n" +
        "        --note T                     and add \"**25 Nov 2026: reopened.** T\" at the end of it\n" +
        "    md-inbox redate LIST N DATE      move the date in an item's tag (\"[Waiting: Ann, 20 Nov 2026]\")\n" +
        "        --note T                     and add \"**18 Nov: T.** Next: <date>.\" under it\n" +
        "    md-inbox move LIST N --section S move an item to the top of a section (--bottom: the end), word for word\n" +
        "        --to LIST                    in another list\n" +
        "        --note T                     and add \"**23 Nov 2026: moved to <section>.** T\" at the end of it\n" +
        "      add, close, reopen, redate, move: --dry-run shows it and changes nothing; --no-commit skips [git]\n" +
        "    md-inbox archive [--dry-run]     move closed items past keep_days to the archive, and commit them\n" +
        "    md-inbox autostart on            run the archive daily and at logon (off, restart, status)\n" +
        "    md-inbox config                  create the settings file (if missing) and say where it is\n\n" +
        "  LIST is a file's name without .md, or enough of it to be unique.\n\n" +
        "exit codes: 0 done (with [git] but no git, or a folder that isn't a repository: saved, not committed, said\n" +
        "  once); 1 failed; 2 settings or arguments; 3 add, close, reopen, redate or move saved but the repository refused the\n" +
        "  commit: don't run it again.\n\n" +
        "options:\n" +
        "  -h, --help       show this help message and exit\n" +
        "  --version        show program's version number and exit\n" +
        "  --config CONFIG  settings file (default %APPDATA%\\md-inbox\\config.toml)\n";

    private static readonly string[] Commands = ["config", "list", "show", "due", "add", "close", "reopen", "redate", "move", "archive", "autostart"];

    public static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    internal sealed class Options
    {
        public string? Config, Section, Tag, File, Reason, Note, To;
        public string Command = "";
        public List<string> Args = [];
        public bool Closed, DryRun, NoCommit, Scheduled, Bottom, Json;
        public int? Days;
        public DateOnly? AsOf, Raised, Since;
    }

    private sealed class ArgumentsException(string message) : Exception(message);

    public static int Run(IReadOnlyList<string> argv, CliHost? host = null)
    {
        host ??= new CliHost();
        Options options;
        try
        {
            var parsed = Parse(argv, host);
            if (parsed is null)
                return 0;
            options = parsed;
        }
        catch (ArgumentsException error)
        {
            host.Err.WriteLine(Usage);
            host.Err.WriteLine($"{Prog}: error: {error.Message}");
            return 2;
        }

        try
        {
            if (options.Command == "config")
            {
                host.Out.WriteLine(MdInbox.Config.CreateDefault(options.Config ?? host.Env(MdInbox.Config.EnvConfig), host.Env));
                return 0;
            }
            var config = MdInbox.Config.Load(options.Config, host.Env);
            return options.Command switch
            {
                "list" => List(config, options, host),
                "show" => Show(config, options, host),
                "due" => DueCommand(config, options, host),
                "add" => AddCommand(config, options, host),
                "close" => CloseCommand(config, options, host),
                "reopen" => ReopenCommand(config, options, host),
                "redate" => RedateCommand(config, options, host),
                "move" => MoveCommand(config, options, host),
                "archive" => ArchiveCommand(config, options, host),
                _ => Autostart(config, options.Args[0], host),
            };
        }
        catch (UsageException error)
        {
            host.Err.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error)
        {
            host.Err.WriteLine($"{error.GetType().Name}: {error.Message}");
            return 1;
        }
    }

    private static int List(Config config, Options options, CliHost host)
    {
        var lists = options.Args.Count == 0 ? Inbox.Lists(config) : options.Args.Select(a => Inbox.List(config, a)).ToList();
        // --since: the archive's items closed since then too, each under the list its tag's [tags] home names.
        var archived = options.Since is { } since ? Inbox.ArchivedSince(config, since) : [];
        var picked = lists.Select(list => (List: list, Items: (IReadOnlyList<Item>)(options.Closed ? list.Closed : list.Open)
            .Concat(archived.Where(a => Inbox.HomeIs(config, a, list)))
            .Where(i => options.Section is null || i.Section.Contains(options.Section, StringComparison.OrdinalIgnoreCase))
            .Where(i => options.Tag is null || (i.Tag?.Contains(options.Tag, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList())).ToList();
        if (options.Json)
        {
            // Every list asked for, even one with nothing in it, so a reader sees them all.
            host.Out.Write(Json.Lists(config, picked));
            return 0;
        }
        var text = new StringBuilder();
        foreach (var (list, items) in picked)
        {
            if (items.Count == 0 && options.Args.Count == 0)
                continue;
            text.Append(text.Length > 0 ? "\n" : "").Append(list.Name).Append(items.Count == 0 ? ": nothing\n" : "\n");
            foreach (var section in items.GroupBy(i => i.Section))
            {
                if (!options.Closed)
                    text.Append("  ").Append(section.Key).Append('\n');
                foreach (var item in section)
                {
                    var number = item.Ref;
                    var date = (options.Closed ? item.ClosedOn : item.Date) is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "          ";
                    var tag = item.Tag is { } t ? $"[{t}] " : "";
                    text.Append($"  {(options.Closed ? "" : "  ")}{number,4}{(item.Archive is null ? "." : "")} {date}  {tag}{item.Title}\n");
                }
            }
        }
        host.Out.Write(text.Length > 0 ? text.ToString() : "Nothing open.\n");
        return 0;
    }

    private static int Show(Config config, Options options, CliHost host)
    {
        var list = Inbox.List(config, options.Args[0]);
        var which = options.Args[1];
        var closed = which.StartsWith('c');
        if (!int.TryParse(closed ? which[1..] : which, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            throw new UsageException($"'{which}' isn't an item number (as `list` gives them: 3, or c2 for a closed one).");
        var items = closed ? list.Closed : list.Open;
        var item = items.FirstOrDefault(i => i.Number == n)
                   ?? throw new UsageException($"{list.Name} has {items.Count} {(closed ? "closed" : "open")} item(s): there's no {which}.");
        host.Out.Write($"{list.Name} / {item.Section}\n\n{item.Text}\n");
        return 0;
    }

    private static int DueCommand(Config config, Options options, CliHost host)
    {
        var today = options.AsOf ?? host.Today();
        var ahead = options.Days ?? config.DueAheadDays;
        var due = Inbox.DueItems(Inbox.Lists(config), today, ahead);
        if (options.Json)
        {
            host.Out.Write(Json.Due(config, today, ahead, due));
            return 0;
        }
        if (due.Count == 0)
            host.Out.WriteLine("Nothing due.");
        foreach (var d in due)
        {
            var when = d.When < today ? "overdue " : d.When == today ? "today   " : "        ";
            var parts = d.Item.Parts;
            var tag = parts is null ? "" : parts.When is null ? $"[{parts}] " : $"[{parts.Name}] ";
            var who = parts?.Who is { } name
                ? $"  ({name}; {(d.Item.Date is { } raised ? $"raised {raised:d MMM}, {Age(today.DayNumber - raised.DayNumber)}" : "no date raised")})"
                : "";
            host.Out.WriteLine($"{d.When:ddd dd MMM}  {when}{d.Item.List} {d.Item.Number}: {tag}{d.Item.Title}{who}");
        }
        return 0;
    }

    private static int AddCommand(Config config, Options options, CliHost host)
    {
        string text;
        string? listName;
        if (options.File is { } file)
        {
            if (options.Args.Count > 1)
                throw new UsageException("With --file, give at most the list.");
            text = File.ReadAllText(file);
            listName = options.Args.Count == 1 ? options.Args[0] : null;
        }
        else
        {
            if (options.Args.Count == 0)
                throw new UsageException("Give the item's text (or --file).");
            text = options.Args[^1];
            listName = options.Args.Count == 2 ? options.Args[0] : null;
        }
        var item = Inbox.Format(text, options.Raised ?? host.Today());
        var (list, section) = Inbox.Place(config, listName, options.Section, Inbox.TagOf(item));
        var done = Inbox.Add(config, list, section, item, options.DryRun);
        return Report(config, options, host, done, $"{(options.DryRun ? "Would add" : "Added")} to {done.List} / {done.Section}",
            $"Inbox: add to {done.List}: {Short(done)}");
    }

    private static int CloseCommand(Config config, Options options, CliHost host)
    {
        var list = Inbox.List(config, options.Args[0]);
        var number = Number(options.Args[1]);
        var from = Inbox.OpenItem(list, number).Section;
        var done = Inbox.Close(config, list, number, options.Reason ?? throw new UsageException("Say why it's closed: --reason \"...\"."),
            options.Raised ?? host.Today(), options.DryRun);
        // The section it came from, so a caller can reopen it there (reopen --section).
        return Report(config, options, host, done, $"{(options.DryRun ? "Would close" : "Closed")} {list.Name} {options.Args[1]} (from {from})",
            $"Inbox: close in {done.List}: {Short(done)}");
    }

    private static int ReopenCommand(Config config, Options options, CliHost host)
    {
        var list = Inbox.List(config, options.Args[0]);
        var done = Inbox.Reopen(config, list, options.Args[1], options.Section, options.Note, host.Today(), options.DryRun);
        return Report(config, options, host, done, $"{(options.DryRun ? "Would reopen" : "Reopened")} {list.Name} {options.Args[1]} into {done.List} / {done.Section}",
            $"Inbox: reopen in {done.List} / {done.Section}: {Short(done)}");
    }

    private static int RedateCommand(Config config, Options options, CliHost host)
    {
        var list = Inbox.List(config, options.Args[0]);
        var when = Inbox.ParseDate(options.Args[2]) ?? throw new UsageException($"'{options.Args[2]}' isn't a date (yyyy-mm-dd, or 20 Nov 2026).");
        var done = Inbox.Redate(config, list, Number(options.Args[1]), when, options.Note, host.Today(), options.DryRun);
        return Report(config, options, host, done, $"{(options.DryRun ? "Would move" : "Moved")} {list.Name} {options.Args[1]} to {when:ddd d MMM}",
            $"Inbox: {done.List}: next date {when:d MMM} for {Short(done)}");
    }

    private static int MoveCommand(Config config, Options options, CliHost host)
    {
        var from = Inbox.List(config, options.Args[0]);
        if (options.Args[1].StartsWith('c'))
            throw new UsageException($"{options.Args[1]} is a closed item: only open items move.");
        var target = options.To is null ? from : Inbox.List(config, options.To);
        if (options.Section is { } s && config.ClosedHeading.Contains(s.Trim(), StringComparison.OrdinalIgnoreCase)
            && !target.Sections.Any(x => x.Contains(s.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new UsageException($"'{config.ClosedHeading}' is where closed items go: use `close` to close it.");
        var (to, section) = Inbox.Place(config, target.Name, options.Section, null);
        var (left, done) = Inbox.Move(config, from, Number(options.Args[1]), to, section, options.Bottom, options.Note, host.Today(), options.DryRun);
        var other = left.Path != done.Path;
        var where = other ? $"{done.List} / {done.Section} (from {left.List} / {left.Section})" : $"{done.List} / {done.Section}";
        return Report(config, options, host, done, $"{(options.DryRun ? "Would move" : "Moved")} {from.Name} {options.Args[1]} to {where}",
            $"Inbox: move to {done.List} / {done.Section}: {Short(done)}", other ? [left.Path] : null);
    }

    private static int Number(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n
            : throw new UsageException($"'{text}' isn't an item number (take it from a fresh `list`).");

    private static string Short(Inbox.Edited done)
    {
        var title = new Item(done.List, done.Section, 0, 0, done.Lines.Count, done.Lines, done.Lines[0].StartsWith("- ✔", StringComparison.Ordinal)).Title;
        return title.Length > 60 ? title[..57].TrimEnd() + "..." : title;
    }

    /// <summary>Shows what an edit did, logs it, and commits the list's file when the settings have [git].</summary>
    private static int Report(Config config, Options options, CliHost host, Inbox.Edited done, string what, string message,
        IReadOnlyList<string>? alsoCommit = null)
    {
        host.Out.Write($"{what}:\n\n{done.Text}\n\n");
        if (options.DryRun)
            return 0;
        Logger.Create(config.LogFile, TextWriter.Null, stampEcho: false)($"{what}: {Short(done)}");
        if (options.NoCommit || config.Git is not { Commit: true } git)
            return 0;
        var log = Logger.Create(config.LogFile, host.Out, stampEcho: false);
        var committed = git.Open(log).Commit(message, [done.Path, .. alsoCommit ?? []],trailers: git.Trailers, push: git.Push);
        if (committed.Error is { } error)
        {
            // The edit is saved: running the command again would make it twice.
            log($"saved, not committed (don't run it again): {error}");
            return SavedNotCommitted;
        }
        Committed(log, committed, git.Push);
        return 0;
    }

    /// <summary>The exit code for an add, close, reopen, redate or move saved in its list but not committed: don't run it again.</summary>
    public const int SavedNotCommitted = 3;

    /// <summary>Logs what a commit did. git not set up here (Skipped) has already said so, once, and isn't a failure.</summary>
    private static void Committed(Action<string> log, RepoCommit.CommitResult done, bool push)
    {
        if (done.Skipped is not null)
            return;
        var pushed = !push ? ""
            : done.Pushed ? ", pushed"
            : done.PushSkipped is { } why ? $", not pushed: {why}"
            : $", push failed: {done.PushError}";
        log(done.Committed ? $"committed {done.Commit}{pushed}" : "nothing to commit");
    }

    private static string Age(int days) => days switch
    {
        <= 0 => "today",
        1 => "1 day ago",
        _ => $"{days} days ago",
    };

    private static int ArchiveCommand(Config config, Options options, CliHost host)
    {
        var log = Logger.Create(config.LogFile, host.Out, stampEcho: false);
        foreach (var note in config.Deprecations)
            log($"settings: {note}");
        // A run by the task (--scheduled) keeps to [schedule]'s hours, days and end_date; one by hand always runs.
        if (options.Scheduled && !config.Schedule.IsActive(host.Now(), out var why))
        {
            log($"archive: not run ({why})");
            return 0;
        }
        var result = Inbox.Archive(config, options.AsOf ?? host.Today(), options.DryRun);
        foreach (var (list, month, item) in result.Moved)
            log($"{(options.DryRun ? "would move" : "moved")}  {list} -> {month}  {item.Title}");
        log($"archive: {result.Moved.Count} closed item(s) {(options.DryRun ? "due" : "moved")}");
        if (options.DryRun || result.Changed.Count == 0 || config.Git is not { Commit: true } git)
            return 0;
        var committer = git.Open(log);
        var done = committer.Commit($"Inbox: archive {result.Moved.Count} closed item(s) older than {config.KeepDays} days",
            result.Changed, trailers: git.Trailers, push: git.Push);
        if (done.Error is { } error)
        {
            log($"commit failed: {error}");
            return 1;   // the items are moved: a rerun finds nothing more to move, so it can't move them twice
        }
        Committed(log, done, git.Push);
        return 0;
    }

    private static int Autostart(Config config, string action, CliHost host)
    {
        try
        {
            return AutostartChange(config, action, host);
        }
        catch (TaskChangeException error)
        {
            // Task Scheduler refused, or another copy owns the task: the reason on one line, not an exception.
            return TaskChangeException.Report(error, host.Err, $"autostart {action}");
        }
    }

    private static int AutostartChange(Config config, string action, CliHost host)
    {
        var task = host.Task();
        switch (action)
        {
            case "on":
                var background = Path.Combine(host.ProgramDir, BackgroundExe);
                var exe = File.Exists(background) ? background : Path.Combine(host.ProgramDir, "md-inbox.exe");
                var line = task.Enable(exe, ["--config", config.Path, "archive", "--scheduled"], Path.GetDirectoryName(config.Path),
                    config.Schedule.ToTaskSchedule(TaskKind.Job, TimeSpan.FromMinutes(10)));
                host.Out.WriteLine($"Autostart is on: '{TaskName}' runs the archive {When(config.Schedule)}, and has run now.\n  {line}");
                return 0;
            case "off":
                host.Out.WriteLine(task.Disable() ? "Autostart is off." : "Autostart was already off.");
                return 0;
            case "restart":
                host.Out.WriteLine(task.Restart() ? $"Started '{TaskName}' now." : "Autostart is off, so there's nothing to restart.");
                return 0;
            default:
                var info = task.Status();
                if (info is null)
                    host.Out.WriteLine("Autostart is off. `md-inbox autostart on` turns it on.");
                else
                {
                    host.Out.WriteLine($"Autostart is on ('{TaskName}').");
                    foreach (var name in new[] { "state", "last_run", "last_result", "next_run", "command" })
                        host.Out.WriteLine($"  {name.Replace('_', ' '),-12} {info.GetValueOrDefault(name, "")}");
                    if (ScheduleDrift.Advice(ScheduleDrift.Check(info, config.Schedule.Fingerprint(TaskKind.Job)), Prog) is { } advice)
                        host.Out.WriteLine($"  {advice}");
                }
                return 0;
        }
    }

    /// <summary>When the task runs, in words: "daily at 06:30 and at logon".</summary>
    internal static string When(ScheduleSettings schedule)
    {
        var parts = new List<string>();
        if (schedule.EveryMinutes is > 0 and var minutes)
            parts.Add($"every {minutes} minutes");
        else if (schedule.DailyAt is { } daily)
            parts.Add($"daily at {daily}");
        if (schedule.AtLogon)
            parts.Add("at logon");
        if (schedule.AfterUnlockMinutes > 0)
            parts.Add($"{schedule.AfterUnlockMinutes} minute(s) after each unlock");
        return parts.Count <= 1 ? string.Join("", parts) : $"{string.Join(", ", parts[..^1])} and {parts[^1]}";
    }

    private static Options? Parse(IReadOnlyList<string> argv, CliHost host)
    {
        var options = new Options();
        var i = 0;
        for (; i < argv.Count && argv[i].StartsWith('-'); i++)
        {
            var arg = argv[i];
            if (arg is "-h" or "--help")
            {
                host.Out.Write(Help);
                return null;
            }
            if (arg == "--version")
            {
                host.Out.WriteLine(Version);
                return null;
            }
            if (arg == "--config")
            {
                if (++i >= argv.Count)
                    throw new ArgumentsException("argument --config: expected one argument");
                options.Config = argv[i];
            }
            else if (arg.StartsWith("--config=", StringComparison.Ordinal))
                options.Config = arg["--config=".Length..];
            else
                throw new ArgumentsException($"unrecognized arguments: {arg}");
        }
        if (i >= argv.Count)
            throw new ArgumentsException("the following arguments are required: command");
        options.Command = argv[i++];
        if (!Commands.Contains(options.Command))
            throw new ArgumentsException($"argument command: invalid choice: '{options.Command}' (choose from {string.Join(", ", Commands.Select(c => $"'{c}'"))})");

        string Value(string name, ref int at, string arg)
        {
            if (arg.StartsWith(name + "=", StringComparison.Ordinal))
                return arg[(name.Length + 1)..];
            if (++at >= argv.Count)
                throw new ArgumentsException($"argument {name}: expected one argument");
            return argv[at];
        }

        for (; i < argv.Count; i++)
        {
            var arg = argv[i];
            var name = arg.Split('=', 2)[0];
            switch (options.Command, name)
            {
                case (_, "-h" or "--help"):
                    host.Out.Write(Help);
                    return null;
                case ("list", "--section"):
                    options.Section = Value(name, ref i, arg);
                    break;
                case ("list", "--tag"):
                    options.Tag = Value(name, ref i, arg);
                    break;
                case ("list", "--closed"):
                    options.Closed = true;
                    break;
                case ("list", "--since"):
                    var from = Value(name, ref i, arg);
                    options.Since = Inbox.ParseDate(from) ?? throw new ArgumentsException($"argument --since: expected a date (yyyy-mm-dd), not '{from}'");
                    break;
                case ("list" or "due", "--json"):
                    options.Json = true;
                    break;
                case ("archive" or "add" or "close" or "reopen" or "redate" or "move", "--dry-run"):
                    options.DryRun = true;
                    break;
                case ("archive", "--scheduled"):
                    options.Scheduled = true;
                    break;
                case ("add" or "close" or "reopen" or "redate" or "move", "--no-commit"):
                    options.NoCommit = true;
                    break;
                case ("add" or "move" or "reopen", "--section"):
                    options.Section = Value(name, ref i, arg);
                    break;
                case ("add", "--file"):
                    options.File = Value(name, ref i, arg);
                    break;
                case ("close", "--reason"):
                    options.Reason = Value(name, ref i, arg);
                    break;
                case ("redate" or "move" or "reopen", "--note"):
                    options.Note = Value(name, ref i, arg);
                    break;
                case ("move", "--to"):
                    options.To = Value(name, ref i, arg);
                    break;
                case ("move", "--bottom"):
                    options.Bottom = true;
                    break;
                case ("move", "--top"):
                    options.Bottom = false;
                    break;
                case ("add" or "close", "--date"):
                    var raised = Value(name, ref i, arg);
                    options.Raised = Inbox.ParseDate(raised) ?? throw new ArgumentsException($"argument --date: expected a date (yyyy-mm-dd), not '{raised}'");
                    break;
                case ("archive" or "due", "--as-of"):
                    var day = Value(name, ref i, arg);
                    if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var asOf))
                        throw new ArgumentsException($"argument --as-of: expected a date (yyyy-mm-dd), not '{day}'");
                    options.AsOf = asOf;
                    break;
                case ("due", "--days"):
                    var text = Value(name, ref i, arg);
                    if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var days) || days > 3650)
                        throw new ArgumentsException($"argument --days: expected a number of days, not '{text}'");
                    options.Days = days;
                    break;
                default:
                    if (arg.StartsWith('-') && arg != "-")
                        throw new ArgumentsException($"unrecognized arguments: {arg}");
                    options.Args.Add(arg);
                    break;
            }
        }
        var (min, max, what) = options.Command switch
        {
            "show" => (2, 2, "list, number"),
            "add" => (0, 2, ""),
            "close" => (2, 2, "list, number"),
            "reopen" => (2, 2, "list, ref"),
            "redate" => (3, 3, "list, number, date"),
            "move" => (2, 2, "list, number"),
            "autostart" => (1, 1, "action"),
            "list" => (0, 50, ""),
            _ => (0, 0, ""),
        };
        if (options.Args.Count < min)
            throw new ArgumentsException($"the following arguments are required: {what}");
        if (options.Args.Count > max)
            throw new ArgumentsException($"unrecognized arguments: {string.Join(" ", options.Args.Skip(max))}");
        if (options.Since is not null && !options.Closed)
            throw new ArgumentsException("argument --since: only with --closed");
        if (options.Command == "autostart" && options.Args[0] is not ("on" or "off" or "restart" or "status"))
            throw new ArgumentsException($"argument action: invalid choice: '{options.Args[0]}' (choose from 'on', 'off', 'restart', 'status')");
        return options;
    }
}
