namespace DynamicODataToSQL;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Microsoft.OData.UriParser;

using SqlKata;
using SqlKata.Compilers;

/// <summary>
/// FilterClauseBuilder
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="FilterClauseBuilder"/> class.
/// </remarks>
/// <param name="query">query.</param>
public class FilterClauseBuilder(Query query, bool tryToParseDates, ColumnNameResolver columnNameResolver) : QueryNodeVisitor<Query>
{
    private const DateTimeStyles DATETIMESTYLES = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AllowWhiteSpaces;
    private Query _query = query;
    private readonly bool _tryToParseDates = tryToParseDates;

    internal static Query Build(Query query, QueryNode expression, bool tryToParseDates, ColumnNameResolver columnNameResolver)
    {
        try
        {
            return expression.Accept(new FilterClauseBuilder(query, tryToParseDates, columnNameResolver));
        }
        catch (NotImplementedException ex)
        {
            // QueryNodeVisitor throws this for unsupported nodes.
            throw new NotSupportedException("$filter supports comparisons, 'in', 'contains', 'startswith' and 'endswith', combined with 'and', 'or' and 'not'", ex);
        }
    }

    /// <inheritdoc/>
    public override Query Visit(InNode nodeIn)
    {
        if (nodeIn.Right.Kind != QueryNodeKind.CollectionConstant)
        {
            throw new NotSupportedException("Non constant collection nodes are not supported by 'in' logical operator");
        }

        var rightValues = GetCollectionConstantValues(nodeIn.Right as CollectionConstantNode);
        if (!columnNameResolver.IsColumn(nodeIn.Left))
        {
            var values = rightValues.ToArray();
            return values.Length == 0
                ? throw new NotSupportedException("'in' requires at least one value")
                : WhereExpression(nodeIn.Left, $"IN ({string.Join(", ", values.Select(_ => "?"))})", values);
        }

        var leftColumnName = columnNameResolver.GetColumnName(nodeIn.Left);

        return _query.WhereIn(leftColumnName, rightValues);
    }

    /// <inheritdoc/>
    public override Query Visit(BinaryOperatorNode nodeIn)
    {
        var left = SqlExpressionTranslator.Unwrap(nodeIn.Left);
        var right = SqlExpressionTranslator.Unwrap(nodeIn.Right);

        switch (nodeIn.OperatorKind)
        {
            case BinaryOperatorKind.Or:
            case BinaryOperatorKind.And:
                _query = _query.Where(q =>
                {
                    var lb = new FilterClauseBuilder(q, _tryToParseDates, columnNameResolver);
                    var lq = left.Accept(lb);
                    if (nodeIn.OperatorKind == BinaryOperatorKind.Or)
                    {
                        lq = lq.Or();
                    }

                    var rb = new FilterClauseBuilder(lq, _tryToParseDates, columnNameResolver);
                    return right.Accept(rb);
                });
                break;

            case BinaryOperatorKind.Equal:
            case BinaryOperatorKind.NotEqual:
            case BinaryOperatorKind.GreaterThan:
            case BinaryOperatorKind.GreaterThanOrEqual:
            case BinaryOperatorKind.LessThan:
            case BinaryOperatorKind.LessThanOrEqual:
                var operatorKind = nodeIn.OperatorKind;
                if (left.Kind == QueryNodeKind.Constant && right.Kind != QueryNodeKind.Constant)
                {
                    (left, right) = (right, left);
                    operatorKind = Mirror(operatorKind);
                }

                var op = GetOperatorString(operatorKind);
                if (right.Kind == QueryNodeKind.Constant && left is SingleValueFunctionCallNode function)
                {
                    _query = ApplyFunction(_query, function, op, (ConstantNode)right);
                }
                else if (right.Kind == QueryNodeKind.Constant && columnNameResolver.IsColumn(left))
                {
                    _query = _query.Where(columnNameResolver.GetColumnName(left), op, GetConstantValue(right));
                }
                else if (columnNameResolver.IsColumn(left) && columnNameResolver.IsColumn(right))
                {
                    _query = _query.WhereColumns(columnNameResolver.GetColumnName(left), op, columnNameResolver.GetColumnName(right));
                }
                else
                {
                    _query = CompareExpressions(_query, left, op, right);
                }
                break;

            case BinaryOperatorKind.Add:
            case BinaryOperatorKind.Subtract:
            case BinaryOperatorKind.Multiply:
            case BinaryOperatorKind.Divide:
            case BinaryOperatorKind.Modulo:
            case BinaryOperatorKind.Has:
            default:
                throw new NotSupportedException($"Operator '{nodeIn.OperatorKind}' is not supported in $filter");
        }

        return _query;
    }

