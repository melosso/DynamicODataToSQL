namespace DynamicODataToSQL;

using System;
using System.Linq;

using Microsoft.OData.UriParser.Aggregation;

using SqlKata;
using SqlKata.Compilers;

/// <summary>
/// ApplyClauseBuilder
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="ApplyClauseBuilder"/> class.
/// </remarks>
/// <param name="compiler">sqlCompiler.</param>
public class ApplyClauseBuilder(Compiler compiler, ColumnNameResolver columnNameResolver)
{
    private readonly Compiler _compiler = compiler;

    /// <summary>
    ///
    /// </summary>
    /// <param name="queryIn"></param>
    /// <param name="applyClause"></param>
    /// <returns></returns>
    public Query BuildApplyClause(Query queryIn, ApplyClause applyClause, bool tryToParseDates)
    {
        ArgumentNullException.ThrowIfNull(queryIn);

        ArgumentNullException.ThrowIfNull(applyClause);

        var i = 0;
        foreach (var node in applyClause.Transformations)
        {
            // Supported nodes
            // 1. Aggregate
            // 2. GroupBy
            // 3. GroupBy / Aggregate
            // 4. Filter / GroupBy
            // 5. Filter / Aggregate
            // 6. Filter / GroupBy / Filter
            // 7. Filter / GroupBy / Aggregate
            // 8. Filter / GroupBy / GroupBy .../ GroupBy / Filter
            if (i > 0 && applyClause.Transformations.ElementAt(i - 1).Kind != TransformationNodeKind.Filter)
            {
                // Use sub queriy if prev transformation is not filter
                queryIn = new Query().From(queryIn, "apply");
            }

            queryIn = node.Kind switch
            {
                TransformationNodeKind.Aggregate => Visit(queryIn, node as AggregateTransformationNode),
                TransformationNodeKind.GroupBy => Visit(queryIn, node as GroupByTransformationNode),
                TransformationNodeKind.Filter => Visit(queryIn, node as FilterTransformationNode, tryToParseDates),
                TransformationNodeKind.Compute => Visit(queryIn, node as ComputeTransformationNode),
                TransformationNodeKind.Expand or _ => throw new NotSupportedException($"TransformationNode not {node.Kind:g} supported"),
            };
            i++;
        }
        return queryIn;
    }

    private Query Visit(Query queryIn, AggregateTransformationNode nodeIn)
    {
        foreach (var expr in nodeIn.AggregateExpressions.OfType<AggregateExpression>())
        {
            if (expr.AggregateKind == AggregateExpressionKind.PropertyAggregate)
            {
                if (expr.Method == AggregationMethod.VirtualPropertyCount)
                {
                    queryIn = queryIn.SelectRaw($"COUNT(1) AS {_compiler.WrapValue(expr.Alias)}");
                    continue;
                }

                var argument = SqlExpressionTranslator.Translate(expr.Expression, columnNameResolver);
                var aggregate = expr.Method switch
                {
                    AggregationMethod.Sum or AggregationMethod.Min or AggregationMethod.Max => $"{expr.Method:g}({argument.Sql})",
                    AggregationMethod.Average => $"AVG({argument.Sql})",
                    AggregationMethod.CountDistinct => $"COUNT(DISTINCT {argument.Sql})",
                    AggregationMethod.VirtualPropertyCount or AggregationMethod.Custom or _ => throw new NotSupportedException($"Aggregate method {expr.Method:g} not supported"),
                };
                queryIn = queryIn.SelectRaw($"{aggregate} AS {_compiler.WrapValue(expr.Alias)}", [.. argument.Bindings]);
            }
        }

        return queryIn;
    }


    private Query Visit(Query queryIn, GroupByTransformationNode nodeIn)
    {
        foreach (var groupByProperty in nodeIn.GroupingProperties)
        {
            var columnName = columnNameResolver.GetColumnName(groupByProperty.Expression);
            queryIn = columnNameResolver.GroupBy(columnNameResolver.Select(queryIn, columnName), columnName);
        }

        if (nodeIn.ChildTransformations?.Kind == TransformationNodeKind.Aggregate)
        {
            queryIn = Visit(queryIn, nodeIn.ChildTransformations as AggregateTransformationNode);
        }

        return queryIn;
    }

    private Query Visit(Query queryIn, ComputeTransformationNode nodeIn)
    {
        queryIn = queryIn.SelectRaw("*");
        foreach (var computeExpression in nodeIn.Expressions)
        {
            var expression = SqlExpressionTranslator.Translate(computeExpression.Expression, columnNameResolver);
            queryIn = queryIn.SelectRaw($"{expression.Sql} AS {_compiler.WrapValue(computeExpression.Alias)}", [.. expression.Bindings]);
        }

        return queryIn;
    }

    private Query Visit(Query queryIn, FilterTransformationNode nodeIn, bool tryToParseDates) =>
        FilterClauseBuilder.Build(queryIn, nodeIn.FilterClause.Expression, tryToParseDates, columnNameResolver);
}
