using Poly.AbstractSyntax.Nodes;

namespace Poly.AbstractSyntax;

/// <summary>
/// Extension methods for <see cref="Node"/> that provide a fluent API for building expressions.
/// </summary>
public static class NodeExtensions {
    extension(Node node) {
        /// <summary>
        /// Visits each child of the node in <see cref="Node.Children"/> order, invoking the provided action on each child.
        /// </summary>
        /// <param name="visit">The action to invoke on each child.</param>
        public void VisitChildren(Action<Node> visit) {
            ArgumentNullException.ThrowIfNull(node);
            ArgumentNullException.ThrowIfNull(visit);

            foreach (var child in node.Children)
                visit(child);
        }

        /// <summary>
        /// Folds a value over the node's children in <see cref="Node.Children"/> order, using the provided selection and combination functions.
        /// </summary>
        /// <typeparam name="T">The type of the value to fold.</typeparam>
        /// <param name="select">A function that selects a value from each child.</param>
        /// <param name="combine">A function that combines two values.</param>
        /// <param name="identity">The identity value for the combination function.</param>
        /// <returns>The result of folding the values over the children.</returns>
        public T AggregateChildren<T>(Func<Node, T> select, Func<T, T, T> combine, T identity) {
            ArgumentNullException.ThrowIfNull(node);
            ArgumentNullException.ThrowIfNull(select);
            ArgumentNullException.ThrowIfNull(combine);

            T result = identity;
            foreach (var child in node.Children) {
                result = combine(result, select(child));
            }
            return result;
        }

        /// <summary>
        /// Determines whether any child of the node satisfies the specified predicate.
        /// </summary>
        /// <param name="predicate">The predicate to test each child against.</param>
        /// <returns><c>true</c> if any child satisfies the predicate; otherwise, <c>false</c>.</returns>
        public bool AnyChild(Func<Node, bool> predicate) {
            ArgumentNullException.ThrowIfNull(node);
            ArgumentNullException.ThrowIfNull(predicate);

            foreach (var child in node.Children) {
                if (predicate(child))
                    return true;
            }
            return false;
        }
    }
    #region Member Access

    /// <summary>
    /// Creates a member access operation for accessing a member of this expression.
    /// </summary>
    /// <param name="instance">The instance expression.</param>
    /// <param name="memberName">The name of the member to access (property, field, or method).</param>
    /// <returns>A <see cref="Member"/> operator representing the member access.</returns>
    public static Member GetMember(this Node instance, string memberName) => new Member(instance, memberName);

    /// <summary>
    /// Creates an index access operation for accessing an indexed member of this expression.
    /// </summary>
    /// <param name="instance">The instance expression.</param>
    /// <param name="indices">The index arguments.</param>
    /// <returns>An <see cref="IndexAccess"/> operator representing the index access.</returns>
    public static IndexAccess Index(this Node instance, params Node[] indices) => new IndexAccess(instance, indices);

    /// <summary>
    /// Creates a method invocation operation for calling a method on this expression.
    /// </summary>
    /// <param name="instance">The instance expression.</param>
    /// <param name="methodName">The name of the method to invoke.</param>
    /// <param name="arguments">The method arguments.</param>
    /// <returns>An <see cref="AbstractSyntaxTree.Invoke"/> representing the method invocation.</returns>
    public static Invoke Invoke(this Node instance, string methodName, params Node[] arguments) => new Invoke(new Member(instance, methodName), arguments);

    #endregion

    #region Arithmetic Operations

    /// <summary>
    /// Creates an addition operation.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to add to this expression.</param>
    /// <returns>An <see cref="Add"/> operator.</returns>
    public static Add Add(this Node left, Node right) => new Add(left, right);

    /// <summary>
    /// Creates a subtraction operation.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to subtract from this expression.</param>
    /// <returns>A <see cref="Subtract"/> operator.</returns>
    public static Subtract Subtract(this Node left, Node right) => new Subtract(left, right);

    /// <summary>
    /// Creates a multiplication operation.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to multiply with this expression.</param>
    /// <returns>A <see cref="Multiply"/> operator.</returns>
    public static Multiply Multiply(this Node left, Node right) => new Multiply(left, right);

    /// <summary>
    /// Creates a division operation.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to divide this expression by.</param>
    /// <returns>A <see cref="Divide"/> operator.</returns>
    public static Divide Divide(this Node left, Node right) => new Divide(left, right);

    /// <summary>
    /// Creates a modulo operation.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The divisor expression.</param>
    /// <returns>A <see cref="Modulo"/> operator.</returns>
    public static Modulo Modulo(this Node left, Node right) => new Modulo(left, right);

    /// <summary>
    /// Creates a unary negation operation.
    /// </summary>
    /// <param name="operand">The operand.</param>
    /// <returns>A <see cref="UnaryMinus"/> operator.</returns>
    public static UnaryMinus Negate(this Node operand) => new UnaryMinus(operand);

    #endregion

    #region Comparison Operations

    /// <summary>
    /// Creates a greater-than comparison.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to compare against.</param>
    /// <returns>A <see cref="GreaterThan"/> operator.</returns>
    public static GreaterThan GreaterThan(this Node left, Node right) => new GreaterThan(left, right);

    /// <summary>
    /// Creates a greater-than-or-equal comparison.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to compare against.</param>
    /// <returns>A <see cref="GreaterThanOrEqual"/> operator.</returns>
    public static GreaterThanOrEqual GreaterThanOrEqual(this Node left, Node right) => new GreaterThanOrEqual(left, right);