    /// <inheritdoc/>
    public override Query Visit(SingleValueFunctionCallNode nodeIn)
    {
        ArgumentNullException.ThrowIfNull(nodeIn);

        var name = nodeIn.Name.ToUpperInvariant();
        if (name is not ("CONTAINS" or "ENDSWITH" or "STARTSWITH" or "MATCHESPATTERN"))
        {
            throw new NotSupportedException($"Function '{nodeIn.Name}' is not supported as a $filter predicate");
        }

        var nodes = nodeIn.Parameters.ToArray();
        var text = GetText(nodes[1]);
        var (value, escape) = EscapeLike(name == "MATCHESPATTERN" ? TrimAnchors(text) : text);
        if (name == "MATCHESPATTERN")
        {
            value = value.Replace(".*", "%");
        }

        if (!IsColumnOrCasedColumn(nodes[0]))
        {
            value = SqlExpressionTranslator.MatchCase(nodes[0], value);
            return WhereExpression(nodes[0], escape is null ? "LIKE ?" : $"LIKE ? ESCAPE '{escape}'", name switch
            {
                "CONTAINS" => $"%{value}%",
                "ENDSWITH" => $"%{value}",
                "STARTSWITH" => $"{value}%",
                _ => value,
            });
        }

        var (caseSensitive, columnName) = ResolveFunctionColumn(nodes);
        return name switch
        {
            "CONTAINS" => _query.WhereContains(columnName, value, caseSensitive, escape),
            "ENDSWITH" => _query.WhereEnds(columnName, value, caseSensitive, escape),
            "STARTSWITH" => _query.WhereStarts(columnName, value, caseSensitive, escape),
            _ => _query.WhereLike(columnName, value, caseSensitive, escape),
        };
    }

    /// <inheritdoc/>
    public override Query Visit(UnaryOperatorNode nodeIn)
    {
        if (nodeIn.OperatorKind != UnaryOperatorKind.Not)
        {
            throw new NotSupportedException($"Operator '{nodeIn.OperatorKind}' is not supported in $filter");
        }

        if (nodeIn.Operand.Kind is not (QueryNodeKind.SingleValueFunctionCall or QueryNodeKind.BinaryOperator or QueryNodeKind.In))
        {
            throw new NotSupportedException("The operand of 'not' is not supported in $filter");
        }

        // operand emits one clause or throws
        var clauses = _query.GetComponents("where").Count;
        // Group comparisons so SqlKata keeps the NOT.
        var negated = nodeIn.Operand is BinaryOperatorNode { OperatorKind: not (BinaryOperatorKind.And or BinaryOperatorKind.Or) }
            ? _query.Not().Where(q => nodeIn.Operand.Accept(new FilterClauseBuilder(q, _tryToParseDates, columnNameResolver)))
            : nodeIn.Operand.Accept(new FilterClauseBuilder(_query.Not(), _tryToParseDates, columnNameResolver));
        if (negated.GetComponents("where").Count != clauses + 1)
        {
            throw new NotSupportedException("The operand of 'not' is not supported in $filter");
        }

        return _query = negated;
    }

