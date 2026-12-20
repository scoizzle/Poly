using System.Globalization;
using System.Reflection;

namespace Poly.Tests.TestHelpers;

/// <summary>Runs a C# statement/expression snippet under Roslyn as the expected-value oracle.</summary>
internal static class RoslynSnippetOracle {
    private static int _nextId;

    public static string Run(string body) {
        var source = $"public static class __Snippet {{ public static object __Run() {{ {body} }} }}";
        var assembly = ExportedCSharp.CompileAndLoad(source, $"SnippetOracle{Interlocked.Increment(ref _nextId)}");
        try {
            var method = assembly.GetType("__Snippet")!
                .GetMethod("__Run", BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidOperationException("Oracle snippet has no __Run method.");
            var value = method.Invoke(null, null);
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null";
        }
        finally {
            RoslynReferences.Unload(assembly);
        }
    }
}
