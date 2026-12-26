using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Poly.Tests.TestHelpers;

/// <summary>Shared helpers for reading and loading C# emitted by DomainModuleLowering.</summary>
public static class ExportedCSharp {
    /// <summary>Extracts a method's text by signature, walking braces to the matching close.</summary>
    public static string ExtractMethod(string cs, string signature) {
        var start = cs.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Method '{signature}' not found.");
        var brace = cs.IndexOf('{', start);
        if (brace < 0)
            throw new InvalidOperationException($"No body for '{signature}'.");
        var depth = 0;
        for (var i = brace; i < cs.Length; i++) {
            if (cs[i] == '{') depth++;
            else if (cs[i] == '}') {
                depth--;
                if (depth == 0)
                    return WithBodyPartner(cs, cs[start..(i + 1)]);
            }
        }
        throw new InvalidOperationException($"Unbalanced braces for '{signature}'.");
    }

    /// <summary>A public action, the static <c>Create</c> factory and a <c>Create{Nav}</c> are scope wrappers that call their
    /// private <c>__BodyOf{Name}</c> partner (<c>this.</c> or <c>Entity.</c>); the wrapper text is returned with the partner's text, so body-content assertions
    /// keep seeing the lowered body.</summary>
    private static string WithBodyPartner(string cs, string method) {
        var call = System.Text.RegularExpressions.Regex.Match(method, "(this|\\b[A-Z]\\w*)\\.(" + System.Text.RegularExpressions.Regex.Escape(Poly.DomainModeling.Lowering.DomainModuleLowering.ActionBodyPrefix) + "\\w+)\\(");
        if (!call.Success)
            return method;
        // A static factory's partner is the one returning that entity's result: every entity declares a `__BodyOfCreate`.
        var receiver = call.Groups[1].Value;
        var returns = receiver == "this" ? @"[\w<>?.]+" : $"DomainResult<{receiver}>";
        var declaration = System.Text.RegularExpressions.Regex.Match(cs, @"(?<![.\w])" + returns + " " + call.Groups[2].Value + @"\(");
        if (!declaration.Success)
            throw new InvalidOperationException($"Body method '{call.Groups[2].Value}' not found.");
        return method + "\n" + ExtractMethod(cs, declaration.Value);
    }

    /// <summary>The usings a printed module needs for the shared <c>Poly.Runtime</c> result family.</summary>
    private const string PolyRuntimeUsings = "using Poly.Runtime;\n";

