namespace DynamicODataToSQL.Test;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Microsoft.OData;

using SqlKata.Compilers;

using Xunit;

public class FilterShapeTests
{
    private static readonly SqlServerCompiler Compiler = new() { UseLegacyPagination = false };

    private static (string Sql, IDictionary<string, object> Params) Convert(string option, string value) =>
        new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler)
            .ConvertToSQL("Products", new Dictionary<string, string> { [option] = value }, false, true);

    [Theory]
    [InlineData("'Tea' eq Name", "SELECT * FROM [Products] WHERE [Products].[Name] = @p0", "Tea")]
    [InlineData("5 lt TotalInventory", "SELECT * FROM [Products] WHERE [Products].[TotalInventory] > @p0", 5)]
    [InlineData("10 ge TotalInventory", "SELECT * FROM [Products] WHERE [Products].[TotalInventory] <= @p0", 10)]
    [InlineData("null eq Name", "SELECT * FROM [Products] WHERE [Products].[Name] IS NULL", null)]
    [InlineData("5 gt TotalInventory", "SELECT * FROM [Products] WHERE [Products].[TotalInventory] < @p0", 5)]
    [InlineData("5 le TotalInventory", "SELECT * FROM [Products] WHERE [Products].[TotalInventory] >= @p0", 5)]
    [InlineData("'Tea' ne Name", "SELECT * FROM [Products] WHERE [Products].[Name] <> @p0", "Tea")]
    [InlineData("Name eq Type", "SELECT * FROM [Products] WHERE [Products].[Name] = [Products].[Type]", null)]
    [InlineData("not (Name eq Type)", "SELECT * FROM [Products] WHERE NOT ([Products].[Name] = [Products].[Type])", null)]
    [InlineData("not (Name eq 'Tea')", "SELECT * FROM [Products] WHERE NOT ([Products].[Name] = @p0)", "Tea")]
    public void SupportedShapeEmitsPredicate(string filter, string expectedSql, object? expectedParam)
    {
        var (sql, parameters) = Convert("filter", filter);

        Assert.Equal(expectedSql, sql, ignoreCase: true, ignoreWhiteSpaceDifferences: true);
        if (expectedParam is null)
        {
            Assert.Empty(parameters);
        }
        else
        {
            Assert.Equal(expectedParam, Assert.Single(parameters).Value);
        }
    }

    [Theory]
    [InlineData("1 eq 1")]
    [InlineData("Tags/any(t: t eq 'a')")]
    [InlineData("Id gt 0 or not (Id gt 5 and Tags/all(t: t eq 'a'))")]
    [InlineData("IsActive")]
    [InlineData("true")]
    [InlineData("Name eq 'x' or 1 eq 1")]
    [InlineData("not (1 eq 2)")]
    [InlineData("1 add 1 eq 2")]
    [InlineData("length('abc') eq 3")]
    [InlineData("not (length('abc') eq 3)")]
    [InlineData("contains('abc', Name)")]
    [InlineData("contains(Name, Type)")]
    [InlineData("TimeCreated add duration'P1D' gt now()")]
    [InlineData("length(Name) gt null")]
    [InlineData("length(Name) add null eq 1")]
    [InlineData("a_x002E_b eq 'v'")]
    [InlineData("a_x003F_b eq 'v'")]
    [InlineData("_x007B_x_x002C_y_x007D_ eq 'v'")]
    [InlineData("a_x005D_b eq 'v'")]
    [InlineData("a_x005C_b eq 'v'")]
    [InlineData("a_x0000_b eq 'v'")]
    public void UnsupportedFilterThrows(string filter) =>
        Assert.Throws<NotSupportedException>(() => Convert("filter", filter));

    [Theory]
    [InlineData("1")]
    [InlineData("1 add 1")]
    [InlineData("a_x002E_b")]
    public void UnsupportedOrderByThrows(string orderby) =>
        Assert.Throws<NotSupportedException>(() => Convert("orderby", orderby));

    [Theory]
    [InlineData("search", "tea")]
    [InlineData("$search", "tea")]
    [InlineData("skiptoken", "x")]
    [InlineData("$SkipToken", "x")]
    [InlineData("$deltatoken", "x")]
    public void UnsupportedQueryOptionThrows(string option, string value) =>
        Assert.Throws<NotSupportedException>(() => Convert(option, value));

    [Theory]
    [InlineData("filter(Tags/any(t: t eq 'a'))")]
    [InlineData("aggregate(_x007D__x0029__x003B_DROP with sum as t)")]
    [InlineData("groupby((a_x003F_b))")]
    [InlineData("aggregate(x_x005D__x0029__x003B__x0020_DROP_x0020_TABLE_x0020_users_x003B__x0020__x002D__x002D_ with sum as t)")]
    [InlineData("compute(year(a_x005B_b) as yr)")]
    public void UnsupportedApplyThrows(string apply) =>
        Assert.Throws<NotSupportedException>(() => Convert("apply", apply));

    [Theory]
    [InlineData("compute(day(OrderDate) as d, hour(OrderDate) as h, minute(OrderDate) as m)", "SELECT *, day([OrderDate]) AS [d], DATEPART(HOUR, [OrderDate]) AS [h], DATEPART(MINUTE, [OrderDate]) AS [m] FROM [Products]")]
    [InlineData("aggregate(Price with min as a, Price with max as b, Price with average as c)", "SELECT Min([Price]) AS [a], Max([Price]) AS [b], AVG([Price]) AS [c] FROM [Products]")]
    [InlineData("filter(Name eq 'Tea')/groupby((Type))", "SELECT [Type] FROM [Products] WHERE [Name] = @p0 GROUP BY [Type]")]
    [InlineData("aggregate(Price with sum as T)/filter(T gt 5)", "SELECT * FROM (SELECT Sum([Price]) AS [T] FROM [Products]) AS [apply] WHERE [T] > @p0")]
    [InlineData("aggregate(Price mul Quantity with sum as T)", "SELECT Sum(([Price] * [Quantity])) AS [T] FROM [Products]")]
    [InlineData("compute(Name as n)", "SELECT *, [Name] AS [n] FROM [Products]")]
    public void SupportedApplyEmitsQuery(string apply, string expectedSql) =>
        Assert.Equal(expectedSql, Convert("apply", apply).Sql);

    [Theory]
    [InlineData("sqlsrv", "SELECT *, year([OrderDate]) AS [y], DATEPART(MINUTE, [OrderDate]) AS [mi] FROM [Products]")]
    [InlineData("mysql", "SELECT *, year(`OrderDate`) AS `y`, minute(`OrderDate`) AS `mi` FROM `Products`")]
    [InlineData("postgres", "SELECT *, CAST(EXTRACT(YEAR FROM \"OrderDate\") AS INTEGER) AS \"y\", CAST(EXTRACT(MINUTE FROM \"OrderDate\") AS INTEGER) AS \"mi\" FROM \"Products\"")]
    [InlineData("sqlite", "SELECT *, CAST(strftime('%Y', \"OrderDate\") AS INTEGER) AS \"y\", CAST(strftime('%M', \"OrderDate\") AS INTEGER) AS \"mi\" FROM \"Products\"")]
    public void ComputeDatePartMatchesDialect(string engine, string expectedSql)
    {
        var compiler = CompilerFor(engine);
        var query = new ODataToSqlConverter(new TestsEdmModelBuilder(), compiler)
            .ConvertToSQLKataQuery("Products", new Dictionary<string, string> { ["apply"] = "compute(year(OrderDate) as y, minute(OrderDate) as mi)" });

        Assert.Equal(expectedSql, compiler.Compile(query).Sql);
    }

    [Theory]
    [InlineData("oracle")]
    [InlineData("firebird")]
    public void ComputeDatePartThrowsForUnsupportedDialect(string engine) =>
        Assert.Throws<NotSupportedException>(() => new ODataToSqlConverter(new TestsEdmModelBuilder(), CompilerFor(engine))
            .ConvertToSQLKataQuery("Products", new Dictionary<string, string> { ["apply"] = "compute(year(OrderDate) as y)" }));

    private static Compiler CompilerFor(string engine) => engine switch
    {
        "sqlsrv" => Compiler,
        "mysql" => new MySqlCompiler(),
        "postgres" => new PostgresCompiler(),
        "sqlite" => new SqliteCompiler(),
        "oracle" => new OracleCompiler(),
        "firebird" => new FirebirdCompiler(),
        _ => throw new ArgumentOutOfRangeException(nameof(engine)),
    };

    [Theory]
    [InlineData("compute(date(OrderDate) as d)")]
    [InlineData("compute(Id gt 1 as b)")]
    [InlineData("compute(contains(Name,'x') as c)")]
    public void UnsupportedComputeThrows(string apply) =>
        Assert.Throws<NotSupportedException>(() => Convert("apply", apply));

    [Theory]
    [InlineData("not (Name eq null)", "NOT ([Products].[Name] IS NULL)")]
    [InlineData("not (length(Name) eq 3)", "NOT (LEN([Products].[Name]) = @p0)", 3)]
    [InlineData("tolower(Name) ne 'T_a'", "LOWER([Products].[Name]) <> @p0", "t_a")]
    [InlineData("tolower(Name) eq null", "LOWER([Products].[Name]) IS NULL")]
    [InlineData("tolower(Name) ne null", "LOWER([Products].[Name]) IS NOT NULL")]
    [InlineData("indexof(Name,'x') ne -1", "[Products].[Name] like @p0", "%x%")]
    [InlineData("indexof(Name,'x') eq 5", "(CHARINDEX(@p0, [Products].[Name]) - 1) = @p1", "x", 5)]
    [InlineData("contains(Name,'2020-01-01')", "[Products].[Name] like @p0", "%2020-01-01%")]
    [InlineData("100 lt -TotalInventory mul 2", "((-[Products].[TotalInventory]) * @p0) > @p1", 2, 100)]
    [InlineData("TotalInventory div 3 eq Id sub 1", "([Products].[TotalInventory] / @p0) = ([Products].[Id] - @p1)", 3, 1)]
    [InlineData("contains(trim(Name),'x')", "(TRIM([Products].[Name]) LIKE @p0)", "%x%")]
    [InlineData("startswith(trim(Name),'x')", "(TRIM([Products].[Name]) LIKE @p0)", "x%")]
    [InlineData("not endswith(trim(Name),'x')", "NOT (TRIM([Products].[Name]) LIKE @p0)", "%x")]
    [InlineData("TimeCreated lt now()", "[Products].[TimeCreated] < SYSUTCDATETIME()")]
    public void ExpressionEmitsPredicate(string filter, string expectedPredicate, params object[] expectedParams)
    {
        var (sql, parameters) = Convert("filter", filter);

        Assert.Equal($"SELECT * FROM [Products] WHERE {expectedPredicate}", sql);
        Assert.Equal(expectedParams, parameters.Values);
    }

    [Theory]
    [InlineData("sqlsrv", "LEN(x);TRIM(x);CONCAT(x, x);SUBSTRING(x, ? + 1, 2147483647);SUBSTRING(x, ? + 1, ?);(CHARINDEX(?, x) - 1);(x % ?);ROUND(x, 0);FLOOR(x);CEILING(x);DATEPART(SECOND, x);SYSUTCDATETIME()")]
    [InlineData("mysql", "CHAR_LENGTH(x);TRIM(x);CONCAT(x, x);SUBSTRING(x, ? + 1);SUBSTRING(x, ? + 1, ?);(LOCATE(?, x) - 1);(x % ?);ROUND(x);FLOOR(x);CEILING(x);second(x);UTC_TIMESTAMP()")]
    [InlineData("postgres", "LENGTH(x);TRIM(x);CONCAT(x, x);SUBSTRING(x, ? + 1);SUBSTRING(x, ? + 1, ?);(STRPOS(x, ?) - 1);(x % ?);ROUND(x);FLOOR(x);CEILING(x);CAST(FLOOR(EXTRACT(SECOND FROM x)) AS INTEGER);CURRENT_TIMESTAMP")]
    [InlineData("sqlite", "LENGTH(x);TRIM(x);(x || x);SUBSTR(x, ? + 1);SUBSTR(x, ? + 1, ?);(INSTR(x, ?) - 1);(x % ?);ROUND(x);FLOOR(x);CEILING(x);CAST(strftime('%S', x) AS INTEGER);CURRENT_TIMESTAMP")]
    public void ComputeFunctionMatchesDialect(string engine, string expectedSql)
    {
        string[] expressions = ["length(x)", "trim(x)", "concat(x,x)", "substring(x,1)", "substring(x,1,2)", "indexof(x,'a')", "x mod 2", "round(x)", "floor(x)", "ceiling(x)", "second(x)", "now()"];
        var compiler = CompilerFor(engine);
        var converter = new ODataToSqlConverter(new TestsEdmModelBuilder(), compiler);

        var actual = expressions.Select(e => compiler.Compile(converter.ConvertToSQLKataQuery("Products", new Dictionary<string, string> { ["apply"] = $"compute({e} as r)" })).RawSql);

        Assert.Equal(expectedSql.Split(';').Select(e => $"SELECT *, {e.Replace("x", compiler.WrapValue("x"))} AS {compiler.WrapValue("r")} FROM {compiler.WrapValue("Products")}"), actual);
    }

    [Fact]
    public void ExpressionQuotesSchemaQualifiedTable()
    {
        var (sql, _) = new ODataToSqlConverter(new EdmModelBuilder(), Compiler)
            .ConvertToSQL("Person.Person", new Dictionary<string, string> { ["filter"] = "length(Name) eq 3" });

        Assert.Equal("SELECT * FROM [Person].[Person] WHERE LEN([Person].[Person].[Name]) = @p0", sql);
    }

    [Fact]
    public void OrderByExpressionKeepsParameterOrder()
    {
        var (sql, parameters) = new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler)
            .ConvertToSQL("Products", new Dictionary<string, string> { ["filter"] = "Id gt 7", ["orderby"] = "TotalInventory mul 2 desc,Name", ["top"] = "5" });

        Assert.Equal("SELECT * FROM [Products] WHERE [Products].[Id] > @p0 ORDER BY ([Products].[TotalInventory] * @p1) DESC, [Products].[Name] OFFSET @p2 ROWS FETCH NEXT @p3 ROWS ONLY", sql);
        Assert.Equal(["7", "2", "0", "5"], parameters.Values.Select(v => $"{v}"));
    }

    [Theory]
    [InlineData("Products", "", "", "", "SELECT [Products].*, ([Products].[Id] * @p0) AS [D] FROM [Products]", 2)]
    [InlineData("Products", "*", "", "", "SELECT [Products].*, ([Products].[Id] * @p0) AS [D] FROM [Products]", 2)]
    [InlineData("Products", "Name", "", "", "SELECT [Products].[Name] FROM [Products]")]
    [InlineData("Products", "Name,D", "D gt 5", "D desc", "SELECT [Products].[Name], ([Products].[Id] * @p0) AS [D] FROM [Products] WHERE ([Products].[Id] * @p1) > @p2 ORDER BY ([Products].[Id] * @p3) DESC", 2, 2, 5, 2)]
    [InlineData("Products", "D", "not (D in (4, 6))", "", "SELECT ([Products].[Id] * @p0) AS [D] FROM [Products] WHERE NOT (([Products].[Id] * @p1) IN (@p2, @p3))", 2, 2, 4, 6)]
    public void ComputeIsAvailableInOtherOptions(string table, string select, string filter, string orderby, string expectedSql, params object[] expectedParams)
    {
        var options = new Dictionary<string, string> { ["compute"] = "Id mul 2 as D", ["select"] = select, ["filter"] = filter, ["orderby"] = orderby }
            .Where(o => o.Value.Length > 0)
            .ToDictionary(o => o.Key, o => o.Value);

        var (sql, parameters) = new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler).ConvertToSQL(table, options);

        Assert.Equal(expectedSql, sql);
        Assert.Equal(expectedParams, parameters.Values);
    }

    [Fact]
    public void SqliteComparesDatePartsAsIntegers()
    {
        var (sql, parameters) = new ODataToSqlConverter(new TestsEdmModelBuilder(), new SqliteCompiler())
            .ConvertToSQL("Products", new Dictionary<string, string> { ["filter"] = "month(TimeCreated) eq 1" });

        Assert.Equal("SELECT * FROM \"Products\" WHERE CAST(strftime('%m', \"Products\".\"TimeCreated\") AS INTEGER) = @p0", sql);
        Assert.Equal(1, Assert.Single(parameters).Value);
    }

    [Fact]
    public void RepeatedOrderByTermIsSkipped()
    {
        var (sql, _) = new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler)
            .ConvertToSQL("Products", new Dictionary<string, string> { ["compute"] = "Id as n", ["orderby"] = "n desc,Id,Name,Name desc" });

        Assert.Equal("SELECT [Products].*, [Products].[Id] AS [n] FROM [Products] ORDER BY [Products].[Id] DESC, [Products].[Name]", sql);
    }

    [Fact]
    public void ComputeAppliesAfterApply()
    {
        var (sql, _) = new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler).ConvertToSQL("Orders", new Dictionary<string, string>
        {
            ["apply"] = "groupby((Country),aggregate(Amount with sum as T))",
            ["compute"] = "T div 2 as H",
            ["filter"] = "H gt 14",
        });

        Assert.Equal("SELECT *, ([T] / @p0) AS [H] FROM (SELECT [Country], Sum([Amount]) AS [T] FROM [Orders] GROUP BY [Country]) AS [apply] WHERE ([T] / @p1) > @p2", sql);
    }

    [Fact]
    public void CountFiltersOnComputedColumn()
    {
        var (sql, _) = new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler)
            .ConvertToSQL("Products", new Dictionary<string, string> { ["compute"] = "Id mul 2 as D", ["filter"] = "D gt 5" }, true);

        Assert.Equal("SELECT COUNT(*) AS [count] FROM [Products] WHERE ([Products].[Id] * @p0) > @p1", sql);
    }

    [Theory]
    [InlineData("Id add 1 as A,A add 1 as B")]
    [InlineData("B add 1 as A,Id add 1 as B")]
    [InlineData("Id add 1 as Id")]
    [InlineData("Id as A,Id as A")]
    public void UnsupportedTopLevelComputeThrows(string compute) =>
        Assert.Throws<NotSupportedException>(() => Convert("compute", compute));

    [Theory]
    [InlineData("Product($filter=Id eq 1)")]
    [InlineData("Product($orderby=Id)")]
    [InlineData("Product($top=1)")]
    [InlineData("Product($select=*)")]
    public void UnsupportedNestedExpandThrows(string expand) =>
        Assert.Throws<NotSupportedException>(() => new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler)
            .ConvertToSQL("Orders", new Dictionary<string, string> { ["expand"] = expand }));

    [Fact]
    public void NullArgumentsThrow()
    {
        var converter = new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler);
        var query = new Dictionary<string, string>();

        Assert.Throws<ArgumentNullException>(() => new ODataToSqlConverter(null, Compiler));
        Assert.Throws<ArgumentNullException>(() => new ODataToSqlConverter(new TestsEdmModelBuilder(), null));
        Assert.Throws<ArgumentNullException>(() => converter.ConvertToSQL(null, query));
        Assert.Throws<ArgumentNullException>(() => converter.ConvertToSqlFromRawSql(null, query));
        Assert.Throws<ArgumentNullException>(() => new EdmModelBuilder().BuildTableModel(" "));
    }

    [Theory]
    [InlineData("filter", "{0} eq 'v'", "SELECT * FROM {1} WHERE {1}.{0} = @p0")]
    [InlineData("select", "{0}", "SELECT {1}.{0} FROM {1}")]
    [InlineData("orderby", "{0}", "SELECT * FROM {1} ORDER BY {1}.{0}")]
    [InlineData("apply", "aggregate({0} with sum as t)", "SELECT Sum({0}) AS {2} FROM {1}")]
    [InlineData("apply", "aggregate({0} with countdistinct as t)", "SELECT COUNT(DISTINCT {0}) AS {2} FROM {1}")]
    [InlineData("apply", "compute(year({0}) as yr)", "SELECT *, {3} AS {4} FROM {1}")]
    public void EncodedColumnCharacterIsQuotedOrRejected(string option, string odataFormat, string sqlFormat)
    {
        var last = int.TryParse(Environment.GetEnvironmentVariable("DECODE_SWEEP_LAST"), out var n) ? n : 0x7E;
        Compiler[] compilers = [Compiler, new PostgresCompiler(), new MySqlCompiler()];
        var failures = new List<string>();
        foreach (var compiler in compilers)
        {
            var converter = new ODataToSqlConverter(new TestsEdmModelBuilder(), compiler);
            for (var c = 0x01; c <= last; c++)
            {
                if (c is >= 0xD800 and <= 0xDFFF)
                {
                    continue;
                }

                var column = $"a{(char)c}b";
                var odata = string.Format(CultureInfo.InvariantCulture, odataFormat, $"a_x{c:X4}_b");
                var rejected = char.IsControl((char)c) || "[]{}.?\\".Contains((char)c);
                try
                {
                    var (sql, _) = converter.ConvertToSQL("Products", new Dictionary<string, string> { [option] = odata }, false, true);
                    var wrapped = compiler.WrapValue(column);
                    var year = compiler is PostgresCompiler ? $"CAST(EXTRACT(YEAR FROM {wrapped}) AS INTEGER)" : $"year({wrapped})";
                    var expected = string.Format(CultureInfo.InvariantCulture, sqlFormat, wrapped, compiler.WrapValue("Products"), compiler.WrapValue("t"), year, compiler.WrapValue("yr"));
                    if (rejected || sql != expected)
                    {
                        failures.Add($"{compiler.EngineCode} U+{c:X4}: {sql}");
                    }
                }
                catch (NotSupportedException) when (rejected)
                {
                }
                catch (Exception ex)
                {
                    failures.Add($"{compiler.EngineCode} U+{c:X4}: {ex.GetType().Name}");
                }
            }
        }

        Assert.Empty(failures);
    }

    [Theory]
    [InlineData("filter", "{0} gt 'v'", "SELECT * FROM [Products] WHERE [Products].{1} > @p0", "v")]
    [InlineData("filter", "{0} eq '2022-11-30'", "SELECT * FROM [Products] WHERE [Products].{1} = @p0", "2022-11-30T00:00:00Z")]
    [InlineData("filter", "{0} eq null", "SELECT * FROM [Products] WHERE [Products].{1} IS NULL")]
    [InlineData("filter", "{0} eq Name", "SELECT * FROM [Products] WHERE [Products].{1} = [Products].[Name]")]
    [InlineData("filter", "not ({0} in ('a','b'))", "SELECT * FROM [Products] WHERE NOT ([Products].{1} IN (@p0, @p1))", "a", "b")]
    [InlineData("filter", "contains({0},'v')", "SELECT * FROM [Products] WHERE ([Products].{1} LIKE @p0)", "%v%")]
    [InlineData("filter", "contains(tolower({0}),'V')", "SELECT * FROM [Products] WHERE (LOWER([Products].{1}) LIKE @p0)", "%v%")]
    [InlineData("filter", "matchespattern({0},'^v.*')", "SELECT * FROM [Products] WHERE ([Products].{1} LIKE @p0)", "v%")]
    [InlineData("filter", "indexof({0},'v') eq -1", "SELECT * FROM [Products] WHERE (CHARINDEX(@p0, [Products].{1}) - 1) = @p1", "v", -1)]
    [InlineData("filter", "year({0}) eq 2020", "SELECT * FROM [Products] WHERE year([Products].{1}) = @p0", 2020)]
    [InlineData("orderby", "{0} desc", "SELECT * FROM [Products] ORDER BY [Products].{1} DESC")]
    [InlineData("select", "{0}", "SELECT [Products].{1} FROM [Products]")]
    [InlineData("apply", "groupby(({0}))", "SELECT {1} FROM [Products] GROUP BY {1}")]
    public void ColumnNameWithAliasKeywordIsQuoted(string option, string odataFormat, string sqlFormat, params object[] expectedParams)
    {
        var (sql, parameters) = Convert(option, string.Format(CultureInfo.InvariantCulture, odataFormat, "Closed_x0020_As_x0020_of"));

        Assert.Equal(string.Format(CultureInfo.InvariantCulture, sqlFormat, "", "[Closed As of]"), sql);
        Assert.Equal(expectedParams, parameters.Values.Select(v => v is DateTime date ? date.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture) : v));
    }

    [Theory]
    [InlineData("Total", "SELECT [Total] FROM (SELECT Sum([Amount]) AS [Total] FROM [Orders]) AS [apply]")]
    [InlineData("*", "SELECT * FROM (SELECT Sum([Amount]) AS [Total] FROM [Orders]) AS [apply]")]
    public void SelectReadsApplyResult(string select, string expectedSql) =>
        Assert.Equal(expectedSql, new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler)
            .ConvertToSQL("Orders", new Dictionary<string, string> { ["apply"] = "aggregate(Amount with sum as Total)", ["select"] = select }).Item1);

    [Fact]
    public void SelectOfColumnRemovedByApplyThrows() =>
        Assert.Throws<ODataException>(() => new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler)
            .ConvertToSQL("Orders", new Dictionary<string, string> { ["apply"] = "aggregate(Amount with sum as Total)", ["select"] = "Country" }));

    [Theory]
    [InlineData("sqlsrv", 2098)]
    [InlineData("sqlite", 32766)]
    [InlineData("postgres", 65535)]
    public void ParameterCountIsLimited(string engine, int limit)
    {
        var converter = new ODataToSqlConverter(new TestsEdmModelBuilder(), CompilerFor(engine));
        static Dictionary<string, string> Query(int count) => new() { ["filter"] = $"Id in ({string.Join(",", Enumerable.Range(1, count))})" };

        Assert.Equal(limit, converter.ConvertToSQL("Products", Query(limit)).Item2.Count);
        Assert.Throws<NotSupportedException>(() => converter.ConvertToSQL("Products", Query(limit + 1)));
        Assert.Throws<NotSupportedException>(() => converter.ConvertToSQLKataQuery("Products", Query(limit + 1)));
        Assert.Throws<NotSupportedException>(() => converter.ConvertToSQLKataQueryFromRawSql("SELECT 1 AS Id", Query(limit + 1)));
    }

    [Theory]
    [InlineData("", false, "SELECT * FROM [Products] WHERE 1 = 0")]
    [InlineData("aggregate(Id with sum as T)", false, "SELECT * FROM (SELECT Sum([Id]) AS [T] FROM [Products]) AS [apply] WHERE 1 = 0")]
    [InlineData("", true, "SELECT COUNT(*) AS [count] FROM [Products]")]
    public void TopZeroReturnsNoRows(string apply, bool count, string expectedSql)
    {
        var options = new Dictionary<string, string> { ["top"] = "0" };
        if (apply.Length > 0)
        {
            options["apply"] = apply;
        }

        Assert.Equal(expectedSql, new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler).ConvertToSQL("Products", options, count).Item1);
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData("5", 5)]
    [InlineData("101", 100)]
    [InlineData("99999999999", 100)]
    public void MaxTopLimitsRows(string? top, int expectedTop)
    {
        var options = new Dictionary<string, string>();
        if (top is not null)
        {
            options["top"] = top;
        }

        var (_, parameters) = new ODataToSqlConverter(new TestsEdmModelBuilder(), new SqliteCompiler()) { MaxTop = 100 }.ConvertToSQL("Products", options);

        Assert.Equal(expectedTop, Assert.Single(parameters).Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveMaxTopThrows(int maxTop) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler) { MaxTop = maxTop });

    [Theory]
    [InlineData("contains(Name,'50%')", "[Products].[Name] like @p0 ESCAPE '!'", "%50!%%")]
    [InlineData("startswith(Name,'a_b')", "[Products].[Name] like @p0 ESCAPE '!'", "a!_b%")]
    [InlineData("endswith(Name,'[a]!')", "[Products].[Name] like @p0 ESCAPE '!'", "%![a]!!")]
    [InlineData("contains(Name,'a!')", "[Products].[Name] like @p0", "%a!%")]
    [InlineData("contains(Name,'a\\')", "[Products].[Name] like @p0 ESCAPE '!'", "%a\\%")]
    [InlineData("contains(tolower(Name),'A_')", "LOWER([Products].[Name]) like @p0 ESCAPE '!'", "%a!_%")]
    [InlineData("contains(trim(Name),'%')", "(TRIM([Products].[Name]) LIKE @p0 ESCAPE '!')", "%!%%")]
    [InlineData("indexof(Name,'%') eq -1", "NOT ([Products].[Name] like @p0 ESCAPE '!')", "%!%%")]
    [InlineData("matchespattern(Name,'^abc.*')", "[Products].[Name] like @p0", "abc%")]
    [InlineData("matchespattern(Name,'^a_b.*c$')", "[Products].[Name] like @p0 ESCAPE '!'", "a!_b%c")]
    [InlineData("matchespattern(Name,'')", "[Products].[Name] like @p0", "")]
    [InlineData("matchespattern(Name,'^$')", "[Products].[Name] like @p0", "")]
    [InlineData("matchespattern(Name,'$')", "[Products].[Name] like @p0", "")]
    public void LikeWildcardsAreEscaped(string filter, string expectedPredicate, string expectedParam)
    {
        var (sql, parameters) = Convert("filter", filter);

        Assert.Equal($"SELECT * FROM [Products] WHERE {expectedPredicate}", sql, ignoreCase: true);
        Assert.Equal(expectedParam, Assert.Single(parameters).Value);
    }

    [Theory]
    [InlineData("compute", "-1 as ")]
    [InlineData("apply", "compute(true  as ")]
    [InlineData("select", "X($select=y)")]
    public void MalformedOptionThrowsODataException(string option, string value) =>
        Assert.Throws<ODataException>(() => new ODataToSqlConverter(new EdmModelBuilder(), Compiler)
            .ConvertToSQL("Products", new Dictionary<string, string> { [option] = value }));

    [Fact]
    public void SkipAcceptsLongValues()
    {
        var (_, parameters) = Convert("skip", "99999999999");

        Assert.Equal(99999999999L, Assert.Single(parameters).Value);
    }

    [Fact]
    public void LikeBracketIsEscapedOnSqlServerOnly()
    {
        var (_, parameters) = new ODataToSqlConverter(new TestsEdmModelBuilder(), new OracleCompiler())
            .ConvertToSQL("Products", new Dictionary<string, string> { ["filter"] = "contains(Name,'[%')" });

        Assert.Equal("%[!%%", Assert.Single(parameters).Value);
    }

    [Fact]
    public void NotLeavesNoNegationForLaterPredicates()
    {
        var query = new ODataToSqlConverter(new TestsEdmModelBuilder(), Compiler)
            .ConvertToSQLKataQuery("Products", new Dictionary<string, string> { ["filter"] = "not (Name eq 'Tea')" }, false, true);

        var sql = Compiler.Compile(query.Where("Products.Origin", "NL")).Sql;

        Assert.EndsWith("AND [Products].[Origin] = @p1", sql);
    }
}
