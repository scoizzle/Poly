using System.Reflection;
using System.Runtime.CompilerServices;

using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Introspection;

/// <summary>
/// The CLR adapter against <see cref="System.Reflection"/>, one sweep per sample type: the type's names and generic
/// arguments, then every field, property, method and constructor the type declares (public or not, static or not) and
/// every member it inherits, each read through the adapter and compared with the reflection member it wraps. The
/// adapter differs in these places, each asserted here as the rule it is: a constructor is named after its type; a
/// parameter with no reflected name is <c>param{position}</c>; an explicit interface indexer (<c>IList.Item</c>) folds
/// into the type's own indexer of the same parameters; and a type that contains a generic parameter
/// (<c>T</c>, <c>IEnumerable&lt;T&gt;</c>) has no full name, so identity is the runtime <see cref="Type"/> itself.
/// An array's synthetic indexer is <see cref="ClrTypeIndexerTests"/>; hierarchy composition (hiding,
/// interface members) is <see cref="ClrTypeInheritanceTests"/>.
/// </summary>
public class ClrReflectionParityTests {
    public static IEnumerable<Type> DeclaredSameTypeOperatorTypes() => [
        typeof(decimal), typeof(TimeSpan), typeof(DateTime), typeof(DateTimeOffset),
    ];

    [Test]
    public async Task Operator_SameTypeDecimalAdd_Resolves() =>
        await AssertOperatorIsDeclared(typeof(decimal), OperatorKind.Add);

    [Test]
    public async Task Operator_SameTypeTimeSpanAdd_Resolves() =>
        await AssertOperatorIsDeclared(typeof(TimeSpan), OperatorKind.Add);

    [Test]
    public async Task Operator_SameTypeDateTimeSubtract_Resolves() =>
        await AssertOperatorIsDeclared(typeof(DateTime), OperatorKind.Subtract);

    [Test]
    public async Task Operator_SameTypeDateTimeOffsetSubtract_Resolves() =>
        await AssertOperatorIsDeclared(typeof(DateTimeOffset), OperatorKind.Subtract);

    [Test]
    [MethodDataSource(nameof(DeclaredSameTypeOperatorTypes))]
    public async Task Operator_EveryDeclaredSameTypeOperator_Resolves(Type type) {
        var definition = ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(type);
        var sameType = definition.Operators
            .Where(op => op.Parameters.All(parameter =>
                TypeDefinitionExtensions.IsSameType(parameter.ParameterTypeDefinition, definition)))
            .ToArray();
        await Assert.That(sameType).IsNotEmpty();
        foreach (var declared in sameType) {
            var unary = OperatorShape.ArityOf(declared.Kind) == 1;
            var resolved = ClrTypeSystem.Shared.Operator(declared.Kind, definition, unary ? null : definition);
            await Assert.That(resolved).IsNotNull()
                .Because($"{type.Name} declares {declared.Kind} on same-type operands");
        }
    }

    private static async Task AssertOperatorIsDeclared(Type type, OperatorKind kind) {
        var definition = ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(type);
        var resolved = ClrTypeSystem.Shared.Operator(kind, definition, definition);
        await Assert.That(resolved).IsNotNull();
        await Assert.That(resolved!.Kind).IsEqualTo(kind);
    }

    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    public static IEnumerable<Type> SampleTypes() => [
        typeof(int), typeof(string), typeof(DateTime), typeof(Console), typeof(int?),
        typeof(List<int>), typeof(List<string>), typeof(List<List<int>>), typeof(Dictionary<string, int>),
        typeof(List<>), typeof(Dictionary<,>), typeof((string, int, double)),
        typeof(IEnumerable<int>), typeof(Action<int>),
        typeof(ConstructorTarget), typeof(FieldHolder), typeof(InitOnlyPropertyHolder), typeof(WriteOnlyPropertyHolder),
        typeof(AbstractBase), typeof(DerivedClass), typeof(SealedClass), typeof(OuterClass.InnerClass), typeof(StaticUtility),
        typeof(TestEnum), typeof(TestStruct), typeof(GenericWithConstraint<string>), typeof(ClassWithPrivateMembers),
        typeof(CustomIndexerClass), typeof(MultiParamIndexerClass), typeof(OptionalParameterHolder),
    ];

