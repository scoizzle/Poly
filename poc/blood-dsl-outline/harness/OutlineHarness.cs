#:project ../../../src/Poly.Extensions.Dsl/Poly.Extensions.Dsl.csproj

using System.Diagnostics;
using System.Text;

using Poly.Extensions.Dsl;
using Poly.Grammar;

// A/B harness: the C# side (Poly's own DslTokenReader / DslOutline) with the same canonical
// dump and benchmark digest as the Blood port in ../main.blood.
//
//   dotnet run OutlineHarness.cs -- dump <file>
//   dotnet run OutlineHarness.cs -- corpus <file>...
//   dotnet run OutlineHarness.cs -- bench <iters> <file>...

static string Hex(string s) => Convert.ToHexStringLower(Encoding.UTF8.GetBytes(s));

static string KindName(DslTokenKind kind) => kind switch {
    DslTokenKind.EndOfFile => "EndOfFile",
    DslTokenKind.Identifier => "Identifier",
    DslTokenKind.Number => "Number",
    DslTokenKind.StringLiteral => "StringLiteral",
    _ => DslGrammar.CanonicalText(kind),
};

static void AppendNodes(StringBuilder sb, IReadOnlyList<OutlineNode> nodes, int depth, string prefix) {
    foreach (var n in nodes) {
        sb.Append(prefix).Append(' ').Append(depth).Append(' ').Append(n.Kind).Append(' ')
            .Append(Hex(n.Name)).Append(' ').Append(Hex(n.Path)).Append(' ')
            .Append(n.StartOffset).Append(' ').Append(n.EndOffset).Append(' ')
            .Append(n.StartLine).Append(' ').Append(n.EndLine).Append(' ')
            .Append(Hex(n.Indent)).Append(' ')
            .Append(n.Addressable ? '1' : '0').Append(' ')
            .Append(n.OpenBrace).Append(' ').Append(n.CloseBrace).Append(' ')
            .Append(n.SharedLine).Append(' ').Append(n.Children.Count).Append('\n');
        AppendNodes(sb, n.Children, depth + 1, prefix);
    }
}

static string DumpDocument(string text) {
    var sb = new StringBuilder();
    switch (DslTokenReader.TryReadAll(text)) {
        case TokenReadFailure failure:
            if (failure.Error is GrammarException ge)
                sb.Append("E ").Append(ge.Line).Append(' ').Append(ge.Column).Append('\n');
            else
                sb.Append("E 0 0\n");
            break;
        case TokenList { Tokens: var tokens }:
            foreach (var t in tokens) {
                sb.Append("T ").Append(KindName(t.Kind)).Append(' ')
                    .Append(t.Start).Append(' ').Append(t.Length).Append(' ')
                    .Append(t.Line).Append(' ').Append(t.Col).Append('\n');
            }
            var outline = DslOutline.Build(text);
            AppendNodes(sb, outline.Roots, 0, "R");
            AppendNodes(sb, outline.Declarations, 0, "D");
            break;
    }
    return sb.ToString();
}

static ulong Mix(ulong d, ulong v) {
    var x = d ^ v;
    return (x << 13) | (x >> 51);
}

static ulong MixStr(ulong d, string s) {
    var bytes = Encoding.UTF8.GetBytes(s);
    foreach (var b in bytes)
        d = Mix(d, b);
    return Mix(d, (ulong)bytes.Length);
}

static (ulong Count, ulong Digest) Walk(IReadOnlyList<OutlineNode> nodes, ulong count, ulong digest) {
    foreach (var n in nodes) {
        count += 1;
        digest = Mix(digest, (ulong)n.StartOffset);
        digest = Mix(digest, (ulong)n.EndOffset);
        digest = Mix(digest, (ulong)n.StartLine);
        digest = Mix(digest, (ulong)n.EndLine);
        digest = Mix(digest, (ulong)n.SharedLine);
        digest = Mix(digest, n.Addressable ? 1UL : 0UL);
        digest = Mix(digest, unchecked((ulong)(long)n.OpenBrace));
        digest = Mix(digest, unchecked((ulong)(long)n.CloseBrace));
        digest = MixStr(digest, n.Kind);
        digest = MixStr(digest, n.Name);
        digest = MixStr(digest, n.Path);
        digest = MixStr(digest, n.Indent);
        (count, digest) = Walk(n.Children, count, digest);
    }
    return (count, digest);
}

