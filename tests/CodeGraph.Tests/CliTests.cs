using System.Text.Json.Nodes;
using CodeGraph.Tests.Output;

namespace CodeGraph.Tests;

/// <summary>Console output is process-wide: these tests must not run next to others that write to it.</summary>
[CollectionDefinition("Console", DisableParallelization = true)]
public sealed class ConsoleCollection;

/// <summary>The command line over a saved graph: search, show filters and clear errors for bad options.</summary>
[Collection("Console")]
public sealed class CliTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cg-cli").FullName;
    private readonly string _config;

    public CliTests()
    {
        _config = Path.Combine(_dir, "codegraph.json");
        File.WriteAllText(_config, """{ "repos": [], "output": "out" }""");
        Directory.CreateDirectory(Path.Combine(_dir, "out"));
        SampleGraph.Create().Save(Path.Combine(_dir, "out", "graph.json"));
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private string Run(params string[] args)
    {
        var old = Console.Out;
        var w = new StringWriter { NewLine = "\n" };
        Console.SetOut(w);
        try { Assert.Equal(0, Cli.Run(["-c", _config, .. args])); }
        finally { Console.SetOut(old); }
        return w.ToString();
    }

    private string Error(params string[] args) =>
        Assert.Throws<CodeGraphException>(() => Cli.Run(["-c", _config, .. args])).Message;

    [Fact]
    public void Search_lists_matches_with_their_ids()
    {
        string text = Run("search", "sav");
        Assert.StartsWith("2 matches for 'sav':\n", text);
        Assert.Contains($"{{{SampleGraph.Save}}}", text);
        Assert.Contains("{db:usp_Save}", Run("search", "save", "--kind", "db_proc"));
        Assert.Equal("Nothing matches 'zzz'.\n", Run("search", "zzz"));
        Assert.StartsWith("Unknown kind 'widget'.", Error("search", "x", "--kind", "widget"));
        Assert.Contains("1 more", Run("search", "sav", "--limit", "1"));
    }

    [Fact]
    public void Show_filters_by_relation_and_direction_and_prints_ids()
    {
        string both = Run("show", "Orders");
        Assert.Contains("writes", both);
        string outgoing = Run("show", "frmMain.Save", "--direction", "out", "--relation", "calls", "--ids");
        Assert.Contains($"{{{SampleGraph.Load}}}", outgoing);
        Assert.DoesNotContain("writes", outgoing);
        Assert.Contains($"{{{SampleGraph.FDb}}}", Run("impact", "usp_Save", "--ids"));  // impact prints file ids
    }

    [Fact]
    public void Impact_follows_only_the_relations_asked_for()
    {
        string writes = Run("impact", "Orders", "--relation", "writes");
        Assert.Contains("(up to 3 steps, following only writes): 2 things", writes);
        Assert.DoesNotContain("modDb.bas", writes);
        Assert.Contains("modDb.bas", Run("impact", "Orders", "--relation", "writes,executes"));
        Assert.StartsWith("Unknown relation 'nope'. Relations in the graph:", Error("impact", "Orders", "--relation", "nope"));
    }

    /// <summary>Exit code and console output of a run that may fail without throwing.</summary>
    private (int Code, string Text) RunAny(params string[] args)
    {
        var old = Console.Out;
        var w = new StringWriter { NewLine = "\n" };
        Console.SetOut(w);
        try { return (Cli.Run(["-c", _config, .. args]), w.ToString()); }
        finally { Console.SetOut(old); }
    }

    private static JsonObject Json(string text) => (JsonObject)JsonNode.Parse(text)!;

    [Fact]
    public void Json_gives_each_query_as_one_object()
    {
        var search = Json(Run("search", "sav", "--json"));
        Assert.Equal(2, (int)search["total"]!);
        Assert.Equal(2, ((JsonArray)search["results"]!).Count);
        Assert.False((bool)search["truncated"]!);
        Assert.Contains(SampleGraph.Save, ((JsonArray)search["results"]!).Select(r => (string)r!["id"]!));

        var show = Json(Run("show", "Orders", "--json"));
        Assert.Equal("Orders", (string)show["node"]!["name"]!);
        Assert.Contains("writes", ((JsonArray)show["connections"]!).Select(c => (string)c!["relation"]!));
        var calls = Json(Run("show", "frmMain.Save", "--direction", "out", "--relation", "calls", "--json"));
        var call = Assert.Single((JsonArray)calls["connections"]!);
        Assert.Equal(SampleGraph.Load, (string)call!["id"]!);
        Assert.Equal("out", (string)call["direction"]!);

        var impact = Json(Run("impact", "Orders", "--relation", "writes", "--json"));
        Assert.Equal(2, (int)impact["total"]!);
        Assert.Equal(2, ((JsonArray)impact["affected"]!).Count);
        Assert.Equal("writes", (string)Assert.Single((JsonArray)impact["relations"]!)!);
        Assert.All((JsonArray)impact["affected"]!, a => Assert.True((int)a!["distance"]! >= 1));

        var path = Json(Run("path", "frmMain.Save", "Orders", "--json"));
        Assert.True((bool)path["found"]!);
        Assert.Equal(SampleGraph.Save, (string)path["from"]!["id"]!);
        Assert.NotEmpty((JsonArray)path["steps"]!);

        var usage = Json(Run("db-usage", "Orders", "--json"));
        Assert.Equal("Orders", (string)usage["target"]!["name"]!);
        Assert.True((int)usage["counts"]!["confirmed"]! > 0);
        Assert.NotEmpty((JsonArray)usage["users"]!);
    }

    [Fact]
    public void Json_is_indented_one_field_per_line()
    {
        string text = Run("search", "sav", "--json");
        Assert.StartsWith("{\n  \"query\": \"sav\",\n  \"total\": 2,\n", text);
        Assert.EndsWith("}\n", text);
        Assert.DoesNotContain("\r", text);
    }

    [Fact]
    public void A_name_that_picks_no_node_fails_with_the_candidates()
    {
        var (code, text) = RunAny("show", "zzz");
        Assert.Equal(1, code);
        Assert.StartsWith("Nothing is called 'zzz'.", text);

        (code, text) = RunAny("impact", "*sav*", "--json");
        Assert.Equal(1, code);
        var err = Json(text);
        Assert.StartsWith("'*sav*' matches 2 things.", (string)err["error"]!);
        Assert.Equal(2, ((JsonArray)err["candidates"]!).Count);
        Assert.Contains(SampleGraph.Save, ((JsonArray)err["candidates"]!).Select(c => (string)c!["id"]!));

        (code, text) = RunAny("path", "frmMain.Save", "zzz", "--json");
        Assert.Equal(1, code);
        Assert.Equal("Nothing is called 'zzz'.", (string)Json(text)["error"]!);
        Assert.Equal(1, RunAny("db-usage", "zzz").Code);
    }

    [Fact]
    public void Out_writes_the_answer_to_a_file_and_says_where()
    {
        string file = Path.Combine(_dir, "answers", "orders.txt");   // the folder is made
        string console = Run("show", "Orders", "--out", file);
        string expected = Run("show", "Orders");
        Assert.Equal(expected, File.ReadAllText(file));
        string[] lines = console.TrimEnd('\n').Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal(expected.Split('\n')[0], lines[0]);   // the headline
        Assert.Equal($"Wrote {expected.Count(c => c == '\n')} lines to {file}", lines[1]);
        Assert.False(File.ReadAllBytes(file).AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));   // no BOM

        string jsonFile = Path.Combine(_dir, "impact.json");
        console = Run("impact", "Orders", "--json", "--out", jsonFile);
        Assert.StartsWith("Wrote ", console);
        Assert.Single(console.TrimEnd('\n').Split('\n'));
        Assert.Equal(Run("impact", "Orders", "--json"), File.ReadAllText(jsonFile));
    }

    [Fact]
    public void Out_lifts_the_default_limit_but_keeps_one_asked_for()
    {
        string file = Path.Combine(_dir, "s.txt");
        Run("search", "s", "--limit", "1");
        Run("search", "sav", "--out", file, "--limit", "1");
        Assert.Contains("1 more", File.ReadAllText(file));
        Run("search", "sav", "--out", file);
        Assert.DoesNotContain("more", File.ReadAllText(file));
        Run("search", "sav", "--out", file, "--json");
        var all = Json(File.ReadAllText(file));
        Assert.False((bool)all["truncated"]!);
        Assert.Equal(2, ((JsonArray)all["results"]!).Count);
    }

    [Fact]
    public void Out_problems_are_reported_and_leave_no_file()
    {
        string file = Path.Combine(_dir, "none.txt");
        var (code, text) = RunAny("show", "zzz", "--out", file);
        Assert.Equal(1, code);
        Assert.StartsWith("Nothing is called 'zzz'.", text);   // on the console, not in the file
        Assert.False(File.Exists(file));
        Assert.StartsWith("Could not write ", Error("show", "Orders", "--out", _dir));   // a folder, not a file
        Assert.Equal("--out needs a value", Error("show", "Orders", "--out"));
        Assert.Equal("Unexpected argument(s): --json", Error("build", "--json"));
    }

    [Fact]
    public void Unknown_options_and_bad_values_say_what_is_wrong()
    {
        Assert.StartsWith("Unknown option for show: --dir", Error("show", "Orders", "--dir", "out"));
        Assert.StartsWith("Unknown options for impact: --deep -x", Error("impact", "Orders", "--deep", "-x"));
        Assert.Equal("--direction must be in, out or both, not 'up'.", Error("show", "Orders", "--direction", "up"));
        Assert.Equal("--depth needs a whole number of at least 1, not 'two'.", Error("impact", "Orders", "--depth", "two"));
        Assert.Equal("Expected one name, got 2: \"Order\", \"Entry\" (quote a name with spaces).", Error("show", "Order", "Entry"));
    }
}