    [Test]
    [MethodDataSource(nameof(SampleTypes))]
    public async Task ClrTypeDefinition_AgreesWithReflection(Type type) {
        var definition = ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(type);
        var problems = new List<string>();
        void Check(bool holds, string what) {
            if (!holds)
                problems.Add(what);
        }

        Check(definition.RuntimeType == type, "runtime type");
        Check(definition.Name == type.Name, $"name {definition.Name}");
        Check(definition.Namespace == type.Namespace, $"namespace {definition.Namespace}");
        Check(definition.FullName == (type.FullName ?? type.Name), $"full name {definition.FullName}");
        Check(definition.ToString() == definition.FullName, $"ToString {definition}");

        var arguments = type.IsGenericType ? type.GetGenericArguments() : [];
        var names = type.IsGenericType ? type.GetGenericTypeDefinition().GetGenericArguments() : [];
        var generic = definition.GenericParameters;
        Check(ReferenceEquals(generic, definition.GenericParameters), "generic parameters are not cached");
        Check(generic.Count == arguments.Length, $"generic parameter count {generic.Count}");
        for (var i = 0; i < Math.Min(generic.Count, arguments.Length); i++) {
            Check(generic[i].Name == names[i].Name && generic[i].Position == i
                && SameType(generic[i].ParameterTypeDefinition, arguments[i])
                && !generic[i].IsOptional && generic[i].DefaultValue is null, $"generic parameter {i}");
        }

        var fields = definition.Fields;
        CheckDeclaredSet(fields.Where(f => f.DeclaringTypeDefinition == definition).Select(static f => (MemberInfo)f.FieldInfo),
            type.GetFields(Declared), "fields", problems);
        foreach (var field in fields) {
            var info = field.FieldInfo;
            var readOnly = info.IsInitOnly || info.IsLiteral;
            Check(field.Name == info.Name
                && field.DeclaringTypeDefinition.RuntimeType == info.DeclaringType
                && SameType(field.MemberTypeDefinition, info.FieldType)
                && field.IsStatic == info.IsStatic
                && field.CanRead && field.CanWrite == !readOnly && field.CanInitialize == readOnly, $"field {info.Name}");
            CheckToString(field, problems);
        }

        var properties = definition.Properties.OfType<ClrTypeProperty>().ToArray();
        CheckDeclaredSet(properties.Where(p => p.DeclaringTypeDefinition == definition).Select(static p => (MemberInfo)p.PropertyInfo),
            type.GetProperties(Declared).GroupBy(IndexerSignature).Select(static g => g.First()), "properties", problems);
        foreach (var property in properties) {
            var info = property.PropertyInfo;
            var setter = info.GetSetMethod(nonPublic: true);
            var init = setter?.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)) == true;
            var isStatic = (info.GetGetMethod(nonPublic: true) ?? setter)!.IsStatic;
            Check(property.Name == info.Name
                && property.DeclaringTypeDefinition.RuntimeType == info.DeclaringType
                && SameType(property.MemberTypeDefinition, info.PropertyType)
                && property.IsStatic == isStatic
                && property.CanRead == (info.GetGetMethod(nonPublic: true) is not null)
                && property.CanWrite == (setter is not null && !init) && property.CanInitialize == init, $"property {info.Name}");
            CheckParameters(property.Parameters, info.GetIndexParameters(), $"property {info.Name}", problems);
            CheckToString(property, problems);
        }

        var methods = definition.Methods;
        CheckDeclaredSet(methods.Where(m => m.DeclaringTypeDefinition == definition).Select(static m => (MemberInfo)m.MethodInfo),
            type.GetMethods(Declared).Where(static m => !m.IsSpecialName), "methods", problems);
        foreach (var method in methods) {
            var info = method.MethodInfo;
            Check(method.Name == info.Name
                && method.DeclaringTypeDefinition.RuntimeType == info.DeclaringType
                && SameType(method.MemberTypeDefinition, info.ReturnType)
                && method.IsStatic == info.IsStatic, $"method {info}");
            CheckParameters(method.Parameters, info.GetParameters(), $"method {info}", problems);
        }

        var constructors = definition.Constructors;
        CheckDeclaredSet(constructors.Select(static c => (MemberInfo)c.ConstructorInfo), type.GetConstructors(Declared), "constructors", problems);
        foreach (var constructor in constructors) {
            var info = constructor.ConstructorInfo;
            // Deliberate: a constructor is named after its type (reflection says .ctor or .cctor) and its member type is the type.
            Check(constructor.Name == type.Name
                && constructor.DeclaringTypeDefinition == definition && constructor.MemberTypeDefinition == definition
                && constructor.IsStatic == info.IsStatic, $"constructor {info}");
            CheckParameters(constructor.Parameters, info.GetParameters(), $"constructor {info}", problems);
        }

        await Assert.That(problems).IsEmpty();
    }

    private static void CheckDeclaredSet(IEnumerable<MemberInfo> adapter, IEnumerable<MemberInfo> reflection, string what, List<string> problems) {
        var (left, right) = (adapter.ToHashSet(), reflection.ToHashSet());
        foreach (var missing in right.Except(left))
            problems.Add($"{what}: reflection declares {missing}, the adapter does not");
        foreach (var extra in left.Except(right))
            problems.Add($"{what}: the adapter declares {extra}, reflection does not");
    }

    private static void CheckParameters(IEnumerable<ClrParameter> adapter, ParameterInfo[] reflection, string owner, List<string> problems) {
        var parameters = adapter.ToArray();
        if (parameters.Length != reflection.Length) {
            problems.Add($"{owner}: {parameters.Length} parameters, reflection {reflection.Length}");
            return;
        }
        for (var i = 0; i < parameters.Length; i++) {
            var (parameter, info) = (parameters[i], reflection[i]);
            // Deliberate: a parameter reflection leaves unnamed is named by its position.
            if (parameter.Name != (info.Name ?? $"param{info.Position}") || parameter.Position != info.Position
                || !SameType(parameter.ParameterTypeDefinition, info.ParameterType)
                || parameter.IsOptional != info.IsOptional || !Equals(parameter.DefaultValue, info.DefaultValue))
                problems.Add($"{owner}: parameter {i} ({info.Name})");
        }
    }

    /// <summary>The registry identifies a definition by its runtime <see cref="Type"/>, generic parameters included.</summary>
    private static bool SameType(ITypeDefinition definition, Type expected) =>
        definition.GetRuntimeType() == expected;

    /// <summary>The adapter's key for a declared property: an explicit interface indexer is keyed as <c>Item</c>.</summary>
    private static string IndexerSignature(PropertyInfo property) {
        var name = property.Name.EndsWith(".Item", StringComparison.Ordinal) ? "Item" : property.Name;
        var isStatic = (property.GetGetMethod(nonPublic: true) ?? property.GetSetMethod(nonPublic: true))!.IsStatic;
        return $"{name}|{isStatic}|{string.Join(",", property.GetIndexParameters().Select(static p => p.ParameterType.FullName ?? p.ParameterType.Name))}";
    }

    private static void CheckToString(ClrTypeMember member, List<string> problems) {
        var text = member.ToString()!;
        if (!text.Contains(member.Name, StringComparison.Ordinal)
            || !text.Contains(member.DeclaringTypeDefinition.FullName, StringComparison.Ordinal)
            || !text.Contains(member.MemberTypeDefinition.FullName, StringComparison.Ordinal))
            problems.Add($"ToString of {member.Name}: {text}");
    }

    // ---- the sample types ----

    public sealed class ConstructorTarget {
        static ConstructorTarget() {
        }

        public ConstructorTarget() {
        }

        public ConstructorTarget(string name, int count = 0) {
            Name = name;
            Count = count;
        }

        private ConstructorTarget(Guid id) {
            Identifier = id;
        }

        public string? Name { get; }

        public int Count { get; }

        public Guid Identifier { get; }
    }

    public class FieldHolder {
        public int PublicField = 42;
        public static readonly string StaticField = "static value";
        public string InstanceField = "instance value";
        public const int ConstantField = 7;
    }

    public sealed class InitOnlyPropertyHolder {
        public int Value { get; init; }
    }

    public sealed class WriteOnlyPropertyHolder {
        public int Value { set { } }
    }

    public abstract class AbstractBase {
        public abstract void AbstractMethod();
        public virtual string ConcreteProperty => "test";
    }

    public class DerivedClass : AbstractBase {
        public override void AbstractMethod() { }
    }

    public sealed class SealedClass {
        public void Method() { }
    }

    public class OuterClass {
        public class InnerClass {
            public int Value { get; set; }
        }
    }

    public static class StaticUtility {
        public static int StaticValue { get; set; }
        public static void StaticMethod() { }
    }

    public enum TestEnum {
        Value1 = 0,
        Value2 = 1,
        Value3 = 2
    }

    public struct TestStruct {
        public int IntValue { get; set; }
        public string StringField;
    }

    public class GenericWithConstraint<T> where T : class {
        public T? Value { get; set; }
    }

    public class ClassWithPrivateMembers(int seed) {
        public int PublicField;
        private readonly int _privateField = seed;

        public int Seed => _privateField;
    }

    public class CustomIndexerClass {
        public int this[int index] => index * 10;
    }

    public class MultiParamIndexerClass {
        public int this[int x, int y] => x + y;
    }

    public static class OptionalParameterHolder {
        public static string Pad(int requiredParam, string optionalParam = "default") => optionalParam + requiredParam;
    }
}
