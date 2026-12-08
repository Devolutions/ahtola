using Ahtola.Core.Parsing;

namespace Ahtola.Core;

/// <summary>
/// Prepare-time rules for Turso's <c>LATERAL (subquery)</c> FROM items (turso-src v0.9
/// core/translate/expand.rs <c>plan_join_constraint</c>). A LATERAL subquery runs once for each
/// row on its left through the evaluator's correlated join path, so a join that keeps the rows
/// of its right side cannot feed it.
/// </summary>
public sealed partial class EmbeddedDatabase
{
    private static void ValidateLateralJoins(TableSource? source)
    {
        if (source is null || !SourceContainsLateral(source))
            return;

        var hasRightOrFullJoin = ContainsRightOrFullJoin(source);
        var leftNames = new List<string>();
        Visit(source);

        void Visit(TableSource node)
        {
            switch (node)
            {
                case JoinTableSource join:
                    Visit(join.Left);
                    if (join.Right is DerivedTableSource { Lateral: true } lateral
                        && FindLeftTableReadByLateral(lateral.Query, leftNames) is { } table)
                    {
                        if (join.Kind is JoinKind.Right or JoinKind.Full)
                        {
                            throw new EmbeddedSqlException(
                                $"invalid reference to FROM-clause entry for table \"{table}\": "
                                + "the combining JOIN type must be INNER or LEFT for a LATERAL reference");
                        }

                        if (hasRightOrFullJoin)
                        {
                            throw new EmbeddedSqlException(
                                "RIGHT and FULL joins are not supported in a FROM clause with a LATERAL "
                                + "subquery that reads a table on its left");
                        }
                    }

                    Visit(join.Right);
                    break;
                case NamedTableSource named:
                    leftNames.Add(named.Alias ?? ManagedSchemaName.Display(named.Name));
                    break;
                case TableValuedFunctionSource function:
                    leftNames.Add(function.Alias ?? function.Name);
                    break;
                case DerivedTableSource { Alias: { } alias }:
                    leftNames.Add(alias);
                    break;
            }
        }
    }

    /// <summary>
    /// Fails a statement whose nested queries would overflow the stack, with Turso's nesting
    /// error, instead of letting the process crash. The parser bounds the nesting at 500 levels
    /// (SqlParser.MaximumQueryNestingDepth); the engine's frames per level are larger than
    /// Turso's, so a smaller depth can still need this check while it is validated or run.
    /// </summary>
    private static void EnsureQueryNestingStack()
    {
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new EmbeddedSqlException(SqlParser.QueryNestedTooDeeplyMessage);
    }

    private const int MaximumJoinedTables = 64;

    private static int CountJoinedTables(TableSource? source)
        => source is JoinTableSource join
            ? CountJoinedTables(join.Left) + CountJoinedTables(join.Right)
            : source is null ? 0 : 1;

    private static bool ContainsRightOrFullJoin(TableSource? source)
        => source is JoinTableSource join
            && (join.Kind is JoinKind.Right or JoinKind.Full
                || ContainsRightOrFullJoin(join.Left)
                || ContainsRightOrFullJoin(join.Right));

    /// <summary>
    /// The first FROM item on the left of a LATERAL subquery that the subquery reads through a
    /// qualified column reference, or null when it reads none.
    /// </summary>
    private static string? FindLeftTableReadByLateral(QueryStatement query, IReadOnlyList<string> leftNames)
    {
        if (leftNames.Count == 0)
            return null;

        var qualifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectQueryQualifiers(query, qualifiers);
        return leftNames.FirstOrDefault(qualifiers.Contains);
    }

    private static void CollectQueryQualifiers(QueryStatement? query, HashSet<string> qualifiers)
    {
        switch (query)
        {
            case SelectStatement select:
                foreach (var projection in select.Projections)
                    CollectExpressionQualifiers(projection.Expression, qualifiers);
                CollectSourceQualifiers(select.Source, qualifiers);
                CollectExpressionQualifiers(select.Where, qualifiers);
                foreach (var expression in select.GroupBy)
                    CollectExpressionQualifiers(expression, qualifiers);
                CollectExpressionQualifiers(select.Having, qualifiers);
                foreach (var term in select.OrderBy)
                    CollectExpressionQualifiers(term.Expression, qualifiers);
                foreach (var term in select.DistinctOn ?? [])
                    CollectExpressionQualifiers(term.Expression, qualifiers);
                CollectExpressionQualifiers(select.Limit, qualifiers);
                CollectExpressionQualifiers(select.Offset, qualifiers);
                break;
            case CompoundSelectStatement compound:
                foreach (var term in compound.Terms)
                    CollectQueryQualifiers(term, qualifiers);
                foreach (var term in compound.OrderBy)
                    CollectExpressionQualifiers(term.Expression, qualifiers);
                break;
            case WithSelectStatement with:
                foreach (var cte in with.CommonTableExpressions)
                    CollectQueryQualifiers(cte.Query, qualifiers);
                CollectQueryQualifiers(with.Query, qualifiers);
                break;
            case ValuesClause values:
                foreach (var row in values.Rows)
                {
                    foreach (var expression in row)
                        CollectExpressionQualifiers(expression, qualifiers);
                }

                break;
        }
    }

