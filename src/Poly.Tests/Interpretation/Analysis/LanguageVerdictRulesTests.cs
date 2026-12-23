using Poly.Extensions.CSharp;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Tests.Interpretation.Analysis;

public class LanguageVerdictRulesTests {
    [Test]
    public async Task CSharpTypeSystem_SuppliesCompoundAssignmentVerdict() {
        var rule = CSharpTypeSystem.Shared.Rule<ICompoundAssignmentRules>();
        await Assert.That(rule).IsNotNull();
        await Assert.That(rule!.IsCompoundAssignable(OperatorKind.Add)).IsTrue();
        await Assert.That(rule.IsCompoundAssignable(OperatorKind.ShiftLeft)).IsTrue();
        await Assert.That(rule.IsCompoundAssignable(OperatorKind.ShiftRight)).IsFalse();
    }

    [Test]
    public async Task CustomTypeSystem_CanSupplyItsOwnNullLiteralForm() {
        var rule = new CustomNullRule();
        var system = new CustomTypeSystem(rule);
        await Assert.That(system.Rule<INullLiteralConversionRules>()).IsSameReferenceAs(rule);
        await Assert.That(system.Rule<INullLiteralConversionRules>()!.IsNullLiteral(new CustomType())).IsTrue();
    }

    sealed class CustomNullRule : INullLiteralConversionRules {
        public ConversionKind? NullLiteralConversion(ITypeDefinition target) => null;
        public bool IsNullLiteral(ITypeDefinition definition) => definition is CustomType;
    }

    sealed class CustomType : ITypeDefinition {
        public ITypeSystem System => throw new NotSupportedException();
        public string Name => "custom-null";
        public string? Namespace => null;
        public ITypeDefinition? BaseType => null;
        public IEnumerable<ITypeDefinition> Interfaces => [];
        public IEnumerable<IParameter> GenericParameters => [];
        public IEnumerable<ITypeMember> Members => [];
        public IEnumerable<ITypeOperator> Operators => [];
        public IEnumerable<ITypeConversion> Conversions => [];
    }

    sealed class CustomTypeSystem(INullLiteralConversionRules rule) : ITypeSystem {
        public ITypeSystem? Target => null;
        public IReadOnlyList<ITypeSource> Sources => [];
        public ITypeDefinition? Resolve(string qualifiedName) => null;
        public ITypeDefinition? Bind(string word) => null;
        public string? Spell(ITypeDefinition definition) => null;
        public bool IsSame(ITypeDefinition a, ITypeDefinition b) => ReferenceEquals(a, b);
        public ITypeDefinition? NullableOf(ITypeDefinition definition) => null;
        public ITypeDefinition? ElementType(ITypeDefinition definition) => null;
        public bool IsAssignableWithoutConversion(ITypeDefinition destination, ITypeDefinition source) => false;
        public ITypeConversion? Conversion(ITypeDefinition source, ITypeDefinition destination) => null;
        public ITypeOperator? Operator(OperatorKind kind, ITypeDefinition left, ITypeDefinition? right) => null;
        public TRule? Rule<TRule>() where TRule : class, ITypeSystemRule => rule as TRule;
    }
}
