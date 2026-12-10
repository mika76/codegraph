using CodeGraph.Text;

namespace CodeGraph.Tests;

public class ScrubTests
{
    [Fact]
    public void CLike_blanks_comments_and_strings_keeping_length()
    {
        const string src = "int a = 1; // note\nvar s = \"select * from Orders\"; /* x\ny */ char c = 'q';";
        var (code, strings) = Scrub.CLike(src);
        Assert.Equal(src.Length, code.Length);
        Assert.DoesNotContain("note", code);
        Assert.DoesNotContain("Orders", code);
        Assert.Equal(src.Split('\n').Length, code.Split('\n').Length);
        Assert.Equal(["select * from Orders"], strings.Select(s => s.Value));
    }

    [Fact]
    public void CLike_verbatim_string_unescapes_doubled_quotes()
    {
        var (_, strings) = Scrub.CLike("x = @\"say \"\"hi\"\"\";");
        Assert.Equal("say \"hi\"", Assert.Single(strings).Value);
    }

    [Fact]
    public void CLike_raw_string_ends_at_as_many_quotes_as_it_started_with()
    {
        string q3 = new('"', 3), q4 = new('"', 4);
        string src = $"a = {q3}\n  it's // not a comment \\ \n  {q3}; b = {q4}x {q3}y{q3} \"z\"{q4}; c = \"last\"; // gone";
        var (code, strings) = Scrub.CLike(src);
        Assert.Equal(src.Length, code.Length);
        Assert.Equal(src.Split('\n').Length, code.Split('\n').Length);
        Assert.Equal(["\n  it's // not a comment \\ \n  ", $"x {q3}y{q3} \"z\"", "last"], strings.Select(s => s.Value));
        Assert.DoesNotContain("comment", code);
        Assert.DoesNotContain("gone", code);
        Assert.Contains("; c = ", code);
        // not closed: the rest is the string; C and JavaScript have no raw strings
        Assert.Equal("rest", Assert.Single(Scrub.CLike(q3 + "rest").Strings).Value);
        Assert.Equal(["", "x"], Scrub.CLike(q3 + "x\n", verbatimAt: false).Strings.Select(s => s.Value));
    }

    [Fact]
    public void Vb_handles_apostrophe_rem_and_doubled_quotes()
    {
        const string src = "x = \"a \"\"b\"\"\" ' comment\nRem whole line\ny = 1";
        var (code, strings) = Scrub.Vb(src);
        Assert.Equal(src.Length, code.Length);
        Assert.DoesNotContain("comment", code);
        Assert.DoesNotContain("whole", code);
        Assert.Contains("y = 1", code);
        Assert.Equal("a \"b\"", Assert.Single(strings).Value);
    }

    [Fact]
    public void Vb_does_not_treat_Remove_as_comment()
    {
        var (code, _) = Scrub.Vb("Remove x");
        Assert.Equal("Remove x", code);
    }

    [Fact]
    public void PowerShell_here_string_close_does_not_open_new_string()
    {
        const string src = "$q = @'\nselect 1\n'@\n$x = 'a'";
        var (code, strings) = Scrub.PowerShell(src);
        Assert.Equal(src.Length, code.Length);
        Assert.Equal(["select 1", "a"], strings.Select(s => s.Value));
    }

    [Fact]
    public void Sql_nested_comments()
    {
        var (code, _) = Scrub.Sql("select /* a /* b */ c */ 1");
        Assert.Equal("select                   1", code);
    }

    [Fact]
    public void LineIndex_maps_offsets()
    {
        var li = new LineIndex("ab\ncd\n\nef");
        Assert.Equal(1, li.Line(0));
        Assert.Equal(1, li.Line(2));
        Assert.Equal(2, li.Line(3));
        Assert.Equal(4, li.Line(7));
    }
}

public class SqlTextTests
{
    [Fact]
    public void Refs_finds_reads_writes_execs()
    {
        var refs = SqlText.Refs("insert into dbo.Orders (a) select a from [dbo].[Accounts] c join Suppliers p on 1=1; exec bill_Customer_Get @x");
        Assert.Contains(("write", "dbo.orders"), refs);
        Assert.Contains(("read", "dbo.accounts"), refs);
        Assert.Contains(("read", "suppliers"), refs);
        Assert.Contains(("exec", "bill_customer_get"), refs);
    }

