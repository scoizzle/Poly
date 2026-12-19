using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Runtime.Support;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Vm;
using RoslynDiagnostic = Microsoft.CodeAnalysis.Diagnostic;

namespace Poly.Tests.TestHelpers;

/// <summary>The outcome of one support operation: a value, or the unwrapped exception it threw.</summary>
public sealed record SupportOutcome<T> {
    public T? Value { get; init; }
    public string? ExceptionType { get; init; }
    public string? ParamName { get; init; }
    public string? Message { get; init; }
    public bool Threw => ExceptionType is not null;

    public static SupportOutcome<T> Ok(T value) => new() { Value = value };
    public static SupportOutcome<T> Fail(Exception exception) => new() {
        ExceptionType = exception.GetType().Name,
        ParamName = exception is ArgumentException argument ? argument.ParamName : null,
        Message = exception.Message,
    };
}

/// <summary>One storage port instance on a side.</summary>
public interface ISupportPortSide {
    SupportOutcome<bool> Exists(string entity, string property, string value);
    SupportOutcome<bool> TryReserve(string entity, string property, string value);
    SupportOutcome<bool> Release(string entity, string property, string value);
    SupportOutcome<bool> Record(string entity, string property, string value);
}

/// <summary>One side of the two-sided support harness.</summary>
public interface ISupportSide {
    string Name { get; }
    SupportOutcome<string> Canonical(object?[] parts);
    SupportOutcome<string> Canonical(string entity, string property, string value);
    ISupportPortSide NewPort();
    SupportOutcome<string> EnumMemberName(string typeName, string member);
    SupportOutcome<string> EnumMembers(string typeName);
}

/// <summary>
/// Two-sided harness (slice 16c). Side A prints the support unit with <see cref="CSharpWriter"/>
/// and compiles it against the BCL only with warnings as errors, driving it by reflection.
/// Side B runs the same support nodes on the VM, one <see cref="VmStaticScope"/> per test.
/// </summary>
public static class SupportSides {
    private static readonly Lazy<PrintedSupport> Printed = new(static () => PrintedSupport.Build());

    /// <summary>The support unit's printed C# (the golden source).</summary>
    public static string SupportUnitText() =>
        new CSharpWriter().Write(new CompilationUnitNode([], "Poly.Runtime", RuntimeSupport.Types, null));

    /// <summary>The Roslyn compilation of the printed support unit, BCL-only and warnings as errors.</summary>
    public static IReadOnlyList<RoslynDiagnostic> SupportUnitDiagnostics() => Printed.Value.Diagnostics;

    public static Assembly SupportAssembly => Printed.Value.Assembly;

    public static SupportRun Start() => new(new PrintedSide(), new VmSide());

    private static AstTypeRegistry Declare(params TypeDefinitionNode[] types) {
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        foreach (var type in types)
            analyzer.Analyze(ctx, type);
        return ctx.Declarations();
    }

