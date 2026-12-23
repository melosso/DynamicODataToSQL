namespace DynamicODataToSQL;

using System;
using System.Collections.Generic;
using System.Linq;

using DynamicODataToSQL.Interfaces;

using Microsoft.OData;
using Microsoft.OData.Edm;
using Microsoft.OData.UriParser;

using SqlKata;
using SqlKata.Compilers;

/// <inheritdoc/>
/// <summary>
/// Initializes a new instance of the <see cref="ODataToSqlConverter"/> class.
/// </summary>
/// <param name="edmModelBuilder">edmModelBuilder.</param>
/// <param name="sqlCompiler">sqlCompiler.</param>
public class ODataToSqlConverter(IEdmModelBuilder edmModelBuilder, Compiler sqlCompiler) : IODataToSqlConverter
{
    public const string SPACESIGNREPLACEMENT = "_x0020_";

    private readonly IEdmModelBuilder _edmModelBuilder = edmModelBuilder ?? throw new ArgumentNullException(nameof(edmModelBuilder));
    private readonly Compiler _sqlCompiler = sqlCompiler ?? throw new ArgumentNullException(nameof(sqlCompiler));

    /// <summary>
    /// Maximum number of rows per query. Applies when $top is missing or larger. Unlimited by default.
    /// </summary>
    public int? MaxTop
    {
        get;
        init
        {
            if (value is { } maxTop)
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTop, nameof(MaxTop));
            }

