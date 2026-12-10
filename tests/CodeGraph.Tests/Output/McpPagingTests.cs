using System.Text.Json.Nodes;
using CodeGraph.Mcp;
using G = CodeGraph.Model.Graph;

namespace CodeGraph.Tests.Output;

/// <summary>
/// A busy node (hundreds of users) must not flood the caller: impact, db_usage and text_search return the totals and
/// a bounded part of the list, and the rest can be read page by page.
/// </summary>
public sealed class McpPagingTests : IDisposable
{
    private const int Procs = 300, Subs = 8;
    private readonly string _dir = Directory.CreateTempSubdirectory("cg-mcp-page").FullName;
    private string GraphPath => Path.Combine(_dir, "graph.json");

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>The sample graph plus 300 procedures and 8 more routines of the form that write Orders.</summary>
    private static G Busy()
    {
        var g = SampleGraph.Create();
        for (int i = 0; i < Procs; i++)
        {
            g.Node($"db:usp_P{i:000}", ("kind", "db_proc"), ("name", $"usp_P{i:000}"));
            g.AddEdge($"db:usp_P{i:000}", "db:Orders", "writes");
        }
        for (int i = 0; i < Subs; i++)
        {
            string id = $"sym:Shop:Sales/frmMain.frm#frmMain.Extra{i}";
            g.Node(id, ("kind", "sub"), ("name", $"Extra{i}"), ("qual", $"frmMain.Extra{i}"), ("file", SampleGraph.FMain), ("line", 20 + i));
            g.AddEdge(SampleGraph.TForm, id, "contains");
            g.AddEdge(id, "db:Orders", "writes");
        }
        return g;
    }

    private McpServer Server(G? g = null, Config? cfg = null)
    {
        (g ?? Busy()).Save(GraphPath);
        return new McpServer(GraphPath, Path.Combine(_dir, "GRAPH_REPORT.md"), config: cfg);
    }