    [Fact]
    public void Comma_joins_read_every_table()
    {
        var refs = SqlText.Refs("select o.Id, l.Qty from Orders o, dbo.Lines l, Items where o.Id = l.OrderId");
        Assert.Contains(("read", "orders"), refs);
        Assert.Contains(("read", "dbo.lines"), refs);
        Assert.Contains(("read", "items"), refs);
        Assert.DoesNotContain(refs, r => r.Name == "where");
        var cols = SqlText.Columns("select o.Total, l.Qty from Orders o, Lines l");
        Assert.Equal("orders", cols.Single(c => c.Name == "total").Table);
        Assert.Equal("lines", cols.Single(c => c.Name == "qty").Table);
    }

    [Fact]
    public void Delete_from_is_not_also_a_read()
    {
        var refs = SqlText.Refs("delete from Orders where id = 1");
        Assert.Equal([("write", "orders")], refs);
    }

    [Fact]
    public void Temp_tables_and_variables_are_skipped()
    {
        Assert.Empty(SqlText.Refs("select * from #tmp join @t on 1=1"));
    }

    [Theory]
    [InlineData("exec get_orders", "get_orders")]
    [InlineData("EXEC dbo.GetOrders @id = 1", "dbo.getorders")]
    [InlineData("EXEC cleanup;", "cleanup")]
    [InlineData("exec fetchall 'x', 2", "fetchall")]
    [InlineData("EXEC archive NULL\nGO", "archive")]
    [InlineData("EXEC master.dbo.xp_info", "master.dbo.xp_info")]
    [InlineData("EXEC orders_purge -- nightly", "orders_purge")]
    [InlineData("EXEC GetOrders \nFailed to load orders", "getorders")]  // the next piece of a concatenation
    [InlineData("Failed to execute backup job", null)]
    [InlineData("execute step : ", null)]
    [InlineData("Execute the command", null)]
    [InlineData("Execute Stored Procedure responsible for it", null)]
    [InlineData("EXEC sp_", null)]                                        // "EXEC sp_" + name
    public void Exec_needs_a_call_shape(string sql, string? proc) =>
        Assert.Equal(proc, SqlText.Refs(sql).Where(r => r.Mode == "exec").Select(r => r.Name).SingleOrDefault());

    private static string Uses(string sql) => string.Join(" ", SqlText.Columns(sql)
        .Select(c => $"{c.Mode}:{(c.Table is null ? "?" : c.Table)}.{c.Name}").Order(StringComparer.Ordinal));

    [Fact]
    public void Columns_with_aliases_and_modes()
    {
        Assert.Equal("read:?.status read:?.total read:dbo.orders.id",
            Uses("select o.Id, Total from dbo.Orders o where Status = @s"));
        Assert.Equal("read:?.id read:?.status write:orders.status write:orders.total",
            Uses("UPDATE Orders SET Total = 0, Orders.Status = Status + 1 WHERE Id = @id"));
        Assert.Equal("write:orders.id write:orders.total",
            Uses("insert into Orders (Id, Total) values (@id, @t)"));
        // two statements: each column belongs to its own statement's tables
        var two = SqlText.Columns("SELECT Total FROM Orders; DELETE FROM Lines WHERE LineNo = 1");
        Assert.Equal(["orders"], two.Single(c => c.Name == "total").Tables);
        Assert.Equal(["lines"], two.Single(c => c.Name == "lineno").Tables);
        // CASE ... END does not end the statement
        Assert.Equal(["orders"], SqlText.Columns("select case when Paid = 1 then 'y' end as x, Total from Orders")
            .Single(c => c.Name == "total").Tables);
    }

