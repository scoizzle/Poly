using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Vm;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Interpretation.Analysis;

public class ConversionCategoryTests {
    private static ConversionMetadata Only(string member, bool isImplicit) {
        var unit = CSharpScript.ReadUnit("public class P { public P() { } " + member + " }");
        var analysis = CSharpInterpreter.Analyze(unit);
        return analysis.GetConversions().Single(c => c.IsImplicit == isImplicit && c.Kind is not ConversionKind.Identity);
    }

    [Test]
    [Arguments("long", "float", "csharp.numeric.lossy", ConversionTraits.Lossy)]
    [Arguments("ulong", "float", "csharp.numeric.lossy", ConversionTraits.Lossy)]
    [Arguments("long", "double", "csharp.numeric.lossy", ConversionTraits.Lossy)]
    [Arguments("ulong", "double", "csharp.numeric.lossy", ConversionTraits.Lossy)]
    [Arguments("int", "float", "csharp.numeric.lossy", ConversionTraits.Lossy)]
    [Arguments("uint", "float", "csharp.numeric.lossy", ConversionTraits.Lossy)]
    [Arguments("System.IntPtr", "double", "csharp.numeric.lossy", ConversionTraits.Lossy)]
    [Arguments("int", "double", "csharp.numeric.widening", ConversionTraits.None)]
    [Arguments("uint", "double", "csharp.numeric.widening", ConversionTraits.None)]
    [Arguments("ushort", "float", "csharp.numeric.widening", ConversionTraits.None)]
    [Arguments("char", "int", "csharp.numeric.widening", ConversionTraits.None)]
    [Arguments("int", "System.IntPtr", "csharp.numeric.widening", ConversionTraits.None)]
    [Arguments("float", "double", "csharp.numeric.widening", ConversionTraits.None)]
    [Arguments("long", "decimal", "csharp.numeric.widening", ConversionTraits.None)]
    [Arguments("long?", "float?", "csharp.nullable.lifted", ConversionTraits.Lossy)]
    [Arguments("int", "long?", "csharp.nullable.lifted", ConversionTraits.None)]
    [Arguments("int", "int?", "csharp.nullable.lift", ConversionTraits.None)]
    [Arguments("int", "object", "csharp.boxing", ConversionTraits.None)]
    [Arguments("string", "object", "csharp.reference", ConversionTraits.None)]
    public async Task ImplicitConversion_HasCSharpCategoryAndTraits(
        string source, string target, string category, ConversionTraits traits) {
        var conversion = Only($"public {target} M({source} x) {{ return x; }}", isImplicit: true);
        await Assert.That(conversion.Category).IsEqualTo(category);
        await Assert.That(conversion.Traits).IsEqualTo(traits);
    }

    [Test]
    [Arguments("long", "int", "csharp.numeric.explicit", ConversionTraits.Lossy)]
    [Arguments("double", "int", "csharp.numeric.explicit", ConversionTraits.Lossy)]
    [Arguments("byte", "char", "csharp.numeric.explicit", ConversionTraits.None)]
    [Arguments("int", "uint", "csharp.numeric.explicit", ConversionTraits.Lossy)]
    [Arguments("double", "decimal", "csharp.numeric.explicit", ConversionTraits.Lossy | ConversionTraits.MayFail)]
    [Arguments("decimal", "int", "csharp.numeric.explicit", ConversionTraits.Lossy | ConversionTraits.MayFail)]
    [Arguments("int?", "int", "csharp.nullable.unwrap", ConversionTraits.MayFail)]
    [Arguments("long?", "int", "csharp.nullable.unwrap", ConversionTraits.MayFail | ConversionTraits.Lossy)]
    [Arguments("object", "int", "csharp.unboxing", ConversionTraits.MayFail)]
    [Arguments("object", "string", "csharp.reference.explicit", ConversionTraits.MayFail)]
    public async Task ExplicitConversion_HasCSharpCategoryAndTraits(
        string source, string target, string category, ConversionTraits traits) {
        var conversion = Only($"public {target} M({source} x) {{ return ({target})x; }}", isImplicit: false);
        await Assert.That(conversion.Category).IsEqualTo(category);
        await Assert.That(conversion.Traits).IsEqualTo(traits);
    }

    [Test]
    [Arguments("E", "int", ConversionTraits.None)]
    [Arguments("E", "long", ConversionTraits.None)]
    [Arguments("E", "byte", ConversionTraits.Lossy)]
    [Arguments("long", "E", ConversionTraits.Lossy)]
    [Arguments("System.DayOfWeek", "int", ConversionTraits.None)]
    [Arguments("System.DayOfWeek", "short", ConversionTraits.Lossy)]
    public async Task EnumConversion_TraitsFollowTheUnderlyingInteger(string source, string target, ConversionTraits traits) {
        var unit = CSharpScript.ReadUnit(
            $"public enum E {{ A = 0, B = 1 }} public class P {{ public P() {{ }} public {target} M({source} x) {{ return ({target})x; }} }}");
        var conversion = CSharpInterpreter.Analyze(unit).GetConversions().Single(static c => c.Kind is ConversionKind.EnumNumeric);
        await Assert.That(conversion.Category).IsEqualTo("csharp.enum");
        await Assert.That(conversion.Traits).IsEqualTo(traits);
    }