    /// <summary>The <see cref="PolyRuntimeUsings"/> lines <paramref name="cs"/> does not already
    /// carry: a printed type list brings its own, a printed compilation unit does not.</summary>
    public static string MissingPolyRuntimeUsings(string cs) =>
        string.Concat(PolyRuntimeUsings
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !cs.Contains(line, StringComparison.Ordinal))
            .Select(line => line + "\n"));

    /// <summary>Compiles exported C# with Roslyn and loads the assembly, appending the single-source support unit.</summary>
    public static Assembly CompileAndLoad(string cs, string assemblyName = "ExportedDomain") {
        var sources = new List<string> { "#nullable enable\n" + MissingPolyRuntimeUsings(cs) + cs };
        if (!cs.Contains("namespace Poly.Runtime", StringComparison.Ordinal))
            sources.Add(SupportSides.SupportUnitText());
        sources.Add(PrintedSupport.PortAdapterSource);
        var trees = sources.Select(static source => CSharpSyntaxTree.ParseText(source)).ToArray();
        var references = RoslynReferences.Platform;
        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var pe = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emit = compilation.Emit(pe);
        if (!emit.Success)
            throw new InvalidOperationException(string.Join("\n", emit.Diagnostics
                .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)) + "\n" + cs);
        pe.Position = 0;
        return new AssemblyLoadContext(assemblyName, isCollectible: true).LoadFromStream(pe);
    }

    /// <summary>Compiles emitted files together, one syntax tree per file as printed (each unit
    /// carries its own usings and namespace), and loads the assembly.</summary>
    public static Assembly CompileAndLoad(
        IReadOnlyList<(string FileName, string Source)> files, string assemblyName = "ExportedDomain") {
        var sources = files
            .Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal))
            .Select(static f => (f.FileName, f.Source))
            .ToList();
        if (!sources.Any(static f => f.Source.Contains("namespace Poly.Runtime", StringComparison.Ordinal)))
            sources.Add(("Poly.Runtime.cs", SupportSides.SupportUnitText()));
        sources.Add(("__TestStoragePortAdapter.cs", PrintedSupport.PortAdapterSource));
        var trees = sources
            .Select(static f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName))
            .ToArray();
        var references = RoslynReferences.Platform;
        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var pe = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emit = compilation.Emit(pe);
        if (!emit.Success)
            throw new InvalidOperationException(string.Join("\n", emit.Diagnostics
                .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                .Select(d => $"{d.Location.SourceTree?.FilePath}: {d}")));
        pe.Position = 0;
        return new AssemblyLoadContext(assemblyName, isCollectible: true).LoadFromStream(pe);
    }

    /// <summary>
    /// Compiles a sample's emitted files together as one compilation with
    /// warnings-as-errors and returns the error diagnostics. Unlike
    /// <see cref="CompileAndLoad"/>, this takes multiple sources (cross-file
    /// entity types) and does not load an assembly.
    /// </summary>
    public static IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic> CompileWithWarningsAsErrors(
        string assemblyName, IReadOnlyList<(string FileName, string Source)> files) {
        var sources = files.ToList();
        if (!sources.Any(static f => f.Source.Contains("namespace Poly.Runtime", StringComparison.Ordinal)))
            sources.Add(("Poly.Runtime.cs", SupportSides.SupportUnitText()));
        var trees = sources
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName))
            .ToArray();
        var references = RoslynReferences.Platform;
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithGeneralDiagnosticOption(ReportDiagnostic.Error);
        var compilation = CSharpCompilation.Create(assemblyName, trees, references, options);
        return compilation.GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToArray();
    }

    /// <summary>Calls the widest static Create (any accessibility) by named args; returns the DomainResult.
    /// Named arguments the public factory no longer takes (collection navigations, #526) are applied through
    /// the generated internal <c>Attach{Nav}</c>/setter after a successful create, so tests can still build
    /// aggregate fixtures without the public factory accepting unvalidated children.</summary>
    public static object InvokeCreate(Type type, params (string Name, object? Value)[] named) {
        var create = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name == "Create")
            .OrderByDescending(m => m.GetParameters().Length)
            .First();
        var parameters = create.GetParameters();
        var callArgs = new object?[parameters.Length];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < parameters.Length; i++) {
            var match = named.FirstOrDefault(n =>
                string.Equals(n.Name, parameters[i].Name, StringComparison.OrdinalIgnoreCase));
            if (match.Name is not null) {
                callArgs[i] = PrintedSupport.AdaptArgument(parameters[i].ParameterType, match.Value);
                used.Add(match.Name);
            }
            else if (parameters[i].HasDefaultValue)
                callArgs[i] = parameters[i].DefaultValue;
            else
                callArgs[i] = null;
        }
        var result = create.Invoke(null, callArgs)!;
        var okProperty = result.GetType().GetProperty("IsSuccess");
        if (okProperty is null || !(bool)okProperty.GetValue(result)!)
            return result;
        var instance = result.GetType().GetProperty("Value")!.GetValue(result)!;
        foreach (var extra in named) {
            if (used.Contains(extra.Name) || extra.Value is null)
                continue;
            ApplyCreateExtra(instance, extra.Name, extra.Value, ref result);
        }
        return result;
    }

    private static void ApplyCreateExtra(object instance, string name, object value, ref object result) {
        var type = instance.GetType();
        var attachName = "Attach" + char.ToUpperInvariant(name[0]) + name[1..];
        var attach = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => string.Equals(m.Name, attachName, StringComparison.Ordinal)
                && m.GetParameters().Length == 1);
        var isCollection = value is System.Collections.IEnumerable and not string;
        var items = isCollection
            ? ((System.Collections.IEnumerable)value).Cast<object?>().ToArray()
            : [value];
        if (attach is null) {
            var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase);
            var setter = property?.GetSetMethod(nonPublic: true);
            if (setter is null)
                return;
            setter.Invoke(instance, [PrintedSupport.AdaptArgument(setter.GetParameters()[0].ParameterType, value)]);
            return;
        }
        var parameterType = attach.GetParameters()[0].ParameterType;
        foreach (var item in items) {
            if (item is null)
                continue;
            var applied = attach.Invoke(instance, [PrintedSupport.AdaptArgument(parameterType, item)]);
            if (applied is not null
                && applied.GetType().GetProperty("IsSuccess") is { } appliedOk
                && !(bool)appliedOk.GetValue(applied)!)
                result = applied;
        }
    }

    /// <summary>Calls the widest static Create by named args and unwraps Value.</summary>
    public static object CreateEntity(Type type, params (string Name, object? Value)[] named) {
        var result = InvokeCreate(type, named);
        var ok = (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;
        if (!ok)
            throw new InvalidOperationException(
                result.GetType().GetProperty("ErrorMessage")?.GetValue(result) as string
                ?? $"{type.Name}.Create failed.");
        return result.GetType().GetProperty("Value")!.GetValue(result)!;
    }

    /// <summary>Calls the widest static Create by named args and unwraps Value.</summary>
    public static object CreateEntity(Assembly assembly, string typeName, params (string Name, object? Value)[] named) =>
        CreateEntity(assembly.GetType(typeName) ?? throw new InvalidOperationException($"Type '{typeName}' not found."), named);
}