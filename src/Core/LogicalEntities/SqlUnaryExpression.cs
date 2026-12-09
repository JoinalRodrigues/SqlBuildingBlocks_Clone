using SqlBuildingBlocks.Interfaces;
using SqlBuildingBlocks.Utils;
using System.Data;
using System.Linq.Expressions;

namespace SqlBuildingBlocks.LogicalEntities;

public class SqlUnaryExpression
{
    public SqlUnaryExpression(SqlExpression? left, SqlUnaryOperator unaryOperator, SqlExpression? right)
    {
        Left = left;
        Operator = unaryOperator;
        Right = right;
    }

    public SqlExpression? Left { get; set; }

    public SqlUnaryOperator Operator { get; set; }
    public SqlExpression? Right { get; set; }

    public void Accept(ISqlExpressionVisitor visitor)
    {
        visitor.Visit(this);
        Left?.Accept(visitor);
        Right?.Accept(visitor);
    }

    public Expression<Func<TDataRow, bool>> BuildExpression<TDataRow>(Dictionary<SqlTable, DataRow> substituteValues, SqlTable tableDataRow)
    {
        var param = Expression.Parameter(typeof(TDataRow), "dataRow");
        var lambdaExpression = Expression.Lambda<Func<TDataRow, bool>>(
                GetExpression(substituteValues, tableDataRow, param),
                param
            );

        return lambdaExpression;
    }

    /// <summary>
    /// Returns a cached compiled predicate that closes over the given <paramref name="tableDataRow"/>
    /// (the SqlTable being filtered on) and accepts the substitute-values dictionary at runtime.
    ///
    /// Issue #188: <see cref="BuildExpression{TDataRow}"/> baked substitute-value constants into a
    /// fresh <see cref="Expression{TDelegate}"/> per call and re-compiled every time. For a 100-row
    /// JOIN that meant 100 compiles for the same structural predicate. This method amortizes the
    /// compile across all calls with the same predicate shape + <typeparamref name="TDataRow"/> +
    /// <paramref name="tableDataRow"/> tuple by computing a structural hash, looking up
    /// <see cref="CompiledPredicateCache"/>, and on miss building a lambda that emits
    /// dictionary-lookup IL for substitute reads (instead of constants), then compiling once.
    ///
    /// The returned delegate is invoked as <c>predicate(row, substituteValues)</c> where the
    /// dictionary may be <c>null</c> (e.g., a top-level WHERE with no JOIN context).
    ///
    /// Predicates whose tree contains arms not handled by the cached path (BETWEEN, CASE, IN, etc.)
    /// would silently bake constants from a <c>null</c> substituteValues. Callers must check
    /// <see cref="IsCacheableShape"/> first and fall back to <see cref="BuildExpression{TDataRow}"/>
    /// when it returns false. This keeps the cache implementation surgical — it does not need to
    /// thread the runtime-substitute-parameter through every <see cref="SqlExpression"/> arm.
    /// </summary>
    public Func<TDataRow, Dictionary<SqlTable, DataRow>?, bool> BuildCompiledPredicate<TDataRow>(SqlTable tableDataRow)
    {
        return CompiledPredicateCache.GetOrAdd<TDataRow>(this, tableDataRow, () =>
        {
            var rowParam = Expression.Parameter(typeof(TDataRow), "dataRow");
            var substituteParam = Expression.Parameter(typeof(Dictionary<SqlTable, DataRow>), "subst");

            // GetExpression with a non-null substituteValuesParam emits dictionary-lookup IL for
            // substitute-table column reads instead of baking literal constants. The other arms
            // (literal values, function calls, column reads on the local row) are unchanged.
            var body = GetExpression(substituteValues: null, tableDataRow, rowParam, substituteParam);

            var lambda = Expression.Lambda<Func<TDataRow, Dictionary<SqlTable, DataRow>?, bool>>(body, rowParam, substituteParam);
            return lambda.Compile();
        });
    }

