using System.Text.Json;

namespace MdInbox.Tests;

/// <summary>list --closed --since (Recently closed plus the archive's items closed since a date) and each item's home
/// (its tag's place in [tags]), on a temporary folder of made-up lists.</summary>
public sealed class ClosedSinceTests : IDisposable
{
    private readonly string dir = TestTemp.NewFolder("since");

    private const string Settings = """
        folder = "inbox"
        log_file = "md-inbox.log"

        [tags]
        Waiting = "waiting / Waiting"
        "Sam 1:1" = "one-to-ones / Sam Rivers"
        Team = "one-to-ones"
        """;

    private const string Waiting = """
        # Waiting

        ## Waiting

        - **2026-12-01:** **[Waiting: Kim Lee, 2026-12-08] The rota.** Asked in the room.

        ## Recently closed

        - ✔ **Closed (2026-12-05): it arrived.** — **2026-11-20:** **[Waiting: Acme IT, 2026-11-27] The approvals.** Detail.
          - **27 Nov: chased.** Emailed servicedesk@example.com.
        """;

    private const string OneToOnes = """
        # One-to-ones

        ## Sam Rivers

        - **2026-12-02:** **[Sam 1:1] The capacity plan.**

        ## Recently closed

        - ✔ **Closed (2026-12-04): checked with Sam.** — **2026-11-26:** **[Sam 1:1] The address blocks.**
        """;

    private const string November = """
        # Closed inbox items: November 2026

        *Items closed in November 2026, newest first, word for word as they were.*

        - ✔ **Closed (2026-11-28): done.** — **2026-11-10:** **[Waiting: Ola Brandt, 2026-11-17] The keys.**
          - **12 Nov: chased.**

        - ✔ **Closed (2026-11-12): dropped.** — **2026-11-01:** **[Sam 1:1] The old plan.**

        - ✔ **Closed (2026-11-03): moved.** — **2026-10-20:** **[Unknown tag] Nowhere to go.**

        - ~~**2026-10-28:** **[Waiting: Pat Day] A legacy item with no close date.**~~ ✓ done
        """;

    private const string October = """
        # Closed inbox items: October 2026

        - ✔ **Closed (2026-10-30): done.** — **2026-10-01:** **[Waiting: Cleo Marsh, 2026-10-08] October's.**
        """;