    [Fact]
    public void Columns_in_definitions_and_alter_table()
    {
        Assert.Empty(SqlText.Columns("CREATE TABLE Orders (Id int, Total money)"));
        var altered = SqlText.Columns("ALTER TABLE dbo.Orders ALTER COLUMN Total decimal(10,2) NOT NULL").Single(c => c.Name == "total");
        Assert.Equal("alter", altered.Mode);
        Assert.Equal("dbo.orders", altered.Table);
        // the usual patch shape: guarded by IF NOT EXISTS
        var guarded = SqlText.Columns("IF NOT EXISTS (SELECT * FROM syscolumns WHERE name = 'Paid') ALTER TABLE Orders ADD Paid bit NULL");
        Assert.Equal(("alter", "orders"), guarded.Where(c => c.Name == "paid").Select(c => (c.Mode, c.Table)).Single());
        // a procedure header names parameters, not columns; its body does
        var proc = SqlText.Columns("CREATE PROCEDURE p @Total int AS BEGIN SELECT Total FROM Orders END");
        Assert.Equal("read", proc.Single(c => c.Name == "total").Mode);
        Assert.DoesNotContain(proc, c => c.Name == "p");
    }

    [Fact]
    public void Function_calls_under_any_schema()
    {
        var refs = SqlText.Refs("select dbo.TotalOf(1), sales.net_total(2), [app].[Fx](3), x.value('a', 'int') from t");
        Assert.Contains(("call", "dbo.totalof"), refs);
        Assert.Contains(("call", "sales.net_total"), refs);
        Assert.Contains(("call", "app.fx"), refs);
        Assert.DoesNotContain(refs, r => r.Name == "totalof" || r.Name.StartsWith("1"));
    }

    [Theory]
    [InlineData("bill___Customer_Get", "bill___customer_get")]
    [InlineData("getorders", "getorders")]
    [InlineData("ORDERS_GET", "orders_get")]
    [InlineData("[dbo].[Orders]", "orders")]
    [InlineData("sales.GetOrders", "sales.getorders")]
    [InlineData("[app].[Order Lines]", "app.order lines")]
    [InlineData("select 1", null)]
    [InlineData("two words", null)]
    [InlineData("a.b.c.d", null)]
    public void LiteralIdentifier(string s, string? expected) => Assert.Equal(expected, SqlText.LiteralIdentifier(s));

    [Theory]
    [InlineData("~/api/Orders/{id:int}/?x=1", "api/orders/{}")]
    [InlineData("`/m/${n}/h`", "m/{}/h")]
    [InlineData("https://host:5000/inventory/items", "inventory/items")]
    [InlineData("/users/:id", "users/{}")]
    [InlineData(":view/:id", "{}/{}")]
    public void Route_normalisation(string input, string expected) => Assert.Equal(expected, Routes.Normalize(input));
}

public class ConfigTests
{
    [Fact]
    public void Loads_json_with_comments_and_resolves_paths()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        string path = Path.Combine(dir, "codegraph.json");
        File.WriteAllText(path, """
            // comment
            {
              "output": "./out",
              "repos": [ { "path": "C:/x/Shop" }, { "name": "B", "path": "rel/b", "ignore": ["Docs"] }, ],
              "external_ignore_extra": ["Foo"],
              "obsidian": { "max_routines_per_note": 10 },
            }
            """);
        var cfg = Config.Load(path);
        Assert.Equal(Path.Combine(dir, "out"), cfg.Output);
        Assert.Equal("Shop", cfg.Repos[0].Name);
        Assert.Equal(Path.GetFullPath(Path.Combine(dir, "rel/b")), cfg.Repos[1].Path);
        Assert.Equal(["Docs"], cfg.Repos[1].Ignore);
        Assert.Contains("Foo", cfg.ExternalIgnore);
        Assert.Contains("mscorlib", cfg.ExternalIgnore);
        Assert.Equal(10, cfg.Obsidian.MaxRoutinesPerNote);
        Assert.True(cfg.Obsidian.GraphColors);
    }

    [Fact]
    public void Duplicate_repo_names_are_rejected()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "c.json");
        File.WriteAllText(path, """{ "repos": [ { "name": "A", "path": "x" }, { "name": "a", "path": "y" } ] }""");
        Assert.Throws<CodeGraphException>(() => Config.Load(path));
    }

    [Fact]
    public void Example_config_written_by_init_loads()
    {
        var cfg = Config.Load(Path.Combine(AppContext.BaseDirectory, "Examples", "codegraph.json"));
        Assert.Equal("MyApp", Assert.Single(cfg.Repos).Name);
    }
}
