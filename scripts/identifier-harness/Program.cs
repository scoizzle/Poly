using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

using Poly.Extensions.CSharp;
using Poly.Extensions.CSharp.Roslyn;

internal static class Program {
    private static int Main(string[] args) {
        if (args.Length >= 3 && args[0] == "--lexer")
            return Measure(args[1], args[2]);
        if (args.Length >= 3 && args[0] == "--set") {
            ICSharpIdentifierLexer lexer = args[1] == "A" ? new RoslynCSharpIdentifierLexer() : new PolyCSharpIdentifierLexer();
            var set = lexer.LexIdentifiers(File.ReadAllText(args[2]), out _).Order(StringComparer.Ordinal);
            Console.WriteLine(string.Join(",", set));
            return 0;
        }
        if (args.Length < 1) {
            Console.Error.WriteLine("usage: IdentifierHarness <slnx-or-directory> | --lexer A|B <slnx-or-directory>");
            return 2;
        }
        return Compare(args[0]);
    }

    private static int Compare(string input) {
        var files = EnumerateFiles(input);
        var a = new RoslynCSharpIdentifierLexer();
        var b = new PolyCSharpIdentifierLexer();
        int same = 0, mismatched = 0, errorsA = 0, errorsB = 0;
        foreach (var file in files) {
            var text = File.ReadAllText(file);
            HashSet<string> setA;
            try {
                setA = [.. a.LexIdentifiers(text, out _)];
            }
            catch (Exception ex) {
                errorsA++;
                Console.WriteLine($"ERROR_A\t{file}\t{ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}");
                continue;
            }
            HashSet<string> setB;
            try {
                setB = [.. b.LexIdentifiers(text, out _)];
            }
            catch (Exception ex) {
                errorsB++;
                mismatched++;
                Console.WriteLine($"ERROR_B\t{file}\t{ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}");
                continue;
            }
            var missing = setA.Except(setB, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var extra = setB.Except(setA, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (missing.Count == 0 && extra.Count == 0) {
                same++;
                continue;
            }
            mismatched++;
            Console.WriteLine($"MISMATCH\t{file}\tmissing={string.Join(',', missing)}\textra={string.Join(',', extra)}");
        }
        Console.WriteLine($"COMPARE\tfiles={files.Count}\tsame={same}\tmismatched={mismatched}\terrorsA={errorsA}\terrorsB={errorsB}");
        var measureA = RunMeasure("A", input);
        var measureB = RunMeasure("B", input);
        Console.WriteLine("MEASURE_A\t" + measureA);
        Console.WriteLine("MEASURE_B\t" + measureB);
        return 0;
    }

    private static int Measure(string lexerName, string input) {
        var files = EnumerateFiles(input);
        ICSharpIdentifierLexer lexer = lexerName switch {
            "A" => new RoslynCSharpIdentifierLexer(),
            "B" => new PolyCSharpIdentifierLexer(),
            _ => throw new ArgumentException($"unknown lexer {lexerName}"),
        };
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var process = Process.GetCurrentProcess();
        var baseline = process.WorkingSet64;
        var totalIdentifiers = 0L;
        var errors = 0;
        var stopwatch = Stopwatch.StartNew();
        foreach (var file in files) {
            try {
                var text = File.ReadAllText(file);
                totalIdentifiers += lexer.LexIdentifiers(text, out _).Count;
            }
            catch (Exception) {
                errors++;
            }
        }
        stopwatch.Stop();
        process.Refresh();
        var peak = Math.Max(process.PeakWorkingSet64, process.WorkingSet64);
        var result = new {
            Lexer = lexerName,
            Files = files.Count,
            Errors = errors,
            TotalMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1),
            PeakWorkingSetMb = Math.Round(peak / (1024.0 * 1024.0), 1),
            BaselineWorkingSetMb = Math.Round(baseline / (1024.0 * 1024.0), 1),
            ManagedMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1),
            Identifiers = totalIdentifiers,
        };
        Console.WriteLine(JsonSerializer.Serialize(result));
        return 0;
    }

    private static string RunMeasure(string lexerName, string input) {
        var processPath = Environment.ProcessPath ?? "dotnet";
        var assembly = typeof(Program).Assembly.Location;
        var info = new ProcessStartInfo(processPath) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(assembly);
        info.ArgumentList.Add("--lexer");
        info.ArgumentList.Add(lexerName);
        info.ArgumentList.Add(input);
        using var child = Process.Start(info) ?? throw new InvalidOperationException("failed to start measure child");
        var stdout = child.StandardOutput.ReadToEnd();
        var stderr = child.StandardError.ReadToEnd();
        child.WaitForExit();
        if (child.ExitCode != 0)
            return $"child failed exit={child.ExitCode} stderr={stderr.Trim()}";
        return stdout.Trim();
    }

    private static List<string> EnumerateFiles(string input) {
        var full = Path.GetFullPath(input);
        var files = new HashSet<string>(StringComparer.Ordinal);
        if (full.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) {
            if (File.Exists(full))
                files.Add(full);
            return [.. files.Order(StringComparer.Ordinal)];
        }
        if (full.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)) {
            var root = Path.GetDirectoryName(full)!;
            var document = XDocument.Load(full);
            foreach (var element in document.Descendants().Where(static e => e.Name.LocalName == "Project")) {
                var path = element.Attribute("Path")?.Value;
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                var project = Path.GetFullPath(Path.Combine(root, path.Replace('\\', '/')));
                var directory = Path.GetDirectoryName(project);
                if (directory is not null && Directory.Exists(directory))
                    AddDirectory(directory, files);
            }
            return [.. files.Order(StringComparer.Ordinal)];
        }
        if (Directory.Exists(full))
            AddDirectory(full, files);
        return [.. files.Order(StringComparer.Ordinal)];
    }

    private static void AddDirectory(string root, HashSet<string> files) {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var current)) {
            foreach (var file in Directory.EnumerateFiles(current, "*.cs"))
                files.Add(file);
            foreach (var directory in Directory.EnumerateDirectories(current)) {
                var name = Path.GetFileName(directory);
                if (name is "bin" or "obj" or "node_modules" || name.StartsWith('.'))
                    continue;
                pending.Push(directory);
            }
        }
    }
}