    private static void CollectSourceQualifiers(TableSource? source, HashSet<string> qualifiers)
    {
        switch (source)
        {
            case JoinTableSource join:
                CollectSourceQualifiers(join.Left, qualifiers);
                CollectSourceQualifiers(join.Right, qualifiers);
                CollectExpressionQualifiers(join.Condition, qualifiers);
                break;
            case DerivedTableSource derived:
                CollectQueryQualifiers(derived.Query, qualifiers);
                break;
            case TableValuedFunctionSource function:
                foreach (var argument in function.Arguments)
                    CollectExpressionQualifiers(argument, qualifiers);
                break;
        }
    }

    private static void CollectExpressionQualifiers(Expression? expression, HashSet<string> qualifiers)
    {
        switch (expression)
        {
            case null:
                return;
            case ColumnExpression { Qualifier: { } qualifier }:
                qualifiers.Add(qualifier);
                return;
            case FunctionExpression function:
                foreach (var argument in function.Arguments)
                    CollectExpressionQualifiers(argument, qualifiers);
                CollectExpressionQualifiers(function.Filter, qualifiers);
                foreach (var term in function.AggregateOrderBy ?? [])
                    CollectExpressionQualifiers(term.Expression, qualifiers);
                if (function.Window is { } window)
                {
                    foreach (var partition in window.PartitionBy)
                        CollectExpressionQualifiers(partition, qualifiers);
                    foreach (var term in window.OrderBy)
                        CollectExpressionQualifiers(term.Expression, qualifiers);
                }

                return;
            case ScalarSubqueryExpression scalar:
                CollectQueryQualifiers(scalar.Query, qualifiers);
                return;
            case ExistsExpression exists:
                CollectQueryQualifiers(exists.Query, qualifiers);
                return;
            case InSubqueryExpression inSubquery:
                CollectExpressionQualifiers(inSubquery.Value, qualifiers);
                CollectQueryQualifiers(inSubquery.Query, qualifiers);
                return;
            case InExpression @in:
                CollectExpressionQualifiers(@in.Value, qualifiers);
                foreach (var value in @in.Values)
                    CollectExpressionQualifiers(value, qualifiers);
                return;
            case BinaryExpression binary:
                CollectExpressionQualifiers(binary.Left, qualifiers);
                CollectExpressionQualifiers(binary.Right, qualifiers);
                return;
            case UnaryExpression unary:
                CollectExpressionQualifiers(unary.Operand, qualifiers);
                return;
            case CollationExpression collation:
                CollectExpressionQualifiers(collation.Expression, qualifiers);
                return;
            case CastExpression cast:
                CollectExpressionQualifiers(cast.Expression, qualifiers);
                return;
            case RowValueExpression row:
                foreach (var value in row.Values)
                    CollectExpressionQualifiers(value, qualifiers);
                return;
            case CaseExpression @case:
                CollectExpressionQualifiers(@case.Operand, qualifiers);
                foreach (var clause in @case.Clauses)
                {
                    CollectExpressionQualifiers(clause.When, qualifiers);
                    CollectExpressionQualifiers(clause.Then, qualifiers);
                }

                CollectExpressionQualifiers(@case.Else, qualifiers);
                return;
            case BetweenExpression between:
                CollectExpressionQualifiers(between.Value, qualifiers);
                CollectExpressionQualifiers(between.Lower, qualifiers);
                CollectExpressionQualifiers(between.Upper, qualifiers);
                return;
            case LikeExpression like:
                CollectExpressionQualifiers(like.Value, qualifiers);
                CollectExpressionQualifiers(like.Pattern, qualifiers);
                CollectExpressionQualifiers(like.Escape, qualifiers);
                return;
            case GlobExpression glob:
                CollectExpressionQualifiers(glob.Value, qualifiers);
                CollectExpressionQualifiers(glob.Pattern, qualifiers);
                return;
        }
    }
}
