using Poly.DomainModeling.Ontology;

using Add = Poly.DomainModeling.Ontology.Add;
using And = Poly.DomainModeling.Ontology.And;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Modulo = Poly.DomainModeling.Ontology.Modulo;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Negate = Poly.DomainModeling.Ontology.Negate;
using Not = Poly.DomainModeling.Ontology.Not;
using Or = Poly.DomainModeling.Ontology.Or;
using Subtract = Poly.DomainModeling.Ontology.Subtract;
using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Dispatch;

/// <summary>
/// Dispatch base for the <see cref="DomainExpression"/> hierarchy.
/// Subclasses override the methods for core subtypes they handle.
/// Methods are named by the type they handle, not by the pattern.
/// The concern (lower, print, parse) lives in the subclass name.
///
/// <para>Core subtypes route through the closed switch below. Library IR
/// (clocks, durations, date ops) hits <see cref="Library"/> — core does not name
/// those types. Unhandled subtypes hit <see cref="Default"/>.</para>
/// </summary>
public abstract class DomainExpressionDispatch<TResult> {

    /// <summary>
    /// Default result for expression subtypes this concern does not handle.
    /// </summary>
    protected abstract TResult Default();

    // ── Methods named by the core DomainExpression subtype ──

    protected virtual TResult PropertyAccess(PropertyAccess e) => Default();
    protected virtual TResult ParameterAccess(ParameterAccess e) => Default();
    protected virtual TResult ActorReference(ActorReference e) => Default();
    protected virtual TResult ActorHasRole(ActorHasRole e) => Default();
    protected virtual TResult QualifiedPolicyReference(QualifiedPolicyReference e) => Default();
    protected virtual TResult MemberAccess(MemberAccess e) => Default();
    protected virtual TResult Literal(Literal e) => Default();
    protected virtual TResult OwnedAccess(OwnedAccess e) => Default();
    protected virtual TResult Exists(Exists e) => Default();
    protected virtual TResult NotExists(NotExists e) => Default();
    protected virtual TResult Subtract(Subtract e) => Default();
    protected virtual TResult Add(Add e) => Default();
    protected virtual TResult Multiply(Multiply e) => Default();
    protected virtual TResult Divide(Divide e) => Default();
    protected virtual TResult Negate(Negate e) => Default();
    protected virtual TResult Modulo(Modulo e) => Default();
    protected virtual TResult MatchExpr(MatchExpr e) => Default();
    protected virtual TResult FunctionCall(FunctionCall e) => Default();
    protected virtual TResult RelationshipNavigation(RelationshipNavigation e) => Default();
    protected virtual TResult AnyExpr(AnyExpr e) => Default();
    protected virtual TResult AllExpr(AllExpr e) => Default();
    protected virtual TResult NoneExpr(NoneExpr e) => Default();
    protected virtual TResult CountExpr(CountExpr e) => Default();
    protected virtual TResult SumExpr(SumExpr e) => Default();
    protected virtual TResult Comparison(Comparison e) => Default();
    protected virtual TResult And(And e) => Default();
    protected virtual TResult Or(Or e) => Default();
    protected virtual TResult Not(Not e) => Default();

    /// <summary>
    /// Pack-owned expression subtypes. Override to consult session Meaning;
    /// rewrite defaults to <see cref="DomainExpression.MapChildren"/>.
    /// </summary>
    protected virtual TResult Library(DomainExpression expr) => Default();

    /// <summary>
    /// Routes a <see cref="DomainExpression"/> to the appropriate handler method.
    /// Core subtypes use the switch; pack-owned subtypes fall through to
    /// <see cref="Library"/>. New core subtypes cause a compile error here
    /// if not added to the switch.
    /// </summary>
    public TResult Route(DomainExpression expr) {
        // Every rewrite and print of an expression tree recurses through here: a tree deeper than the thread's
        // stack is a typed failure, never an abort (#882).
        ExecutionStack.Ensure();
        return RouteCore(expr);
    }

    private TResult RouteCore(DomainExpression expr) => expr switch {
        PropertyAccess e => PropertyAccess(e),
        ParameterAccess e => ParameterAccess(e),
        ActorReference e => ActorReference(e),
        ActorHasRole e => ActorHasRole(e),
        QualifiedPolicyReference e => QualifiedPolicyReference(e),
        MemberAccess e => MemberAccess(e),
        Literal e => Literal(e),
        OwnedAccess e => OwnedAccess(e),
        Exists e => Exists(e),
        NotExists e => NotExists(e),
        Subtract e => Subtract(e),
        Add e => Add(e),
        Multiply e => Multiply(e),
        Divide e => Divide(e),
        Negate e => Negate(e),
        Modulo e => Modulo(e),
        MatchExpr e => MatchExpr(e),
        FunctionCall e => FunctionCall(e),
        RelationshipNavigation e => RelationshipNavigation(e),
        AnyExpr e => AnyExpr(e),
        AllExpr e => AllExpr(e),
        NoneExpr e => NoneExpr(e),
        CountExpr e => CountExpr(e),
        SumExpr e => SumExpr(e),
        Comparison e => Comparison(e),
        And e => And(e),
        Or e => Or(e),
        Not e => Not(e),
        _ => Library(expr),
    };
}