    [Test]
    public async Task ConstantThatFitsANarrowerType_IsNotLossy() {
        var conversion = Only("public byte M() { return 5; }", isImplicit: true);
        await Assert.That(conversion.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(conversion.Category).IsEqualTo("csharp.numeric.constant");
        await Assert.That(conversion.Traits).IsEqualTo(ConversionTraits.None);
    }

    // Asks the internal table directly: "no C# pair becomes BuiltIn" is a statement about every pair, and most pairs
    // (void, pointers, spans) have no program that states them.
    [Test]
    public async Task Classify_CSharpPair_IsNeverBuiltIn() {
        Type[] types = [
            typeof(bool), typeof(char), typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(int), typeof(uint),
            typeof(long), typeof(ulong), typeof(nint), typeof(nuint), typeof(float), typeof(double), typeof(decimal),
            typeof(string), typeof(object), typeof(byte[]), typeof(int[]), typeof(DateTime), typeof(DateTimeOffset),
            typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan), typeof(Guid), typeof(DayOfWeek), typeof(ValueType),
            typeof(Enum), typeof(IComparable), typeof(List<int>), typeof(IEnumerable<int>), typeof(Action),
            typeof(Half), typeof(Int128), typeof(System.Numerics.BigInteger), typeof(ReadOnlySpan<char>), typeof(void),
        ];
        var definitions = types
            .Concat(types.Where(static type => type.IsValueType && !type.IsByRefLike && type != typeof(void))
                .Select(static type => typeof(Nullable<>).MakeGenericType(type)))
            .Select(ClrTypeDefinitionRegistry.Shared.GetTypeDefinition).ToArray();
        var builtIn = new List<string>();
        var numeric = 0;
        foreach (var source in definitions) {
            foreach (var target in definitions) {
                foreach (var explicitAllowed in new[] { false, true }) {
                    var verdict = ConversionRules.Classify(CSharpTypeSystem.Shared, source, target, explicitAllowed);
                    if (verdict.Kind is ConversionKind.BuiltIn || verdict.Inner is ConversionKind.BuiltIn)
                        builtIn.Add($"{source.FullName} -> {target.FullName}");
                    numeric += verdict.Kind is ConversionKind.Numeric ? 1 : 0;
                }
            }
        }
        await Assert.That(numeric).IsGreaterThan(100);
        await Assert.That(string.Join("; ", builtIn)).IsEmpty();
    }

    [Test]
    public async Task PlatformConversionBetweenNonNumericTypes_IsBuiltInWithTheLanguagesCategory() {
        var x = new Variable("x");
        var text = new Parameter("text", TypeReference.To<string>());
        var assignment = new TypeCast(text, TypeReference.To<int>());
        var unit = new Block([new Assignment(x, assignment), x], [x]);
        var analysis = Interpreter.Analyze(unit, TextToNumberSystem.Instance);
        var conversion = analysis.GetConversions().Single(c => c.Kind is ConversionKind.BuiltIn);
        await Assert.That(conversion.SourceType.FullName).IsEqualTo("System.String");
        await Assert.That(conversion.TargetType.FullName).IsEqualTo("System.Int32");
        await Assert.That(conversion.Method).IsNull();
        await Assert.That(conversion.Category).IsEqualTo("test.char-to-number");
        await Assert.That(conversion.Traits).IsEqualTo(ConversionTraits.MayFail | ConversionTraits.EnvironmentDependent);
    }

    [Test]
    public async Task BuiltInConversion_TheVmCannotExecute_IsRefused() {
        var root = new TypeCast(new Constant("42"), TypeReference.To<int>());
        await Assert.That(() => Interpreter.Compile(root, TextToNumberSystem.Instance)).Throws<VmCompileRejectedException>();
    }

    /// <summary>A language over the C# definitions that also converts text to a number itself.</summary>
    private sealed class TextToNumberSystem : ITypeSystem, IConversionCategoryRule {
        public static readonly TextToNumberSystem Instance = new();
        private static ITypeSystem Below => CSharpTypeSystem.Shared;

        public ITypeSystem? Target => Below;
        public IReadOnlyList<ITypeSource> Sources => Below.Sources;
        public ITypeDefinition? Resolve(string qualifiedName) => Below.Resolve(qualifiedName);
        public ITypeDefinition? Bind(string word) => Below.Bind(word);
        public string? Spell(ITypeDefinition definition) => Below.Spell(definition);
        public bool IsSame(ITypeDefinition a, ITypeDefinition b) => Below.IsSame(a, b);
        public ITypeDefinition? NullableOf(ITypeDefinition definition) => Below.NullableOf(definition);
        public ITypeDefinition? ElementType(ITypeDefinition definition) => Below.ElementType(definition);
        public bool IsAssignableWithoutConversion(ITypeDefinition destination, ITypeDefinition source) =>
            Below.IsAssignableWithoutConversion(destination, source);
        public ITypeConversion? Conversion(ITypeDefinition source, ITypeDefinition destination) =>
            source.FullName == "System.String" && destination.FullName == "System.Int32"
                ? new TextToNumber(source, destination)
                : Below.Conversion(source, destination);
        public ITypeOperator? Operator(OperatorKind kind, ITypeDefinition left, ITypeDefinition? right) =>
            Below.Operator(kind, left, right);
        public TRule? Rule<TRule>() where TRule : class, ITypeSystemRule => this as TRule ?? Below.Rule<TRule>();

        public (string Category, ConversionTraits Traits) Categorize(ConversionMetadata conversion, ITypeSystem system) =>
            conversion.Kind is ConversionKind.BuiltIn
                ? ("test.char-to-number", ConversionTraits.MayFail | ConversionTraits.EnvironmentDependent)
                : ("test.other", ConversionTraits.None);

        private sealed record TextToNumber(ITypeDefinition SourceTypeDefinition, ITypeDefinition ResultTypeDefinition) : ITypeConversion {
            public ConversionOperatorKind Kind => ConversionOperatorKind.Implicit;
            public ITypeMethod? Method => null;
        }
    }
}