    private sealed record PrintedSupport(Assembly Assembly, IReadOnlyList<RoslynDiagnostic> Diagnostics) {
        public static PrintedSupport Build() {
            var text = SupportUnitText();
            var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Latest));
            var references = RoslynReferences.Core
                .Concat(new[] {
                    typeof(StringBuilder).Assembly,
                    typeof(Monitor).Assembly,
                    typeof(List<>).Assembly,
                    typeof(HashSet<>).Assembly,
                    typeof(CultureInfo).Assembly,
                    typeof(System.Collections.Generic.ReferenceEqualityComparer).Assembly,
                    typeof(Exception).Assembly,
                }.Select(RoslynReferences.Of))
                .DistinctBy(static reference => reference.Display)
                .ToArray();
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithGeneralDiagnosticOption(ReportDiagnostic.Error)
                .WithNullableContextOptions(NullableContextOptions.Enable);
            var compilation = CSharpCompilation.Create("SupportUnit", [tree], references, options);
            var diagnostics = compilation.GetDiagnostics()
                .Where(static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                .ToArray();
            if (diagnostics.Length > 0)
                return new PrintedSupport(typeof(SupportSides).Assembly, diagnostics);
            using var pe = new MemoryStream();
            var emit = compilation.Emit(pe);
            if (!emit.Success) {
                return new PrintedSupport(typeof(SupportSides).Assembly,
                    [.. emit.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)]);
            }
            pe.Position = 0;
            var assembly = new AssemblyLoadContext("SupportUnit", isCollectible: true).LoadFromStream(pe);
            return new PrintedSupport(assembly, []);
        }
    }

    private static Exception Unwrap(Exception exception) =>
        exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;

    private static SupportOutcome<T> Capture<T>(Func<T> operation) {
        try {
            return SupportOutcome<T>.Ok(operation());
        }
        catch (Exception exception) {
            return SupportOutcome<T>.Fail(Unwrap(exception));
        }
    }

    private sealed class PrintedSide : ISupportSide {
        private readonly Assembly _assembly = SupportAssembly;

        public string Name => "printed";

        private Type Get(string name) => _assembly.GetType("Poly.Runtime." + name)
            ?? throw new InvalidOperationException($"The printed support unit has no Poly.Runtime.{name}.");

        private static object?[] ToReflectionArgs(Type[] parameters, object?[] arguments) {
            var count = parameters.Length;
            var call = new object?[count];
            if (count == 1 && parameters[0].IsArray && parameters[0] != typeof(string)) {
                call[0] = arguments;
                return call;
            }
            for (var i = 0; i < count; i++)
                call[i] = i < arguments.Length ? arguments[i] : null;
            return call;
        }

        public SupportOutcome<string> Canonical(object?[] parts) {
            var methods = Get("KeyCodec").GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(static method => method.Name == "Canonical")
                .ToArray();
            var method = methods.Single(static candidate =>
                candidate.GetParameters() is [{ ParameterType: var type }]
                && type.IsArray);
            return Capture(() => (string)method.Invoke(null, new object?[] { parts })!);
        }

        public SupportOutcome<string> Canonical(string entity, string property, string value) {
            var method = Get("KeyCodec").GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(static candidate =>
                    candidate.Name == "Canonical"
                    && candidate.GetParameters().Length == 3);
            return Capture(() => (string)method.Invoke(null, [entity, property, value])!);
        }

        public ISupportPortSide NewPort() => new PrintedPort(Get("InMemoryStoragePort"));

        private sealed class PrintedPort(Type portType) : ISupportPortSide {
            private readonly object _port = Activator.CreateInstance(portType)!;

            private SupportOutcome<bool> Call(string name, string entity, string property, string value) {
                var method = portType.GetMethod(name, BindingFlags.Public | BindingFlags.Instance)!;
                return Capture(() => {
                    var result = method.Invoke(_port, [entity, property, value]);
                    return result is bool flag ? flag : true;
                });
            }

            public SupportOutcome<bool> Exists(string entity, string property, string value) => Call("Exists", entity, property, value);
            public SupportOutcome<bool> TryReserve(string entity, string property, string value) => Call("TryReserve", entity, property, value);
            public SupportOutcome<bool> Release(string entity, string property, string value) => Call("Release", entity, property, value);
            public SupportOutcome<bool> Record(string entity, string property, string value) => Call("Record", entity, property, value);
        }

        public SupportOutcome<string> EnumMemberName(string typeName, string member) {
            var type = Get(typeName);
            return Capture(() => Enum.Parse(type, member).ToString()!);
        }

        public SupportOutcome<string> EnumMembers(string typeName) {
            var type = Get(typeName);
            return Capture(() => string.Join(",", Enum.GetNames(type)));
        }
    }

    private sealed class VmSide : ISupportSide {
        private readonly AstTypeRegistry _source;
        private readonly VmStaticScope _scope = new();
        private int _nextSlot;

        public VmSide() {
            var fields = Enumerable.Range(0, 4)
                .Select(slot => new FieldDefinitionNode("Port" + slot,
                    new NamedTypeReference("InMemoryStoragePort", "Poly.Runtime"), IsStatic: true))
                .ToArray();
            var stateType = new TypeDefinitionNode("SupportTestState", "Poly.Runtime", Fields: fields);
            _source = Declare([.. RuntimeSupport.Types, stateType]);
        }

        public string Name => "vm";

        public SupportOutcome<T> Eval<T>(Node node) {
            try {
                var analysis = Interpreter.Analyze(node, _source, CSharpTypeSystem.Shared);
                var program = Interpreter.Compile(node, analysis, CompilationMode.Normal, _scope);
                using var execution = CSharpInterpreter.Execute(program);
                return SupportOutcome<T>.Ok(execution.GetValue<T>()!);
            }
            catch (Exception exception) {
                return SupportOutcome<T>.Fail(exception);
            }
        }

        public void Exec(Node node) {
            var outcome = Eval<object?>(node);
            if (outcome.Threw)
                throw new InvalidOperationException($"{outcome.ExceptionType}: {outcome.Message}");
        }

        private static Node CallStatic(string type, string method, params Node[] arguments) =>
            new Invoke(new Member(new NamedTypeReference(type, "Poly.Runtime"), method), arguments);

        private static Node PartsArray(object?[] values) {
            var parts = new Variable("parts");
            var nodes = new List<Node> {
                new Assignment(parts, new NewArray(TypeReference.To(typeof(object)), new Constant(values.Length)))
            };
            for (var i = 0; i < values.Length; i++) {
                nodes.Add(new Assignment(
                    new IndexAccess(parts, new Constant(i)),
                    values[i] is null ? new Constant(null) : new Constant(values[i])));
            }
            nodes.Add(parts);
            return new Block(nodes, [parts]);
        }

        public SupportOutcome<string> Canonical(object?[] parts) =>
            Eval<string>(CallStatic("KeyCodec", "Canonical",
                parts is null ? new Constant(null) : PartsArray(parts)));

        public SupportOutcome<string> Canonical(string entity, string property, string value) =>
            Eval<string>(CallStatic("KeyCodec", "Canonical",
                new Constant(entity), new Constant(property), new Constant(value)));

        private static Node StateField(int slot) =>
            new Member(new NamedTypeReference("SupportTestState", "Poly.Runtime"), "Port" + slot);

        public ISupportPortSide NewPort() {
            var slot = _nextSlot++;
            Exec(new Assignment(StateField(slot), new New(new NamedTypeReference("InMemoryStoragePort", "Poly.Runtime"))));
            return new VmPort(this, slot);
        }

        private sealed class VmPort(VmSide side, int slot) : ISupportPortSide {
            private SupportOutcome<bool> Call(string name, string entity, string property, string value) =>
                side.Eval<bool>(new Invoke(new Member(StateField(slot), name),
                    new Constant(entity), new Constant(property), new Constant(value)));

            public SupportOutcome<bool> Exists(string entity, string property, string value) => Call("Exists", entity, property, value);
            public SupportOutcome<bool> TryReserve(string entity, string property, string value) => Call("TryReserve", entity, property, value);
            public SupportOutcome<bool> Release(string entity, string property, string value) => Call("Release", entity, property, value);
            public SupportOutcome<bool> Record(string entity, string property, string value) => Call("Record", entity, property, value);
        }

        public SupportOutcome<string> EnumMemberName(string typeName, string member) =>
            Eval<string>(new Member(new NamedTypeReference(typeName, "Poly.Runtime"), member));

        public SupportOutcome<string> EnumMembers(string typeName) {
            var type = RuntimeSupport.Type(typeName);
            var names = (type.Fields ?? []).Select(static field => field.Name).ToArray();
            return SupportOutcome<string>.Ok(string.Join(",", names));
        }
    }
}

/// <summary>One test's paired sides (side B gets a fresh <see cref="VmStaticScope"/>).</summary>
public sealed class SupportRun(ISupportSide printed, ISupportSide vm) {
    public ISupportSide A { get; } = printed;
    public ISupportSide B { get; } = vm;
}
