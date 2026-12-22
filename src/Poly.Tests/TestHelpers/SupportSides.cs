using System.Collections;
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
using Poly.Introspection;

using RoslynDiagnostic = Microsoft.CodeAnalysis.Diagnostic;

namespace Poly.Tests.TestHelpers;

/// <summary>The outcome of one support operation: a value, or the exception it threw.</summary>
public sealed record SupportOutcome<T> {
    public T? Value { get; init; }
    public Exception? Exception { get; init; }
    public string? ExceptionType { get; init; }
    public string? ParamName { get; init; }
    public string? Message { get; init; }
    public bool Threw => ExceptionType is not null;

    public static SupportOutcome<T> Ok(T value) => new() { Value = value };
    public static SupportOutcome<T> Fail(Exception exception) => new() {
        Exception = exception,
        ExceptionType = exception.GetType().Name,
        ParamName = exception is ArgumentException argument ? argument.ParamName : null,
        Message = exception.Message,
    };
}

/// <summary>A support failure on one side.</summary>
public interface ISupportFailure {
    SupportOutcome<string> Kind { get; }
    SupportOutcome<string> Message { get; }
    SupportOutcome<string?> ElementPath { get; }
    SupportOutcome<string?> Guard { get; }
    SupportOutcome<ISupportFailure> At(string? segment);
    SupportOutcome<string> Render();
    SupportOutcome<string> Text { get; }
    SupportOutcome<bool> EqualsTo(ISupportFailure other);
    SupportOutcome<bool> OperatorEquals(ISupportFailure other);
    SupportOutcome<bool> OperatorNotEquals(ISupportFailure other);
    SupportOutcome<int> Hash { get; }
}

/// <summary>A support result on one side (void, or a closed DomainResult&lt;T&gt;).</summary>
public interface ISupportResult {
    SupportOutcome<bool> IsSuccess { get; }
    SupportOutcome<bool> IsSuccessViaInterface { get; }
    SupportOutcome<bool> IsDomainResult { get; }
    SupportOutcome<bool> HasError { get; }
    SupportOutcome<string?> ErrorMessage { get; }
    SupportOutcome<ISupportFailure?> Error { get; }
    SupportOutcome<string> Text { get; }
    SupportOutcome<string> ValueString { get; }
    SupportOutcome<int> ValueInt { get; }
    SupportOutcome<bool> ValueBool { get; }
    SupportOutcome<bool> EqualsTo(ISupportResult other);
    SupportOutcome<bool> OperatorEquals(ISupportResult other);
    SupportOutcome<bool> OperatorNotEquals(ISupportResult other);
    SupportOutcome<int> Hash { get; }
    SupportOutcome<TryGetStringResult> TryGetValueString();
    SupportOutcome<TryGetIntResult> TryGetValueInt();
    SupportOutcome<TryGetBoolResult> TryGetValueBool();
}

public sealed record TryGetStringResult(bool Ok, string? Value);
public sealed record TryGetIntResult(bool Ok, int Value);
public sealed record TryGetBoolResult(bool Ok, bool Value);

/// <summary>One storage port instance on a side.</summary>
public interface ISupportPortSide {
    SupportOutcome<bool> Exists(string entity, string property, string value);
    SupportOutcome<bool> TryReserve(string entity, string property, string value);
    SupportOutcome<bool> Release(string entity, string property, string value);
    SupportOutcome<bool> Record(string entity, string property, string value);
    SupportOutcome<int> TryReserveMany(string entity, string property, IReadOnlyList<string> values);
}

/// <summary>An IActionScoped test entity on a side.</summary>
public interface IScopedHandle {
    SupportOutcome<string> Name { get; }
    SupportOutcome<string> Value { get; }
    SupportOutcome<bool> SetValue(string value);
    SupportOutcome<int> SnapshotCount { get; }
    SupportOutcome<int> RestoreCount { get; }
    SupportOutcome<bool> SetThrowOnRestore(bool value);
}

/// <summary>An ActionScopeToken on a side.</summary>
public interface ITokenHandle {
    SupportOutcome<bool> IsRoot { get; }
    SupportOutcome<bool> Commit();
    SupportOutcome<bool> Rollback();
}

/// <summary>One side of the two-sided support harness.</summary>
public interface ISupportSide {
    string Name { get; }
    SupportOutcome<string> Canonical(object?[] parts);
    SupportOutcome<string> Canonical(string entity, string property, string value);
    ISupportPortSide NewPort();
    SupportOutcome<string> EnumMemberName(string typeName, string member);
    SupportOutcome<string> EnumMembers(string typeName);

    SupportOutcome<ISupportFailure> Failure(string factory, string? message, string? elementPath = null, string? guard = null);
    SupportOutcome<ISupportResult> ResultVoid(string factory, string? message = null, ISupportFailure? failure = null);
    SupportOutcome<ISupportResult> ResultString(string factory, string? value = null, string? message = null, ISupportFailure? failure = null);
    SupportOutcome<ISupportResult> ResultInt(string factory, int value = 0, string? message = null, ISupportFailure? failure = null);
    SupportOutcome<ISupportResult> ResultBool(string factory, bool value = false, string? message = null, ISupportFailure? failure = null);

    SupportOutcome<IScopedHandle> NewScoped(string name, string value = "a", bool throwOnRestore = false);
    SupportOutcome<ITokenHandle> Begin();
    SupportOutcome<bool> Touch(IScopedHandle handle);
    SupportOutcome<bool> TouchObject();
    SupportOutcome<bool> TouchNull();
    SupportOutcome<bool> Create(IScopedHandle? handle, string? entity);
    SupportOutcome<bool> HasOpenScope();
    SupportOutcome<int> CreatedCount();
    SupportOutcome<string> CreatedEntityAt(int index);
    SupportOutcome<string> CreatedInstanceNameAt(int index);
    SupportOutcome<bool> ResetLogs();
    SupportOutcome<string> SnapshotLog();
    SupportOutcome<string> RestoreLog();
}

/// <summary>
/// Two-sided harness (slice 16c). Side A prints the support unit with <see cref="CSharpWriter"/>
/// and compiles it against the BCL only with warnings as errors, driving it by reflection.
/// Side B runs the same support nodes on the VM, one <see cref="VmStaticScope"/> per test.
/// </summary>
public static class SupportSides {
    private static readonly Lazy<CompiledUnit> SupportOnly = new(static () =>
        Compile("SupportUnit", SupportUnitText()));
    private static readonly Lazy<CompiledUnit> Harness = new(static () =>
        Compile("SupportHarness", HarnessUnitText()));