            field = value;
        }
    }

    /// <inheritdoc/>
    public (string, IDictionary<string, object>) ConvertToSQL(
        string tableName,
        IDictionary<string, string> odataQuery,
        bool count = false,
        bool tryToParseDates = true)
    {
        var query = BuildSqlKataQuery(tableName, odataQuery, count, tryToParseDates);
        return CompileSqlKataQuery(query);
    }
    public Query ConvertToSQLKataQuery(
        string tableName,
        IDictionary<string, string> odataQuery,
        bool count = false,
        bool tryToParseDates = true) => EnsureCompilable(BuildSqlKataQuery(tableName, odataQuery, count, tryToParseDates));



    public (string, IDictionary<string, object>) ConvertToSqlFromRawSql(
        string rawSql,
        IDictionary<string, string> odataQuery,
        bool count = false,
        bool tryToParseDates = true)
    {
        var query = BuildSqlKataQueryFromRawSql(rawSql, odataQuery, count, tryToParseDates);
        return CompileSqlKataQuery(query);
    }

    public Query ConvertToSQLKataQueryFromRawSql(
        string rawSql,
        IDictionary<string, string> odataQuery,
        bool count = false,
        bool tryToParseDates = true) => EnsureCompilable(BuildSqlKataQueryFromRawSql(rawSql, odataQuery, count, tryToParseDates));


    private Query BuildSqlKataQueryFromRawSql(
        string rawSql,
        IDictionary<string, string> odataQuery,
        bool count,
        bool tryToParseDates)
    {
        if (string.IsNullOrWhiteSpace(rawSql))
        {
            throw new ArgumentNullException(nameof(rawSql));
        }

        var tableName = "RawSql";
        var query = new Query(tableName);
        query = BuildSqlKataQueryFromOdataParameters(query, tableName, odataQuery, count, tryToParseDates, false);

        query.WithRaw(tableName, rawSql);

        return query;
    }

    private Query BuildSqlKataQuery(
        string tableName,
        IDictionary<string, string> odataQuery,
        bool count,
        bool tryToParseDates)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentNullException(nameof(tableName));
        }

        var query = new Query(tableName);

        return BuildSqlKataQueryFromOdataParameters(query, tableName, odataQuery, count, tryToParseDates, true);
    }

    private Query BuildSqlKataQueryFromOdataParameters(Query query, string modelName, IDictionary<string, string> odataQuery, bool count, bool tryToParseDates, bool allowNavigationProperties)
    {
        var (parser, model) = GetParser(modelName, odataQuery);

        if (parser.ParseSearch() is not null || parser.ParseSkipToken() is not null || parser.ParseDeltaToken() is not null)
        {
            throw new NotSupportedException("The query options $search, $skiptoken and $deltatoken are not supported");
        }

        var applyClause = Parse(parser.ParseApply);
        var computeClause = Parse(parser.ParseCompute);
        var filterClause = parser.ParseFilter();
        var top = parser.ParseTop() ?? MaxTop;
        var skip = parser.ParseSkip();
        var orderbyClause = parser.ParseOrderBy();
        var selectClause = Parse(parser.ParseSelectAndExpand);

        var useNamespacing = allowNavigationProperties && applyClause == null;
        var columnNameResolver = new ColumnNameResolver(_sqlCompiler, modelName, model, useNamespacing);

        if (applyClause != null)
        {
            query = new ApplyClauseBuilder(_sqlCompiler, columnNameResolver).BuildApplyClause(query, applyClause, tryToParseDates);
            if (filterClause != null || selectClause != null || computeClause != null || (top == 0 && !count))
            {
                query = new Query().From(query, "apply");
            }
        }

        if (computeClause != null)
        {
            columnNameResolver.AddComputedColumns(computeClause);
        }

        if (filterClause != null)
        {
            query = FilterClauseBuilder.Build(query, filterClause.Expression, tryToParseDates, columnNameResolver);
        }

        if (count)
        {
            query = query.AsCount();

            query = new JoinClauseBuilder(columnNameResolver.NavigationProperties).BuildJoinClause(query, model, modelName);
        }
        else
        {
            if (top == 0)
            {
                // SqlKata ignores a zero limit.
                query = query.WhereRaw("1 = 0");
            }
            else if (top.HasValue)
            {
                query = query.Take((int)Math.Min(top.Value, MaxTop ?? int.MaxValue));
            }

            if (skip.HasValue)
            {
                query = query.Offset(skip.Value);
            }

            if (orderbyClause != null)
            {
                query = BuildOrderByClause(query, orderbyClause, columnNameResolver);
            }

            if (selectClause != null)
            {
                query = BuildSelectClause(query, selectClause, columnNameResolver);
            }
            else if (computeClause != null)
            {
                query = SelectComputedColumns(query.Select(columnNameResolver.GetColumnName("*")), columnNameResolver);
            }

            query = new JoinClauseBuilder(columnNameResolver.NavigationProperties).BuildJoinClause(query, model, modelName);
        }

        return query;
    }

    // The parser throws this for malformed input.
    private static T Parse<T>(Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (ArgumentNullException ex)
        {
            throw new ODataException("The query options are malformed", ex);
        }
    }

    private (ODataQueryOptionParser, IEdmModel) GetParser(string name, IDictionary<string, string> odataQuery)
    {
        var result = _edmModelBuilder.BuildTableModel(name);
        var model = result.Item1;
        var entityType = result.Item2;
        var entitySet = result.Item3;
        var parser = new ODataQueryOptionParser(model, entityType, entitySet, odataQuery);
        parser.Resolver.EnableCaseInsensitive = true;
        parser.Resolver.EnableNoDollarQueryOptions = true;
        return (parser, model);
    }

    private (string, IDictionary<string, object>) CompileSqlKataQuery(Query query)
    {
        var sqlResult = _sqlCompiler.Compile(query);
        var limit = _sqlCompiler.EngineCode switch
        {
            // Reserve two parameters for sp_executesql.
            EngineCodes.SqlServer => 2098,
            EngineCodes.Sqlite => 32766,
            _ => 65535,
        };
        return sqlResult.NamedBindings.Count <= limit
            ? (sqlResult.Sql, sqlResult.NamedBindings)
            : throw new NotSupportedException($"The query has {sqlResult.NamedBindings.Count} parameters, the database supports {limit}");
    }

    private Query EnsureCompilable(Query query)
    {
        CompileSqlKataQuery(query);
        return query;
    }

    private static Query BuildOrderByClause(Query query, OrderByClause orderbyClause, ColumnNameResolver columnNameResolver)
    {
        var terms = new HashSet<string>();
        while (orderbyClause != null)
        {
            var direction = orderbyClause.Direction;
            var expression = SqlExpressionTranslator.Translate(orderbyClause.Expression, columnNameResolver);
            if (!expression.HasColumn)
            {
                throw new NotSupportedException("An $orderby expression must reference a column");
            }

            // Skip repeated terms: SQL Server rejects them.
            if (expression.Bindings.Count > 0 || terms.Add(expression.Sql))
            {
                if (columnNameResolver.IsColumn(orderbyClause.Expression))
                {
                    var column = columnNameResolver.GetColumnName(orderbyClause.Expression);
                    query = direction == OrderByDirection.Ascending ? query.OrderBy(column) : query.OrderByDesc(column);
                }
                else
                {
                    query = query.OrderByRaw(direction == OrderByDirection.Ascending ? expression.Sql : $"{expression.Sql} DESC", [.. expression.Bindings]);
                }
            }

            orderbyClause = orderbyClause.ThenBy;
        }

        return query;
    }

    private static Query SelectComputedColumns(Query query, ColumnNameResolver columnNameResolver) =>
        columnNameResolver.ComputedColumnNames.Aggregate(query, (q, name) => SelectComputedColumn(q, name, columnNameResolver));

    private static Query SelectComputedColumn(Query query, string name, ColumnNameResolver columnNameResolver) =>
        columnNameResolver.TryGetComputedColumn(name, out var expression)
            ? query.SelectRaw($"{expression.Sql} AS {columnNameResolver.Compiler.WrapValue(name)}", [.. expression.Bindings])
            : throw new InvalidOperationException($"'{name}' is not a computed column.");

    private static Query BuildSelectClause(Query query, SelectExpandClause selectClause, ColumnNameResolver columnNameResolver)
    {
        if (selectClause.AllSelected)
        {
            foreach (var property in columnNameResolver.GetColumnNames())
            {
                query = columnNameResolver.Select(query, property);
            }

            query = SelectComputedColumns(query, columnNameResolver);
        }
        // If AllSelected is true, then only EXPAND clauses will be in this collection so we don't need to worry about duplicate selections.
        foreach (var selectItem in selectClause.SelectedItems)
        {
            if (selectItem is WildcardSelectItem)
            {
                query = SelectComputedColumns(query.Select(columnNameResolver.GetColumnName("*")), columnNameResolver);
            }
            else if (selectItem is PathSelectItem computedPath && columnNameResolver.TryGetComputedColumn(computedPath.SelectedPath.FirstSegment.Identifier, out _))
            {
                query = SelectComputedColumn(query, computedPath.SelectedPath.FirstSegment.Identifier, columnNameResolver);
            }
            else if (selectItem is PathSelectItem path)
            {
                var property = columnNameResolver.GetColumnName(path.SelectedPath.FirstSegment.Identifier);
                query = columnNameResolver.Select(query, property);
            }
            else if (selectItem is ExpandedNavigationSelectItem expanded)
            {
                if (expanded is not
                    {
                        FilterOption: null, OrderByOption: null, TopOption: null, SkipOption: null, CountOption: null,
                        SearchOption: null, LevelsOption: null, ComputeOption: null, ApplyOption: null
                    }
                    || expanded.SelectAndExpand.SelectedItems.Any(i => i is not PathSelectItem))
                {
                    throw new NotSupportedException("$expand supports $select with column names as its only nested option");
                }

                if (expanded.SelectAndExpand.AllSelected)
                {
                    foreach (var property in columnNameResolver.GetColumnNames(expanded.NavigationSource.Name))
                    {
                        query = query.SelectRaw($"{columnNameResolver.Quote(property)} AS {columnNameResolver.Compiler.WrapValue(property)}");
                    }
                }
                else
                {
                    foreach (var expandedSelection in expanded.SelectAndExpand.SelectedItems)
                    {
                        if (expandedSelection is PathSelectItem expandedPath)
                        {
                            var property = columnNameResolver.GetColumnName(expanded.NavigationSource.Name, expandedPath.SelectedPath.FirstSegment.Identifier);
                            query = query.SelectRaw($"{columnNameResolver.Quote(property)} AS {columnNameResolver.Compiler.WrapValue(property)}");
                        }
                    }
                }
            }
        }

        return query;
    }
}
