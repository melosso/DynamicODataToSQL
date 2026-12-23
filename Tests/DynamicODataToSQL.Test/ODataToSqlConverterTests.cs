namespace DynamicODataToSQL.Test;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using SqlKata.Compilers;

using Xunit;
using Xunit.Abstractions;

public class ODataToSqlConverterTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Theory]
    [MemberData(nameof(GetTestData))]
    public void ConvertToSQLExpectedBehavior(
        string testName,
        string tableName,
        bool tryToParseDates,
        IDictionary<string, string> odataQuery,
        bool count,
        string expectedSQL,
        IDictionary<string, object> expectedSQLParams)
    {
        // Arrange
        var oDataToSqlConverter = CreateODataToSqlConverter();

        // Act
        _output.WriteLine($"Test: {testName}");
        _output.WriteLine($"ODataQuery : {string.Join("&", odataQuery.Select(kvp => $"{kvp.Key}={kvp.Value}"))}");
        _output.WriteLine("Expected SQL: \n{0} \nParams: {1}", expectedSQL, string.Join(",", expectedSQLParams.ToArray().Select(kvp => $"{kvp.Key}={kvp.Value}")));
        var result = oDataToSqlConverter.ConvertToSQL(
            tableName,
            odataQuery,
            count,
            tryToParseDates);

        // Assert
        var actualSQL = result.Item1;
        var actualSQLParams = result.Item2;
        _output.WriteLine("Actual SQL: \n{0} \nParams: {1}", actualSQL, string.Join(",", actualSQLParams.ToArray().Select(kvp => $"{kvp.Key}={kvp.Value}")));

        Assert.Equal(expectedSQL, actualSQL, ignoreCase: true, ignoreLineEndingDifferences: true, ignoreWhiteSpaceDifferences: true);
        Assert.True(Utility.DictionariesAreEqual(expectedSQLParams, actualSQLParams));
    }

    [Fact]
    public void ConvertToSQLConcurrentExpectedBehavior()
    {
        // Arrange: one shared instance, as when registered as a singleton.
        var oDataToSqlConverter = CreateODataToSqlConverter();
        var cases = GetTestData().ToArray();
        var expected = cases.Select(Run).ToArray();
        var iterations = int.TryParse(Environment.GetEnvironmentVariable("CONCURRENCY_ITERATIONS"), out var n) ? n : 50;
        var failures = new ConcurrentBag<string>();

        // Act
        Parallel.For(0, cases.Length * iterations, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount * 2 }, i =>
        {
            var index = i % cases.Length;
            var actual = Run(cases[index]);
            if (actual != expected[index])
            {
                failures.Add($"{cases[index][0]}: {actual}");
            }
        });

        // Assert
        Assert.Empty(failures);

        string Run(object[] c)
        {
            try
            {
                var (sql, parameters) = oDataToSqlConverter.ConvertToSQL((string)c[1], (IDictionary<string, string>)c[3], (bool)c[4], (bool)c[2]);
                return sql + "|" + string.Join(",", parameters.Select(kvp => $"{kvp.Key}={kvp.Value}"));
            }
            catch (Exception ex)
            {
                return ex.GetType().Name;
            }
        }
    }

    public static IEnumerable<object[]> GetTestData()
    {
        // Test 1
        {
            var testName = "Select+Filter+Sort+Pagination";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"filter", "contains(Name,'Tea')" },
                {"orderby", "Id desc" },
                {"top", "20" },
                {"skip", "5" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] WHERE [Products].[Name] like @p0 ORDER BY [Products].[Id] DESC OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%Tea%"},
                {"@p1", (long)5},
                {"@p2", 20},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 2
        {
            var testName = "Select+Sort+Pagination";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"orderby", "Id desc" },
                {"top", "20" },
                {"skip", "5"},
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] ORDER BY [Products].[Id] DESC OFFSET @p0 ROWS FETCH NEXT @p1 ROWS ONLY";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", (long)5 },
                {"@p1", 20},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 3
        {
            var testName = "SelectAll+Filter+Sort+Pagination";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter", "contains(Name,'Tea')" },
                {"orderby", "Id desc" },
                {"top", "20" },
                {"skip", "0" },
            };
            var expectedSQL = @"SELECT * FROM [Products] WHERE [Products].[Name] like @p0 ORDER BY [Products].[Id] DESC OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%Tea%"},
                {"@p1", (long)0 },
                {"@p2", 20 },
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 4
        {
            var testName = "Select+Filter";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"filter", "contains(Name,'Tea')" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] WHERE [Products].[Name] like @p0";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%Tea%"}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }


        // Test 5
        {
            var testName = "AdvancedFilters";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter", "contains(Name,'Tea') or (TotalInventory ge 100 and TotalInventory le 1000) or (TimeCreated gt 2020-06-01T00:00-04:00 and TimeCreated lt 2020-07-01T00:00-04:00) or not (Origin eq 'Canada' or Origin eq 'USA')" },
                {"orderby", "Id desc" }
            };
            var expectedSQL = @"SELECT * FROM [Products] WHERE ((([Products].[Name] like @p0 OR ([Products].[TotalInventory] >= @p1 AND [Products].[TotalInventory] <= @p2)) OR ([Products].[TimeCreated] > @p3 AND [Products].[TimeCreated] < @p4)) OR NOT ([Products].[Origin] = @p5 OR [Products].[Origin] = @p6)) ORDER BY [Products].[Id] DESC";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%Tea%"},
                {"@p1", 100},
                {"@p2", 1000},
                {"@p3", new DateTimeOffset(2020,6,1,4,0,0,TimeSpan.Zero)},
                {"@p4", new DateTimeOffset(2020,7,1,4,0,0,TimeSpan.Zero)},
                {"@p5", "Canada"},
                {"@p6", "USA"},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }


        // Test 6
        {
            var testName = "Aggregate";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"apply","aggregate(TotalAmount with sum as TotalAmount, TotalAmount with average as AverageAmount,$count as OrderCount)"}
            };
            var expectedSQL = @"SELECT SUM([TotalAmount]) AS [TotalAmount], AVG([TotalAmount]) AS [AverageAmount], Count(1) AS [OrderCount] FROM [Orders]";
            var expectedSQLParams = new Dictionary<string, object> { };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }


        // Test 7
        {
            var testName = "GroupBy";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"apply","groupby((Country),aggregate(Amount with sum as Total,Amount with average as AvgAmt))"}
            };
            var expectedSQL = @"SELECT [Country], Sum([Amount]) AS [Total], Avg([Amount]) AS [AvgAmt] FROM [Orders] GROUP BY [Country]";
            var expectedSQLParams = new Dictionary<string, object> { };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }


        // Test 8
        {
            var testName = "Filter+GroupBy";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"apply","filter(Amount ge 100)/groupby((Country),aggregate(Amount with sum as Total,Amount with average as AvgAmt))"}
            };
            var expectedSQL = @"SELECT [Country], Sum([Amount]) AS [Total], AVG([Amount]) AS [AvgAmt] FROM [Orders] WHERE [Amount] >= @p0 GROUP BY [Country]";
            var expectedSQLParams = new Dictionary<string, object> { { "@p0", 100d } };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 9
        {
            var testName = "Filter+GroupBy+Filter";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"apply","filter(Amount ge 100)/groupby((Country),aggregate(Amount with sum as Total,Amount with average as AvgAmt))/filter(AvgAmt ge 20)"}
            };
            var expectedSQL = @"SELECT * FROM (SELECT [Country], Sum([Amount]) AS [Total], AVG([Amount]) AS [AvgAmt] FROM [Orders] WHERE [Amount] >= @p0 GROUP BY [Country]) AS [apply] WHERE [AvgAmt] >= @p1";
            var expectedSQLParams = new Dictionary<string, object> { { "@p0", 100d }, { "@p1", 20 } };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 10
        {
            var testName = "Filter+GroupBy++Filter";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"apply","filter(Amount ge 100)/groupby((Country),aggregate(Amount with sum as Total,Amount with average as AvgAmt))"},
                {"filter","AvgAmt ge 20" }
            };
            var expectedSQL = @"SELECT * FROM (SELECT [Country], Sum([Amount]) AS [Total], AVG([Amount]) AS [AvgAmt] FROM [Orders] WHERE [Amount] >= @p0 GROUP BY [Country]) AS [apply] WHERE [AvgAmt] >= @p1";
            var expectedSQLParams = new Dictionary<string, object> { { "@p0", 100d }, { "@p1", 20 } };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 11
        {
            var testName = "DateTimeFunctions";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter","year(OrderDate) eq 1971" }
            };
            var expectedSQL = @"SELECT * FROM [Orders] WHERE DATEPART(YEAR, [Orders].[OrderDate]) = @p0";
            var expectedSQLParams = new Dictionary<string, object> { { "@p0", 1971 } };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 12
        {
            var testName = "DateTimeFunctions-Date";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter","date(OrderDate) gt 2001-01-17" }
            };
            var expectedSQL = @"SELECT * FROM [Orders] WHERE CAST([Orders].[OrderDate] as DATE) > @p0";
            var expectedSQLParams = new Dictionary<string, object> { { "@p0", new DateTime(2001, 1, 17) } };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 13
        {
            var testName = "DateTimeFunctions-Time";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter","time(OrderDate) gt 16:30" }
            };
            var expectedSQL = @"SELECT * FROM [Orders] WHERE CAST([Orders].[OrderDate] as TIME) > @p0";
            var expectedSQLParams = new Dictionary<string, object> { { "@p0", new TimeSpan(0, 16, 30, 0, 0) } };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 14
        {
            var testName = "Filter+ToUpper";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"filter", "toupper(Name) eq 'Tea'" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] WHERE UPPER([Products].[Name]) = @p0";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "TEA"}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 15
        {
            var testName = "Filter+Contains+ToUpper";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"filter", "contains(toupper(Name),'Tea')" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] WHERE LOWER([Products].[Name]) like @p0";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%tea%"}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 16
        {
            var testName = "Compute+GroupBy";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"apply","compute(year(OrderDate) as yr, month(OrderDate) as mn)/groupby((yr,mn),aggregate(value with average as AvgValue))" }
            };
            var expectedSQL = @"SELECT [yr], [mn], AVG([value]) AS [AvgValue] FROM (SELECT *, year([OrderDate]) AS [yr], month([OrderDate]) AS [mn] FROM [Orders]) AS [apply] GROUP BY [yr], [mn]";
            var expectedSQLParams = new Dictionary<string, object> { };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 17
        {
            var testName = "FilterWithoutParsingValuesToDate";
            var tableName = "Products";
            var tryToParseDates = false;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"filter", "Name eq '2022-11-30'" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] WHERE [Products].[Name] = @p0";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "2022-11-30"}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 18
        {
            var testName = "Filter+Not+Contains";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"filter", "indexof(Name,'Tea') eq -1" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] WHERE  NOT ([Products].[Name] like @p0)";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%Tea%"}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 19
        {
            var testName = "Filter+Not+Contains+ToUpper";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"filter", "indexof(toupper(Name),'Tea') eq -1" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] WHERE  NOT (LOWER([Products].[Name]) like @p0)";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%tea%"}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 19
        {
            var testName = "Filter+Contains+IndexOf+ToUpper";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"filter", "indexof(toupper(Name),'Tea') eq 1" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] WHERE (CHARINDEX(@p0, UPPER([Products].[Name])) - 1) = @p1";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "TEA"},
                {"@p1", 1}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 20
        {
            var testName = "Select+ColumnsWithSpaces";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type, Spaced_x0020_Column" },
                {"filter", "contains(Spaced_x0020_Column,'Tea')" },
                {"orderby", "Spaced_x0020_Column desc" },
                {"top", "20" },
                {"skip", "5" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type], [Products].[Spaced Column] FROM [Products] WHERE [Products].[Spaced Column] like @p0 ORDER BY [Products].[Spaced Column] DESC OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%Tea%"},
                {"@p1", (long)5},
                {"@p2", 20},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 21
        {
            var testName = "FilterIn";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter", "Name in ('John', 'Doe')" }
            };
            var expectedSQL = @"SELECT * FROM [Products] WHERE [Products].[Name] IN (@p0, @p1)";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "John"},
                {"@p1", "Doe"}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 22
        {
            var testName = "FilterInInts";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter", "OrderId in (2, 4, 8, 16)" }
            };
            var expectedSQL = @"SELECT * FROM [Orders] WHERE [Orders].[OrderId] IN (@p0, @p1, @p2, @p3)";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", 2},
                {"@p1", 4},
                {"@p2", 8},
                {"@p3", 16}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 23
        {
            var testName = "AdvancedFiltersWithNotIn";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter", "contains(Name,'Tea') or (TotalInventory ge 100 and TotalInventory le 1000) or (TimeCreated gt 2020-06-01T00:00-04:00 and TimeCreated lt 2020-07-01T00:00-04:00) or not (Origin in ('Canada', 'USA'))" },
                {"orderby", "Id desc" }
            };
            var expectedSQL = @"SELECT * FROM [Products] WHERE ((([Products].[Name] like @p0 OR ([Products].[TotalInventory] >= @p1 AND [Products].[TotalInventory] <= @p2)) OR ([Products].[TimeCreated] > @p3 AND [Products].[TimeCreated] < @p4)) OR [Products].[Origin] NOT IN (@p5, @p6)) ORDER BY [Products].[Id] DESC";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%Tea%"},
                {"@p1", 100},
                {"@p2", 1000},
                {"@p3", new DateTimeOffset(2020,6,1,4,0,0,TimeSpan.Zero)},
                {"@p4", new DateTimeOffset(2020,7,1,4,0,0,TimeSpan.Zero)},
                {"@p5", "Canada"},
                {"@p6", "USA"},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 24
        {
            var testName = "Filter+matchesPattern";
            var tableName = "Products";
            var tryToParseDates = true;
            var pattern = ".*ello.*rld";
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "Name, Type" },
                {"filter", $"matchesPattern(Name,'%5E{pattern}$')" },
                {"orderby", "Name desc" },
                {"top", "20" },
                {"skip", "5" },
            };
            var expectedSQL = @"SELECT [Products].[Name], [Products].[Type] FROM [Products] WHERE [Products].[Name] like @p0 ORDER BY [Products].[Name] DESC OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", $"{pattern.Replace(".*", "%")}"},
                {"@p1", (long)5},
                {"@p2", 20},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 25
        {
            var testName = "Select+Filter+NavigationProperty";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "OrderId, Amount" },
                {"filter", "Product/Id eq 1" },
            };
            var expectedSQL = @"SELECT [Orders].[OrderId], [Orders].[Amount] FROM [Orders] 
