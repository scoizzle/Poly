using Poly.DomainModeling.Dispatch;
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

namespace Poly.Extensions.Dsl;

// DomainDslPrinter partial: expression printing and the expression dispatch printer (G-00b mechanical split).
public sealed partial class DomainDslPrinter {
    private string PrintExpression(DomainExpression expr) {
        return ExpressionPrinter.Run(this, expr);
    }

    /// <summary>
    /// Expression dispatch for printing. Methods are named by the Expression subtype.
    /// The verb (print) comes from the containing DomainDslPrinter.
    /// </summary>
    private sealed class ExpressionPrinter : DomainExpressionDispatch<string> {
        private readonly DomainDslPrinter _printer;

        private ExpressionPrinter(DomainDslPrinter printer) => _printer = printer;

        protected override string Default() =>
            throw new InvalidOperationException(
                $"Cannot print expression type '{CurrentExpr?.GetType().Name}': no registered print binder or pattern.");

        private DomainExpression? CurrentExpr { get; set; }

        public static string Run(DomainDslPrinter printer, DomainExpression expr) {
            var ep = new ExpressionPrinter(printer) { CurrentExpr = expr };
            return ep.Print(expr);
        }

        private string Print(DomainExpression expr) {
            CurrentExpr = expr;
            return _printer.TryPrintBoundExpression(expr) ?? Route(expr);
        }

        private string Operand(DomainExpression operand, OperandPosition position) =>
            ExpressionGrouping.NeedsGroup(operand, position) ? $"({Run(_printer, operand)})" : Run(_printer, operand);

        protected override string PropertyAccess(PropertyAccess p) => p.Name;
        protected override string ParameterAccess(ParameterAccess p) => p.Name;
        protected override string ActorReference(ActorReference a) => "actor";
        protected override string ActorHasRole(ActorHasRole a) =>
            $"actor has role \"{Poly.DomainModeling.Ontology.StructuralExpressionPrinter.EscapeStringLiteral(a.Role)}\"";
        protected override string QualifiedPolicyReference(QualifiedPolicyReference q) =>
            $"{q.EntityName}.{q.PolicyName}";
        protected override string MemberAccess(MemberAccess m) => $"{Run(_printer, m.Target)}.{m.MemberName}";
        protected override string Literal(Literal l) => DomainDslPrinter.PrintLiteral(l);

        protected override string OwnedAccess(OwnedAccess o) =>
            $"{o.OwnedName} {Run(_printer, o.Inner)}";

        /// <summary>
        /// Subject first: <c>Rel Prop</c> and <c>Rel Prop op value</c> for a property body, else <c>Rel where body</c>.
        /// </summary>
        protected override string RelationshipNavigation(RelationshipNavigation r) => r.TargetProperty switch {
            Poly.DomainModeling.Ontology.PropertyAccess p => $"{r.RelationshipName} {p.Name}",
            Poly.DomainModeling.Ontology.Comparison { Left: Poly.DomainModeling.Ontology.PropertyAccess p } c =>
                $"{r.RelationshipName} {p.Name} {DomainDslPrinter.PrintComparisonKind(c.Kind)} {Operand(c.Right, OperandPosition.PathComparisonRight)}",
            _ => $"{r.RelationshipName} where {Operand(r.TargetProperty, OperandPosition.WhereBody)}",
        };

        protected override string Comparison(Comparison c) =>
            $"{Operand(c.Left, OperandPosition.ComparisonLeft)} {DomainDslPrinter.PrintComparisonKind(c.Kind)} {Operand(c.Right, OperandPosition.ComparisonRight)}";

        protected override string And(And a) =>
            $"({Operand(a.Left, OperandPosition.AndLeft)} and {Run(_printer, a.Right)})";

        protected override string Or(Or o) =>
            $"({Run(_printer, o.Left)} or {Run(_printer, o.Right)})";

        protected override string Not(Not n) =>
            $"not {Operand(n.Operand, OperandPosition.NotOperand)}";

        protected override string Add(Add a) =>
            $"({Operand(a.Left, OperandPosition.AdditiveLeft)} + {Operand(a.Right, OperandPosition.ArithmeticOperand)})";

        protected override string Subtract(Subtract s) =>
            $"({Operand(s.Left, OperandPosition.AdditiveLeft)} - {Operand(s.Right, OperandPosition.ArithmeticOperand)})";

        protected override string Multiply(Multiply m) =>
            $"({Operand(m.Left, OperandPosition.ArithmeticOperand)} * {Operand(m.Right, OperandPosition.ArithmeticOperand)})";

        protected override string Divide(Divide d) =>
            $"({Operand(d.Left, OperandPosition.ArithmeticOperand)} / {Operand(d.Right, OperandPosition.ArithmeticOperand)})";

        /// <summary>
        /// <c>-x</c>. The arithmetic and logical operators print their own parentheses (<c>-(1 + 2)</c>), a nested
        /// negation takes a pair (<c>-(-3)</c>), and a primary prints bare: <c>-3</c>, <c>-Balance</c>, <c>-Add(1, 2)</c>.
        /// </summary>
        protected override string Negate(Negate n) =>
            $"-{Operand(n.Operand, OperandPosition.NegateOperand)}";

        protected override string Modulo(Modulo m) =>
            $"({Operand(m.Left, OperandPosition.ArithmeticOperand)} % {Operand(m.Right, OperandPosition.ArithmeticOperand)})";

        protected override string Exists(Exists e) =>
            $"{Run(_printer, e.Target)} exists";

        protected override string NotExists(NotExists n) =>
            $"not {Run(_printer, n.Target)} exists";

        protected override string AnyExpr(AnyExpr a) =>
            $"any {a.RelationshipName} where {Operand(a.Body, OperandPosition.WhereBody)}";

        protected override string AllExpr(AllExpr a) =>
            $"all {a.RelationshipName} where {Operand(a.Body, OperandPosition.WhereBody)}";

        protected override string NoneExpr(NoneExpr n) =>
            $"none {n.RelationshipName} where {Operand(n.Body, OperandPosition.WhereBody)}";

        protected override string CountExpr(CountExpr c) =>
            c.Body is not null
                ? $"count {c.RelationshipName} where {Operand(c.Body, OperandPosition.WhereBody)}"
                : $"count {c.RelationshipName}";

        protected override string MatchExpr(MatchExpr m) =>
            "match { "
            + string.Join(", ", m.Arms.Select(a => $"{Run(_printer, a.Condition)} -> {Run(_printer, a.Value)}")
                .Append($"else -> {Run(_printer, m.Else)}"))
            + " }";
        protected override string FunctionCall(FunctionCall f) =>
            $"{f.Name}({string.Join(", ", f.Arguments.Select(a => Run(_printer, a)))})";

        protected override string SumExpr(SumExpr s) =>
            $"sum {s.RelationshipName} {s.PropertyName}";
    }
}