    private Query ApplyFunction(Query query, SingleValueFunctionCallNode leftNode, string operand, ConstantNode rightNode)
    {
        var nodes = leftNode.Parameters.ToArray();
        switch (leftNode.Name.ToUpperInvariant())
        {
            // Avoid SqlKata comparing SQLite date parts as text.
            case "YEAR" or "MONTH" or "DAY" or "HOUR" or "MINUTE"
                when columnNameResolver.IsColumn(nodes[0]) && columnNameResolver.Compiler.EngineCode != EngineCodes.Sqlite:
                query = query.WhereDatePart(leftNode.Name, columnNameResolver.GetColumnName(nodes[0]), operand, GetConstantValue(rightNode));
                break;
            case "DATE" when columnNameResolver.IsColumn(nodes[0]):
                query = query.WhereDate(columnNameResolver.GetColumnName(nodes[0]), operand, GetConstantValue(rightNode));
                break;
            case "TIME" when columnNameResolver.IsColumn(nodes[0]):
                query = query.WhereTime(columnNameResolver.GetColumnName(nodes[0]), operand, GetConstantValue(rightNode));
                break;
            case "INDEXOF" when rightNode.Value is -1 && operand is "=" or "<>" && IsColumnOrCasedColumn(nodes[0]):
                var (caseSensitive, columnName) = ResolveFunctionColumn(nodes);
                var (value, escape) = EscapeLike(GetText(nodes[1]));
                query = operand == "="
                    ? query.WhereNotContains(columnName, value, caseSensitive, escape)
                    : query.WhereContains(columnName, value, caseSensitive, escape);
                break;
            default:
                query = CompareExpressions(query, leftNode, operand, rightNode);
                break;
        }

        return query;
    }

    private Query CompareExpressions(Query query, QueryNode leftNode, string operand, QueryNode rightNode)
    {
        var left = SqlExpressionTranslator.Translate(leftNode, columnNameResolver);
        if (left.HasColumn && rightNode is ConstantNode { Value: null })
        {
            return operand switch
            {
                "=" => query.WhereRaw($"{left.Sql} IS NULL", [.. left.Bindings]),
                "<>" => query.WhereRaw($"{left.Sql} IS NOT NULL", [.. left.Bindings]),
                _ => throw new NotSupportedException("'null' supports the operators 'eq' and 'ne'"),
            };
        }

        var right = rightNode is ConstantNode { Value: string text }
            ? new SqlExpression("?", [columnNameResolver.IsProperty(leftNode) ? GetConstantValue(rightNode) : SqlExpressionTranslator.MatchCase(leftNode, text)], false)
            : SqlExpressionTranslator.Translate(rightNode, columnNameResolver);
        return left.HasColumn || right.HasColumn
            ? query.WhereRaw($"{left.Sql} {operand} {right.Sql}", [.. left.Bindings, .. right.Bindings])
            : throw new NotSupportedException("A $filter comparison must reference a column");
    }

    // Group the raw condition so NOT applies.
    private Query WhereExpression(QueryNode node, string condition, params object[] values)
    {
        var expression = SqlExpressionTranslator.Translate(node, columnNameResolver);
        return expression.HasColumn
            ? _query.Where(q => q.WhereRaw($"{expression.Sql} {condition}", [.. expression.Bindings, .. values]))
            : throw new NotSupportedException("A $filter predicate must reference a column");
    }

    private bool IsColumnOrCasedColumn(QueryNode node) =>
        columnNameResolver.IsColumn(node)
        || (SqlExpressionTranslator.Unwrap(node) is SingleValueFunctionCallNode function
            && function.Name.ToUpperInvariant() is "TOUPPER" or "TOLOWER"
            && columnNameResolver.IsColumn(function.Parameters.First()));

    private static string GetText(QueryNode node) => SqlExpressionTranslator.Unwrap(node) is ConstantNode { Value: string text }
        ? text
        : throw new NotSupportedException("A $filter function argument must be a string literal");

    private (string Value, string Escape) EscapeLike(string text)
    {
        // Include backslash: MySQL and PostgreSQL escape with it.
        if (text.IndexOfAny(['%', '_', '[', '\\']) < 0)
        {
            return (text, null);
        }

        var value = text.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
        // Escape only on SQL Server: Oracle rejects it.
        return (columnNameResolver.Compiler.EngineCode == EngineCodes.SqlServer ? value.Replace("[", "![") : value, "!");
    }

    private static string TrimAnchors(string pattern)
    {
        var start = pattern.StartsWith('^') ? 1 : pattern.StartsWith("%5E", StringComparison.OrdinalIgnoreCase) ? 3 : 0;
        return pattern[start..(pattern.Length > start && pattern.EndsWith('$') ? ^1 : ^0)];
    }

