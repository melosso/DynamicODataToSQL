# DynamicODataToSQL

[![License](https://img.shields.io/github/license/melosso/DynamicODataToSQL)](https://github.com/melosso/DynamicODataToSQL/blob/master/LICENSE)
[![Build](https://github.com/melosso/DynamicODataToSQL/actions/workflows/build.yml/badge.svg?branch=master)](https://github.com/melosso/DynamicODataToSQL/actions/workflows/build.yml)
[![Latest tag](https://img.shields.io/github/v/tag/melosso/DynamicODataToSQL?sort=semver)](https://github.com/melosso/DynamicODataToSQL/tags)
[![Nuget](https://img.shields.io/nuget/v/Melosso.DynamicODataToSQL)](https://www.nuget.org/packages/Melosso.DynamicODataToSQL/)

DynamicODataToSQL is a .NET library that converts OData query options to parameterized SQL. It is intended for applications with a dynamic data model, where Entity Framework or another ORM with `IQueryable` support cannot be used.

An example is a multi-tenant issue tracker. Each tenant adds its own columns and tables, and the database schema differs per tenant. The tenant Contoso adds a `Customers` table and queries it through the same OData service as every other tenant:

```
GET /contoso/odata/Customers?$filter=contains(Email,'outlook.com')
```

The library converts the `$filter` value to a SQL query with parameters. No C# class for `Customers` is required. Your application runs the query with a database library of your choice, such as Dapper.

> [!IMPORTANT]
> This repository is a fork of the [original](https://github.com/DynamicODataToSQL/DynamicODataToSQL) package for .NET 10 and later. It adds `$expand` and `$compute`, and is not backwards compatible with the original.

## Getting started

**1. Install the package.** It targets .NET 10 and includes [SqlKata](https://sqlkata.com), which generates the SQL for each database.

```
dotnet add package Melosso.DynamicODataToSQL
```

**2. Create a converter.** The converter requires two objects:

- `EdmModelBuilder` describes the tables. The default builder accepts any table and column name.
- The SqlKata compiler selects the SQL dialect: `SqlServerCompiler`, `PostgresCompiler`, `MySqlCompiler` or `SqliteCompiler`.

```c#
using DynamicODataToSQL;
using SqlKata.Compilers;

var converter = new ODataToSqlConverter(new EdmModelBuilder(), new SqlServerCompiler { UseLegacyPagination = false });
```

**3. Convert a query.** Pass the table name and the OData query options. The `$` prefix of the option names is optional. This example selects 20 customers with an Outlook address, sorted by name, and skips the first 5:

```c#
var (sql, parameters) = converter.ConvertToSQL("Customers", new Dictionary<string, string>
{
    ["select"] = "Name, Email",
    ["filter"] = "contains(Email,'outlook.com')",
    ["orderby"] = "Name",
    ["top"] = "20",
    ["skip"] = "5",
});
```

The result contains the SQL text and its parameters. Values from the query are sent as parameters and are not part of the SQL text:

```sql
SELECT [Customers].[Name], [Customers].[Email] FROM [Customers] WHERE [Customers].[Email] like @p0
ORDER BY [Customers].[Name] OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY
-- @p0 = '%outlook.com%', @p1 = 5, @p2 = 20
```

**4. Run the query.** This example uses Dapper and an open database connection:

```c#
var customers = await connection.QueryAsync(sql, parameters);
```

Other ways to call the converter:

- `count: true` returns a `SELECT COUNT(*)` query.
- `ConvertToSQLKataQuery` returns a SqlKata `Query` that you can modify before compiling it.
- `ConvertToSqlFromRawSql` uses a [custom SQL query](#advanced) as the source.

## Supported features

The table lists the OData syntax that the library converts to SQL.

| | Supported | Not supported |
|---|---|---|
| Query options | `select`, `filter`, `expand`, `compute`, `orderby`, `top`, `skip`, `apply` | `search`, `skiptoken`, `deltatoken` |
| Logical operators | `eq`, `ne`, `gt`, `ge`, `lt`, `le`, `and`, `or`, `not`, `in`, `()` | `has`, `any`, `all` |
| Arithmetic | `add`, `sub`, `mul`, `div`, `mod`, negation (`-`) | `divby` |
| String functions | `contains`, `startswith`, `endswith`, `matchespattern`, `indexof`, `length`, `substring`, `concat`, `trim`, `tolower`, `toupper` | |
| Date functions | `date`, `time`, `year`, `month`, `day`, `hour`, `minute`, `second`, `now` | |
| Math functions | `round`, `floor`, `ceiling` | |
| `apply` transformations | `filter`, `groupby`, `aggregate`, `compute` | `expand`, `concat`, `search`, `top`, `bottom` |
| Aggregates | `sum`, `min`, `max`, `average`, `countdistinct`, `$count` | |

Syntax: [OData 4.01 URL conventions](http://docs.oasis-open.org/odata/odata/v4.01/odata-v4.01-part2-url-conventions.html) and [data aggregation extension](http://docs.oasis-open.org/odata/odata-data-aggregation-ext/v4.0/odata-data-aggregation-ext-v4.0.html).

**Databases:** SQL Server 2017 or later, PostgreSQL, MySQL and SQLite support all features. Oracle and Firebird do not support `mod`, `length`, `trim`, `concat`, `substring`, `second`, `now` and the math functions.

### Behavior to know

- **Rows are not limited by default.** Set `MaxTop` on the converter to limit the rows per query. The limit applies if `top` is missing or larger: `new ODataToSqlConverter(builder, compiler) { MaxTop = 1000 }`.
- **Parameters are limited per database.** SQL Server accepts 2098, SQLite 32766 and other databases 65535. Larger queries, e.g. a long `in` list, throw `NotSupportedException`.
- **Text search is literal.** `%`, `_` and `[` in `contains`, `startswith`, `endswith` and `matchespattern` match the character itself. `matchespattern` supports `.*` and the anchors `^` and `$`. The pattern matches the full value, with or without anchors.
- **Column names are not validated.** An unknown column causes a database error. Callers can query every column of the table.
- **Date strings are converted.** `Name eq '2022-11-30'` sends a `DateTime` parameter. Pass `tryToParseDates: false` to send the text.
- **Boolean columns need a comparison.** Use `IsActive eq true`. `$filter=IsActive` throws `NotSupportedException`.
- **Errors:** malformed queries throw `ODataException`. Unsupported query options, operators and functions throw `NotSupportedException`. Return both as a client error (HTTP 400).

## Advanced

Each section below describes one feature in detail. The examples show query strings as a client sends them.

<details>
<summary>Expressions and database differences</summary>

Expressions calculate a value from columns, literals and functions. They can be nested and are supported in `filter`, `orderby`, `compute` and `aggregate`. This example filters on a calculated price and a trimmed name:

```
$filter=Price mul Quantity gt 100 and length(trim(Name)) le 20&$orderby=tolower(Name) desc
```

Some rules depend on the function or the database:

- `date` and `time` are supported in a `filter` comparison between a column and a literal.
- The second argument of `contains`, `startswith` and `endswith` is a string literal.
- Comparisons with `tolower` and `toupper` ignore the casing of the string literal.
- Date strings inside an expression are sent as text.
- `now` returns the current UTC time on SQL Server, MySQL and SQLite. On PostgreSQL it returns `CURRENT_TIMESTAMP`.
- `length` on SQL Server uses `LEN`, which ignores trailing spaces.
- `div` uses the division rules of the database. MySQL returns a decimal for two integers.

</details>

<details>
<summary>Computed columns (<code>compute</code>)</summary>

`compute` adds a calculated column to the result. The column name is also available in `select`, `filter` and `orderby`. This example calculates `Total` and returns the rows above 100:

```
$compute=Price mul Quantity as Total&$select=Name,Total&$filter=Total gt 100&$orderby=Total desc
```

The following rules apply:

- Without `select`, or with `$select=*`, the result includes all computed columns.
- `compute` is evaluated after `apply`.
- A computed column cannot reference another computed column. Aliases must be unique and must differ from the columns in their expressions.

</details>

<details>
<summary>Related records (<code>expand</code>)</summary>

`expand` returns columns of a related table together with the main record. This example returns each order with the name of its product:

```
$select=OrderId&$expand=Product($select=Name)
```

- `expand` adds a `LEFT JOIN` for a to-one navigation property and returns its columns as `Navigation.Column`, e.g. `Product.Name`. Rows without a related record are included.
- The supported nested option is `$select` with column names.
- Navigation properties and their key columns must be declared in the model. Subclass `EdmModelBuilder` and override `AddProperties` and `AddNavigationProperties`, as in [TestsEdmModelBuilder](Tests/DynamicODataToSQL.Test/TestsEdmModelBuilder.cs).

</details>

<details>
<summary>Aggregations (<code>apply</code>)</summary>

`apply` groups rows and calculates totals. This example returns the total and average order amount per country:

```
$apply=groupby((Country),aggregate(Amount with sum as Total,Amount with average as AvgAmt))
```

The query is converted to:

```sql
SELECT [Country], Sum([Amount]) AS [Total], AVG([Amount]) AS [AvgAmt] FROM [Orders] GROUP BY [Country]
```

After `apply`, the options `select`, `filter`, `compute` and `orderby` accept the columns of the `apply` result. Other columns throw `ODataException`.

Transformations are separated by `/` and run from left to right. `aggregate` accepts expressions, e.g. `aggregate(Price mul Quantity with sum as Total)`.

</details>

<details>
<summary>Custom SQL as the source</summary>

`ConvertToSqlFromRawSql` applies the OData options to the result of your own SQL query. Use it for joins, views or tenant filters that OData cannot express. The custom query becomes a `WITH` clause:

```c#
converter.ConvertToSqlFromRawSql("SELECT * FROM [Orders]", new Dictionary<string, string>
{
    ["apply"] = "aggregate(Amount with sum as Total,$count as OrderCount)",
});
```

The query is converted to:

```sql
WITH [RawSql] AS (SELECT * FROM [Orders])
SELECT Sum([Amount]) AS [Total], COUNT(1) AS [OrderCount] FROM [RawSql]
```

The custom SQL is inserted without changes. Do not build it from user input.

</details>

<details>
<summary>Column names with special characters</summary>

OData identifiers allow letters, digits and `_`. Escape any other character as `_xHHHH_` (the `XmlConvert.EncodeName` format), e.g. `Closed_x0020__x0028_UTC_x0029_` for `Closed (UTC)` or `_x0032_TableName` for `2TableName`.

Names that decode to a control character or to `.` `?` `{` `}` `[` `]` `\` throw `NotSupportedException`, because SqlKata treats these characters as syntax inside quoted identifiers.

</details>

<details>
<summary>Dependency injection and thread safety</summary>

`ODataToSqlConverter` and `EdmModelBuilder` keep no per-call state and can be registered as singletons:

```c#
services.AddSingleton<IEdmModelBuilder, EdmModelBuilder>();
services.AddSingleton<Compiler>(new SqlServerCompiler { UseLegacyPagination = false });
services.AddSingleton<IODataToSqlConverter, ODataToSqlConverter>();
```

Configure the `Compiler` before sharing it and do not change its properties afterwards. A custom `IEdmModelBuilder` must be thread-safe.

</details>

<details>
<summary>Sample OData service</summary>

[DynamicODataSampleService](Samples/DynamicODataSampleService) is an ASP.NET Core service that returns any table of the AdventureWorks2019 database through OData. It requires SQL Server. To run it:

1. Restore the [AdventureWorks2019 backup](https://github.com/Microsoft/sql-server-samples/releases/download/adventureworks/AdventureWorks2019.bak).
2. Create the database user:

    ```sql
    CREATE LOGIN odata_service WITH PASSWORD = 'Password123';
    USE AdventureWorks2019
    CREATE USER odata_service FOR LOGIN odata_service;
    GRANT SELECT ON DATABASE::AdventureWorks2019 TO odata_service;
    GO
    ```

3. Start the service: `dotnet run --project Samples/DynamicODataSampleService`
4. Query the service from PowerShell. This example returns 10 products with a safety stock level below 100:

    ```powershell
    Invoke-RestMethod 'https://localhost:5001/tables/Production.Product?$filter=SafetyStockLevel lt 100&$top=10' | ConvertTo-Json
    ```

</details>

The [unit tests](Tests/DynamicODataToSQL.Test) contain more examples.

## Roadmap

- [ ] Keyset paging with `$skiptoken`.
- [ ] Support for validating column names and column data types.

## Contributing and license

See the [Contributing Guide](.github/CONTRIBUTING.md) and the [Code of Conduct](.github/CODE_OF_CONDUCT.md). Original contributors: [Vaibhav Goyal](https://github.com/vaibhav-goyal), [Maciej Pieprzyk](https://github.com/maciejpieprzyk).

Forked and maintained by [Melosso](https://github.com/melosso). Based on work licensed under the [MIT License](LICENSE) (MIT © 2020 Vaibhav Goyal and contributors).
