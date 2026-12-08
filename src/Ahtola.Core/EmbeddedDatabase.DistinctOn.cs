using Ahtola.Core.Parsing;

namespace Ahtola.Core;

/// <summary>
/// <c>SELECT DISTINCT ON (k1, ...)</c>, Turso's PostgreSQL-style extension to SQLite
/// (turso-src v0.9 core/translate/select.rs <c>sort_by_distinct_on_exprs</c> and
/// <c>check_distinct_on_can_run_after_the_sort</c>, emitter/select.rs). The keys become the
/// first ORDER BY terms, the rows are sorted, and the first row of each group of equal keys is
/// kept. LIMIT and OFFSET count the kept rows.
/// </summary>
public sealed partial class EmbeddedDatabase
{
    private const string DistinctOnHiddenColumnPrefix = "__ahtola_distinct_on_";

    private ExecutionResult ExecuteDistinctOnSelect(
        SelectStatement select,
        SqlValue[] parameters,
        QueryContext context,
        SourceRow? outerRow)
    {
        context.CheckInterrupt();
        var plan = PlanDistinctOn(select, context);
        if (plan.SingleRow)
        {
            // An aggregate without GROUP BY makes one row, so there is one group and ORDER BY
            // has nothing to order (select.rs clears the order for a single-row aggregate).
            return ExecuteQuery(
                select with { Distinct = false, DistinctOn = null, OrderBy = [] },
                parameters,
                context,
                outerRow);
        }

        var keyCount = plan.Keys.Count;
        var projections = select.Projections.ToList();
        for (var index = 0; index < keyCount; index++)
            projections.Add(new Projection(plan.Keys[index], DistinctOnHiddenColumnPrefix + index));

        var sorted = select with
        {
            Distinct = false,
            DistinctOn = null,
            Projections = projections,
            OrderBy = plan.OrderBy,
            Limit = null,
            Offset = null,
        };
        var result = MaterializeQueryResult(ExecuteQuery(sorted, parameters, context, outerRow));
        var columnCount = result.Columns.Length - keyCount;
        var keyCollations = GetQueryOutputCollations(sorted, context)
            .Skip(projections.Count - keyCount)
            .Take(keyCount)
            .ToArray();
        if (keyCollations.Length != keyCount)
            keyCollations = new string?[keyCount];

        ResolveLimitOffset(select, parameters, context, outerRow, out var limit, out var offset);
        var groups = new DistinctRowSet(this, keyCollations);
        var kept = new List<SqlValue[]>();
        long skipped = 0;
        foreach (var row in result.Rows)
        {
            context.CheckInterrupt();
            if (limit is >= 0 && kept.Count >= limit.Value)
                break;

            if (!groups.TryAdd(row[columnCount..]))
                continue;

            if (skipped < offset)
            {
                skipped++;
                continue;
            }

            kept.Add(row[..columnCount]);
        }

        return new ExecutionResult(result.Columns[..columnCount], kept, 0);
    }

    private sealed record DistinctOnPlan(
        IReadOnlyList<Expression> Keys,
        IReadOnlyList<OrderByTerm> OrderBy,
        bool SingleRow);

    private DistinctOnPlan PlanDistinctOn(SelectStatement select, QueryContext context)
    {
        var outputColumns = GetOutputColumns(select.Source, context);
        var resultColumns = GetSelectBindingColumns(
            select.Projections,
            outputColumns,
            GetRawOutputColumns(select.Source, context));

        // Bind each DISTINCT ON key and ORDER BY term the way bind_sort_term does: a position
        // names a result column, and a bare name that is a result column's name is that column.
        var keys = new List<Expression>();
        for (var index = 0; index < select.DistinctOn!.Count; index++)
        {
            var key = BindDistinctOnSortTerm(select.DistinctOn[index], resultColumns, index, "DISTINCT ON");
            if (!keys.Any(seen => DistinctOnExpressionsMatch(seen, key)))
                keys.Add(key);
        }

        var orderBy = new List<OrderByTerm>(select.OrderBy.Count + keys.Count);
        for (var index = 0; index < select.OrderBy.Count; index++)
        {
            var term = select.OrderBy[index];
            orderBy.Add(term with
            {
                Expression = BindDistinctOnSortTerm(term, resultColumns, index, "ORDER BY"),
                Ordinal = null,
            });
        }

        if (!orderBy
                .Take(keys.Count)
                .All(term => keys.Any(key => DistinctOnExpressionsMatch(key, term.Expression))))
        {
            throw new EmbeddedSqlException(
                "SELECT DISTINCT ON expressions must match initial ORDER BY expressions");
        }

        foreach (var key in keys)
        {
            if (!orderBy.Any(term => DistinctOnExpressionsMatch(term.Expression, key)))
                orderBy.Add(new OrderByTerm(key, Descending: false));
        }

        var isAggregateQuery = IsAggregateSelect(select);
        if (!isAggregateQuery && keys.Any(ContainsAggregate))
        {
            throw new EmbeddedSqlException(
                "an aggregate in a SELECT DISTINCT ON expression of a query with no other aggregate is not supported");
        }

        foreach (var projection in select.Projections)
        {
            if (ContainsFunctionThatChangesWithinStatement(projection.Expression))
            {
                throw new EmbeddedSqlException(
                    "SELECT DISTINCT ON with a volatile function in the select list is not supported");
            }
        }

        if (isAggregateQuery)
        {
            foreach (var key in keys)
            {
                if (!ReadsOnlyGroupedValues(key, select.GroupBy))
                {
                    throw new EmbeddedSqlException(
                        "a DISTINCT ON expression that is neither a GROUP BY expression nor an aggregate is not supported");
                }
            }
        }

        var singleRow = isAggregateQuery
            && select.GroupBy.Count == 0
            && CollectSelectWindowFunctions(select).Count == 0;
        if (singleRow && !keys.All(key => key is FunctionExpression { Window: null } function && ContainsAggregate(function)))
        {
            throw new EmbeddedSqlException(
                "a SELECT DISTINCT ON expression that computes on an aggregate in a query without GROUP BY is not supported");
        }

        return new DistinctOnPlan(keys, orderBy, singleRow);
    }