    // tolower or toupper means case insensitive
    private (bool CaseSensitive, string ColumnName) ResolveFunctionColumn(QueryNode[] nodes)
    {
        var source = nodes[0] is ConvertNode convert ? convert.Source : nodes[0];
        return source is SingleValueFunctionCallNode inner && inner.Name.ToUpperInvariant() is "TOUPPER" or "TOLOWER"
            ? (false, columnNameResolver.GetColumnName(inner.Parameters.First()))
            : (true, columnNameResolver.GetColumnName(nodes[0]));
    }

    private static bool ConvertToDateTimeUTC(string dateTimeString, out DateTime? dateTime)
    {
        if (DateTime.TryParse(dateTimeString, CultureInfo.InvariantCulture.DateTimeFormat, DATETIMESTYLES, out var dateTimeValue))
        {
            dateTime = dateTimeValue;
            return true;
        }
        else
        {
            dateTime = null;
            return false;
        }
    }

    private object GetConstantValue(QueryNode node)
    {
        if (node.Kind == QueryNodeKind.Convert)
        {
            return GetConstantValue((node as ConvertNode).Source);
        }
        else if (node.Kind == QueryNodeKind.Constant)
        {
            var value = (node as ConstantNode).Value;
            if (value is string)
            {
                var text = value.ToString();
                if (_tryToParseDates && ConvertToDateTimeUTC(text, out var dateTime))
                {
                    return dateTime.Value;
                }

                return text;
            }

            return SqlExpressionTranslator.ToParameterValue(value);
        }
        else if (node.Kind == QueryNodeKind.CollectionConstant)
        {
            return GetCollectionConstantValues(node as CollectionConstantNode);
        }

        throw new NotSupportedException("A $filter function argument must be a literal");
    }

    private IEnumerable<object> GetCollectionConstantValues(CollectionConstantNode node) =>
        node.Items.Select(n =>
        {
            // The OData library parser will take empty strings and replace them with quoted text strings, specifically
            // in collection filter clauses:
            // eg. $filter=Name in ('', 'Value')
            // That means that you can never check for a text value in a collection where the collection should include
            // an empty string, unless you special case it here. This does not seem to be an issue for general filters:
            // eg. $filter=Name eq ''
            // So we can focus this workaround to just processing collection constant values.
            if (n is ConstantNode { Value: @"""""" })
            {
                return string.Empty;
            }
            else
            {
                return GetConstantValue(n);
            }
        });

    private static BinaryOperatorKind Mirror(BinaryOperatorKind kind) => kind switch
    {
        BinaryOperatorKind.GreaterThan => BinaryOperatorKind.LessThan,
        BinaryOperatorKind.GreaterThanOrEqual => BinaryOperatorKind.LessThanOrEqual,
        BinaryOperatorKind.LessThan => BinaryOperatorKind.GreaterThan,
        BinaryOperatorKind.LessThanOrEqual => BinaryOperatorKind.GreaterThanOrEqual,
        BinaryOperatorKind.Equal or BinaryOperatorKind.NotEqual => kind,
        BinaryOperatorKind.Or or BinaryOperatorKind.And or BinaryOperatorKind.Add or BinaryOperatorKind.Subtract
            or BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide or BinaryOperatorKind.Modulo or BinaryOperatorKind.Has
            => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only comparison operators mirror"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only comparison operators mirror"),
    };

    private static string GetOperatorString(BinaryOperatorKind operatorKind) => operatorKind switch
    {
        BinaryOperatorKind.Equal => "=",
        BinaryOperatorKind.NotEqual => "<>",
        BinaryOperatorKind.GreaterThan => ">",
        BinaryOperatorKind.GreaterThanOrEqual => ">=",
        BinaryOperatorKind.LessThan => "<",
        BinaryOperatorKind.LessThanOrEqual => "<=",
        BinaryOperatorKind.Or or BinaryOperatorKind.And or BinaryOperatorKind.Add or BinaryOperatorKind.Subtract
            or BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide or BinaryOperatorKind.Modulo or BinaryOperatorKind.Has
            => throw new ArgumentOutOfRangeException(nameof(operatorKind), operatorKind, "Only comparison operators are supported"),
        _ => throw new ArgumentOutOfRangeException(nameof(operatorKind), operatorKind, "Only comparison operators are supported"),
    };
}