    /// <summary>The support unit's printed C# (the golden source).</summary>
    public static string SupportUnitText() =>
        new CSharpWriter().Write(new CompilationUnitNode(["System.Diagnostics.CodeAnalysis"], "Poly.Runtime", RuntimeSupport.Types, null));

    public static string HarnessUnitText() =>
        new CSharpWriter().Write(new CompilationUnitNode(["System.Diagnostics.CodeAnalysis"], "Poly.Runtime",
            [.. RuntimeSupport.Types, ScopedEntityType()], null));

    /// <summary>The Roslyn diagnostics of the support unit, BCL-only and warnings as errors.</summary>
    public static IReadOnlyList<RoslynDiagnostic> SupportUnitDiagnostics() => SupportOnly.Value.Diagnostics;

    public static Assembly SupportAssembly => Harness.Value.Assembly;

    public static SupportRun Start() {
        var printed = new PrintedSide();
        printed.ResetLogsCore();
        return new(printed, new VmSide());
    }

    private sealed record CompiledUnit(Assembly Assembly, IReadOnlyList<RoslynDiagnostic> Diagnostics) {
    }

    private static CompiledUnit Compile(string name, string text) {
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
        var compilation = CSharpCompilation.Create(name, [tree], references, options);
        var diagnostics = compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToArray();
        if (diagnostics.Length > 0)
            return new CompiledUnit(typeof(SupportSides).Assembly, diagnostics);
        using var pe = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emit = compilation.Emit(pe);
        if (!emit.Success) {
            return new CompiledUnit(typeof(SupportSides).Assembly,
                [.. emit.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)]);
        }
        pe.Position = 0;
        var assembly = new AssemblyLoadContext(name, isCollectible: true).LoadFromStream(pe);
        return new CompiledUnit(assembly, []);
    }

    private static AstTypeRegistry Declare(params TypeDefinitionNode[] types) {
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        foreach (var type in types)
            analyzer.Analyze(ctx, type);
        return ctx.Declarations();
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

    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private static string Ns => RuntimeSupport.Type("ActionScope").Namespace!;

    private static NamedTypeReference T(string name, params Node[] args) =>
        new(name, Ns, args.Length == 0 ? null : args);

    private static Node N(string name, params Node[] args) => T(name, args);

    private static Node TypeRef(string name) => new TypeReference(Ns + "." + name);

    private static Node StrType => TypeReference.To(typeof(string));
    private static Node ObjType => TypeReference.To(typeof(object));
    private static Node BoolType => TypeReference.To(typeof(bool));
    private static Node IntType => TypeReference.To(typeof(int));
    private static Node Null => new Constant(null);
    private static Node True => new Constant(true);

    private static Node StateMember(string name) => new Member(TypeRef("SupportTestState"), name);
    private static Node TypeMemberOf(string type, string name) => new Member(TypeRef(type), name);

    private static MethodDefinitionNode Method(string name, Node returnType, IReadOnlyList<Parameter>? parameters, Node? body,
        bool isStatic = false, AccessModifier access = AccessModifier.Public) =>
        new(name, returnType, parameters, body, isStatic, AccessModifier: access);

    private static Parameter P(string name, Node? type = null, Node? defaultValue = null) => new(name, type, defaultValue);

    private static Node Call(Node receiver, string name, params Node[] args) => new Invoke(new Member(receiver, name), args);

    private static Node Set(Node destination, Node value) => new Assignment(destination, value);

    private static Node B(params Node[] nodes) => new Block(nodes);

    private static Node CtorCall(string type, params Node[] args) => new New(T(type), args);

    private static Node Prop(Node receiver, string name) => new Member(receiver, name);

    private static Node Eq(Node left, Node right) => new Equal(left, right);

    private static SupportOutcome<bool> Outcome(bool value) => SupportOutcome<bool>.Ok(value);
    private static SupportOutcome<bool> VmOk() => SupportOutcome<bool>.Ok(true);

    /// <summary>The test double implementing Poly.Runtime.IActionScoped for side A and side B.</summary>
    internal static TypeDefinitionNode ScopedEntityType() {
        var name = P("name", StrType);
        var state = P("state", ObjType);
        var ctor = new ConstructorDefinitionNode([name], B(
            Set(Prop(new ThisReference(), "Name"), name),
            Set(Prop(new ThisReference(), "Value"), new Constant("a")),
            Set(Prop(new ThisReference(), "SnapshotCount"), new Constant(0)),
            Set(Prop(new ThisReference(), "RestoreCount"), new Constant(0)),
            Set(Prop(new ThisReference(), "ThrowOnRestore"), new Constant(false))));
        var snapshot = Method("__Snapshot", ObjType, [], B(
            Set(Prop(new ThisReference(), "SnapshotCount"),
                new Add(Prop(new ThisReference(), "SnapshotCount"), new Constant(1))),
            Set(TypeMemberOf("SupportScopedEntity", "SnapshotLog"),
                new Add(
                    new Add(TypeMemberOf("SupportScopedEntity", "SnapshotLog"), Prop(new ThisReference(), "Name")),
                    new Constant(","))),
            new Return(Prop(new ThisReference(), "Value"))));
        var restore = Method("__Restore", new TypeReference("void"), [state], B(
            Set(Prop(new ThisReference(), "RestoreCount"),
                new Add(Prop(new ThisReference(), "RestoreCount"), new Constant(1))),
            Set(TypeMemberOf("SupportScopedEntity", "RestoreLog"),
                new Add(
                    new Add(TypeMemberOf("SupportScopedEntity", "RestoreLog"), Prop(new ThisReference(), "Name")),
                    new Constant(","))),
            new IfStatement(Prop(new ThisReference(), "ThrowOnRestore"),
                new ThrowStatement(new New(TypeReference.To(typeof(InvalidOperationException)),
                    new Add(new Constant("restore failed: "), Prop(new ThisReference(), "Name"))))),
            Set(Prop(new ThisReference(), "Value"),
                new TypeCast(state, StrType))));
        return new TypeDefinitionNode(
            "SupportScopedEntity",
            Ns,
            Constructors: [ctor],
            Fields: [
                new FieldDefinitionNode("Name", StrType),
                new FieldDefinitionNode("Value", StrType),
                new FieldDefinitionNode("SnapshotCount", IntType),
                new FieldDefinitionNode("RestoreCount", IntType),
                new FieldDefinitionNode("ThrowOnRestore", BoolType),
                new FieldDefinitionNode("SnapshotLog", StrType, new Constant(""), IsStatic: true),
                new FieldDefinitionNode("RestoreLog", StrType, new Constant(""), IsStatic: true),
            ],
            Interfaces: [N("IActionScoped")],
            Methods: [snapshot, restore]);
    }

    private sealed class PrintedSide : ISupportSide {
        private readonly Assembly _assembly = SupportAssembly;

        public string Name => "printed";

        private Type Get(string name) => _assembly.GetType("Poly.Runtime." + name)
            ?? throw new InvalidOperationException($"The printed support unit has no Poly.Runtime.{name}.");

        private object? StaticField(string type, string field) =>
            Get(type).GetField(field, AnyStatic)!.GetValue(null);

        private void SetStaticField(string type, string field, object? value) =>
            Get(type).GetField(field, AnyStatic)!.SetValue(null, value);

        private object ScopedField(IScopedHandle handle, string field) =>
            ((PrintedScoped)handle).Instance.GetType().GetField(field, AnyInstance)!.GetValue(((PrintedScoped)handle).Instance)!;

        private void SetScopedField(IScopedHandle handle, string field, object? value) =>
            ((PrintedScoped)handle).Instance.GetType().GetField(field, AnyInstance)!.SetValue(((PrintedScoped)handle).Instance, value);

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
            var method = Get("KeyCodec").GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(static candidate =>
                    candidate.Name == "Canonical" && candidate.GetParameters() is [{ ParameterType: var type }] && type.IsArray);
            return Capture(() => (string)method.Invoke(null, new object?[] { parts })!);
        }

        public SupportOutcome<string> Canonical(string entity, string property, string value) {
            var method = Get("KeyCodec").GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(static candidate => candidate.Name == "Canonical" && candidate.GetParameters().Length == 3);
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

            public SupportOutcome<int> TryReserveMany(string entity, string property, IReadOnlyList<string> values) =>
                Capture(() => {
                    var method = portType.GetMethod("TryReserve", BindingFlags.Public | BindingFlags.Instance)!;
                    var wins = 0;
                    foreach (var value in values)
                        if (method.Invoke(_port, [entity, property, value]) is true)
                            wins++;
                    return wins;
                });
        }

        public SupportOutcome<string> EnumMemberName(string typeName, string member) {
            var type = Get(typeName);
            return Capture(() => Enum.Parse(type, member).ToString()!);
        }

        public SupportOutcome<string> EnumMembers(string typeName) {
            var type = Get(typeName);
            return Capture(() => string.Join(",", Enum.GetNames(type)));
        }

        public SupportOutcome<ISupportFailure> Failure(string factory, string? message, string? elementPath = null, string? guard = null) {
            var method = Get("DomainFailure").GetMethods(AnyStatic)
                .Single(candidate => candidate.Name == factory && candidate.GetParameters().Length == 3);
            var args = new object?[] {
                message,
                elementPath is null ? Type.Missing : elementPath,
                guard is null ? Type.Missing : guard,
            };
            return Capture(() => (ISupportFailure)new PrintedFailure(method.Invoke(null, args)!));
        }

        public SupportOutcome<ISupportResult> ResultVoid(string factory, string? message = null, ISupportFailure? failure = null) =>
            MakeResult(Get("DomainResult"), "void", factory, null, message, failure);

        public SupportOutcome<ISupportResult> ResultString(string factory, string? value = null, string? message = null, ISupportFailure? failure = null) =>
            MakeResult(Get("DomainResult`1").MakeGenericType(typeof(string)), "string", factory, value, message, failure);

        public SupportOutcome<ISupportResult> ResultInt(string factory, int value = 0, string? message = null, ISupportFailure? failure = null) =>
            MakeResult(Get("DomainResult`1").MakeGenericType(typeof(int)), "int", factory, value, message, failure);

        public SupportOutcome<ISupportResult> ResultBool(string factory, bool value = false, string? message = null, ISupportFailure? failure = null) =>
            MakeResult(Get("DomainResult`1").MakeGenericType(typeof(bool)), "bool", factory, value, message, failure);

        private SupportOutcome<ISupportResult> MakeResult(Type resultType, string kind, string factory,
            object? value, string? message, ISupportFailure? failure) {
            return Capture(() => {
                var methods = resultType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Where(candidate => candidate.Name is "Success" or "Failure")
                    .ToArray();
                object? result;
                switch (factory) {
                    case "Success": {
                        var method = kind == "void"
                            ? methods.Single(candidate => candidate.Name == "Success")
                            : methods.Single(candidate => candidate.Name == "Success");
                        result = method.Invoke(null, kind == "void" ? null : [value]);
                        break;
                    }
                    case "FailureError": {
                        var method = methods.Single(candidate => candidate.Name == "Failure"
                            && candidate.GetParameters()[0].ParameterType.Name == "DomainFailure");
                        result = method.Invoke(null, [failure is PrintedFailure printed ? printed.Object : null]);
                        break;
                    }
                    case "FailureNullError": {
                        var method = methods.Single(candidate => candidate.Name == "Failure"
                            && candidate.GetParameters()[0].ParameterType.Name == "DomainFailure");
                        result = method.Invoke(null, [null]);
                        break;
                    }
                    case "FailureString": {
                        var method = methods.Single(candidate => candidate.Name == "Failure"
                            && candidate.GetParameters()[0].ParameterType == typeof(string));
                        result = method.Invoke(null, [message]);
                        break;
                    }
                    case "FailureNullString": {
                        var method = methods.Single(candidate => candidate.Name == "Failure"
                            && candidate.GetParameters()[0].ParameterType == typeof(string));
                        result = method.Invoke(null, [null]);
                        break;
                    }
                    default:
                        throw new ArgumentException($"Unknown result factory '{factory}'.", nameof(factory));
                }
                return (ISupportResult)new PrintedResult(result!, kind, resultType);
            });
        }

        public SupportOutcome<IScopedHandle> NewScoped(string name, string value = "a", bool throwOnRestore = false) {
            return Capture(() => {
                var entityType = Get("SupportScopedEntity");
                var instance = Activator.CreateInstance(entityType, [name])!;
                entityType.GetField("Value", AnyInstance)!.SetValue(instance, value);
                entityType.GetField("ThrowOnRestore", AnyInstance)!.SetValue(instance, throwOnRestore);
                return (IScopedHandle)new PrintedScoped(instance);
            });
        }

        public SupportOutcome<ITokenHandle> Begin() {
            var method = Get("ActionScope").GetMethods(AnyStatic)
                .Single(candidate => candidate.Name == "Begin" && candidate.GetParameters().Length == 0);
            return Capture(() => (ITokenHandle)new PrintedToken(method.Invoke(null, null)!));
        }

        private void CallAction(string method, params object?[] args) {
            Get("ActionScope").GetMethods(AnyStatic)
                .Single(candidate => candidate.Name == method && candidate.GetParameters().Length == args.Length)
                .Invoke(null, args);
        }

        public SupportOutcome<bool> Touch(IScopedHandle handle) =>
            Capture(() => { CallAction("Touch", ((PrintedScoped)handle).Instance); return true; });

        public SupportOutcome<bool> TouchObject() =>
            Capture(() => { CallAction("Touch", new object()); return true; });

        public SupportOutcome<bool> TouchNull() =>
            Capture(() => { CallAction("Touch", [null]); return true; });

        public SupportOutcome<bool> Create(IScopedHandle? handle, string? entity) =>
            Capture(() => {
                CallAction("Create", handle is PrintedScoped scoped ? scoped.Instance : null, entity);
                return true;
            });

        public SupportOutcome<bool> HasOpenScope() =>
            Capture(() => (bool)Get("ActionScope").GetProperty("HasOpenScope", AnyStatic)!.GetValue(null)!);

        public SupportOutcome<int> CreatedCount() =>
            Capture(() => {
                var list = (IList)Get("ActionScope").GetProperty("CreatedInstances", AnyStatic)!.GetValue(null)!;
                return list.Count;
            });

        public SupportOutcome<string> CreatedEntityAt(int index) =>
            Capture(() => {
                var list = (IList)Get("ActionScope").GetProperty("CreatedInstances", AnyStatic)!.GetValue(null)!;
                return (string)list[index]!.GetType().GetProperty("Entity")!.GetValue(list[index])!;
            });

        public SupportOutcome<string> CreatedInstanceNameAt(int index) =>
            Capture(() => {
                var list = (IList)Get("ActionScope").GetProperty("CreatedInstances", AnyStatic)!.GetValue(null)!;
                var instance = list[index]!.GetType().GetProperty("Instance")!.GetValue(list[index])!;
                return (string)instance.GetType().GetField("Name", AnyInstance)!.GetValue(instance)!;
            });

        public SupportOutcome<bool> ResetLogs() {
            ResetLogsCore();
            return Outcome(true);
        }

        internal void ResetLogsCore() {
            SetStaticField("SupportScopedEntity", "SnapshotLog", "");
            SetStaticField("SupportScopedEntity", "RestoreLog", "");
        }

        public SupportOutcome<string> SnapshotLog() =>
            Capture(() => (string)StaticField("SupportScopedEntity", "SnapshotLog")!);

        public SupportOutcome<string> RestoreLog() =>
            Capture(() => (string)StaticField("SupportScopedEntity", "RestoreLog")!);

        private sealed class PrintedToken(object token) : ITokenHandle {
            public SupportOutcome<bool> IsRoot =>
                Capture(() => (bool)token.GetType().GetProperty("IsRoot")!.GetValue(token)!);

            private SupportOutcome<bool> Call(string method) =>
                Capture(() => {
                    var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    var actionType = token.GetType().Assembly.GetType("Poly.Runtime.ActionScope")!;
                    actionType.GetMethods(flags)
                        .Single(candidate => candidate.Name == method && candidate.GetParameters().Length == 1)
                        .Invoke(null, [token]);
                    return true;
                });

            public SupportOutcome<bool> Commit() => Call("Commit");
            public SupportOutcome<bool> Rollback() => Call("Rollback");
        }

        private sealed class PrintedScoped(object instance) : IScopedHandle {
            public object Instance { get; } = instance;

            private SupportOutcome<T> Read<T>(string field) =>
                Capture(() => (T)Instance.GetType().GetField(field, AnyInstance)!.GetValue(Instance)!);

            private SupportOutcome<bool> Write(string field, object? value) =>
                Capture(() => {
                    Instance.GetType().GetField(field, AnyInstance)!.SetValue(Instance, value);
                    return true;
                });

            public SupportOutcome<string> Name => Read<string>("Name");
            public SupportOutcome<string> Value => Read<string>("Value");
            public SupportOutcome<bool> SetValue(string value) => Write("Value", value);
            public SupportOutcome<int> SnapshotCount => Read<int>("SnapshotCount");
            public SupportOutcome<int> RestoreCount => Read<int>("RestoreCount");
            public SupportOutcome<bool> SetThrowOnRestore(bool value) => Write("ThrowOnRestore", value);
        }

        private sealed class PrintedFailure : ISupportFailure {
            private readonly object _instance;

            public PrintedFailure(object instance) {
                _instance = instance;
                Object = instance;
            }

            public object Object { get; }

            private SupportOutcome<string> TextOf(object target) => Capture(() => target.ToString() ?? "");

            public SupportOutcome<string> Kind =>
                Capture(() => _instance.GetType().GetProperty("Kind")!.GetValue(_instance)!.ToString()!);
            public SupportOutcome<string> Message =>
                Capture(() => (string)_instance.GetType().GetProperty("Message")!.GetValue(_instance)!);
            public SupportOutcome<string?> ElementPath =>
                Capture(() => (string?)_instance.GetType().GetProperty("ElementPath")!.GetValue(_instance));
            public SupportOutcome<string?> Guard =>
                Capture(() => (string?)_instance.GetType().GetProperty("Guard")!.GetValue(_instance));

            public SupportOutcome<ISupportFailure> At(string? segment) =>
                Capture(() => {
                    var result = _instance.GetType().GetMethod("At", AnyInstance)!
                        .Invoke(_instance, [segment]);
                    return (ISupportFailure)new PrintedFailure(result!);
                });

            public SupportOutcome<string> Render() =>
                Capture(() => (string)_instance.GetType().GetMethod("Render", AnyInstance)!.Invoke(_instance, null)!);

            public SupportOutcome<string> Text => TextOf(_instance);

            public SupportOutcome<bool> EqualsTo(ISupportFailure other) =>
                Capture(() => object.Equals(_instance, ((PrintedFailure)other).Object));

            public SupportOutcome<bool> OperatorEquals(ISupportFailure other) =>
                Capture(() => (bool)_instance.GetType().GetMethod("op_Equality", AnyStatic)!
                    .Invoke(null, [_instance, ((PrintedFailure)other).Object])!);

            public SupportOutcome<bool> OperatorNotEquals(ISupportFailure other) =>
                Capture(() => (bool)_instance.GetType().GetMethod("op_Inequality", AnyStatic)!
                    .Invoke(null, [_instance, ((PrintedFailure)other).Object])!);

            public SupportOutcome<int> Hash =>
                Capture(() => _instance.GetHashCode());
        }

        private sealed class PrintedResult : ISupportResult {
            private readonly object _instance;
            private readonly Type _resultType;

            public PrintedResult(object instance, string kind, Type resultType) {
                _instance = instance;
                _resultType = resultType;
                Kind = kind;
                Object = instance;
            }

            public object Object { get; }
            public string Kind { get; }

            private SupportOutcome<T> Get<T>(string property) =>
                Capture(() => {
                    try {
                        return (T)_instance.GetType().GetProperty(property, AnyInstance)!.GetValue(_instance)!;
                    }
                    catch (TargetInvocationException exception) {
                        throw exception.InnerException!;
                    }
                });

            public SupportOutcome<bool> IsSuccess => Get<bool>("IsSuccess");

            public SupportOutcome<bool> IsSuccessViaInterface =>
                Capture(() => {
                    try {
                        var interfaceType = _instance.GetType().Assembly.GetType("Poly.Runtime.IDomainResult")!;
                        return (bool)interfaceType.GetProperty("IsSuccess")!.GetValue(_instance)!;
                    }
                    catch (TargetInvocationException exception) {
                        throw exception.InnerException!;
                    }
                });

            public SupportOutcome<bool> IsDomainResult =>
                Capture(() => _instance.GetType().Assembly.GetType("Poly.Runtime.IDomainResult")!.IsInstanceOfType(_instance));

            public SupportOutcome<bool> HasError =>
                Capture(() => _instance.GetType().GetProperty("Error", AnyInstance)!.GetValue(_instance) is not null);

            public SupportOutcome<string?> ErrorMessage => Get<string?>("ErrorMessage");

            public SupportOutcome<ISupportFailure?> Error =>
                Capture(() => {
                    object? error;
                    try {
                        error = _instance.GetType().GetProperty("Error", AnyInstance)!.GetValue(_instance);
                    }
                    catch (TargetInvocationException exception) {
                        throw exception.InnerException!;
                    }
                    return error is null ? null : (ISupportFailure?)new PrintedFailure(error);
                });

            public SupportOutcome<string> Text =>
                Capture(() => {
                    try {
                        return _instance.ToString() ?? "";
                    }
                    catch (TargetInvocationException exception) {
                        throw exception.InnerException!;
                    }
                });

            public SupportOutcome<string> ValueString => Get<string>("Value");
            public SupportOutcome<int> ValueInt => Get<int>("Value");
            public SupportOutcome<bool> ValueBool => Get<bool>("Value");

            public SupportOutcome<bool> EqualsTo(ISupportResult other) =>
                Capture(() => object.Equals(_instance, ((PrintedResult)other).Object));

            public SupportOutcome<bool> OperatorEquals(ISupportResult other) =>
                Capture(() => (bool)_resultType.GetMethod("op_Equality", AnyStatic)!
                    .Invoke(null, [_instance, ((PrintedResult)other).Object])!);

            public SupportOutcome<bool> OperatorNotEquals(ISupportResult other) =>
                Capture(() => (bool)_resultType.GetMethod("op_Inequality", AnyStatic)!
                    .Invoke(null, [_instance, ((PrintedResult)other).Object])!);

            public SupportOutcome<int> Hash =>
                Capture(() => {
                    try {
                        return _instance.GetHashCode();
                    }
                    catch (TargetInvocationException exception) {
                        throw exception.InnerException!;
                    }
                });

            private SupportOutcome<(bool Ok, object? Value)> InvokeTryGetValue() =>
                Capture(() => {
                    var method = _resultType.GetMethod("TryGetValue", BindingFlags.Public | BindingFlags.Instance)!;
                    var parameter = method.GetParameters()[0];
                    var defaultValue = parameter.ParameterType.IsValueType
                        ? Activator.CreateInstance(parameter.ParameterType)
                        : null;
                    var args = new object?[] { defaultValue };
                    object? result;
                    try {
                        result = method.Invoke(_instance, args);
                    }
                    catch (TargetInvocationException exception) {
                        throw exception.InnerException!;
                    }
                    return ((bool)result!, args[0]);
                });

            public SupportOutcome<TryGetStringResult> TryGetValueString() {
                var outcome = InvokeTryGetValue();
                if (outcome.Threw)
                    return SupportOutcome<TryGetStringResult>.Fail(outcome.Exception!);
                return SupportOutcome<TryGetStringResult>.Ok(new TryGetStringResult(outcome.Value.Ok, (string?)outcome.Value.Value));
            }

            public SupportOutcome<TryGetIntResult> TryGetValueInt() {
                var outcome = InvokeTryGetValue();
                if (outcome.Threw)
                    return SupportOutcome<TryGetIntResult>.Fail(outcome.Exception!);
                return SupportOutcome<TryGetIntResult>.Ok(new TryGetIntResult(outcome.Value.Ok, (int)outcome.Value.Value!));
            }

            public SupportOutcome<TryGetBoolResult> TryGetValueBool() {
                var outcome = InvokeTryGetValue();
                if (outcome.Threw)
                    return SupportOutcome<TryGetBoolResult>.Fail(outcome.Exception!);
                return SupportOutcome<TryGetBoolResult>.Ok(new TryGetBoolResult(outcome.Value.Ok, (bool)outcome.Value.Value!));
            }
        }
    }

    private sealed class VmSide : ISupportSide {
        private readonly AstTypeRegistry _source;
        private readonly VmStaticScope _scope = new();
        private int _nextEntity;
        private int _nextToken;
        private int _nextPort;
        private int _nextFailure;
        private readonly Dictionary<string, int> _nextResult = new(StringComparer.Ordinal);

        public VmSide() {
            var fields = new List<FieldDefinitionNode>();
            for (var i = 0; i < 16; i++)
                fields.Add(new FieldDefinitionNode("Entity" + i, N("SupportScopedEntity"), IsStatic: true));
            for (var i = 0; i < 16; i++)
                fields.Add(new FieldDefinitionNode("Token" + i, N("ActionScopeToken"), IsStatic: true));
            for (var i = 0; i < 8; i++)
                fields.Add(new FieldDefinitionNode("Port" + i, N("InMemoryStoragePort"), IsStatic: true));
            for (var i = 0; i < 128; i++)
                fields.Add(new FieldDefinitionNode("Failure" + i, N("DomainFailure"), IsStatic: true));
            for (var i = 0; i < 8; i++) {
                fields.Add(new FieldDefinitionNode("ResultVoid" + i, N("DomainResult"), IsStatic: true));
                fields.Add(new FieldDefinitionNode("ResultString" + i, N("DomainResult", StrType), IsStatic: true));
                fields.Add(new FieldDefinitionNode("ResultInt" + i, N("DomainResult", IntType), IsStatic: true));
                fields.Add(new FieldDefinitionNode("ResultBool" + i, N("DomainResult", BoolType), IsStatic: true));
            }
            fields.Add(new FieldDefinitionNode("OutString", StrType, IsStatic: true));
            fields.Add(new FieldDefinitionNode("OutInt", IntType, IsStatic: true));
            fields.Add(new FieldDefinitionNode("OutBool", BoolType, IsStatic: true));
            var stateType = new TypeDefinitionNode("SupportTestState", Ns, Fields: fields);
            _source = Declare([.. RuntimeSupport.Types, ScopedEntityType(), stateType]);
        }

        public string Name => "vm";

        private SupportOutcome<T> Eval<T>(Node node) {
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

        private SupportOutcome<bool> Exec(Node statement) =>
            Eval<bool>(new Block([statement, True]));

        private static Node EntityField(int slot) => StateMember("Entity" + slot);
        private static Node TokenField(int slot) => StateMember("Token" + slot);
        private static Node PortField(int slot) => StateMember("Port" + slot);
        private static Node FailureField(int slot) => StateMember("Failure" + slot);
        private static string ResultFieldName(string kind, int slot) => "Result" + kind + slot;
        private static Node ResultField(string kind, int slot) => StateMember(ResultFieldName(kind, slot));

        public SupportOutcome<string> Canonical(object?[] parts) =>
            Eval<string>(new Invoke(new Member(TypeRef("KeyCodec"), "Canonical"),
                parts is null ? Null : PartsArray(parts)));

        public SupportOutcome<string> Canonical(string entity, string property, string value) =>
            Eval<string>(new Invoke(new Member(TypeRef("KeyCodec"), "Canonical"),
                new Constant(entity), new Constant(property), new Constant(value)));

        private static Node PartsArray(object?[] values) {
            var parts = new Variable("parts");
            var nodes = new List<Node> {
                new Assignment(parts, new NewArray(ObjType, new Constant(values.Length)))
            };
            for (var i = 0; i < values.Length; i++) {
                nodes.Add(new Assignment(new IndexAccess(parts, new Constant(i)),
                    values[i] is null ? Null : new Constant(values[i])));
            }
            nodes.Add(parts);
            return new Block(nodes, [parts]);
        }

        public ISupportPortSide NewPort() {
            var slot = _nextPort++;
            var ok = Exec(Set(PortField(slot), CtorCall("InMemoryStoragePort")));
            if (ok.Threw)
                throw new InvalidOperationException($"{ok.ExceptionType}: {ok.Message}");
            return new VmPort(this, slot);
        }

        private sealed class VmPort(VmSide side, int slot) : ISupportPortSide {
            private SupportOutcome<bool> Call(string name, string entity, string property, string value) =>
                side.Eval<bool>(new Invoke(new Member(PortField(slot), name),
                    new Constant(entity), new Constant(property), new Constant(value)));

            public SupportOutcome<bool> Exists(string entity, string property, string value) => Call("Exists", entity, property, value);
            public SupportOutcome<bool> TryReserve(string entity, string property, string value) => Call("TryReserve", entity, property, value);
            public SupportOutcome<bool> Release(string entity, string property, string value) => Call("Release", entity, property, value);
            public SupportOutcome<bool> Record(string entity, string property, string value) => Call("Record", entity, property, value);

            public SupportOutcome<int> TryReserveMany(string entity, string property, IReadOnlyList<string> values) {
                var wins = new Variable("wins");
                var nodes = new List<Node> { Set(wins, new Constant(0)) };
                foreach (var value in values) {
                    nodes.Add(new IfStatement(
                        new Invoke(new Member(PortField(slot), "TryReserve"),
                            new Constant(entity), new Constant(property), new Constant(value)),
                        Set(wins, new Add(wins, new Constant(1)))));
                }
                nodes.Add(wins);
                return side.Eval<int>(new Block(nodes, [wins]));
            }
        }

        public SupportOutcome<string> EnumMemberName(string typeName, string member) =>
            Eval<string>(new Member(T(typeName), member));

        public SupportOutcome<string> EnumMembers(string typeName) {
            var type = RuntimeSupport.Type(typeName);
            return SupportOutcome<string>.Ok(string.Join(",", (type.Fields ?? []).Select(static field => field.Name)));
        }

        public SupportOutcome<ISupportFailure> Failure(string factory, string? message, string? elementPath = null, string? guard = null) {
            var slot = _nextFailure++;
            var args = new List<Node> { new Constant(message) };
            if (guard is not null) {
                args.Add(elementPath is null ? Null : new Constant(elementPath));
                args.Add(new Constant(guard));
            }
            else if (elementPath is not null) {
                args.Add(new Constant(elementPath));
            }
            var made = Exec(Set(FailureField(slot),
                new Invoke(new Member(TypeRef("DomainFailure"), factory), [.. args])));
            if (made.Threw)
                return new SupportOutcome<ISupportFailure> {
                    Exception = made.Exception,
                    ExceptionType = made.ExceptionType,
                    ParamName = made.ParamName,
                    Message = made.Message,
                };
            return SupportOutcome<ISupportFailure>.Ok(new VmFailure(this, slot));
        }

        private sealed class VmFailure(VmSide side, int slot) : ISupportFailure {
            internal int Slot => slot;
            private Node Field => FailureField(slot);

            public SupportOutcome<string> Kind => side.Eval<string>(Prop(Field, "Kind"));
            public SupportOutcome<string> Message => side.Eval<string>(Prop(Field, "Message"));
            public SupportOutcome<string?> ElementPath => side.Eval<string?>(Prop(Field, "ElementPath"));
            public SupportOutcome<string?> Guard => side.Eval<string?>(Prop(Field, "Guard"));

            public SupportOutcome<ISupportFailure> At(string? segment) {
                var next = side._nextFailure++;
                var made = side.Exec(Set(FailureField(next), Call(Field, "At",
                    segment is null ? Null : new Constant(segment))));
                if (made.Threw)
                    return new SupportOutcome<ISupportFailure> {
                        Exception = made.Exception,
                        ExceptionType = made.ExceptionType,
                        ParamName = made.ParamName,
                        Message = made.Message,
                    };
                return SupportOutcome<ISupportFailure>.Ok(new VmFailure(side, next));
            }

            public SupportOutcome<string> Render() => side.Eval<string>(Call(Field, "Render"));
            public SupportOutcome<string> Text => side.Eval<string>(Call(Field, "ToString"));

            public SupportOutcome<bool> EqualsTo(ISupportFailure other) =>
                side.Eval<bool>(new Equal(Field, FailureField(((VmFailure)other).Slot)));

            public SupportOutcome<bool> OperatorEquals(ISupportFailure other) =>
                side.Eval<bool>(new Equal(Field, FailureField(((VmFailure)other).Slot)));

            public SupportOutcome<bool> OperatorNotEquals(ISupportFailure other) =>
                side.Eval<bool>(new NotEqual(Field, FailureField(((VmFailure)other).Slot)));

            public SupportOutcome<int> Hash => side.Eval<int>(Call(Field, "GetHashCode"));
        }

        private int NextResultSlot(string kind) {
            var slot = _nextResult.TryGetValue(kind, out var current) ? current : 0;
            _nextResult[kind] = slot + 1;
            return slot;
        }

        public SupportOutcome<ISupportResult> ResultVoid(string factory, string? message = null, ISupportFailure? failure = null) =>
            MakeResult("Void", "void", N("DomainResult"), factory, null, message, failure);

        public SupportOutcome<ISupportResult> ResultString(string factory, string? value = null, string? message = null, ISupportFailure? failure = null) =>
            MakeResult("String", "string", N("DomainResult", StrType), factory, value, message, failure);

        public SupportOutcome<ISupportResult> ResultInt(string factory, int value = 0, string? message = null, ISupportFailure? failure = null) =>
            MakeResult("Int", "int", N("DomainResult", IntType), factory, value, message, failure);

        public SupportOutcome<ISupportResult> ResultBool(string factory, bool value = false, string? message = null, ISupportFailure? failure = null) =>
            MakeResult("Bool", "bool", N("DomainResult", BoolType), factory, value, message, failure);

        private SupportOutcome<ISupportResult> MakeResult(string fieldKind, string kind, Node resultType,
            string factory, object? value, string? message, ISupportFailure? failure) {
            var slot = NextResultSlot(fieldKind);
            var field = ResultField(fieldKind, slot);
            Node make;
            switch (factory) {
                case "Success":
                    make = kind == "void"
                        ? Call(resultType, "Success")
                        : Call(resultType, "Success", new Constant(value));
                    break;
                case "FailureError":
                    make = Call(resultType, "Failure", FailureField(RequiredFailureSlot(failure)));
                    break;
                case "FailureNullError":
                    make = Call(resultType, "Failure",
                        new TypeCast(Null, N("DomainFailure")));
                    break;
                case "FailureString":
                    make = Call(resultType, "Failure", new Constant(message));
                    break;
                case "FailureNullString":
                    make = Call(resultType, "Failure", new TypeCast(Null, StrType));
                    break;
                default:
                    throw new ArgumentException($"Unknown result factory '{factory}'.", nameof(factory));
            }
            var made = Exec(Set(field, make));
            if (made.Threw)
                return new SupportOutcome<ISupportResult> {
                    Exception = made.Exception,
                    ExceptionType = made.ExceptionType,
                    ParamName = made.ParamName,
                    Message = made.Message,
                };
            return SupportOutcome<ISupportResult>.Ok(new VmResult(this, fieldKind, slot));
        }

        private static int RequiredFailureSlot(ISupportFailure? failure) =>
            failure is VmFailure vm ? vm.Slot : throw new ArgumentException("A VM failure handle is required.", nameof(failure));

        private sealed class VmResult(VmSide side, string fieldKind, int slot) : ISupportResult {
            private Node Field => ResultField(fieldKind, slot);

            public SupportOutcome<bool> IsSuccess => side.Eval<bool>(Prop(Field, "IsSuccess"));

            public SupportOutcome<bool> IsSuccessViaInterface =>
                side.Eval<bool>(Prop(new TypeCast(Field, N("IDomainResult")), "IsSuccess"));

            public SupportOutcome<bool> IsDomainResult =>
                side.Eval<bool>(new TypeIs(Field, N("IDomainResult")));

            public SupportOutcome<bool> HasError => side.Eval<bool>(NotExprNull(Prop(Field, "Error")));
            public SupportOutcome<string?> ErrorMessage => side.Eval<string?>(Prop(Field, "ErrorMessage"));

            public SupportOutcome<ISupportFailure?> Error {
                get {
                    var next = side._nextFailure++;
                    var made = side.Exec(Set(FailureField(next), Prop(Field, "Error")));
                    if (made.Threw)
                        return new SupportOutcome<ISupportFailure?> {
                            Exception = made.Exception,
                            ExceptionType = made.ExceptionType,
                            ParamName = made.ParamName,
                            Message = made.Message,
                        };
                    return SupportOutcome<ISupportFailure?>.Ok(new VmFailure(side, next));
                }
            }

            private static Node NotExprNull(Node value) => new NotEqual(value, Null);

            public SupportOutcome<string> Text => side.Eval<string>(Call(Field, "ToString"));
            public SupportOutcome<string> ValueString => side.Eval<string>(Prop(Field, "Value"));
            public SupportOutcome<int> ValueInt => side.Eval<int>(Prop(Field, "Value"));
            public SupportOutcome<bool> ValueBool => side.Eval<bool>(Prop(Field, "Value"));

            public SupportOutcome<bool> EqualsTo(ISupportResult other) =>
                side.Eval<bool>(new Equal(Field, ((VmResult)other).Field));

            public SupportOutcome<bool> OperatorEquals(ISupportResult other) =>
                side.Eval<bool>(new Equal(Field, ((VmResult)other).Field));

            public SupportOutcome<bool> OperatorNotEquals(ISupportResult other) =>
                side.Eval<bool>(new NotEqual(Field, ((VmResult)other).Field));

            public SupportOutcome<int> Hash => side.Eval<int>(Call(Field, "GetHashCode"));

            private SupportOutcome<bool> InvokeTryGetValue(Node outputField) {
                var outVar = new Variable("outValue") { IsOut = true, OutVar = true };
                var okVar = new Variable("ok");
                var block = new Block([
                    new Assignment(okVar, Call(Field, "TryGetValue", outVar)),
                    Set(outputField, outVar),
                    okVar,
                ], [outVar, okVar]);
                return side.Eval<bool>(block);
            }

            public SupportOutcome<TryGetStringResult> TryGetValueString() {
                var ok = InvokeTryGetValue(StateMember("OutString"));
                if (ok.Threw)
                    return SupportOutcome<TryGetStringResult>.Fail(ok.Exception!);
                var value = side.Eval<string?>(StateMember("OutString"));
                if (value.Threw)
                    return SupportOutcome<TryGetStringResult>.Fail(value.Exception!);
                return SupportOutcome<TryGetStringResult>.Ok(new TryGetStringResult(ok.Value, value.Value));
            }

            public SupportOutcome<TryGetIntResult> TryGetValueInt() {
                var ok = InvokeTryGetValue(StateMember("OutInt"));
                if (ok.Threw)
                    return SupportOutcome<TryGetIntResult>.Fail(ok.Exception!);
                var value = side.Eval<int>(StateMember("OutInt"));
                if (value.Threw)
                    return SupportOutcome<TryGetIntResult>.Fail(value.Exception!);
                return SupportOutcome<TryGetIntResult>.Ok(new TryGetIntResult(ok.Value, value.Value));
            }

            public SupportOutcome<TryGetBoolResult> TryGetValueBool() {
                var ok = InvokeTryGetValue(StateMember("OutBool"));
                if (ok.Threw)
                    return SupportOutcome<TryGetBoolResult>.Fail(ok.Exception!);
                var value = side.Eval<bool>(StateMember("OutBool"));
                if (value.Threw)
                    return SupportOutcome<TryGetBoolResult>.Fail(value.Exception!);
                return SupportOutcome<TryGetBoolResult>.Ok(new TryGetBoolResult(ok.Value, value.Value));
            }
        }

        public SupportOutcome<IScopedHandle> NewScoped(string name, string value = "a", bool throwOnRestore = false) {
            var slot = _nextEntity++;
            var field = EntityField(slot);
            var nodes = new List<Node> {
                Set(field, CtorCall("SupportScopedEntity", new Constant(name)))
            };
            if (!string.Equals(value, "a", StringComparison.Ordinal))
                nodes.Add(Set(Prop(field, "Value"), new Constant(value)));
            if (throwOnRestore)
                nodes.Add(Set(Prop(field, "ThrowOnRestore"), True));
            nodes.Add(True);
            var made = Eval<bool>(new Block(nodes, []));
            if (made.Threw)
                return new SupportOutcome<IScopedHandle> {
                    Exception = made.Exception,
                    ExceptionType = made.ExceptionType,
                    ParamName = made.ParamName,
                    Message = made.Message,
                };
            return SupportOutcome<IScopedHandle>.Ok(new VmScoped(this, slot));
        }

        private sealed class VmScoped(VmSide side, int slot) : IScopedHandle {
            internal int Slot => slot;
            private Node Field => EntityField(slot);
            public SupportOutcome<string> Name => side.Eval<string>(Prop(Field, "Name"));
            public SupportOutcome<string> Value => side.Eval<string>(Prop(Field, "Value"));
            public SupportOutcome<bool> SetValue(string value) => side.Exec(Set(Prop(Field, "Value"), new Constant(value)));
            public SupportOutcome<int> SnapshotCount => side.Eval<int>(Prop(Field, "SnapshotCount"));
            public SupportOutcome<int> RestoreCount => side.Eval<int>(Prop(Field, "RestoreCount"));
            public SupportOutcome<bool> SetThrowOnRestore(bool value) => side.Exec(Set(Prop(Field, "ThrowOnRestore"), new Constant(value)));
        }

        public SupportOutcome<ITokenHandle> Begin() {
            var slot = _nextToken++;
            var field = TokenField(slot);
            var made = Exec(Set(field, Call(TypeRef("ActionScope"), "Begin")));
            if (made.Threw)
                return new SupportOutcome<ITokenHandle> {
                    Exception = made.Exception,
                    ExceptionType = made.ExceptionType,
                    ParamName = made.ParamName,
                    Message = made.Message,
                };
            return SupportOutcome<ITokenHandle>.Ok(new VmToken(this, slot));
        }

        private sealed class VmToken(VmSide side, int slot) : ITokenHandle {
            private Node Field => TokenField(slot);
            public SupportOutcome<bool> IsRoot => side.Eval<bool>(Prop(Field, "IsRoot"));
            public SupportOutcome<bool> Commit() => side.Exec(Call(TypeRef("ActionScope"), "Commit", Field));
            public SupportOutcome<bool> Rollback() => side.Exec(Call(TypeRef("ActionScope"), "Rollback", Field));
        }

        private SupportOutcome<bool> ActionCall(string method, params Node[] args) =>
            Exec(Call(TypeRef("ActionScope"), method, args));

        public SupportOutcome<bool> Touch(IScopedHandle handle) =>
            ActionCall("Touch", EntityField(((VmScoped)handle).Slot));

        public SupportOutcome<bool> TouchObject() =>
            ActionCall("Touch", new New(ObjType));

        public SupportOutcome<bool> TouchNull() =>
            ActionCall("Touch", Null);

        public SupportOutcome<bool> Create(IScopedHandle? handle, string? entity) =>
            ActionCall("Create",
                handle is VmScoped scoped ? EntityField(scoped.Slot) : Null,
                entity is null ? Null : new Constant(entity));

        public SupportOutcome<bool> HasOpenScope() =>
            Eval<bool>(new Member(TypeRef("ActionScope"), "HasOpenScope"));

        private Node CreatedCollection => new Member(TypeRef("ActionScope"), "CreatedInstances");

        public SupportOutcome<int> CreatedCount() =>
            Eval<int>(Prop(CreatedCollection, "Count"));

        private Node CreatedAt(int index) =>
            new IndexAccess(CreatedCollection, new Constant(index));

        public SupportOutcome<string> CreatedEntityAt(int index) =>
            Eval<string>(Prop(CreatedAt(index), "Entity"));

        public SupportOutcome<string> CreatedInstanceNameAt(int index) =>
            Eval<string>(Prop(new TypeCast(Prop(CreatedAt(index), "Instance"), N("SupportScopedEntity")), "Name"));

        public SupportOutcome<bool> ResetLogs() =>
            Exec(new Block([
                Set(TypeMemberOf("SupportScopedEntity", "SnapshotLog"), new Constant("")),
                Set(TypeMemberOf("SupportScopedEntity", "RestoreLog"), new Constant("")),
            ], []));

        public SupportOutcome<string> SnapshotLog() =>
            Eval<string>(TypeMemberOf("SupportScopedEntity", "SnapshotLog"));

        public SupportOutcome<string> RestoreLog() =>
            Eval<string>(TypeMemberOf("SupportScopedEntity", "RestoreLog"));
    }
}

/// <summary>One test's paired sides (side B gets a fresh <see cref="VmStaticScope"/>).</summary>
public sealed class SupportRun(ISupportSide printed, ISupportSide vm) {
    public ISupportSide A { get; } = printed;
    public ISupportSide B { get; } = vm;
}