    private static JsonObject Result(McpServer s, string tool, JsonObject args) =>
        s.Handle(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args.DeepClone() },
        }.ToJsonString())!["result"]!.AsObject();

    private static JsonObject Data(McpServer s, string tool, JsonObject args) => Result(s, tool, args)["structuredContent"]!.AsObject();

    private static string Text(McpServer s, string tool, JsonObject args) => (string)Result(s, tool, args)["content"]![0]!["text"]!;

    private static JsonObject Args(string name, params (string Key, JsonNode? Value)[] more)
    {
        var o = new JsonObject { ["name"] = name };
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }

    [Fact]
    public void Impact_gives_the_totals_and_the_nearest_fifty()
    {
        var s = Server();
        var d = Data(s, "impact", Args("db:Orders"));
        int total = (int)d["total"]!;
        Assert.True(total > Procs);
        Assert.Equal(50, d["affected"]!.AsArray().Count);
        Assert.True((bool)d["truncated"]!);
        Assert.Equal(0, (int)d["offset"]!);
        var sum = d["summary"]!;
        Assert.Equal(total, sum["by_distance"]!.AsArray().Sum(x => (int)x!["count"]!));
        Assert.Equal(total, sum["by_kind"]!.AsArray().Sum(x => (int)x!["count"]!));
        var procs = sum["by_kind"]!.AsArray().Single(x => (string)x!["kind"]! == "db_proc")!;
        Assert.Equal(Procs + 1, (int)procs["count"]!);   // the 300 and usp_Save
        Assert.Equal("db_proc", (string)sum["by_kind"]![0]!["kind"]!);   // largest first
        Assert.Equal(1, (int)sum["projects"]!);
        Assert.Equal("Order Entry", (string)sum["by_project"]![0]!["project"]!);
        // nearest first: every listed thing is one step away, as most of them are
        Assert.All(d["affected"]!.AsArray(), a => Assert.Equal(1, (int)a!["distance"]!));
    }

    [Fact]
    public void Impact_pages_cover_everything_once()
    {
        var s = Server();
        int total = (int)Data(s, "impact", Args("db:Orders"))["total"]!;
        var seen = new HashSet<string>();
        int calls = 0;
        for (int offset = 0; ; offset += 100, calls++)
        {
            var page = Data(s, "impact", Args("db:Orders", ("limit", 100), ("offset", offset)));
            Assert.Equal(offset, (int)page["offset"]!);
            foreach (var a in page["affected"]!.AsArray()) Assert.True(seen.Add((string)a!["id"]!));
            if (!(bool)page["truncated"]!) break;
            Assert.Equal(100, page["affected"]!.AsArray().Count);
        }
        Assert.Equal(total, seen.Count);
        Assert.Equal(total / 100, calls);
        var past = Data(s, "impact", Args("db:Orders", ("offset", total + 5)));
        Assert.Empty(past["affected"]!.AsArray());
        Assert.False((bool)past["truncated"]!);
        Assert.Equal(total, (int)past["total"]!);
    }

    [Fact]
    public void Impact_text_is_totals_first_when_long_and_grouped_when_short()
    {
        var s = Server();
        string longText = Text(s, "impact", Args("db:Orders"));
        Assert.StartsWith("Impact of changing Orders (db_table)  {db:Orders} (up to 3 steps): ", longText);
        Assert.Contains("\nBy distance - 1 step(s): ", longText);
        Assert.Contains($"\nBy kind - db_proc {Procs + 1}, ", longText);
        Assert.Contains("\nBy project (1) - Order Entry ", longText);
        Assert.Contains(" nearest first (more: offset=50; fewer: relations, or a smaller depth):\n  1  ", longText);
        Assert.Contains("  {db:usp_P000}", longText);
        Assert.DoesNotContain("{db:usp_P299}", longText);
        string next = Text(s, "impact", Args("db:Orders", ("offset", 50)));
        Assert.Contains("Listed 51-100 of ", next);

        // everything fits: the answer grouped by project and file, as before
        string whole = Text(s, "impact", Args("db:Orders", ("limit", 2000)));
        Assert.DoesNotContain("Listed ", whole);
        Assert.DoesNotContain("By kind", whole);
        Assert.Contains("Sales/frmMain.frm", whole);
        string small = Text(Server(SampleGraph.Create()), "impact", Args("db:Orders"));
        Assert.DoesNotContain("By kind", small);
        Assert.Contains("Sales/frmMain.frm", small);
        var smallData = Data(Server(SampleGraph.Create()), "impact", Args("db:Orders"));
        Assert.False((bool)smallData["truncated"]!);
        Assert.Equal((int)smallData["total"]!, smallData["affected"]!.AsArray().Count);
        Assert.NotNull(smallData["summary"]);
    }

    [Fact]
    public void Impact_relations_and_limit_bounds_still_apply()
    {
        var s = Server();
        var d = Data(s, "impact", Args("db:Orders", ("relations", "writes"), ("limit", 10)));
        Assert.Equal(10, d["affected"]!.AsArray().Count);
        Assert.Contains("following only writes", Text(s, "impact", Args("db:Orders", ("relations", "writes"), ("limit", 10))));
        Assert.True((bool)Result(s, "impact", Args("db:Orders", ("limit", 0)))["isError"]!);
        Assert.True((bool)Result(s, "impact", Args("db:Orders", ("offset", -1)))["isError"]!);
    }

    [Fact]
    public void Db_usage_lists_a_page_of_each_and_counts_all()
    {
        var s = Server();
        var d = Data(s, "db_usage", Args("db:Orders"));
        int users = Procs + 1 + Subs + 1;   // the procedures, usp_Save, the extra routines and Save
        Assert.Equal(users, (int)d["counts"]!["confirmed"]!);
        Assert.Equal(25, d["users"]!.AsArray().Count);
        Assert.True((bool)d["truncated"]!);
        var seen = new HashSet<string>();
        for (int offset = 0; ; offset += 50)
        {
            var page = Data(s, "db_usage", Args("db:Orders", ("offset", offset), ("limit", 50)));
            foreach (var u in page["users"]!.AsArray()) Assert.True(seen.Add((string)u!["id"]!));
            if (!(bool)page["truncated"]!) break;
        }
        Assert.Equal(users, seen.Count);
        var all = Data(s, "db_usage", Args("db:Orders", ("limit", 2000)));
        Assert.False((bool)all["truncated"]!);
        Assert.Equal(users, all["users"]!.AsArray().Count);
    }

    [Fact]
    public void Db_usage_text_and_json_list_the_same_page()
    {
        var s = Server();
        int users = Procs + 1 + Subs + 1;
        string first = Text(s, "db_usage", Args("db:Orders"));
        Assert.Contains($"\nDirect users ({users}, linked):\n  application code ({Subs + 1}):\n", first);
        Assert.Contains($"\n  database objects ({Procs + 1}), {25 - Subs - 1} listed here:\n", first);
        Assert.Contains($"\nUsers listed: 1-25 of {users} (more: offset=25)\n", first);
        // application code comes first in both, so the first page of the JSON starts with the form's routines
        var page = Data(s, "db_usage", Args("db:Orders"))["users"]!.AsArray();
        Assert.All(page.Take(Subs + 1), u => Assert.Equal("app", (string)u!["layer"]!));
        Assert.All(page.Skip(Subs + 1), u => Assert.Equal("database", (string)u!["layer"]!));
        foreach (var u in page) Assert.Contains($"{{{(string)u!["id"]!}}}", first);
        Assert.DoesNotContain("{db:usp_P299}", first);

        string second = Text(s, "db_usage", Args("db:Orders", ("offset", 25)));
        Assert.Contains($"\n  application code ({Subs + 1}): not listed here\n", second);
        Assert.Contains($"\nUsers listed: 26-50 of {users} (more: offset=50)\n", second);
        string last = Text(s, "db_usage", Args("db:Orders", ("offset", users - 5)));
        Assert.Contains($"\nUsers listed: {users - 4}-{users} of {users}\n", last);
        Assert.Contains("{db:usp_P299}", last);
        Assert.Contains($"Users listed: none of {users}", Text(s, "db_usage", Args("db:Orders", ("offset", users + 1))));

        // everything on one page: no paging line
        string small = Text(Server(SampleGraph.Create()), "db_usage", Args("db:Orders"));
        Assert.DoesNotContain("Users listed", small);
        Assert.DoesNotContain("listed here", small);
    }

    [Fact]
    public void Db_usage_names_a_few_of_the_users_behind_an_entry_point()
    {
        var s = Server();
        var form = Data(s, "db_usage", Args("db:Orders"))["entry_points"]!.AsArray()
            .Single(e => (string)e!["id"]! == SampleGraph.TForm)!;
        Assert.Equal(3, form["through"]!.AsArray().Count);
        Assert.Equal(Subs + 2, (int)form["through_total"]!);   // the 8 extra routines, Save, and usp_Save (Save calls Load, which runs it)
        var few = Data(Server(SampleGraph.Create()), "db_usage", Args("db:Orders"))["entry_points"]!.AsArray()
            .Single(e => (string)e!["id"]! == SampleGraph.TForm)!;
        Assert.Null(few["through_total"]);
    }

    [Fact]
    public void A_busy_node_stays_within_a_readable_size()
    {
        var s = Server();
        foreach (var tool in new[] { "impact", "db_usage" })
        {
            var r = Result(s, tool, Args("db:Orders"));
            int size = r["structuredContent"]!.ToJsonString().Length + ((string)r["content"]![0]!["text"]!).Length;
            Assert.True(size < 40_000, $"{tool}: {size} characters");
        }
    }

    [Fact]
    public void Text_search_counts_all_hits_and_lists_a_page()
    {
        string repo = Path.Combine(_dir, "Shop");
        Directory.CreateDirectory(Path.Combine(repo, "Sales"));
        var lines = Enumerable.Range(1, 20).Select(i => $"' line {i}").ToArray();
        lines[11] = "    sql = \"UPDATE Orders SET Status = 1\"";   // line 12, inside Save (10-14): linked
        File.WriteAllLines(Path.Combine(repo, "Sales", "frmMain.frm"), lines);
        File.WriteAllLines(Path.Combine(repo, "Sales", "Old.bas"),
            new[] { "Attribute VB_Name = \"Old\"" }.Concat(Enumerable.Range(1, 60).Select(i => $"x{i} = \"Orders\"")));
        File.WriteAllText(Path.Combine(repo, "Sales", "modDb.bas"), "Attribute VB_Name = \"modDb\"\n' Orders\n");
        var g = SampleGraph.Create();
        g.Node("repo:Shop", ("path", repo));
        var s = Server(g, new Config { Repos = [new RepoConfig { Name = "Shop", Path = repo }] });
        var args = new JsonObject { ["text"] = "Orders" };

        var d = Data(s, "text_search", args);
        Assert.Equal(62, (int)d["total"]!);
        Assert.Equal(40, d["hits"]!.AsArray().Count);
        Assert.True((bool)d["truncated"]!);
        Assert.Equal(1, (int)d["linked_total"]!);
        Assert.Equal(61, (int)d["unlinked_total"]!);
        var top = d["files"]![0]!;
        Assert.Equal(("Sales/Old.bas", 60, 60), ((string)top["file"]!, (int)top["hits"]!, (int)top["unlinked"]!));
        Assert.Equal(3, d["files"]!.AsArray().Count);

        var rest = Data(s, "text_search", new JsonObject { ["text"] = "Orders", ["offset"] = 40 });
        Assert.Equal(22, rest["hits"]!.AsArray().Count);
        Assert.False((bool)rest["truncated"]!);
        Assert.Equal(40, (int)rest["offset"]!);

        var unlinked = Data(s, "text_search", new JsonObject { ["text"] = "Orders", ["only_unlinked"] = true, ["limit"] = 100 });
        Assert.Equal(61, unlinked["hits"]!.AsArray().Count);
        Assert.All(unlinked["hits"]!.AsArray(), h => Assert.False((bool)h!["linked"]!));
        Assert.Equal(2, unlinked["files"]!.AsArray().Count);   // the file with only the linked hit is left out
        Assert.Equal(62, (int)unlinked["total"]!);

        string text = Text(s, "text_search", args);
        Assert.Contains("\nLinked: 1, not linked: 61.\n", text);
        Assert.Contains("Files with the most matches: Shop/Sales/Old.bas 60 (60 not linked); ", text);
        Assert.Contains("\nListed 1-40 of 62:\n", text);
        Assert.EndsWith("  ... 22 more (offset=40 for the next ones; narrow with repo or only_unlinked)\n", text);
        // a short answer has no summary lines
        string all = Text(s, "text_search", new JsonObject { ["text"] = "Orders", ["limit"] = 100 });
        Assert.DoesNotContain("Files with the most matches", all);
        Assert.DoesNotContain("more (offset", all);
    }

    [Fact]
    public void The_schemas_declare_the_new_fields()
    {
        var tools = Server().Handle("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")!["result"]!["tools"]!.AsArray()
            .ToDictionary(t => (string)t!["name"]!, t => t!);
        foreach (var name in new[] { "impact", "db_usage", "text_search" })
        {
            var input = tools[name]["inputSchema"]!["properties"]!;
            Assert.Equal("integer", (string)input["limit"]!["type"]!);
            Assert.Equal("integer", (string)input["offset"]!["type"]!);
            var output = tools[name]["outputSchema"]!["properties"]!;
            Assert.NotNull(output["offset"]);
            Assert.NotNull(output["truncated"]);
        }
        Assert.Equal(50, (int)tools["impact"]["inputSchema"]!["properties"]!["limit"]!["default"]!);
        Assert.Equal(40, (int)tools["text_search"]["inputSchema"]!["properties"]!["limit"]!["default"]!);
        Assert.NotNull(tools["impact"]["outputSchema"]!["properties"]!["summary"]);
        Assert.NotNull(tools["text_search"]["inputSchema"]!["properties"]!["only_unlinked"]);
        Assert.NotNull(tools["text_search"]["outputSchema"]!["properties"]!["files"]);
    }
}