    /// <summary>
    /// Issue #188: returns true when this binary-expression tree consists solely of arms whose
    /// <c>GetExpression</c> emission paths thread <paramref name="substituteValuesParam"/> through
    /// to <see cref="SqlExpression.GetColumnExpression"/>. False for any tree containing BETWEEN,
    /// CASE, IN, NOT IN, function calls, or other arms whose <c>GetExpression</c> overloads in
    /// other logical-entity files do not yet accept the runtime-substitute parameter — those must
    /// fall back to the legacy per-call <see cref="BuildExpression{TDataRow}"/> compile path.
    ///
    /// The conservative default for any unrecognized arm is "not cacheable", which means new arm
    /// types automatically use the slow path until they are explicitly opted into the cache.
    ///
    /// Issue #225: when <paramref name="tableDataRow"/> is non-null, column arms that reference a
    /// different table (cross-table references, e.g. JOIN ON conditions) are treated as
    /// non-cacheable because <see cref="BuildCompiledPredicate{TDataRow}"/> wraps substitute values
    /// in <c>Nullable&lt;T&gt;</c> but <see cref="CastExpression"/> cannot create
    /// <c>Expression.Constant(null, typeof(int))</c> for non-nullable value types. Falling back to
    /// the legacy <see cref="BuildExpression{TDataRow}"/> path for cross-table predicates avoids
    /// the <see cref="ArgumentException"/> that propagated as 0-row or exception results in JOIN ON
    /// conditions.
    /// </summary>
    public bool IsCacheableShape(SqlTable? tableDataRow = null)
    {
        // IS NULL / IS NOT NULL: only the Left is consulted, and only via column-or-DataRow access
        // (the GetIsNullExpression DataRow short-circuit is value-and-substitute-independent).
        if (Left != null)
            return IsCacheableArm(Left, tableDataRow);
        if (Right != null)
            return IsCacheableArm(Right, tableDataRow);

        // Standard binary: both arms must be cacheable.
        return (Left == null || IsCacheableArm(Left, tableDataRow)) && (Right == null || IsCacheableArm(Right, tableDataRow));
    }

    private static bool IsCacheableArm(SqlExpression expression, SqlTable? tableDataRow)
    {
        switch (expression.Kind)
        {
            case SqlExpressionKind.Column:
                // Issue #225: a column arm whose TableRef resolves to a different table than
                // tableDataRow is a cross-table reference (e.g. the right-hand side of a JOIN ON
                // condition). BuildCompiledPredicate wraps substitute DataRow values in Nullable<T>
                // for value-type columns, but CastExpression then tries to create
                // Expression.Constant(null, typeof(int)) for a non-nullable int target — which
                // throws ArgumentException. Returning false here forces the predicate to the
                // legacy BuildExpression path that bakes the actual value as Expression.Constant.
                if (tableDataRow is not null)
                {
                    var sqlColumn = expression.Column!.Column as SqlColumn;
                    if (sqlColumn?.TableRef is SqlTable columnTableRef &&
                        !SqlTableOccurrenceComparer.Instance.Equals(columnTableRef, tableDataRow))
                        return false;
                }
                return true;

            case SqlExpressionKind.Value:
                return true;

            case SqlExpressionKind.UnaryExpr:
                return expression.UnaryExpr!.IsCacheableShape(tableDataRow);

            // BetweenExpr, CaseExpr, Function, InList, Parameter, ExistsExpr, ScalarSubqueryExpr,
            // CastExpr, ArrayConstructor, ArraySubscript, JsonExpr — none of these flow the
            // substituteValuesParam through their GetExpression overloads in other files, so a
            // cached compile would silently bake null-dictionary constants. Stay on the legacy path.
            default:
                return false;
        }
    }

    public Expression GetExpression(Dictionary<SqlTable, DataRow>? substituteValues, SqlTable tableDataRow, ParameterExpression param)
        => GetExpression(substituteValues, tableDataRow, param, substituteValuesParam: null);

