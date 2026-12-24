using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary>A restored SDK project under a code root whose analysis depends on evaluation:
/// DefineConstants turns the class on, ImplicitUsings types List and HttpClient, the HintPath
/// reference resolves Poly.Mcp, and Nullable is stated for the front end. A sibling Escape.csproj
/// pulls a Compile item from outside the root, and secret.cs sits outside for traversal probes.</summary>
internal static class ProjectFixture {
    internal const string Source = """
        #if POLY_PROJECT
        public class C {
          public List<int> Items = new();
          public HttpClient Client = null!;
          public Poly.Mcp.AnalyzeRequest Ref = null!;
          public object M(string? s) => s;
          public float F(long x) => x;
        }
        #endif
        """;

    internal const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <DefineConstants>POLY_PROJECT</DefineConstants>
            <Nullable>enable</Nullable>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="Poly.Mcp"><HintPath>lib/Poly.Mcp.dll</HintPath></Reference>
          </ItemGroup>
        </Project>
        """;

    internal static string Write() {
        var outer = HostingTestSupport.TempDir();
        var root = Path.Combine(outer, "root");
        Directory.CreateDirectory(Path.Combine(root, "lib"));
        File.Copy(typeof(Poly.Mcp.PolyMcpInstructions).Assembly.Location, Path.Combine(root, "lib", "Poly.Mcp.dll"));
        File.WriteAllText(Path.Combine(root, "App.csproj"), Project);
        File.WriteAllText(Path.Combine(root, "Escape.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup><Compile Include="../secret.cs" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "A.cs"), Source);
        File.WriteAllText(Path.Combine(outer, "secret.cs"), "public class Secret { }");
        return root;
    }

    internal static async Task<string> RestoredAsync() {
        var root = Write();
        foreach (var name in (string[])["App.csproj", "Escape.csproj"]) {
            var restore = await PolyProcess.RunAsync(new ChildSpec("restore", [Path.Combine(root, name), "-nodeReuse:false"]));
            if (restore.ExitCode != 0)
                throw new InvalidOperationException($"restore {name} failed: {restore.Stdout}{restore.Stderr}");
        }
        return root;
    }
}
