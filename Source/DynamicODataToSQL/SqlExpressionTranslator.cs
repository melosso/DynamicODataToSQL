namespace DynamicODataToSQL;

using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.OData.UriParser;

using SqlKata.Compilers;

internal sealed record SqlExpression(string Sql, IReadOnlyList<object> Bindings, bool HasColumn);

internal static class SqlExpressionTranslator
{
    public static SqlExpression Translate(QueryNode node, ColumnNameResolver columnNameResolver) => node switch
    {
        ConvertNode convert => Translate(convert.Source, columnNameResolver),
        ConstantNode constant => Constant(constant),
        _ when columnNameResolver.TryGetComputedColumn(node, out var computed) => computed,
        SingleValuePropertyAccessNode or SingleValueOpenPropertyAccessNode => new(columnNameResolver.GetColumnName(node, true), [], true),
        UnaryOperatorNode { OperatorKind: UnaryOperatorKind.Negate } unary => Compose(columnNameResolver, [unary.Operand], a => $"(-{a[0]})"),
        BinaryOperatorNode binary => Arithmetic(binary, columnNameResolver),
        SingleValueFunctionCallNode function => Function(function, columnNameResolver),
        _ => throw new NotSupportedException($"Expression '{node.Kind}' is not supported"),
    };

    public static object ToParameterValue(object value) => value switch
    {
        DateOnly date => date.ToDateTime(TimeOnly.MinValue),
        TimeOnly timeOfDay => timeOfDay.ToTimeSpan(),
        _ => value,
    };

    public static QueryNode Unwrap(QueryNode node) => node is ConvertNode convert ? Unwrap(convert.Source) : node;

    // Apply the source casing to the literal.
    public static string MatchCase(QueryNode source, string text) =>
        (Unwrap(source) as SingleValueFunctionCallNode)?.Name.ToUpperInvariant() switch
        {
            "TOLOWER" => text.ToLowerInvariant(),
            "TOUPPER" => text.ToUpperInvariant(),
            _ => text,
        };

    private static SqlExpression Constant(ConstantNode node) => node.Value switch
    {
        null => throw new NotSupportedException("'null' is not supported inside an expression"),
        TimeSpan => throw new NotSupportedException("Duration literals are not supported inside an expression"),
        var value => new("?", [ToParameterValue(value)], false),
    };

    private static SqlExpression Arithmetic(BinaryOperatorNode node, ColumnNameResolver columnNameResolver)
    {
        var symbol = node.OperatorKind switch
        {
            BinaryOperatorKind.Add => "+",
            BinaryOperatorKind.Subtract => "-",
            BinaryOperatorKind.Multiply => "*",
            BinaryOperatorKind.Divide => "/",
            BinaryOperatorKind.Modulo when IsKnownEngine(columnNameResolver) => "%",
            BinaryOperatorKind.Or or BinaryOperatorKind.And or BinaryOperatorKind.Equal or BinaryOperatorKind.NotEqual
                or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual or BinaryOperatorKind.LessThan
                or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.Has or _ => throw new NotSupportedException($"Operator '{node.OperatorKind}' is not supported in an expression"),
        };

        return Compose(columnNameResolver, [node.Left, node.Right], a => $"({a[0]} {symbol} {a[1]})");
    }