    /// <summary>
    /// Issue #188: when <paramref name="substituteValuesParam"/> is non-null, substitute-table
    /// column reads emit runtime dictionary-lookup IL (cached-compile path). When it is null, the
    /// historical behavior bakes constants from <paramref name="substituteValues"/>.
    /// </summary>
    internal Expression GetExpression(Dictionary<SqlTable, DataRow>? substituteValues, SqlTable tableDataRow, ParameterExpression param, ParameterExpression? substituteValuesParam)
    {
        Expression evaluatedUnaryProperty = null;
        if (Left != null)
            evaluatedUnaryProperty = Left!.GetExpression(substituteValues, tableDataRow, param, Left!, substituteValuesParam);

        if (Right != null)
            evaluatedUnaryProperty = Right!.GetExpression(substituteValues, tableDataRow, param, Right!, substituteValuesParam);

        return Operator switch
        {
            SqlUnaryOperator.Not => GetUnaryExpression(evaluatedUnaryProperty, Expression.Not),
            SqlUnaryOperator.Minus => GetUnaryExpression(evaluatedUnaryProperty, Expression.Negate),
            SqlUnaryOperator.Plus => GetUnaryExpression(evaluatedUnaryProperty, Expression.UnaryPlus),
            SqlUnaryOperator.Bitwise_Not => GetUnaryExpression(evaluatedUnaryProperty, Expression.OnesComplement),
            _ => throw new ArgumentException($"Invalid binary operator {Operator} in {nameof(GetExpression)}", nameof(Operator))
        };
    }

    private UnaryExpression GetUnaryExpression(Expression expr, Func<Expression, UnaryExpression> unaryOperatorExpressionFunc)
    {
        var commonType = GetCommonType(expr.Type, expr.Type);
        var exprCasted = CastExpression(expr, commonType);

        var exprNullable = IsNullable(expr.Type);

        if (!exprNullable)
            return unaryOperatorExpressionFunc(exprCasted);

        var exprHasValue = exprNullable ? Expression.Property(expr, "HasValue") : null;
        var exprValue = exprNullable ? Expression.Property(expr, "Value") : null;
        var exprNull = exprNullable ? Expression.Constant(null, expr.Type) : null;

        var ternary = Expression.Condition(Expression.Not(exprHasValue), exprNull, Expression.Convert(exprValue, expr.Type));
        var unaryOperatorExpression = unaryOperatorExpressionFunc(ternary);
        return unaryOperatorExpression;
    }

    private Type GetCommonType(Type type1, Type type2)
    {
        // If both types are same, return that type
        if (type1 == type2)
            return type1;

        // If one type is assignable from the other, return the assignable type
        if (type1.IsAssignableFrom(type2))
            return type1;
        if (type2.IsAssignableFrom(type1))
            return type2;

        // If one of the types is nullable, get the underlying type and try again
        if (IsNullable(type1))
            return GetCommonType(Nullable.GetUnderlyingType(type1), type2);
        if (IsNullable(type2))
            return GetCommonType(type1, Nullable.GetUnderlyingType(type2));

        // Example of handling some numeric promotions explicitly
        Dictionary<Type, int> typePrecedence = new Dictionary<Type, int>
        {
            { typeof(byte), 1 },
            { typeof(short), 2 },
            { typeof(int), 3 },
            { typeof(long), 4 },
            { typeof(float), 5 },
            { typeof(double), 6 },
            { typeof(decimal), 7 }
        };

        if (typePrecedence.TryGetValue(type1, out int type1Precedence) &&
            typePrecedence.TryGetValue(type2, out int type2Precedence))
        {
            Type higherPrecedenceType = type1Precedence > type2Precedence ? type1 : type2;

            // You might want to handle nullable types here as well
            return higherPrecedenceType;
        }

        // If no common type found, throw an exception
        throw new Exception($"No common type found for {type1} and {type2}");
    }

    private Expression CastExpression(Expression expression, Type targetType)
    {
        // If expression type matches target type, no need for casting
        if (expression.Type == targetType)
            return expression;

        // If expression is nullable and target type is non-nullable, perform null check and cast
        if (IsNullable(expression.Type) && !IsNullable(targetType))
        {
            var hasValue = Expression.Property(expression, "HasValue");
            var value = Expression.Property(expression, "Value");
            return Expression.Condition(Expression.Not(hasValue), Expression.Constant(null, targetType), Expression.Convert(value, targetType));
        }

        // Perform standard conversion
        return Expression.Convert(expression, targetType);
    }

    private bool IsNullable(Type type)
    {
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>);
    }

    public string ToExpressionString() => $"{Expr.CreateUnaryOperator(Operator)} {Right!.ToExpressionString()}";

    public override string ToString() => $"{Expr.CreateUnaryOperator(Operator)} {Right}";
}