    /// <summary>
    /// Creates a less-than comparison.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to compare against.</param>
    /// <returns>A <see cref="LessThan"/> operator.</returns>
    public static LessThan LessThan(this Node left, Node right) => new LessThan(left, right);

    /// <summary>
    /// Creates a less-than-or-equal comparison.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to compare against.</param>
    /// <returns>A <see cref="LessThanOrEqual"/> operator.</returns>
    public static LessThanOrEqual LessThanOrEqual(this Node left, Node right) => new LessThanOrEqual(left, right);

    #endregion

    #region Equality Operations

    /// <summary>
    /// Creates an equality comparison.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to compare against.</param>
    /// <returns>An <see cref="Equal"/> operator.</returns>
    public static Equal Equal(this Node left, Node right) => new Equal(left, right);

    /// <summary>
    /// Creates a not-equal comparison.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to compare against.</param>
    /// <returns>A <see cref="NotEqual"/> operator.</returns>
    public static NotEqual NotEqual(this Node left, Node right) => new NotEqual(left, right);

    #endregion

    #region Boolean Operations

    /// <summary>
    /// Creates a logical AND operation.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to AND with this expression.</param>
    /// <returns>An <see cref="And"/> operator.</returns>
    public static And And(this Node left, Node right) => new And(left, right);

    /// <summary>
    /// Creates a logical OR operation.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The expression to OR with this expression.</param>
    /// <returns>An <see cref="Or"/> operator.</returns>
    public static Or Or(this Node left, Node right) => new Or(left, right);

    /// <summary>
    /// Creates a logical NOT operation.
    /// </summary>
    /// <param name="operand">The operand.</param>
    /// <returns>A <see cref="Not"/> operator.</returns>
    public static Not Not(this Node operand) => new Not(operand);

    #endregion

    #region Conditional and Coalesce Operations

    /// <summary>
    /// Creates a conditional (ternary) expression.
    /// </summary>
    /// <param name="condition">The condition expression.</param>
    /// <param name="ifTrue">The value to return if this condition is true.</param>
    /// <param name="ifFalse">The value to return if this condition is false.</param>
    /// <returns>A <see cref="Conditional"/> operator.</returns>
    public static Conditional Conditional(this Node condition, Node ifTrue, Node ifFalse) => new Conditional(condition, ifTrue, ifFalse);

    /// <summary>
    /// Creates a null-coalescing operation.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="fallback">The fallback value if this value is null.</param>
    /// <returns>A <see cref="Coalesce"/> operator.</returns>
    public static Coalesce Coalesce(this Node left, Node fallback) => new Coalesce(left, fallback);

    #endregion

    #region Type Operations

    /// <summary>
    /// Creates a type cast operation.
    /// </summary>
    /// <param name="operand">The operand.</param>
    /// <param name="targetType">The type to cast to.</param>
    /// <param name="isChecked">Whether to use checked conversion.</param>
    /// <returns>A <see cref="TypeCast"/> operator.</returns>
    public static TypeCast CastTo(this Node operand, Node targetType, bool isChecked = false) => new TypeCast(operand, targetType, isChecked);

    /// <summary>
    /// Creates a type test operation.
    /// </summary>
    /// <param name="operand">The operand.</param>
    /// <param name="targetTypeName">The name of the type to test against.</param>
    /// <returns>A <see cref="TypeIs"/> operator.</returns>
    public static TypeIs Is(this Node operand, Node targetType) => new TypeIs(operand, targetType);

    /// <summary>
    /// Creates a safe cast operation that returns null on failure.
    /// </summary>
    /// <param name="operand">The operand.</param>
    /// <param name="targetTypeName">The name of the type to cast to.</param>
    /// <returns>A <see cref="TypeAs"/> operator.</returns>
    public static TypeAs As(this Node operand, Node targetType) => new TypeAs(operand, targetType);

    #endregion

    #region Assignment

    /// <summary>
    /// Creates an assignment operation.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="value">The value to assign.</param>
    /// <returns>An <see cref="Assignment"/> operator.</returns>
    public static Assignment Assign(this Node destination, Node value) => new Assignment(destination, value);

    /// <summary>
    /// Creates a fresh temporary local and its store assignment. This is the only assignment
    /// construction analysis passes may use: rebuild an existing assignment with <c>with</c>
    /// so init-only flags such as <see cref="Assignment.IsCompound"/> survive.
    /// </summary>
    public static (Variable Temp, Assignment Store) NewTempAssignment(string name, Node value) {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        var temp = new Variable(name);
        return (temp, new Assignment(temp, value));
    }

    #endregion

    #region Lambda and Invocation

    /// <summary>
    /// Invokes this expression as a delegate or lambda with the given arguments.
    /// </summary>
    /// <param name="delegate">The delegate or lambda expression to invoke.</param>
    /// <param name="arguments">The arguments to pass.</param>
    /// <returns>An <see cref="Invoke"/> operator.</returns>
    public static Invoke InvokeWith(this Node @delegate, params Node[] arguments) => new Invoke(@delegate, arguments);

    #endregion

    #region Static Factory Methods

    /// <summary>A <c>null</c> constant.</summary>
    public static readonly Constant Null = new(null);

    /// <summary>A <c>true</c> constant.</summary>
    public static readonly Constant True = new(true);

    /// <summary>A <c>false</c> constant.</summary>
    public static readonly Constant False = new(false);

    /// <summary>Wraps a CLR value into a <see cref="Constant"/> node.</summary>
    public static Constant Wrap(object? value) => new Constant(value);

    #endregion
}