    private static SqlExpression Function(SingleValueFunctionCallNode node, ColumnNameResolver columnNameResolver)
    {
        var name = node.Name.ToUpperInvariant();
        var nodes = node.Parameters.ToArray();
        var engine = columnNameResolver.Compiler.EngineCode;

        if (name is "TOLOWER" or "TOUPPER")
        {
            return Compose(columnNameResolver, nodes, a => name == "TOLOWER" ? $"LOWER({a[0]})" : $"UPPER({a[0]})");
        }

        if (!IsKnownEngine(columnNameResolver))
        {
            throw new NotSupportedException($"Function '{node.Name}' is not supported for the {engine} compiler");
        }

        if (name == "INDEXOF")
        {
            // Bind search text first for CHARINDEX, LOCATE.
            var source = Translate(nodes[0], columnNameResolver);
            var text = Unwrap(nodes[1]) is ConstantNode { Value: string value }
                ? new SqlExpression("?", [MatchCase(nodes[0], value)], false)
                : Translate(nodes[1], columnNameResolver);
            return engine switch
            {
                EngineCodes.SqlServer => Combine([text, source], a => $"(CHARINDEX({a[0]}, {a[1]}) - 1)"),
                EngineCodes.MySql => Combine([text, source], a => $"(LOCATE({a[0]}, {a[1]}) - 1)"),
                EngineCodes.PostgreSql => Combine([source, text], a => $"(STRPOS({a[0]}, {a[1]}) - 1)"),
                _ => Combine([source, text], a => $"(INSTR({a[0]}, {a[1]}) - 1)"),
            };
        }

        Func<string[], string> format = (name, engine) switch
        {
            ("YEAR" or "MONTH" or "DAY" or "HOUR" or "MINUTE" or "SECOND", _) => a => DatePart(node.Name, engine, a[0]),
            ("NOW", EngineCodes.SqlServer) => _ => "SYSUTCDATETIME()",
            ("NOW", EngineCodes.MySql) => _ => "UTC_TIMESTAMP()",
            ("NOW", _) => _ => "CURRENT_TIMESTAMP",
            ("LENGTH", EngineCodes.SqlServer) => a => $"LEN({a[0]})",
            ("LENGTH", EngineCodes.MySql) => a => $"CHAR_LENGTH({a[0]})",
            ("LENGTH", _) => a => $"LENGTH({a[0]})",
            ("TRIM", _) => a => $"TRIM({a[0]})",
            ("CONCAT", EngineCodes.Sqlite) => a => $"({string.Join(" || ", a)})",
            ("CONCAT", _) => a => $"CONCAT({string.Join(", ", a)})",
            // Pass the required length to SQL Server.
            ("SUBSTRING", EngineCodes.SqlServer) when nodes.Length == 2 => a => $"SUBSTRING({a[0]}, {a[1]} + 1, {int.MaxValue})",
            ("SUBSTRING", EngineCodes.Sqlite) => a => $"SUBSTR({a[0]}, {a[1]} + 1{(a.Length > 2 ? $", {a[2]}" : "")})",
            ("SUBSTRING", _) => a => $"SUBSTRING({a[0]}, {a[1]} + 1{(a.Length > 2 ? $", {a[2]}" : "")})",
            ("ROUND", EngineCodes.SqlServer) => a => $"ROUND({a[0]}, 0)",
            ("ROUND", _) => a => $"ROUND({a[0]})",
            ("FLOOR", _) => a => $"FLOOR({a[0]})",
            ("CEILING", _) => a => $"CEILING({a[0]})",
            _ => throw new NotSupportedException($"Function '{node.Name}' is not supported in an expression"),
        };

        return Compose(columnNameResolver, nodes, format);
    }

    // Use DATEPART where SQL Server lacks functions.
    private static string DatePart(string part, string engine, string column)
    {
        var name = part.ToUpperInvariant();
        return engine switch
        {
            EngineCodes.SqlServer when name is "HOUR" or "MINUTE" or "SECOND" => $"DATEPART({name}, {column})",
            EngineCodes.SqlServer or EngineCodes.MySql => $"{part}({column})",
            // Floor fractional seconds before the rounding cast.
            EngineCodes.PostgreSql when name == "SECOND" => $"CAST(FLOOR(EXTRACT(SECOND FROM {column})) AS INTEGER)",
            EngineCodes.PostgreSql => $"CAST(EXTRACT({name} FROM {column}) AS INTEGER)",
            _ => $"CAST(strftime('{SqliteFormat(name)}', {column}) AS INTEGER)",
        };
    }

    private static string SqliteFormat(string part) => part switch
    {
        "YEAR" => "%Y",
        "MONTH" => "%m",
        "DAY" => "%d",
        "HOUR" => "%H",
        "MINUTE" => "%M",
        _ => "%S",
    };

    private static bool IsKnownEngine(ColumnNameResolver columnNameResolver) =>
        columnNameResolver.Compiler.EngineCode is EngineCodes.SqlServer or EngineCodes.MySql or EngineCodes.PostgreSql or EngineCodes.Sqlite;

    private static SqlExpression Compose(ColumnNameResolver columnNameResolver, IEnumerable<QueryNode> nodes, Func<string[], string> format) =>
        Combine([.. nodes.Select(n => Translate(n, columnNameResolver))], format);

    // Use arguments in order: placeholders are positional.
    private static SqlExpression Combine(SqlExpression[] arguments, Func<string[], string> format) =>
        new(format([.. arguments.Select(a => a.Sql)]), [.. arguments.SelectMany(a => a.Bindings)], arguments.Any(a => a.HasColumn));
}
