using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// The two sides of one conversion row: Roslyn's compiled result (or diagnostic ids) and the
/// VM's script result (or refusal). Outcomes are canonical strings so the corpus can record
/// both sides exactly.
/// </summary>
internal static class ConversionDifferential {
    public static string RunRoslyn(string declarations, string typeName, string methodName, string assemblyName) {
        var tree = CSharpSyntaxTree.ParseText(declarations);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            RoslynReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var pe = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emit = compilation.Emit(pe);
        if (!emit.Success) {
            var codes = emit.Diagnostics
                .Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                .Select(static d => d.Id)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);
            return "error:" + string.Join("+", codes);
        }
        pe.Position = 0;
        var assembly = new AssemblyLoadContext(assemblyName, isCollectible: true).LoadFromStream(pe);
        try {
            var type = assembly.GetType(typeName) ?? throw new InvalidOperationException($"No type {typeName}.");
            var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                ?? throw new InvalidOperationException($"No method {typeName}.{methodName}.");
            var instance = method.IsStatic ? null : Activator.CreateInstance(type);
            try {
                return "value:" + Format(method.Invoke(instance, null));
            }
            catch (TargetInvocationException ex) when (ex.InnerException is { } inner) {
                return "throw:" + inner.GetType().Name;
            }
            catch (Exception ex) {
                return "throw:" + ex.GetType().Name;
            }
        }
        finally {
            RoslynReferences.Unload(assembly);
        }
    }

    public static string RunVm(string source) {
        try {
            var unit = CSharpScript.ReadUnit(source);
            var analysis = CSharpInterpreter.Analyze(unit);
            var errors = analysis.Diagnostics
                .Where(static d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                .ToArray();
            if (errors.Length > 0) {
                var codes = errors
                    .Select(static d => d.Code ?? "VmUnknown")
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal);
                return "error:" + string.Join("+", codes);
            }
            var node = CSharpScript.ProgramBlock(unit);
            var program = CSharpInterpreter.Compile(node, analysis, CompilationMode.Normal);
            using var execution = CSharpInterpreter.Execute(program);
            return "value:" + Format(execution.Result.Value);
        }
        catch (VmCompileRejectedException ex) {
            return "error:" + (ex.Code ?? "VmCompileRejected");
        }
        catch (Exception ex) {
            return "throw:" + ex.GetType().Name;
        }
    }

    public static bool Agrees(string roslyn, string vm) {
        if (roslyn.StartsWith("value:", StringComparison.Ordinal))
            return string.Equals(vm, roslyn, StringComparison.Ordinal);
        if (roslyn.StartsWith("error:", StringComparison.Ordinal))
            return vm.StartsWith("error:", StringComparison.Ordinal);
        return string.Equals(vm, roslyn, StringComparison.Ordinal);
    }

    private static string Format(object? value) => value switch {
        null => "null",
        string text => $"String:\"{text}\"",
        bool flag => $"Boolean:{(flag ? "true" : "false")}",
        IFormattable formattable => $"{value.GetType().Name}:{formattable.ToString(null, CultureInfo.InvariantCulture)}",
        _ => $"{value.GetType().Name}:{value.ToString() ?? "?"}",
    };
}