    private static Expression BindDistinctOnSortTerm(
        OrderByTerm term,
        IReadOnlyList<SelectBindingColumn> resultColumns,
        int termIndex,
        string clause)
    {
        if (term.Ordinal is { } ordinal and >= int.MinValue and <= int.MaxValue)
        {
            if (ordinal < 1 || ordinal > resultColumns.Count)
            {
                throw new EmbeddedSqlException(
                    $"{OrdinalSuffix(termIndex)} {clause} term out of range - should be between 1 and {resultColumns.Count}");
            }

            return resultColumns[(int)ordinal - 1].Expression;
        }

        if (term.Expression is ColumnExpression { Qualifier: null } column)
        {
            foreach (var resultColumn in resultColumns)
            {
                if (string.Equals(resultColumn.Name, column.Name, StringComparison.OrdinalIgnoreCase))
                    return resultColumn.Expression;
            }
        }

        return term.Expression;
    }

    /// <summary>
    /// Turso's <c>exprs_are_equivalent_as_written</c>: names compare case-insensitively and a
    /// qualified column matches the same unqualified column, but operands are never swapped, so
    /// <c>a + b</c> does not match <c>b + a</c>.
    /// </summary>
    private static bool DistinctOnExpressionsMatch(Expression? left, Expression? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;

        return (left, right) switch
        {
            (ColumnExpression l, ColumnExpression r) =>
                string.Equals(l.Name, r.Name, StringComparison.OrdinalIgnoreCase)
                && (l.Qualifier is null
                    || r.Qualifier is null
                    || string.Equals(l.Qualifier, r.Qualifier, StringComparison.OrdinalIgnoreCase)),
            (BinaryExpression l, BinaryExpression r) =>
                l.Operator == r.Operator
                && DistinctOnExpressionsMatch(l.Left, r.Left)
                && DistinctOnExpressionsMatch(l.Right, r.Right),
            (UnaryExpression l, UnaryExpression r) =>
                l.Operator == r.Operator && DistinctOnExpressionsMatch(l.Operand, r.Operand),
            (CollationExpression l, CollationExpression r) =>
                string.Equals(l.Name, r.Name, StringComparison.OrdinalIgnoreCase)
                && DistinctOnExpressionsMatch(l.Expression, r.Expression),
            (CastExpression l, CastExpression r) =>
                string.Equals(l.TypeName, r.TypeName, StringComparison.OrdinalIgnoreCase)
                && DistinctOnExpressionsMatch(l.Expression, r.Expression),
            (LiteralExpression l, LiteralExpression r) => l.Value.Equals(r.Value),
            (ParameterExpression l, ParameterExpression r) => l.Index == r.Index,
            (FunctionExpression l, FunctionExpression r) =>
                l.Window is null
                && r.Window is null
                && l.Filter is null
                && r.Filter is null
                && string.Equals(l.Name, r.Name, StringComparison.OrdinalIgnoreCase)
                && l.CountStar == r.CountStar
                && l.Distinct == r.Distinct
                && l.Arguments.Count == r.Arguments.Count
                && l.Arguments.Zip(r.Arguments).All(pair => DistinctOnExpressionsMatch(pair.First, pair.Second)),
            (RowValueExpression l, RowValueExpression r) =>
                l.Values.Count == r.Values.Count
                && l.Values.Zip(r.Values).All(pair => DistinctOnExpressionsMatch(pair.First, pair.Second)),
            (BetweenExpression l, BetweenExpression r) =>
                l.Negated == r.Negated
                && DistinctOnExpressionsMatch(l.Value, r.Value)
                && DistinctOnExpressionsMatch(l.Lower, r.Lower)
                && DistinctOnExpressionsMatch(l.Upper, r.Upper),
            (CaseExpression l, CaseExpression r) =>
                DistinctOnExpressionsMatch(l.Operand, r.Operand)
                && DistinctOnExpressionsMatch(l.Else, r.Else)
                && l.Clauses.Count == r.Clauses.Count
                && l.Clauses.Zip(r.Clauses).All(pair =>
                    DistinctOnExpressionsMatch(pair.First.When, pair.Second.When)
                    && DistinctOnExpressionsMatch(pair.First.Then, pair.Second.Then)),
            _ => left.Equals(right),
        };
    }

