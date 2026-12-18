using System.Runtime.CompilerServices;

using Poly.DomainModeling.Compile;
using Poly.Extensions.CSharp;

namespace Poly.Tests.TestHelpers;

/// <summary>Test host composition: the process supplies C#'s type system explicitly for sessions created from the core catalog.</summary>
internal static class TestHost {
    [ModuleInitializer]
    internal static void Initialize() => LibraryCatalog.SetCoreTargetTypeSystem(CSharpTypeSystem.Shared);
}