static (ulong Nodes, ulong Digest) BenchPass(List<string> texts, int iters, ulong nodes, ulong digest) {
    for (var it = 0; it < iters; it++) {
        foreach (var text in texts) {
            switch (DslOutline.TryBuild(text)) {
                case DslOutline outline:
                    (nodes, digest) = Walk(outline.Roots, nodes, digest);
                    (nodes, digest) = Walk(outline.Declarations, nodes, digest);
                    break;
                case ParseFailure:
                    break;
            }
        }
    }
    return (nodes, digest);
}

static string RunBench(List<string> texts, int iters) {
    const ulong seed = 1469598103934665603UL;
    var warm = BenchPass(texts, 1, 0, seed);
    var sw = Stopwatch.StartNew();
    var result = BenchPass(texts, iters, 0, seed);
    sw.Stop();
    var ns = (ulong)(sw.Elapsed.TotalMilliseconds * 1_000_000.0);
    return $"nodes={result.Nodes} digest={result.Digest:x16} warm={warm.Nodes} ns={ns}\n";
}

static (ulong Tokens, ulong Digest) TokensPass(List<string> texts, int iters, ulong tokens, ulong digest) {
    for (var it = 0; it < iters; it++) {
        foreach (var text in texts) {
            switch (DslTokenReader.TryReadAll(text)) {
                case TokenList { Tokens: var list }:
                    tokens += (ulong)list.Count;
                    foreach (var t in list) {
                        digest = Mix(digest, (ulong)t.Start);
                        digest = Mix(digest, (ulong)t.Length);
                        digest = Mix(digest, (ulong)t.Line);
                        digest = Mix(digest, (ulong)t.Col);
                        digest = MixStr(digest, KindName(t.Kind));
                    }
                    break;
                case TokenReadFailure:
                    break;
            }
        }
    }
    return (tokens, digest);
}

static string RunBenchTokens(List<string> texts, int iters) {
    const ulong seed = 1469598103934665603UL;
    var warm = TokensPass(texts, 1, 0, seed);
    var sw = Stopwatch.StartNew();
    var result = TokensPass(texts, iters, 0, seed);
    sw.Stop();
    var ns = (ulong)(sw.Elapsed.TotalMilliseconds * 1_000_000.0);
    return $"tokens={result.Tokens} digest={result.Digest:x16} warm={warm.Tokens} ns={ns}\n";
}

if (args.Length < 2) {
    Console.Error.WriteLine("usage: OutlineHarness dump <file> | corpus <file>... | bench <iters> <file>...");
    return 2;
}

switch (args[0]) {
    case "dump" when args.Length == 2:
        Console.Out.Write(DumpDocument(File.ReadAllText(args[1])));
        return 0;
    case "corpus": {
        var sb = new StringBuilder();
        for (var i = 1; i < args.Length; i++) {
            sb.Append("F ").Append(args[i]).Append('\n');
            sb.Append(DumpDocument(File.ReadAllText(args[i])));
        }
        Console.Out.Write(sb.ToString());
        return 0;
    }
    case "bench" or "bench-tokens" when args.Length >= 3: {
        var iters = int.Parse(args[1]);
        var texts = new List<string>();
        for (var i = 2; i < args.Length; i++)
            texts.Add(File.ReadAllText(args[i]));
        Console.Out.Write(args[0] == "bench" ? RunBench(texts, iters) : RunBenchTokens(texts, iters));
        return 0;
    }
    default:
        Console.Error.WriteLine("usage: OutlineHarness dump <file> | corpus <file>... | bench <iters> <file>...");
        return 2;
}