    /// <summary>
    /// Whether a DISTINCT ON key of a grouped query is computed only from GROUP BY expressions
    /// and aggregates (select.rs <c>expr_reads_only_grouped_values</c>).
    /// </summary>
    private bool ReadsOnlyGroupedValues(Expression expression, IReadOnlyList<Expression> groupBy)
    {
        if (groupBy.Any(group => DistinctOnExpressionsMatch(group, expression)))
            return true;

        return expression switch
        {
            ColumnExpression => false,
            FunctionExpression { Window: not null } => true,
            FunctionExpression function when ContainsAggregate(function)
                && (IsBuiltInAggregate(function) || IsAggregateFunctionCall(function)) => true,
            FunctionExpression function => function.Arguments.All(argument => ReadsOnlyGroupedValues(argument, groupBy)),
            UnaryExpression unary => ReadsOnlyGroupedValues(unary.Operand, groupBy),
            BinaryExpression binary => ReadsOnlyGroupedValues(binary.Left, groupBy)
                && ReadsOnlyGroupedValues(binary.Right, groupBy),
            CollationExpression collation => ReadsOnlyGroupedValues(collation.Expression, groupBy),
            CastExpression cast => ReadsOnlyGroupedValues(cast.Expression, groupBy),
            RowValueExpression row => row.Values.All(value => ReadsOnlyGroupedValues(value, groupBy)),
            BetweenExpression between => ReadsOnlyGroupedValues(between.Value, groupBy)
                && ReadsOnlyGroupedValues(between.Lower, groupBy)
                && ReadsOnlyGroupedValues(between.Upper, groupBy),
            CaseExpression @case => (@case.Operand is null || ReadsOnlyGroupedValues(@case.Operand, groupBy))
                && (@case.Else is null || ReadsOnlyGroupedValues(@case.Else, groupBy))
                && @case.Clauses.All(clause => ReadsOnlyGroupedValues(clause.When, groupBy)
                    && ReadsOnlyGroupedValues(clause.Then, groupBy)),
            InExpression @in => ReadsOnlyGroupedValues(@in.Value, groupBy)
                && @in.Values.All(value => ReadsOnlyGroupedValues(value, groupBy)),
            LikeExpression like => ReadsOnlyGroupedValues(like.Value, groupBy)
                && ReadsOnlyGroupedValues(like.Pattern, groupBy)
                && (like.Escape is null || ReadsOnlyGroupedValues(like.Escape, groupBy)),
            GlobExpression glob => ReadsOnlyGroupedValues(glob.Value, groupBy)
                && ReadsOnlyGroupedValues(glob.Pattern, groupBy),
            _ => true,
        };
    }

    /// <summary>
    /// Whether an expression calls a function whose value can change from one row of a statement
    /// to the next (select.rs <c>expr_contains_function_that_changes_within_statement</c>).
    /// Functions like <c>date('now')</c> are fixed for a statement and do not count.
    /// </summary>
    private static bool ContainsFunctionThatChangesWithinStatement(Expression expression)
    {
        return expression switch
        {
            FunctionExpression function => function.Name.ToUpperInvariant() is "RANDOM" or "RANDOMBLOB"
                    or "UUID4" or "UUID4_STR" or "UUID7" or "UUID7_STR" or "GEN_RANDOM_UUID"
                || function.Arguments.Any(ContainsFunctionThatChangesWithinStatement),
            UnaryExpression unary => ContainsFunctionThatChangesWithinStatement(unary.Operand),
            BinaryExpression binary => ContainsFunctionThatChangesWithinStatement(binary.Left)
                || ContainsFunctionThatChangesWithinStatement(binary.Right),
            CollationExpression collation => ContainsFunctionThatChangesWithinStatement(collation.Expression),
            CastExpression cast => ContainsFunctionThatChangesWithinStatement(cast.Expression),
            CaseExpression @case => (@case.Operand is not null && ContainsFunctionThatChangesWithinStatement(@case.Operand))
                || (@case.Else is not null && ContainsFunctionThatChangesWithinStatement(@case.Else))
                || @case.Clauses.Any(clause => ContainsFunctionThatChangesWithinStatement(clause.When)
                    || ContainsFunctionThatChangesWithinStatement(clause.Then)),
            _ => false,
        };
    }
}