    public ClosedSinceTests()
    {
        Directory.CreateDirectory(Path.Combine(dir, "inbox", "closed"));
        File.WriteAllText(Path.Combine(dir, "config.toml"), Settings);
        File.WriteAllText(Path.Combine(dir, "inbox", "waiting.md"), Waiting + "\n");
        File.WriteAllText(Path.Combine(dir, "inbox", "one-to-ones.md"), OneToOnes + "\n");
        File.WriteAllText(Path.Combine(dir, "inbox", "closed", "2026-11.md"), November.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n");   // CRLF
        File.WriteAllText(Path.Combine(dir, "inbox", "closed", "2026-10.md"), October + "\n");
        File.WriteAllText(Path.Combine(dir, "inbox", "closed", "notes.md"), "- ✔ **Closed (2026-11-30): not a month file.**\n");
    }

    public void Dispose() => TestTemp.Delete(dir);

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", Path.Combine(dir, "config.toml"), .. args],
            new CliHost { Out = output, Err = errors, Env = _ => null, Today = () => new DateOnly(2026, 12, 14) });
        return (code, output.ToString(), errors.ToString());
    }

    private static List<JsonElement> Items(string json, string list) =>
        JsonDocument.Parse(json).RootElement.GetProperty("lists").EnumerateArray()
            .Single(l => l.GetProperty("name").GetString() == list).GetProperty("items").EnumerateArray().ToList();

    private static string? S(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();

    [Fact]
    public void Since_adds_the_archives_items_closed_on_or_after_the_date_under_their_tags_list()
    {
        var (code, output, err) = Run("list", "--closed", "--since", "2026-11-10", "--json");
        Assert.Equal(0, code);
        Assert.Equal("", err);
        var waiting = Items(output, "waiting");
        // Recently closed first, then the archive, newest month first
        Assert.Equal(["The approvals", "The keys"], waiting.Select(i => S(i, "title")));
        var keys = waiting[1];
        Assert.Equal(("2026-11/1", "2026-11", "archive", "2026-11-28"), (S(keys, "ref"), S(keys, "archive"), S(keys, "section"), S(keys, "closedOn")));
        Assert.True(keys.GetProperty("closed").GetBoolean());
        Assert.Equal(("Ola Brandt", "waiting / Waiting"), (S(keys, "who"), S(keys, "home")));
        Assert.Equal(["**12 Nov: chased.**"], keys.GetProperty("subitems").EnumerateArray().Select(s => s.GetString()));
        Assert.Null(S(waiting[0], "archive"));
        Assert.Equal("c1", S(waiting[0], "ref"));

        var ones = Items(output, "one-to-ones");
        Assert.Equal(["The address blocks", "The old plan"], ones.Select(i => S(i, "title")));   // 12 Nov: on or after the 10th
        Assert.Equal("2026-11/2", S(ones[1], "ref"));
        Assert.Equal("one-to-ones / Sam Rivers", S(ones[1], "home"));
    }

    [Fact]
    public void A_date_inside_a_month_leaves_out_what_closed_before_it_and_older_months()
    {
        var ones = Items(Run("list", "one-to-ones", "--closed", "--since", "2026-11-13", "--json").Out, "one-to-ones");
        Assert.Equal(["The address blocks"], ones.Select(i => S(i, "title")));   // the old plan closed on the 12th

        var waiting = Items(Run("list", "waiting", "--closed", "--since", "2026-10-01", "--json").Out, "waiting");
        Assert.Equal(["The approvals", "The keys", "October's"], waiting.Select(i => S(i, "title")));   // two archive months
        Assert.Equal("2026-10/1", S(waiting[2], "ref"));
    }

    [Fact]
    public void An_item_with_no_readable_close_date_or_no_home_is_left_out_never_guessed()
    {
        var output = Run("list", "--closed", "--since", "2026-10-01", "--json").Out;
        Assert.DoesNotContain("legacy item", output);   // no "Closed (date)": skipped
        Assert.DoesNotContain("Nowhere to go", output); // its tag isn't in [tags]: no list to put it under
        Assert.DoesNotContain("not a month file", output);
    }

    [Fact]
    public void Home_comes_from_tags_for_open_and_closed_items_and_is_null_without_one()
    {
        var output = Run("list", "--json").Out;
        Assert.Equal("waiting / Waiting", S(Items(output, "waiting")[0], "home"));
        Assert.Equal("one-to-ones / Sam Rivers", S(Items(output, "one-to-ones")[0], "home"));
        var closed = Run("list", "one-to-ones", "--closed", "--json").Out;
        Assert.Equal("one-to-ones / Sam Rivers", S(Items(closed, "one-to-ones")[0], "home"));   // closed: its section can't say whose it is

        File.WriteAllText(Path.Combine(dir, "inbox", "waiting.md"), "# Waiting\n\n## Waiting\n\n- **2026-12-01:** **[Odd tag] Something.**\n\n- **2026-12-01:** No tag at all.\n\n- **2026-12-02:** **[Team] The whole team.**\n");
        var items = Items(Run("list", "waiting", "--json").Out, "waiting");
        Assert.Null(S(items[0], "home"));
        Assert.Null(S(items[1], "home"));
        Assert.Equal("one-to-ones", S(items[2], "home"));   // a tag mapped to a list alone
    }

    [Fact]
    public void Without_since_nothing_changes_and_since_needs_closed()
    {
        var open = Items(Run("list", "--json").Out, "waiting");
        Assert.Equal(["The rota"], open.Select(i => S(i, "title")));
        Assert.Null(S(open[0], "archive"));
        var closed = Items(Run("list", "--closed", "--json").Out, "waiting");
        Assert.Equal(["The approvals"], closed.Select(i => S(i, "title")));   // no archive without --since

        var (code, _, err) = Run("list", "--since", "2026-11-01");
        Assert.Equal(2, code);
        Assert.Contains("only with --closed", err);
        Assert.Equal(2, Run("list", "--closed", "--since", "last week").Code);
    }

    [Fact]
    public void The_text_output_shows_archive_items_by_their_ref()
    {
        var (code, output, _) = Run("list", "waiting", "--closed", "--since", "2026-11-01");
        Assert.Equal(0, code);
        Assert.Contains("c1. 2026-12-05  [Waiting: Acme IT, 2026-11-27] The approvals", output);
        Assert.Contains("2026-11/1 2026-11-28  [Waiting: Ola Brandt, 2026-11-17] The keys", output);
    }

    [Fact]
    public void No_archive_folder_is_just_the_recently_closed()
    {
        Directory.Delete(Path.Combine(dir, "inbox", "closed"), recursive: true);
        Assert.Equal(["The approvals"], Items(Run("list", "--closed", "--since", "2026-01-01", "--json").Out, "waiting").Select(i => S(i, "title")));
    }
}