LEFT JOIN [Products] AS [Product] ON ([Product].[Id] = [Orders].[ProductId]) WHERE [Product].[Id] = @p0";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", 1}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 26
        {
            var testName = "Select+Filter+NavigationPropertyFunction";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "OrderId, Amount" },
                {"filter", "contains(Product/Name, 'a')" },
            };
            var expectedSQL = @"SELECT [Orders].[OrderId], [Orders].[Amount] FROM [Orders] 
LEFT JOIN [Products] AS [Product] ON ([Product].[Id] = [Orders].[ProductId]) WHERE [Product].[Name] LIKE @p0";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "%a%"}
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 27
        {
            var testName = "Filter+WhitespaceHandling";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter", "Name in ('', '\"\"', '''', 'Value', ' ', '   ')" },
            };
            var expectedSQL = @"SELECT * FROM [Products] WHERE [Products].[Name] IN (@p0, @p1, @p2, @p3, @p4)";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", ""},
                {"@p1", "'"},
                {"@p2", "Value"},
                {"@p3", " "},
                {"@p4", "   "},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 28
        {
            var testName = "Expand+NavigationPropertyFunction";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "OrderId, Amount" },
                {"expand", "Product($select=Name)" },
            };
            var expectedSQL = @"SELECT [Product].[Name] AS [Product.Name], [Orders].[OrderId], [Orders].[Amount] FROM [Orders] 
LEFT JOIN [Products] AS [Product] ON ([Product].[Id] = [Orders].[ProductId])";
            var expectedSQLParams = new Dictionary<string, object>();
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 29
        {
            var testName = "Expand+All+NavigationPropertyFunction";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "OrderId, Amount" },
                {"expand", "Product" },
            };
            var expectedSQL = @"SELECT [Product].[Id] AS [Product.Id], [Product].[Name] AS [Product.Name], [Product].[Type] AS [Product.Type], [Product].[TotalInventory] AS [Product.TotalInventory], [Product].[TimeCreated] AS [Product.TimeCreated], [Product].[Origin] AS [Product.Origin], [Product].[Spaced Column] AS [Product.Spaced Column], [Orders].[OrderId], [Orders].[Amount] FROM [Orders] 
LEFT JOIN [Products] AS [Product] ON ([Product].[Id] = [Orders].[ProductId])";
            var expectedSQLParams = new Dictionary<string, object>();
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 29
        {
            var testName = "Expand+NoSelect+NavigationPropertyFunction";
            var tableName = "Orders";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"expand", "Product" },
            };
            var expectedSQL = @"SELECT [Orders].[OrderId], [Orders].[TotalAmount], [Orders].[Country], [Orders].[Amount], [Orders].[OrderDate], [Orders].[value], [Orders].[ProductId], [Product].[Id] AS [Product.Id], [Product].[Name] AS [Product.Name], [Product].[Type] AS [Product.Type], [Product].[TotalInventory] AS [Product.TotalInventory], [Product].[TimeCreated] AS [Product.TimeCreated], [Product].[Origin] AS [Product.Origin], [Product].[Spaced Column] AS [Product.Spaced Column] FROM [Orders] 
LEFT JOIN [Products] AS [Product] ON ([Product].[Id] = [Orders].[ProductId])";
            var expectedSQLParams = new Dictionary<string, object>();
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }

        // Test 30
        {
            var testName = "Select+Filter+Sort+EncodedColumnNames";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"select", "_x0032_TableName, Closed_x0020__x0028_UTC_x0029_" },
                {"filter", "a_x007E_b eq 'Tea'" },
                {"orderby", "_x0032_TableName" },
            };
            var expectedSQL = @"SELECT [Products].[2TableName], [Products].[Closed (UTC)] FROM [Products] WHERE [Products].[a~b] = @p0 ORDER BY [Products].[2TableName]";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "Tea"},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 31
        {
            var testName = "Filter+EncodedSqlPunctuation";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter", "a_x0027__x0029__x003B__x0020__x002D__x002D_b eq _x0032_A" },
            };
            var expectedSQL = @"SELECT * FROM [Products] WHERE [Products].[a'); --b] = [Products].[2A]";
            var expectedSQLParams = new Dictionary<string, object> { };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 32
        {
            var testName = "Filter+WhitespaceInStringConstants";
            var tableName = "Products";
            var tryToParseDates = true;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter", "Name eq 'Test ' or Name eq ' Test' or Name eq ' ' or Name eq '' or Name eq ' it''s '" },
            };
            var expectedSQL = @"SELECT * FROM [Products] WHERE (((([Products].[Name] = @p0 OR [Products].[Name] = @p1) OR [Products].[Name] = @p2) OR [Products].[Name] = @p3) OR [Products].[Name] = @p4)";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "Test "},
                {"@p1", " Test"},
                {"@p2", " "},
                {"@p3", ""},
                {"@p4", " it's "},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
        // Test 33
        {
            var testName = "Filter+WhitespaceInFunctionsAndIn";
            var tableName = "Products";
            var tryToParseDates = false;
            var odataQueryParams = new Dictionary<string, string>
            {
                {"filter", "contains(Name,' a ') and Type in (' b ', 'c') and Name eq ' 2020-09-08 '" },
            };
            var expectedSQL = @"SELECT * FROM [Products] WHERE (([Products].[Name] like @p0 AND [Products].[Type] IN (@p1, @p2)) AND [Products].[Name] = @p3)";
            var expectedSQLParams = new Dictionary<string, object>
            {
                {"@p0", "% a %"},
                {"@p1", " b "},
                {"@p2", "c"},
                {"@p3", " 2020-09-08 "},
            };
            yield return new object[] { testName, tableName, tryToParseDates, odataQueryParams, false, expectedSQL, expectedSQLParams };
        }
    }

    private static ODataToSqlConverter CreateODataToSqlConverter() => new(new TestsEdmModelBuilder(), new SqlServerCompiler() { UseLegacyPagination = false });
}
