namespace DynamicODataToSQL;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;

using Microsoft.OData.Edm;
using Microsoft.OData.UriParser;

using SqlKata;
using SqlKata.Compilers;

public class ColumnNameResolver(Compiler compiler, string tableName, IEdmModel model, bool useNamespacing)
{
    private IEdmEntityType EntityType { get; } = model.EntityContainer.FindEntitySet(tableName).EntityType;

    internal Compiler Compiler => compiler;

    private Dictionary<string, SqlExpression> ComputedColumns { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal void AddComputedColumns(ComputeClause computeClause)
    {
        var items = computeClause.ComputedItems.ToArray();
        // Reserve aliases to reject references between them.
        foreach (var item in items)
        {
            if (!ComputedColumns.TryAdd(item.Alias, null))
            {
                throw new NotSupportedException($"Computed column '{item.Alias}' is defined more than once");
            }
        }

        var expressions = items.Select(i => SqlExpressionTranslator.Translate(i.Expression, this)).ToArray();
        for (var i = 0; i < items.Length; i++)
        {
            ComputedColumns[items[i].Alias] = expressions[i];
        }
    }

    internal IEnumerable<string> ComputedColumnNames => ComputedColumns.Keys;

    internal bool TryGetComputedColumn(string name, out SqlExpression expression) =>
        ComputedColumns.TryGetValue(name, out expression) && expression is null
            ? throw new NotSupportedException($"Computed column '{name}' cannot be used inside $compute")
            : expression is not null;

    internal bool TryGetComputedColumn(QueryNode node, out SqlExpression expression)
    {
        expression = null;
        return SqlExpressionTranslator.Unwrap(node) switch
        {
            SingleValuePropertyAccessNode { Source: not SingleNavigationNode } property => TryGetComputedColumn(property.Property.Name, out expression),
            SingleValueOpenPropertyAccessNode { Source: not SingleNavigationNode } property => TryGetComputedColumn(property.Name, out expression),
            _ => false,
        };
    }

    internal bool IsProperty(QueryNode node) =>
        SqlExpressionTranslator.Unwrap(node) is SingleValuePropertyAccessNode or SingleValueOpenPropertyAccessNode
        && !TryGetComputedColumn(node, out _);

    // Send alias-like names through raw expressions.
    internal bool IsColumn(QueryNode node) =>
        IsProperty(node) && !IsAliasLike(GetColumnName(SqlExpressionTranslator.Unwrap(node)));

    internal Query Select(Query query, string column) =>
        IsAliasLike(column) ? query.SelectRaw(Quote(column)) : query.Select(column);

    internal Query GroupBy(Query query, string column) =>
        IsAliasLike(column) ? query.GroupByRaw(Quote(column)) : query.GroupBy(column);

    internal string Quote(string name) => string.Join('.', name.Split('.').Select(compiler.WrapValue));

    // SqlKata splits these names into column and alias.
    private static bool IsAliasLike(string name) => name.Contains(" as ", StringComparison.OrdinalIgnoreCase);

    public HashSet<IEdmNavigationProperty> NavigationProperties { get; } = [];

    /// <param name="wrap">if true returned value will be wrapped in opening and closing column identifier</param>
    public string GetColumnName(QueryNode node, bool wrap = false)
    {
        var table = tableName;
        var column = string.Empty;
        if (node.Kind == QueryNodeKind.Convert)
        {
            node = (node as ConvertNode).Source;
        }

        if (node.Kind == QueryNodeKind.SingleValuePropertyAccess)
        {
            // I would like to get rid of the is/as casts. Are there some first class
            // interface members I can use?
            // Additionally, is this the place where I can maybe dereference the entity set linked
            // to by the lookup property?
            if (node is SingleValuePropertyAccessNode singleValueProperty
                && singleValueProperty.Source is SingleNavigationNode navigationNode)
            {
                column = (node as SingleValuePropertyAccessNode).Property.Name.Trim();
                table = navigationNode.NavigationProperty.Name;

                NavigationProperties.Add(navigationNode.NavigationProperty);
            }
            else
            {
                column = (node as SingleValuePropertyAccessNode).Property.Name.Trim();
            }
        }

        if (node.Kind == QueryNodeKind.SingleValueOpenPropertyAccess)
        {
            column = (node as SingleValueOpenPropertyAccessNode).Name.Trim();
        }

        if (column.Length == 0)
        {
            throw new NotSupportedException($"Expected a property, found '{node.Kind}'");
        }

        // Decode before wrapping so a decoded closing quote (e.g. _x005D_) is escaped by WrapValue.
        table = XmlConvert.DecodeName(table);
        column = DecodeColumnName(column);
        if (wrap)
        {
            // Quote each schema part separately.
            table = Quote(table);
            column = compiler.WrapValue(column);
        }

        return useNamespacing ? $"{table}.{column}" : column;
    }

    public string GetColumnName(string propertyName)
    {
        if (useNamespacing)
        {
            return $"{XmlConvert.DecodeName(tableName)}.{DecodeColumnName(propertyName)}";
        }
        else
        {
            return DecodeColumnName(propertyName);
        }
    }

    public string[] GetColumnNames()
    {
        var names = new List<string>();
        foreach (var property in EntityType.DeclaredProperties)
        {
            if (property is EdmStructuralProperty structuralProperty)
            {
                if (useNamespacing)
                {
                    names.Add($"{tableName}.{DecodeColumnName(structuralProperty.Name)}");
                }
                else
                {
                    names.Add(DecodeColumnName(structuralProperty.Name));
                }
            }
        }
        return [.. names];
    }

    public string GetColumnName(string navigationPropertyName, string propertyName)
    {
        if (!useNamespacing)
        {
            throw new InvalidOperationException("Navigation properties require namespacing.");
        }

        var navigationProperty = EntityType.DeclaredProperties.FirstOrDefault(p => p.Name == navigationPropertyName);
        if (navigationProperty == null || navigationProperty is not IEdmNavigationProperty edmNavigationProperty)
        {
            throw new InvalidOperationException("Name is not a navigation property.");
        }
        NavigationProperties.Add(edmNavigationProperty);

        var property = (navigationProperty.Type.Definition as IEdmEntityType).DeclaredProperties.FirstOrDefault(p => p.Name == propertyName);
        if (property is not EdmStructuralProperty structuralProperty)
        {
            throw new InvalidOperationException("Only structural properties may be selected.");
        }
        return $"{navigationPropertyName}.{DecodeColumnName(structuralProperty.Name)}";
    }

    public string[] GetColumnNames(string navigationPropertyName)
    {
        if (!useNamespacing)
        {
            throw new InvalidOperationException("Navigation properties require namespacing.");
        }

        var navigationProperty = EntityType.DeclaredProperties.FirstOrDefault(p => p.Name == navigationPropertyName);
        if (navigationProperty == null || navigationProperty is not IEdmNavigationProperty edmNavigationProperty)
        {
            throw new InvalidOperationException("Name is not a navigation property.");
        }
        NavigationProperties.Add(edmNavigationProperty);

        var names = new List<string>();
        foreach (var property in (navigationProperty.Type.Definition as IEdmEntityType).DeclaredProperties)
        {
            if (property is EdmStructuralProperty structuralProperty)
            {
                names.Add($"{navigationPropertyName}.{DecodeColumnName(structuralProperty.Name)}");
            }
        }
        return [.. names];
    }

    // OData names escape non-identifier characters as _xHHHH_ (e.g. _x0020_ for a space).
    private static string DecodeColumnName(string name)
    {
        var decoded = XmlConvert.DecodeName(name);
        // SqlKata treats these as syntax even inside quoted identifiers: '.' splits names, '?' is a parameter
        // placeholder, '{' '}' '[' ']' become unescaped quote characters in raw SQL and '\' escapes them.
        // Databases accept any other character in a quoted identifier, so this list stays a denylist.
        return decoded.IndexOfAny(['.', '?', '{', '}', '[', ']', '\\']) >= 0 || decoded.Any(char.IsControl)
            ? throw new NotSupportedException($"Column name '{name}' contains a character that is not supported")
            : decoded;
    }
}
