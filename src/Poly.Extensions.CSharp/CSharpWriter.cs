using System.Collections.Frozen;
using System.Globalization;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Runtime.Support;
using Poly.Grammar;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection.CommonLanguageRuntime;
namespace Poly.Extensions.CSharp;

/// <summary>
/// Prints Poly Syntax AST nodes as C# source through the <see cref="CSharpGrammar"/>
/// table — the write half of the C# language surface. Declarations and statements
/// print by looking up their rule + pattern and emitting the pattern's fixed
/// skeleton around runtime content; expression wording (operators, grouping, type
/// spelling) is composed by the writer because it is content, not table structure.
///
/// This replaces the former StringBuilder-only generator. Output is validated
/// against Roslyn and read back by <see cref="CSharpReader"/> in the test suite.
/// </summary>
public sealed class CSharpWriter {
    private readonly AnalysisResult? _analysisResult;
    private readonly Stack<Dictionary<string, bool>> _parameterOptionality = new();
    private readonly Func<string, string>? _memberNameMap;
    private readonly bool _applyReplacements;
    private readonly bool _simplifyGenerated;
    private readonly string? _defaultTypeNamespace;
    private readonly IReadOnlySet<string>? _domainTypeNames;
    private bool _shortenCollections;
    private readonly Stack<LocalScope> _declScopes = new();
    private readonly Stack<HashSet<string>> _typeMemberScopes = new();
    private readonly HashSet<string> _emittedTypeNames = new(StringComparer.Ordinal);
    private string? _currentNamespace;
    private bool _fuseUndeclaredName;
    private bool _insideUnchecked;
    private int _statementIndent;

    /// <summary>Creates a writer without analysis metadata. Some type-aware
    /// features (e.g. resolved member names) may be unavailable.</summary>
    public CSharpWriter() {
    }

    /// <summary>Creates a writer with semantic analysis results for
    /// type-aware code generation.</summary>
    public CSharpWriter(AnalysisResult analysisResult) {
        ArgumentNullException.ThrowIfNull(analysisResult);
        _analysisResult = analysisResult;
    }

    public CSharpWriter(Func<string, string> memberNameMap) : this(memberNameMap, typeNamespace: null) {
    }

    /// <summary>Creates a writer that knows the namespace of generated domain types, so a type
    /// reference shadowed by a member or local can be qualified with that namespace.</summary>
    public CSharpWriter(Func<string, string> memberNameMap, string? typeNamespace)
        : this(memberNameMap, typeNamespace, domainTypeNames: null) {
    }

    /// <summary>Creates a writer with the generated domain's type names; an unqualified reference
    /// to one of those resolves to the domain namespace even when a BCL/runtime type shares its name.</summary>
    public CSharpWriter(
        Func<string, string> memberNameMap, string? typeNamespace, IReadOnlySet<string>? domainTypeNames) {
        ArgumentNullException.ThrowIfNull(memberNameMap);
        _memberNameMap = memberNameMap;
        _defaultTypeNamespace = typeNamespace;
        _domainTypeNames = domainTypeNames;
        _simplifyGenerated = true;
    }

    internal CSharpWriter(
        AnalysisResult analysisResult, Func<string, string>? memberNameMap, string? typeNamespace = null,
        IReadOnlySet<string>? domainTypeNames = null) : this(analysisResult) {
        _memberNameMap = memberNameMap;
        _defaultTypeNamespace = typeNamespace;
        _domainTypeNames = domainTypeNames;
        _simplifyGenerated = true;
    }

    internal CSharpWriter(bool simplifyGenerated) {
        _simplifyGenerated = simplifyGenerated;
    }

    private string MemberName(string name) => _memberNameMap?.Invoke(name) ?? name;

    /// <summary>Prints with analysis metadata and substitutes each analyzed node replacement (used for folded-node display).</summary>
    internal CSharpWriter(AnalysisResult analysisResult, bool applyReplacements) : this(analysisResult) {
        _applyReplacements = applyReplacements;
    }

    /// <summary>Prints a single AST node as a statement (expression nodes print
    /// as expression statements).</summary>
    public string Write(Node node) {
        ArgumentNullException.ThrowIfNull(node);
        _shortenCollections = false;
        return WithDeclScope(() => {
            var previousNamespace = _currentNamespace;
            _currentNamespace = _defaultTypeNamespace;
            var sb = new StringBuilder();
            try {
                WriteStatement(sb, node, 0);
                return sb.ToString().TrimEnd();
            }
            finally {
                _currentNamespace = previousNamespace;
            }
        });
    }

    /// <summary>Prints a single expression node as a C# expression without a
    /// statement wrapper or terminator.</summary>
    internal string WriteExpression(Node node) {
        ArgumentNullException.ThrowIfNull(node);
        _shortenCollections = false;
        return WithDeclScope(() => {
            var previousNamespace = _currentNamespace;
            _currentNamespace = _defaultTypeNamespace;
            try {
                return Expr(node);
            }
            finally {
                _currentNamespace = previousNamespace;
            }
        });
    }

    /// <summary>Prints a complete compilation unit: a generated-file banner, one
    /// nullable directive, usings (explicit plus inferred from the printed body,
    /// System-first), file-scoped namespace, top-level statements, and types. The
    /// banner lets the reader treat the header as trivia, so
    /// <c>Write(Read(x))</c> is stable.</summary>
    public string Write(CompilationUnitNode unit) {
        ArgumentNullException.ThrowIfNull(unit);
        _shortenCollections = _simplifyGenerated;
        return WithDeclScope(() => {
            var previousNamespace = _currentNamespace;
            _currentNamespace = unit.Namespace ?? _defaultTypeNamespace;
            var body = new StringBuilder();
            try {
                return WriteUnitBody(unit, body);
            }
            finally {
                _currentNamespace = previousNamespace;
            }
        });
    }

    private string WriteUnitBody(CompilationUnitNode unit, StringBuilder body) {
        if (unit.TopLevelStatements != null) {
            _fuseUndeclaredName = true;
            foreach (var stmt in unit.TopLevelStatements) {
                WriteStatement(body, stmt, 0);
                body.AppendLine();
            }
            _fuseUndeclaredName = false;
            body.AppendLine();
        }
        foreach (var typeDef in unit.Types)
            _emittedTypeNames.Add(typeDef.Name);
        foreach (var typeDef in unit.Types) {
            WriteTypeDefinition(body, typeDef, 0);
            body.AppendLine();
        }
        var text = body.ToString().TrimEnd();

        var header = new StringBuilder();
        header.AppendLine(GeneratedFileBanner);
        header.AppendLine();
        header.AppendLine("#nullable enable");
        header.AppendLine();
        var usings = UnitUsings(unit.Usings, text, unit.Namespace, _simplifyGenerated);
        foreach (var usingNs in usings)
            header.AppendLine(Render("using", "directive", usingNs));
        if (usings.Count > 0)
            header.AppendLine();
        if (unit.Namespace != null) {
            ValidateDottedName(unit.Namespace, "namespace");
            header.AppendLine(Render("namespace", "file-scoped", unit.Namespace));
            header.AppendLine();
        }
        return header.Append(text).ToString().TrimEnd();
    }

    /// <summary>
    /// Prints one compilation unit holding several block-scoped namespaces: one banner, one
    /// nullable directive, one merged using set, then each namespace and its types. The
    /// single-unit export combines the domain namespace and the generated <c>Poly.Runtime</c>
    /// support block this way; the reader stays file-scoped-only.
    /// </summary>
    internal string WriteBlockUnit(
        IReadOnlyList<(string Namespace, IReadOnlyList<TypeDefinitionNode> Types)> blocks,
        IReadOnlyList<string> usings) {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(usings);
        _shortenCollections = _simplifyGenerated;
        return WithDeclScope(() => {
            var previousNamespace = _currentNamespace;
            var body = new StringBuilder();
            foreach (var (ns, types) in blocks) {
                if (types.Count == 0)
                    continue;
                ValidateDottedName(ns, "namespace");
                _currentNamespace = ns;
                body.Append("namespace ").Append(ns).Append('\n').Append("{\n");
                foreach (var typeDef in types)
                    _emittedTypeNames.Add(typeDef.Name);
                foreach (var typeDef in types) {
                    WriteTypeDefinition(body, typeDef, 1);
                    body.AppendLine();
                }
                body.Append("}\n\n");
            }
            _currentNamespace = previousNamespace;
            var text = body.ToString().TrimEnd();
            var header = new StringBuilder();
            header.AppendLine(GeneratedFileBanner);
            header.AppendLine();
            header.AppendLine("#nullable enable");
            header.AppendLine();
            var merged = UnitUsings(usings, text, null, _simplifyGenerated);
            foreach (var usingNs in merged)
                header.AppendLine(Render("using", "directive", usingNs));
            if (merged.Count > 0)
                header.AppendLine();
            return header.Append(text).ToString().TrimEnd();
        });
    }

    /// <summary>The first line of every emitted compilation unit, and the marker
    /// <see cref="CSharpReader"/> consumes as header trivia.</summary>
    internal const string GeneratedFileBanner = "// <auto-generated/>";

    /// <summary>The explicit usings plus the ones the printed body needs, deduped
    /// and ordered System-first then ordinal. Every name is validated before it
    /// can reach the header.</summary>
    private static IReadOnlyList<string> UnitUsings(IReadOnlyList<string> explicitUsings, string body, string? @namespace, bool simplifyGenerated = true) {
        var names = new HashSet<string>(explicitUsings, StringComparer.Ordinal);
        if (UsesSystem(body))
            names.Add("System");
        if (UsesCollections(body))
            names.Add("System.Collections.Generic");
        if (@namespace != "Poly.Runtime"
            && (UsesConstraintFailure(body) || UsesDomainResult(body) || (simplifyGenerated && UsesRuntimeType(body))))
            names.Add("Poly.Runtime");
        if (UsesLinq(body))
            names.Add("System.Linq");
        if (body.Contains("Task<", StringComparison.Ordinal))
            names.Add("System.Threading.Tasks");
        if (body.Contains("CancellationToken", StringComparison.Ordinal))
            names.Add("System.Threading");
        var ordered = new List<string>(names);
        ordered.Sort(CompareUsings);
        foreach (var name in ordered)
            ValidateDottedName(name, "using");
        return ordered;
    }

    /// <summary>The one using comparator: <c>System</c> and its sub-namespaces sort
    /// before every other namespace, then ordinal.</summary>
    private static int CompareUsings(string left, string right) {
        var leftSystem = IsSystemNamespace(left);
        var rightSystem = IsSystemNamespace(right);
        if (leftSystem != rightSystem)
            return leftSystem ? -1 : 1;
        return string.CompareOrdinal(left, right);
    }

    private static bool IsSystemNamespace(string ns) =>
        ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal);

    /// <summary>Rejects a dotted name that would not print as the intended C#
    /// identifier sequence: an empty or non-identifier segment (<c>@</c>,
    /// <c>global::</c>, <c>=</c>) or a segment that is a C# keyword.</summary>
    private static void ValidateDottedName(string value, string kind) {
        if (value.Length == 0)
            throw InvalidDottedName(value, kind);
        foreach (var segment in value.Split('.')) {
            if (!IsIdentifierSegment(segment) || CSharpKeywords.Contains(segment))
                throw InvalidDottedName(value, kind);
        }
    }

    internal static bool IsIdentifierSegment(string segment) {
        if (segment.Length == 0)
            return false;
        if (segment[0] != '_' && !char.IsAsciiLetter(segment[0]))
            return false;
        for (var index = 1; index < segment.Length; index++) {
            if (segment[index] != '_' && !char.IsAsciiLetterOrDigit(segment[index]))
                return false;
        }
        return true;
    }

    internal static bool IsKeyword(string segment) => CSharpKeywords.Contains(segment);

    private static InvalidOperationException InvalidDottedName(string value, string kind) =>
        new($"Invalid {kind} name '{value}': expected dotted C# identifiers with no '@', 'global::', '=', 'static', or keyword segment. "
            + "Contextual keywords (for example 'file' or 'record') are rejected too until E-10 escapes them.");

    /// <summary>Prints type definitions with the standard header.</summary>
    public string Write(IReadOnlyList<TypeDefinitionNode> typeDefs) => Write(typeDefs, testStatements: null);

    /// <summary>Prints optional leading statements (test scaffolding) followed by
    /// type definitions.</summary>
    public string Write(IReadOnlyList<TypeDefinitionNode> typeDefs, IReadOnlyList<Node>? testStatements) {
        ArgumentNullException.ThrowIfNull(typeDefs);
        _shortenCollections = _simplifyGenerated;
        return WithDeclScope(() => {
            var previousNamespace = _currentNamespace;
            _currentNamespace = _defaultTypeNamespace;
            var body = new StringBuilder();
            try {
                if (testStatements is not null) {
                    _fuseUndeclaredName = true;
                    foreach (var stmt in testStatements) {
                        WriteStatement(body, stmt, 0);
                        body.AppendLine();
                    }
                    _fuseUndeclaredName = false;
                    body.AppendLine();
                }
                foreach (var typeDef in typeDefs)
                    _emittedTypeNames.Add(typeDef.Name);
                foreach (var typeDef in typeDefs) {
                    WriteTypeDefinition(body, typeDef, 0);
                    body.AppendLine();
                }

                var text = body.ToString().TrimEnd();
                return text.Length == 0 ? "#nullable enable" : Header(text) + text;
            }
            finally {
                _currentNamespace = previousNamespace;
            }
        });
    }

    /// <summary>The type-list header (R-03b / A6): the System group, one blank line, the
    /// Poly group, one blank line, then the body. A group appears only when one of its
    /// identifiers is present, and with neither group the header is the nullable
    /// directive alone. The order is written here on purpose — the groups are separated,
    /// which <see cref="CompareUsings"/> cannot express.</summary>
    private string Header(string text) {
        var system = UsesSystem(text);
        var collections = UsesCollections(text);
        var constraintFailure = UsesConstraintFailure(text);
        var domainResult = UsesDomainResult(text);

        var header = new StringBuilder("#nullable enable\n");
        var usesTasks = text.Contains("Task<", StringComparison.Ordinal);
        var usesCancellation = text.Contains("CancellationToken", StringComparison.Ordinal);
        if (system || collections || usesTasks || usesCancellation) {
            if (system)
                header.AppendLine("using System;");
            if (collections)
                header.AppendLine("using System.Collections.Generic;");
            if (usesTasks)
                header.AppendLine("using System.Threading.Tasks;");
            if (usesCancellation)
                header.AppendLine("using System.Threading;");
            header.AppendLine();
        }
        if (constraintFailure || domainResult || (_simplifyGenerated && UsesRuntimeType(text))) {
            header.AppendLine("using Poly.Runtime;");
            header.AppendLine();
        }
        if (UsesLinq(text)) {
            header.AppendLine("using System.Linq;");
            header.AppendLine();
        }
        return header.ToString();
    }

    private string WithDeclScope(Func<string> write) {
        _declScopes.Clear();
        _typeMemberScopes.Clear();
        _emittedTypeNames.Clear();
        _fuseUndeclaredName = false;
        _insideUnchecked = false;
        _declScopes.Push(new LocalScope());
        try {
            return write();
        }
        finally {
            _declScopes.Clear();
            _typeMemberScopes.Clear();
            _emittedTypeNames.Clear();
            _fuseUndeclaredName = false;
            _insideUnchecked = false;
        }
    }

    /// <summary>One lexical scope of printed locals: source name to the name it prints as. A block
    /// may shadow an outer local in this AST and not in C# (CS0136), so a declaration whose name an
    /// enclosing scope already uses prints a deterministic suffix instead.</summary>
    private sealed class LocalScope {
        public Dictionary<string, string> Names { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ShadowNames { get; } = new(StringComparer.Ordinal);
    }

    private bool DeclaredHere(string name) =>
        _declScopes.Count > 0 && _declScopes.Peek().Names.ContainsKey(name);

    private void MarkDeclared(string name) => MarkDeclared(name, name);

    private void MarkDeclared(string name, string printed) {
        if (_declScopes.Count == 0)
            _declScopes.Push(new LocalScope());
        _declScopes.Peek().Names[name] = printed;
    }

    /// <summary>Records a local's declaration in the current scope and returns the name it prints
    /// as: the source name, or <c>name_2</c>, <c>name_3</c>… when an enclosing scope already uses
    /// the name. The VM executes the shadowing, so the writer renames rather than refusing.</summary>
    private string DeclareLocal(string name) {
        var printed = name;
        if (Visible(name)) {
            var ordinal = 2;
            while (Visible(name + "_" + ordinal))
                ordinal++;
            printed = name + "_" + ordinal;
        }
        MarkDeclared(name, printed);
        MarkShadowedValue(printed);
        return printed;
    }

    private void MarkShadowedValue(string name) {
        if (_declScopes.Count == 0)
            _declScopes.Push(new LocalScope());
        _declScopes.Peek().ShadowNames.Add(name);
    }

    private bool Visible(string name) {
        foreach (var scope in _declScopes) {
            if (scope.Names.ContainsKey(name) || scope.Names.ContainsValue(name))
                return true;
        }
        return false;
    }

    /// <summary>The name a local prints as: the nearest declaring scope's mapping, or the source
    /// name when no printed local declares it (a parameter, a field, an undeclared name).</summary>
    private string LocalText(string name) {
        foreach (var scope in _declScopes) {
            if (scope.Names.TryGetValue(name, out var printed))
                return printed;
        }
        return name;
    }

    // ── printer plumbing ─────────────────────────────────────────────────────

    /// <summary>Prints a named pattern. Positional content strings land on the
    /// pattern's content positions (unnamed values, refs, repeats, optionals) in
    /// element order; named holes come from <paramref name="fills"/>.</summary>
    private static string Render(string rule, string pattern, params string?[] content) =>
        CSharpLanguage.Printer.Render(rule, pattern, content);

    private static string Render(string rule, string pattern, IReadOnlyDictionary<string, string> fills, params string?[] content) =>
        CSharpLanguage.Printer.Render(rule, pattern, fills, content);

    private static IReadOnlyDictionary<string, string> Braces() => Fills.Of(("open", "{"), ("close", "}"));

    /// <summary>The text a comment statement prints: <c>// body</c> or <c>/* body */</c>.</summary>
    private static string CommentText(Comment comment) =>
        comment.IsBlock ? $"/* {comment.Text} */" : $"// {comment.Text}";

    private static string Pad(int indent) => new(' ', indent * 4);

    // ── statements ───────────────────────────────────────────────────────────

    private void WriteStatement(StringBuilder sb, Node node, int indent) {
        _statementIndent = indent;
        if (_simplifyGenerated && node is IfStatement guard
            && TrySimplifiedArgumentNull(guard, out var simplified)) {
            sb.Append(Pad(indent));
            sb.AppendLine(simplified);
            return;
        }
        if (_simplifyGenerated && node is Block locked
            && TrySimplifiedLock(locked, out var lockGate, out var lockBody)) {
            sb.Append(Pad(indent));
            sb.AppendLine($"lock ({Expr(lockGate)})");
            sb.AppendLine(BlockText(lockBody, indent));
            return;
        }
        if (_applyReplacements && _analysisResult?.GetEffectiveNode(node) is { } effective && !ReferenceEquals(effective, node)) {
            WriteStatement(sb, effective, indent);
            return;
        }
        switch (node) {
            case AttributedNode attrNode:
                WriteAttributes(sb, attrNode.Attributes, indent);
                WriteStatement(sb, attrNode.Inner, indent);
                return;
            case MethodDefinitionNode method:
                WriteLocalFunction(sb, method, indent);
                return;
            case TypeDefinitionNode typeDef:
                WriteTypeDefinition(sb, typeDef, indent);
                return;
            case ConstructorDefinitionNode ctor:
                sb.AppendLine(ConstructorText(ctor, indent, "ctor"));
                return;
            case PropertyDefinitionNode prop:
                sb.AppendLine(PropertyText(prop, indent));
                return;
            case FieldDefinitionNode field:
                sb.AppendLine(FieldText(field, indent));
                return;
            case Assignment assign:
                sb.Append(Pad(indent));
                sb.AppendLine(AssignmentStatementText(assign));
                return;
            case Block block:
                sb.AppendLine(BlockText(block, indent));
                return;
            case IfStatement ifStmt:
                if (!TryWriteGuardChain(sb, ifStmt, indent)) {
                    sb.Append(Pad(indent));
                    sb.AppendLine(IfText(ifStmt, indent));
                }
                return;
            case WhileLoop whileLoop:
                sb.Append(Pad(indent));
                sb.AppendLine(WhileText(whileLoop, indent));
                return;
            case DoWhileLoop doWhile:
                sb.Append(Pad(indent));
                sb.AppendLine(DoWhileText(doWhile, indent));
                return;
            case ForLoop forLoop:
                sb.Append(Pad(indent));
                sb.AppendLine(ForText(forLoop, indent));
                return;
            case ForEachLoop forEach:
                sb.Append(Pad(indent));
                sb.AppendLine(ForEachText(forEach, indent));
                return;
            case SwitchStatement switchStmt:
                sb.Append(Pad(indent));
                sb.AppendLine(SwitchText(switchStmt, indent));
                return;
            case TryCatchFinally tryCatch:
                sb.AppendLine(TryText(tryCatch, indent));
                return;
            case UsingStatement usingStmt:
                sb.Append(Pad(indent));
                sb.AppendLine(UsingText(usingStmt, indent));
                return;
            case BreakStatement:
                sb.Append(Pad(indent));
                sb.AppendLine(Render("statement", "break"));
                return;
            case ContinueStatement:
                sb.Append(Pad(indent));
                sb.AppendLine(Render("statement", "continue"));
                return;
            case YieldStatement yieldStmt:
                sb.Append(Pad(indent));
                sb.AppendLine(yieldStmt.Value is null
                    ? Render("statement", "yield-break")
                    : Render("statement", "yield-return", " " + Expr(yieldStmt.Value)));
                return;
            case GotoStatement gotoStmt:
                sb.Append(Pad(indent));
                sb.AppendLine(Render("statement", "goto", Fills.Of(("target", gotoStmt.Target))));
                return;
            case LabelDeclaration label:
                sb.Append(Pad(indent));
                sb.AppendLine(Render("statement", "label",
                    Fills.Of(("label", label.Name), ("colon", ":")), "\n" + StatementText(label.Statement, indent)));
                return;
            case Return ret:
                sb.Append(Pad(indent));
                sb.AppendLine(Render("statement", "return", ret.Value is null ? null : " " + Expr(ret.Value)));
                return;
            case ThrowStatement throwStmt:
                sb.Append(Pad(indent));
                sb.AppendLine(throwStmt.IsRethrow
                    ? Render("statement", "throw-bare")
                    : Render("statement", "throw", " " + Expr(throwStmt.Exception)));
                return;
            case Variable variable:
                sb.Append(Pad(indent));
                sb.AppendLine(ExpressionStatementText(variable));
                return;
            case Comment comment:
                sb.Append(Pad(indent));
                sb.AppendLine(CommentText(comment));
                return;
            default:
                sb.Append(Pad(indent));
                sb.AppendLine(ExpressionStatementText(node));
                return;
        }
    }

    /// <summary>An expression in statement position, where its value is discarded. A
    /// statement-expression prints bare; any other value prints as a discard assignment, which
    /// evaluates it even though C# has no statement form for it. A lambda is the exception: a
    /// discard gives it no type to convert to, so it fails closed.</summary>
    private string ExpressionStatementText(Node node) {
        if (node is Lambda)
            return Unprintable(node, "a lambda has no statement form; its value needs a consumer that gives it a type");
        return Render("statement", "expr-stmt",
            node is Assignment or Invoke or New or NewArray or Await or ThrowExpression
                ? Expr(node)
                : "_ = " + Expr(node));
    }

    private string StatementText(Node node, int indent) {
        var sb = new StringBuilder();
        WriteStatement(sb, node, indent);
        return sb.ToString().TrimEnd('\n', '\r');
    }

    private string BlockText(Block block, int indent) {
        if (_simplifyGenerated && TrySimplifiedLock(block, out var gate, out var lockedBody))
            return Pad(indent) + $"lock ({Expr(gate)})" + "\n" + BlockText(lockedBody, indent);
        if (block.Nodes.Count == 0 && block.Variables.Count == 0)
            return Pad(indent) + Render("block", "block", Braces(), " ");
        return Pad(indent) + Render("block", "block", Braces(),
            "\n" + BlockInner(block, indent) + Pad(indent));
    }

    private string BlockInner(Block block, int indent) {
        var inner = new StringBuilder();
        _declScopes.Push(new LocalScope());
        var fused = new Dictionary<Variable, string>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        foreach (var v in block.Variables) {
            if (v is not Variable variable)
                continue;
            var printed = DeclareLocal(variable.Name);
            if (variable.IsOut && (variable.OutVar || variable.OutType is not null))
                continue;
            var assignIndex = -1;
            for (var i = 0; i < block.Nodes.Count; i++) {
                if (block.Nodes[i] is Assignment a && ReferenceEquals(a.Destination, variable)) {
                    assignIndex = i;
                    break;
                }
            }
            if (assignIndex >= 0 && !MentionsVariableBefore(block, variable, assignIndex))
                fused[variable] = printed;
            else {
                inner.Append(Pad(indent + 1));
                inner.AppendLine(DeclaredLocalText(variable, block, printed));
            }
        }
        for (var i = 0; i < block.Nodes.Count; i++) {
            var node = block.Nodes[i];
            if (i != block.Nodes.Count - 1 && _analysisResult != null && _analysisResult.CanElide(node))
                continue;
            if (node is Assignment a
                && a.Destination is Variable dest
                && fused.Remove(dest, out var printed)
                && !MentionsVariableBefore(block, dest, i)) {
                inner.Append(Pad(indent + 1));
                inner.Append(FusedDeclarationText(dest, printed, a.Value));
                inner.AppendLine();
                continue;
            }
            WriteStatement(inner, node, indent + 1);
        }
        _declScopes.Pop();
        return inner.ToString();
    }

    private string DeclaredLocalText(Variable variable, Block block, string printed) {
        if (variable.DeclaredType is { } declared) {
            var type = TypeText(declared);
            return Render("statement", variable.IsConst ? "const-decl" : "typed-decl",
                Fills.Of(("name", EscapeIdent(printed))), type, $"default({type})");
        }
        return $"var {EscapeIdent(printed)} = default({TypeNameForVariable(variable, block)});";
    }

    private string FusedDeclarationText(Variable variable, string printed, Node value) {
        if (variable.DeclaredType is { } declared) {
            var declaredText = TypeText(declared);
            var valueText = value is TypeCast { IsTypeAnnotation: true } cast
                && string.Equals(TypeText(cast.TargetTypeReference), declaredText, StringComparison.Ordinal)
                ? Expr(cast.Operand)
                : Expr(value);
            return Render("statement", variable.IsConst ? "const-decl" : "typed-decl",
                Fills.Of(("name", EscapeIdent(printed))), declaredText, valueText);
        }
        if (variable.IsConst) {
            if (value is Constant { Value: { } literal }) {
                return Render("statement", "const-decl", Fills.Of(("name", EscapeIdent(printed))),
                    TypeText(TypeReference.To(literal.GetType())), Expr(value));
            }
            if (value is TypeCast { Operand: Constant, TargetTypeReference: { } type } cast) {
                return Render("statement", "const-decl", Fills.Of(("name", EscapeIdent(printed))),
                    TypeText(type), Expr(cast.Operand));
            }
        }
        return Render("statement", "var-decl", Fills.Of(("name", EscapeIdent(printed))), Expr(value));
    }

    private static bool MentionsVariableBefore(Block block, Variable variable, int exclusiveEnd) {
        for (var i = 0; i < exclusiveEnd; i++) {
            if (MentionsVariable(block.Nodes[i], variable))
                return true;
        }
        return false;
    }

    private static bool MentionsVariable(Node node, Variable variable) {
        if (ReferenceEquals(node, variable))
            return true;
        if (node is Assignment a && ReferenceEquals(a.Destination, variable))
            return true;
        return node.AnyChild(child => MentionsVariable(child, variable));
    }

    private string TypeNameForVariable(Variable variable, Block block) {
        var td = _analysisResult?.GetResolvedType(variable);
        if (td is not null) {
            var runtime = td.GetRuntimeType();
            if (runtime is not null)
                return RuntimeTypeText(runtime);
            if (!string.IsNullOrEmpty(td.Name)) {
                var definitionName = td.Name.Replace('`', '_');
                return IsShadowed(SimpleTypeName(definitionName))
                    ? QualifyShadowed(StripGenericArity(td.FullName), SimpleTypeName(definitionName), null)
                    : definitionName;
            }
        }
        var inferred = InferTypeNameFromFirstAssignment(block, variable);
        if (inferred is not null)
            return inferred;
        if (block.Nodes.Any(node => ReadsVariable(node, variable)))
            return Unprintable(variable,
                "a declared local with no resolved type and no inferable first assignment is read");
        return "object";
    }

    /// <summary>True when <paramref name="variable"/> is used as a value, not only written.
    /// An assignment's destination is a write; everything else that names the variable
    /// reads it.</summary>
    private static bool ReadsVariable(Node node, Variable variable) {
        if (ReferenceEquals(node, variable))
            return true;
        if (node is Assignment assign && ReferenceEquals(assign.Destination, variable))
            return ReadsVariable(assign.Value, variable);
        return node.AnyChild(child => ReadsVariable(child, variable));
    }

    private string? InferTypeNameFromFirstAssignment(Node node, Variable variable) {
        if (node is Assignment a && ReferenceEquals(a.Destination, variable))
            return InferTypeNameFromValue(a.Value);
        foreach (var child in node.Children) {
            var inferred = InferTypeNameFromFirstAssignment(child, variable);
            if (inferred is not null)
                return inferred;
        }
        return null;
    }

    private string? InferTypeNameFromValue(Node value) => value switch {
        Constant { Value: not null } c => RuntimeTypeText(c.Value.GetType()),
        New n => TypeRefName(n.Type),
        NewArray arr => (TypeRefName(arr.ElementType) ?? "object") + "[]",
        TypeCast tc => TypeRefName(tc.TargetTypeReference),
        TypeAs ta => TypeRefName(ta.TargetTypeReference),
        _ => null,
    };

    private string? TypeRefName(Node? type) => type switch {
        TypeDefinitionReference t when CSharpTypeNames.SpellingOf(t.TypeDefinition) is { } spelled => GroundTypeText(t, spelled),
        NamedTypeReference n => NamedTypeText(n, asArgument: false),
        TypeReference t => TypeReferenceTypeText(t),
        OptionalTypeReference o => (TypeRefName(o.InnerType) ?? "object") + "?",
        CollectionTypeReference { Kind: CollectionKind.Array } c =>
            (TypeRefName(c.ElementType) ?? "object") + "[]",
        CollectionTypeReference c => CollectionTypeText(
            c.Kind == CollectionKind.Set ? "ISet" : "List",
            c.Kind == CollectionKind.Set ? "System.Collections.Generic.ISet" : "System.Collections.Generic.List",
            c.ElementType),
        _ => null,
    };

    /// <summary>A runtime CLR type rendered with a shadowed simple name qualified.</summary>
    private string RuntimeTypeText(Type type) {
        if (type.IsArray) {
            var element = type.GetElementType();
            return element is null ? "object[]" : RuntimeTypeText(element) + "[]";
        }
        var nullable = Nullable.GetUnderlyingType(type);
        if (nullable is not null)
            return RuntimeTypeText(nullable) + "?";
        if (type.IsGenericType) {
            var raw = type.Name;
            var tick = raw.IndexOf('`');
            var head = tick >= 0 ? raw[..tick] : raw;
            var headText = IsShadowed(head)
                ? MakeAbsolute(StripGenericArity(ClrTypeName(type.GetGenericTypeDefinition())))
                : head;
            return headText + "<" + string.Join(", ", type.GetGenericArguments().Select(RuntimeTypeText)) + ">";
        }
        var text = ToCSharpTypeName(type);
        if (CSharpKeywords.Contains(text))
            return text;
        return IsShadowed(SimpleTypeName(text)) ? MakeAbsolute(ClrTypeName(type)) : text;
    }

    private static string ToCSharpTypeName(Type type) {
        if (type.IsArray) {
            var elem = type.GetElementType();
            return elem is null ? "object[]" : $"{ToCSharpTypeName(elem)}[]";
        }
        var nullable = Nullable.GetUnderlyingType(type);
        if (nullable is not null)
            return $"{ToCSharpTypeName(nullable)}?";
        if (type.IsGenericType) {
            var raw = type.Name;
            var tick = raw.IndexOf('`');
            var head = tick >= 0 ? raw[..tick] : raw;
            var args = type.GetGenericArguments().Select(ToCSharpTypeName);
            return $"{head}<{string.Join(", ", args)}>";
        }
        return Type.GetTypeCode(type) switch {
            TypeCode.Boolean => "bool",
            TypeCode.Byte => "byte",
            TypeCode.SByte => "sbyte",
            TypeCode.Int16 => "short",
            TypeCode.UInt16 => "ushort",
            TypeCode.Int32 => "int",
            TypeCode.UInt32 => "uint",
            TypeCode.Int64 => "long",
            TypeCode.UInt64 => "ulong",
            TypeCode.Single => "float",
            TypeCode.Double => "double",
            TypeCode.Decimal => "decimal",
            TypeCode.Char => "char",
            TypeCode.String => "string",
            _ => type == typeof(object) ? "object" : ClrTypeName(type),
        };
    }

    /// <summary>The text a CLR type prints as: a C# spelling for a generic or <c>object</c>, a full name otherwise.</summary>
    private static string ClrTypeText(Type type) =>
        type.IsGenericType || type == typeof(object) ? ToCSharpTypeName(type) : EscapeTypeName(ClrTypeName(type));

    /// <summary>A CLR type's own name with the reflection nesting separator written as the dot
    /// C# requires: <c>Outer+Inner</c> is <c>Outer.Inner</c>.</summary>
    private static string ClrTypeName(Type type) => (type.FullName ?? type.Name).Replace('+', '.');

    /// <summary>
    /// Prints a chain of terminating branches as guard clauses: when a branch returns, the
    /// following <c>else if</c>/<c>else</c> becomes a sibling, removing the nested else pyramid (#1582).
    /// </summary>
    private bool TryWriteGuardChain(StringBuilder sb, IfStatement ifStmt, int indent) {
        if (!_simplifyGenerated || ifStmt.ElseBranch is null || !Terminates(ifStmt.ThenBranch))
            return false;
        Node elseBranch = ifStmt;
        while (elseBranch is IfStatement current) {
            if (current.ElseBranch is not null && !Terminates(current.ThenBranch)) {
                sb.Append(Pad(indent));
                sb.AppendLine(IfText(current, indent));
                return true;
            }
            var body = _analysisResult is null || !_analysisResult.CanElide(current.ThenBranch)
                ? BodyText(current.ThenBranch, indent)
                : "\n" + Pad(indent) + Render("block", "block", Braces(), " ");
            sb.Append(Pad(indent));
            sb.AppendLine(Render("statement", "if", Expr(current.Condition), body, null));
            if (current.ElseBranch is null)
                return true;
            elseBranch = current.ElseBranch;
            while (elseBranch is Block { Variables.Count: 0, Nodes: [IfStatement onlyIf] })
                elseBranch = onlyIf;
        }
        var block = BodyText(elseBranch, indent);
        if (block.StartsWith("\n", StringComparison.Ordinal))
            block = block[1..];
        sb.AppendLine(block);
        return true;
    }

    private string IfText(IfStatement ifStmt, int indent) {
        var body = _analysisResult is null || !_analysisResult.CanElide(ifStmt.ThenBranch)
            ? BodyText(ifStmt.ThenBranch, indent)
            : "\n" + Pad(indent) + Render("block", "block", Braces(), " ");
        var elseText = ifStmt.ElseBranch is null ? null : ElseText(ifStmt.ElseBranch, indent);
        return Render("statement", "if", Expr(ifStmt.Condition), body, elseText);
    }

    private string ElseText(Node elseBranch, int indent) {
        if (elseBranch is IfStatement elseIf)
            return "\n" + Pad(indent) + Render("else", "else", IfText(elseIf, indent));
        return "\n" + Pad(indent) + Render("else", "else", BodyText(elseBranch, indent));
    }

    private string BodyText(Node body, int indent) {
        if (body is Block block)
            return "\n" + BlockText(block, indent);
        var inner = new StringBuilder();
        WriteStatement(inner, body, indent + 1);
        return "\n" + Pad(indent) + Render("block", "block", Braces(), "\n" + inner + Pad(indent));
    }

    private string WhileText(WhileLoop whileLoop, int indent) =>
        Render("statement", "while", Expr(whileLoop.Condition), BodyText(whileLoop.Body, indent));

    private string DoWhileText(DoWhileLoop doWhile, int indent) =>
        Render("statement", "do",
            BodyText(doWhile.Body, indent) + "\n" + Pad(indent),
            Expr(doWhile.Condition));

    private string ForText(ForLoop forLoop, int indent) {
        _declScopes.Push(new LocalScope());
        try {
            // A declaration initializer (`for (var i = 0; …)`) owns a loop-local variable and
            // prints through the for-init declaration pattern; a plain assignment initializer
            // writes one declared in an enclosing scope and prints as an expression.
            string? init;
            if (forLoop.DeclaredVariables is { Count: > 0 } declared
                && forLoop.Initializer is Assignment { Destination: Variable v } declaration
                && declared.Any(d => ReferenceEquals(d, v))) {
                init = v.DeclaredType is { } declaredType
                    ? Render("for-init", "typed-decl",
                        Fills.Of(("name", EscapeIdent(DeclareLocal(v.Name)))), TypeText(declaredType), Expr(declaration.Value))
                    : Render("for-init", "var-decl",
                        Fills.Of(("name", EscapeIdent(DeclareLocal(v.Name)))), Expr(declaration.Value));
            }
            else {
                init = forLoop.Initializer != null && (_analysisResult is null || !_analysisResult.CanElide(forLoop.Initializer))
                    ? Expr(forLoop.Initializer) : null;
            }
            var condition = ForHeaderExpression(forLoop.Condition);
            var increment = forLoop.Increment != null && (_analysisResult is null || !_analysisResult.CanElide(forLoop.Increment))
                ? ForHeaderExpression(forLoop.Increment) : null;
            return Render("statement", "for", Fills.Of(("semi1", "; "), ("semi2", "; ")),
                init, condition, increment, BodyText(forLoop.Body, indent));
        }
        finally {
            _declScopes.Pop();
        }
    }

    /// <summary>Prints a <c>for</c> header expression. The condition and increment slots hold
    /// expressions, so a statement-shaped node, which has no expression form, rejects.</summary>
    private string? ForHeaderExpression(Node? node) {
        if (node is null)
            return null;
        if (node is Statement or Block)
            return Unprintable(node, "a for header slot holds one expression, and a statement or block has no expression form");
        return Expr(node);
    }

    private string ForEachText(ForEachLoop forEach, int indent) {
        _declScopes.Push(new LocalScope());
        try {
            var collection = Expr(forEach.Collection);
            if (collection.StartsWith('('))
                collection = " " + collection;
            return Render("statement", "foreach",
                Fills.Of(("name", EscapeIdent(DeclareLocal(forEach.LoopVariable.Name)))),
                forEach.DeclaredType is null
                    ? Render("foreach-decl", "var")
                    : Render("foreach-decl", "typed", TypeText(forEach.DeclaredType)),
                collection, BodyText(forEach.Body, indent));
        }
        finally {
            _declScopes.Pop();
        }
    }

    private string SwitchText(SwitchStatement switchStmt, int indent) {
        var cases = new StringBuilder();
        foreach (var caseNode in switchStmt.Cases) {
            cases.Append('\n');
            cases.Append(Pad(indent + 1));
            var label = " " + PatternNodeText(caseNode.Pattern);
            if (caseNode.Guard is { } guard)
                label += " " + Render("switch-when", "when", " " + Expr(guard));
            cases.Append(CaseText("case", "case-break", label, caseNode.Body, indent));
        }
        if (switchStmt.DefaultCase != null) {
            cases.Append('\n');
            cases.Append(Pad(indent + 1));
            cases.Append(CaseText("default", "default-break", null, switchStmt.DefaultCase, indent));
        }
        return Render("statement", "switch",
            Fills.Of(("open", "\n" + Pad(indent) + "{"), ("close", "}")),
            Expr(switchStmt.Value), cases.Length == 0 ? null : cases + "\n" + Pad(indent));
    }

    /// <summary>Prints a case, adding the terminating <c>break</c> the C# compiler requires
    /// unless the body already leaves the switch.</summary>
    private string CaseText(string pattern, string terminatingPattern, string? patternText, Node body, int indent) {
        var terminates = Terminates(body);
        var rule = terminates ? pattern : terminatingPattern;
        var bodyText = "\n" + StatementText(body, indent + 1) + (terminates ? "" : "\n" + Pad(indent + 1));
        return patternText is null
            ? Render("switch-case", rule, Fills.Of(("colon", ":")), bodyText)
            : Render("switch-case", rule, Fills.Of(("colon", ":")), patternText, bodyText);
    }

    private static bool Terminates(Node body) => body switch {
        Return or ThrowStatement or BreakStatement or ContinueStatement or GotoStatement => true,
        Block block => block.Nodes.Count > 0 && Terminates(block.Nodes[^1]),
        _ => false,
    };

    private string TryText(TryCatchFinally tryCatch, int indent) {
        var catches = new StringBuilder();
        if (tryCatch.CatchClauses != null) {
            foreach (var clause in tryCatch.CatchClauses) {
                var types = new List<Node?>();
                if (clause.AlsoCatches is { Count: > 0 } also) {
                    if (clause.ExceptionType is null)
                        throw new InvalidOperationException(
                            $"CSharpWriter cannot print catch clause {clause.Body.Id}: additional exception types need a primary exception type.");
                    types.Add(clause.ExceptionType);
                    types.AddRange(also);
                }
                else {
                    types.Add(clause.ExceptionType);
                }
                _declScopes.Push(new LocalScope());
                try {
                    if (clause.VariableName is not null)
                        MarkShadowedValue(clause.VariableName);
                    foreach (var exceptionType in types) {
                        catches.Append('\n');
                        catches.Append(Pad(indent));
                        var blockText = "\n" + BlockOrWrappedText(clause.Body, indent);
                        var filterText = clause.Filter is null
                            ? null
                            : " " + Render("catch-filter", "when", Fills.Of(("open", " ("), ("close", ")")), Expr(clause.Filter));
                        if (exceptionType is null && clause.VariableName is null) {
                            catches.Append(filterText is null
                                ? Render("catch", "bare", blockText)
                                : Render("catch", "when", filterText, blockText));
                            continue;
                        }
                        var decl = exceptionType != null
                            ? clause.VariableName != null
                                ? Render("catch-decl", "typed", Fills.Of(("name", EscapeIdent(clause.VariableName))), TypeText(exceptionType))
                                : Render("catch-decl", "typed-bare", TypeText(exceptionType))
                            : Render("catch-decl", "typed", Fills.Of(("name", EscapeIdent(clause.VariableName!))),
                                LocatedTypeName("Exception", "System"));
                        catches.Append(Render("catch", "catch", decl, filterText, blockText));
                    }
                }
                finally {
                    _declScopes.Pop();
                }
            }
        }
        var finallyText = tryCatch.FinallyBlock != null
            ? "\n" + Pad(indent) + Render("finally", "finally", "\n" + BlockOrWrappedText(tryCatch.FinallyBlock, indent))
            : null;
        return Pad(indent) + Render("statement", "try",
            "\n" + BlockOrWrappedText(tryCatch.TryBlock, indent), catches.ToString(), finallyText);
    }

    private string BlockOrWrappedText(Node body, int indent) =>
        body is Block block
            ? BlockText(block, indent)
            : Pad(indent) + Render("block", "block", Braces(),
                "\n" + StatementText(body, indent + 1) + "\n" + Pad(indent));

    private string UsingText(UsingStatement usingStmt, int indent) {
        if (usingStmt.IsDeclaration && usingStmt.Resource is Assignment { Destination: Variable declaration } declared) {
            _declScopes.Push(new LocalScope());
            try {
                MarkShadowedValue(declaration.Name);
                var head = Render("statement", "using-decl",
                    Fills.Of(("name", EscapeIdent(declaration.Name))), Expr(declared.Value));
                if (usingStmt.Body is Block block) {
                    var inner = BlockInner(block, indent - 1);
                    return inner.Length == 0 ? head : head + "\n" + inner.TrimEnd('\n', '\r');
                }
                return head + "\n" + StatementText(usingStmt.Body, indent);
            }
            finally {
                _declScopes.Pop();
            }
        }
        if (usingStmt.Resource is Assignment { Destination: Variable v } a) {
            _declScopes.Push(new LocalScope());
            try {
                MarkShadowedValue(v.Name);
                var resource = Render("using-resource", "declare", Fills.Of(("name", EscapeIdent(v.Name))), Expr(a.Value));
                return Render("statement", "using", resource, BodyText(usingStmt.Body, indent));
            }
            finally {
                _declScopes.Pop();
            }
        }
        return Render("statement", "using", Expr(usingStmt.Resource), BodyText(usingStmt.Body, indent));
    }

    // ── type definitions ─────────────────────────────────────────────────────

    private void WriteTypeDefinition(StringBuilder sb, TypeDefinitionNode typeDef, int indent, bool nested = false) {
        var previousNamespace = _currentNamespace;
        if (!string.IsNullOrEmpty(typeDef.Namespace))
            _currentNamespace = typeDef.Namespace;
        _typeMemberScopes.Push(CollectTypeMemberNames(typeDef));
        _emittedTypeNames.Add(typeDef.Name);
        try {
            WriteTypeDefinitionCore(sb, typeDef, indent, nested);
        }
        finally {
            _typeMemberScopes.Pop();
            _currentNamespace = previousNamespace;
        }
    }

    /// <summary>The simple names a member of <paramref name="typeDef"/> gives to its enclosing C# scope:
    /// properties (through the member-name map), fields, methods, nested types and primary-constructor
    /// parameters. A type name matching any of these binds to the member inside the class body.</summary>
    private HashSet<string> CollectTypeMemberNames(TypeDefinitionNode typeDef) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in typeDef.Fields ?? [])
            names.Add(field.Name);
        foreach (var property in typeDef.Properties ?? [])
            names.Add(MemberName(property.Name));
        foreach (var method in typeDef.Methods ?? [])
            names.Add(method.Name);
        foreach (var parameter in typeDef.PrimaryConstructorParameters ?? [])
            names.Add(parameter.Name);
        return names;
    }

    private void WriteTypeDefinitionCore(StringBuilder sb, TypeDefinitionNode typeDef, int indent, bool nested = false) {
        var form = typeDef.Form;
        if (form is not (TypeDeclarationForm.Enum or TypeDeclarationForm.Interface or TypeDeclarationForm.Class or TypeDeclarationForm.Record or TypeDeclarationForm.Struct))
            throw new InvalidOperationException($"Cannot print type '{typeDef.Name}' declared as {form}.");
        if (typeDef.Extensions is { Count: > 0 }
            && (nested || form != TypeDeclarationForm.Class || !typeDef.IsStatic
                || typeDef.GenericParameters is { Count: > 0 }))
            throw new InvalidOperationException(
                $"Cannot print extension blocks in '{typeDef.Name}': extensions must be declared in a top-level, non-generic static class.");

        var attrs = AttributesText(typeDef.Attributes, indent);
        var isRecordStruct = form is TypeDeclarationForm.Record && typeDef.IsRecordStruct;
        var mods = (AccessModifierText(typeDef.AccessModifier)
            + (typeDef.IsStatic ? "static " : "")
            + (form is TypeDeclarationForm.Struct || isRecordStruct ? "readonly " : typeDef.IsSealed ? "sealed " : "")).Trim();
        sb.Append(attrs);

        if (form is TypeDeclarationForm.Enum) {
            string? members = null;
            if (typeDef.Fields is { Count: > 0 } fields) {
                var list = new StringBuilder();
                for (var i = 0; i < fields.Count; i++) {
                    list.Append('\n');
                    list.Append(Pad(indent + 1));
                    var value = EnumMemberValueText(fields[i], i);
                    var negative = value.StartsWith('-');
                    list.Append(Render("enum-member", "member", Fills.Of(
                        ("name", EscapeIdent(fields[i].Name)),
                        ("value", negative ? value[1..] : value)), negative ? "-" : null));
                    if (i < fields.Count - 1)
                        list.Append(',');
                }
                list.Append('\n');
                list.Append(Pad(indent));
                members = list.ToString();
            }
            var body = Pad(indent) + Render("enum-body", "body", Braces(), members);
            sb.Append(Pad(indent));
            sb.AppendLine(Render("type-decl", "enum", TypeNameFill(typeDef.Name), null, mods,
                "\n" + body));
            return;
        }

        if (form is TypeDeclarationForm.Interface) {
            var interfaceMembers = new List<(Node Member, string? CtorName)>();
            foreach (var property in typeDef.Properties ?? [])
                interfaceMembers.Add((property, null));
            foreach (var method in typeDef.Methods ?? [])
                interfaceMembers.Add((method, null));
            sb.Append(Pad(indent));
            sb.AppendLine(Render("type-decl", "interface", TypeNameFill(typeDef.Name), null, mods,
                GenericParamsText(typeDef.GenericParameters), LineageText(typeDef), TypeBodyText(interfaceMembers, indent)));
            return;
        }

        var isStruct = form is TypeDeclarationForm.Struct;
        var isRecord = form is TypeDeclarationForm.Record
            || (!isStruct && typeDef.EffectiveSemantics.HasValueEquality);
        if (isRecord && !TypeDefinitionHasBody(typeDef)) {
            sb.Append(Pad(indent));
            sb.AppendLine(isRecordStruct
                ? Render("type-decl", "record-struct-semi", TypeNameFill(typeDef.Name), null, mods,
                    GenericParamsText(typeDef.GenericParameters), PrimaryParamsText(typeDef.PrimaryConstructorParameters),
                    LineageText(typeDef))
                : Render(nested ? "member" : "type-decl",
                    nested ? "nested-record" : "record-semi", TypeNameFill(typeDef.Name), null, mods,
                    GenericParamsText(typeDef.GenericParameters), PrimaryParamsText(typeDef.PrimaryConstructorParameters),
                    LineageText(typeDef)));
            return;
        }

        var bodyMembers = new List<(Node Member, string? CtorName)>();
        if (typeDef.DeclarationOrder is { Count: > 0 } declarationOrder) {
            foreach (var member in declarationOrder)
                bodyMembers.Add(member is ConstructorDefinitionNode ? (member, typeDef.Name) : (member, null));
            foreach (var nestedType in typeDef.NestedTypes ?? [])
                if (!declarationOrder.Any(member => ReferenceEquals(member, nestedType)))
                    bodyMembers.Add((nestedType, null));
        }
        else {
            foreach (var field in typeDef.Fields ?? [])
                bodyMembers.Add((field, null));
            foreach (var ctor in typeDef.Constructors ?? [])
                bodyMembers.Add((ctor, typeDef.Name));
            foreach (var prop in GetBodyProperties(typeDef))
                bodyMembers.Add((prop, null));
            foreach (var method in typeDef.Methods ?? [])
                bodyMembers.Add((method, null));
            foreach (var extension in typeDef.Extensions ?? [])
                bodyMembers.Add((extension, null));
            foreach (var nestedType in typeDef.NestedTypes ?? [])
                bodyMembers.Add((nestedType, null));
        }
        var bodyText = TypeBodyText(bodyMembers, indent, typeDef.BlankLineBetweenMembers);

        sb.Append(Pad(indent));
        sb.AppendLine(isRecord
            ? Render("type-decl", isRecordStruct ? "record-struct" : "record", TypeNameFill(typeDef.Name),
                null, mods, GenericParamsText(typeDef.GenericParameters),
                PrimaryParamsText(typeDef.PrimaryConstructorParameters), LineageText(typeDef), bodyText)
            : isStruct
                ? Render("type-decl", "struct", TypeNameFill(typeDef.Name),
                    null, mods, GenericParamsText(typeDef.GenericParameters),
                    LineageText(typeDef), bodyText)
                : Render("type-decl", "class", TypeNameFill(typeDef.Name),
                    null, mods, GenericParamsText(typeDef.GenericParameters),
                    LineageText(typeDef), bodyText));
    }

    private static IReadOnlyDictionary<string, string> TypeNameFill(string name) => Fills.Of(("name", EscapeIdent(name)));

    /// <summary>An enum member's value: its integral constant default, else its ordinal (the domain
    /// exporter stores member-name strings as defaults, so those print as ordinals).</summary>
    private static string EnumMemberValueText(FieldDefinitionNode field, int ordinal) =>
        field.DefaultValue is Constant { Value: sbyte or byte or short or ushort or int or uint or long or ulong } constant
            ? Convert.ToString(constant.Value, CultureInfo.InvariantCulture)!
            : ordinal.ToString(CultureInfo.InvariantCulture);

    /// <summary>A class, record or interface body: every member through its member row, in the braces of
    /// <c>type-body/body</c>. The constructor name is the type's own name.</summary>
    private string TypeBodyText(IReadOnlyList<(Node Member, string? CtorName)> members, int indent, bool blankLineBetween = false) {
        var block = new StringBuilder();
        for (var index = 0; index < members.Count; index++) {
            if (blankLineBetween && index > 0)
                block.Append('\n');
            block.Append('\n');
            block.Append(MemberText(members[index].Member, indent + 1, members[index].CtorName));
        }
        return "\n" + Pad(indent) + Render("type-body", "body", Braces(), block + "\n" + Pad(indent));
    }

    private static bool TypeDefinitionHasBody(TypeDefinitionNode typeDef) =>
        (typeDef.Fields?.Count ?? 0) > 0
        || (typeDef.Constructors?.Count ?? 0) > 0
        || GetBodyProperties(typeDef).Count > 0
        || (typeDef.Methods?.Count ?? 0) > 0
        || (typeDef.Extensions?.Count ?? 0) > 0
        || (typeDef.NestedTypes?.Count ?? 0) > 0;

    private static IReadOnlyList<PropertyDefinitionNode> GetBodyProperties(TypeDefinitionNode typeDef) {
        if (typeDef.Properties is null || !(typeDef.Form == TypeDeclarationForm.Record || typeDef.EffectiveSemantics.HasValueEquality) || typeDef.PrimaryConstructorParameters is not { Count: > 0 })
            return typeDef.Properties ?? [];
        var primaryParameterNames = typeDef.PrimaryConstructorParameters
            .Where(static parameter => parameter.TypeReference is not null)
            .Select(static parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        return typeDef.Properties
            .Where(property => !primaryParameterNames.Contains(property.Name))
            .ToArray();
    }

    // ── members ──────────────────────────────────────────────────────────────

    private string MemberText(Node member, int indent, string? ctorName = null, bool inExtensionBlock = false) {
        var sb = new StringBuilder();
        switch (member) {
            case AttributedNode attrNode:
                WriteAttributes(sb, attrNode.Attributes, indent);
                return sb.ToString() + MemberText(attrNode.Inner, indent, ctorName, inExtensionBlock);
            case MethodDefinitionNode method:
                return MethodText(method, indent, inExtensionBlock);
            case ConstructorDefinitionNode ctor:
                return ConstructorText(ctor, indent, ctorName ?? "ctor");
            case PropertyDefinitionNode prop:
                return PropertyText(prop, indent);
            case FieldDefinitionNode field:
                return FieldText(field, indent);
            case ExtensionBlockNode extension:
                return ExtensionBlockText(extension, indent);
            case TypeDefinitionNode nestedType:
                WriteTypeDefinition(sb, nestedType, indent, nested: true);
                return sb.ToString().TrimEnd('\n', '\r');
            default:
                WriteStatement(sb, member, indent);
                return sb.ToString().TrimEnd('\n', '\r');
        }
    }

    private string ExtensionBlockText(ExtensionBlockNode extension, int indent) {
        var attrs = AttributesText(extension.Attributes, indent);
        var receiverText = extension.ReceiverName is null
            ? Render("extension-receiver", "unnamed", TypeText(extension.ReceiverType))
            : Render("extension-receiver", "named",
                Fills.Of(("name", EscapeIdent(extension.ReceiverName))), TypeText(extension.ReceiverType));
        var members = extension.DeclarationOrder is { Count: > 0 } order
            ? order
            : [.. extension.Methods ?? [], .. extension.Properties ?? []];
        _declScopes.Push(new LocalScope());
        try {
            if (extension.ReceiverName is not null) {
                MarkDeclared(extension.ReceiverName);
                MarkShadowedValue(extension.ReceiverName);
            }
            var block = new StringBuilder();
            for (var index = 0; index < members.Count; index++) {
                if (extension.BlankLineBetweenMembers && index > 0)
                    block.Append('\n');
                block.Append('\n');
                block.Append(MemberText(members[index], indent + 1, null, inExtensionBlock: true));
            }
            var body = "\n" + Pad(indent) + Render("extension-body", "body", Braces(), block + "\n" + Pad(indent));
            var genericText = GenericParamsText(extension.GenericParameters);
            return attrs + Pad(indent) + Render("member", "extension", new string?[] { null, genericText, receiverText, body });
        }
        finally {
            _declScopes.Pop();
        }
    }

    private string FieldText(FieldDefinitionNode field, int indent) {
        var attrs = AttributesText(field.Attributes, indent);
        var mut = field.Mutability;
        var mods = AccessModifierText(field.AccessModifier)
            + (field.IsStatic && !field.IsConst ? "static " : "")
            + (mut.HasFlag(Mutability.CompileTimeConst) ? "const " : mut.HasFlag(Mutability.ReadOnlyAfterInit) ? "readonly " : "")
            + (mut.HasFlag(Mutability.VolatileAccess) ? "volatile " : "");
        return attrs + Pad(indent) + Render("member", "field", Fills.Of(("name", EscapeIdent(field.Name))),
            null, mods.Trim(),
            TypeText(field.FieldType),
            field.DefaultValue != null ? " = " + Expr(field.DefaultValue) : null);
    }

    private string MethodText(MethodDefinitionNode method, int indent, bool inExtensionBlock = false) {
        var attrs = AttributesText(method.Attributes, indent);
        if (inExtensionBlock && (method.Operator is not null || method.Conversion is not null))
            return OperatorText(method, indent, attrs);
        var mods = method.ExplicitInterface is not null
            ? ""
            : AccessModifierText(method.AccessModifier)
                + (method.IsSealed ? "sealed " : "")
                + (method.IsOverride ? "override " : "")
                + (method.IsStatic ? "static " : "")
                + (method.IsAsync ? "async " : "");
        var interfaceName = method.ExplicitInterface is null
            ? null
            : IsShortenedTypeShadowed(method.ExplicitInterface)
                ? "Poly.Runtime." + method.ExplicitInterface
                : method.ExplicitInterface;
        var methodName = interfaceName is null
            ? method.Name
            : $"{interfaceName}.{method.Name}";
        return WithParameters(method.Parameters, () => {
            var body = MethodBodyText(method, indent);
            if (interfaceName is not null) {
                var parts = interfaceName.Split('.');
                if (parts.Length == 1) {
                    return attrs + Pad(indent) + Render("member", "method-explicit", Fills.Of(
                            ("name", EscapeIdent(method.Name)), ("interface", EscapeIdent(parts[0]))),
                        null, string.Empty,
                        TypeText(method.ReturnType),
                        GenericParamsText(method.GenericParameters),
                        ParamsText(method.Parameters),
                        body);
                }
                if (parts.Length == 3) {
                    return attrs + Pad(indent) + Render("member", "method-explicit-qualified", Fills.Of(
                            ("name", EscapeIdent(method.Name)), ("interface", EscapeIdent(parts[2])),
                            ("namespaceRoot", EscapeIdent(parts[0])), ("namespaceTail", EscapeIdent(parts[1]))),
                        null, string.Empty,
                        TypeText(method.ReturnType),
                        GenericParamsText(method.GenericParameters),
                        ParamsText(method.Parameters),
                        body);
                }
                throw new InvalidOperationException(
                    $"Explicit interface name '{interfaceName}' has an unsupported qualified shape.");
            }
            return attrs + Pad(indent) + Render("member", "method", Fills.Of(("name", EscapeIdent(methodName))),
                null, mods.Trim(),
                TypeText(method.ReturnType),
                GenericParamsText(method.GenericParameters),
                ParamsText(method.Parameters),
                body);
        });
    }

    private string MethodBodyText(MethodDefinitionNode method, int indent) => method.Body switch {
        Block block when _simplifyGenerated && TrySimplifiedLock(block, out var gate, out var lockedBody) =>
            "\n" + Pad(indent) + "{\n" + Pad(indent + 1) + $"lock ({Expr(gate)})\n"
            + BlockText(lockedBody, indent + 1) + "\n" + Pad(indent) + "}",
        Block { Nodes: [Return r] } when r.Value is null => " { return; }",
        Block { Nodes: [Return r] } => " " + Render("method-body", "arrow", Expr(r.Value!)),
        Block block => "\n" + BlockText(block, indent),
        null => Render("method-body", "semi"),
        _ => "\n" + BodyText(method.Body!, indent),
    };

    private string OperatorText(MethodDefinitionNode method, int indent, string attrs) {
        var mods = (AccessModifierText(method.AccessModifier) + (method.IsStatic ? "static " : "")).Trim();
        return WithParameters(method.Parameters, () => {
            var body = MethodBodyText(method, indent);
            if (method.Conversion is { } conversion) {
                var pattern = conversion switch {
                    ConversionOperatorKind.Implicit => "conversion-implicit",
                    ConversionOperatorKind.Explicit => "conversion-explicit",
                    _ => throw new ArgumentOutOfRangeException(nameof(conversion), conversion, "Unknown conversion kind."),
                };
                return attrs + Pad(indent) + Render("member", pattern,
                    new string?[] { null, mods, TypeText(method.ReturnType), ParamsText(method.Parameters), body });
            }
            if (method.Operator is not { } op)
                throw new InvalidOperationException("Cannot print an operator method without an operator kind.");
            return attrs + Pad(indent) + Render("member", "operator",
                new string?[] { null, mods, TypeText(method.ReturnType), " " + OperatorSymbolText(op), ParamsText(method.Parameters), body });
        });
    }

    private static string OperatorSymbolText(OperatorKind kind) {
        var pattern = kind switch {
            OperatorKind.Add or OperatorKind.UnaryPlus => "plus",
            OperatorKind.Subtract or OperatorKind.UnaryMinus => "minus",
            OperatorKind.Multiply => "star",
            OperatorKind.Divide => "slash",
            OperatorKind.Modulo => "percent",
            OperatorKind.Equal => "eqeq",
            OperatorKind.NotEqual => "noteq",
            OperatorKind.LessThan => "lt",
            OperatorKind.LessThanOrEqual => "lteq",
            OperatorKind.GreaterThan => "gt",
            OperatorKind.GreaterThanOrEqual => "gteq",
            OperatorKind.BitwiseAnd => "amp",
            OperatorKind.BitwiseOr => "pipe",
            OperatorKind.BitwiseXor => "caret",
            OperatorKind.Not => "bang",
            OperatorKind.BitwiseNot => "tilde",
            OperatorKind.ShiftLeft => "shift-left",
            OperatorKind.ShiftRight => "shift-right",
            OperatorKind.And or OperatorKind.Or =>
                throw new InvalidOperationException($"Operator kind '{kind}' has no C# declaration symbol."),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown operator kind."),
        };
        return Render("operator-symbol", pattern);
    }

    private string WithParameters(IReadOnlyList<Parameter>? parameters, Func<string> write) {
        _declScopes.Push(new LocalScope());
        var optional = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (parameters is not null)
            foreach (var parameter in parameters) {
                MarkShadowedValue(parameter.Name);
                optional[parameter.Name] = parameter.TypeReference is OptionalTypeReference;
            }
        _parameterOptionality.Push(optional);
        try {
            return write();
        }
        finally {
            _parameterOptionality.Pop();
            _declScopes.Pop();
        }
    }

    private bool IsOptionalParameter(string name) =>
        _parameterOptionality.TryPeek(out var optional)
        && optional.TryGetValue(name, out var isOptional)
        && isOptional;

    private void WriteLocalFunction(StringBuilder sb, MethodDefinitionNode method, int indent) {
        var attrs = AttributesText(method.Attributes, indent);
        var mods = ((method.IsStatic ? "static " : "") + (method.IsAsync ? "async " : "")).Trim();
        var text = WithParameters(method.Parameters, () => {
            var body = method.Body switch {
                Block block => "\n" + BlockText(block, indent),
                null => Render("method-body", "semi"),
                _ => "\n" + BodyText(method.Body, indent),
            };
            return Render("member", "method", Fills.Of(("name", EscapeIdent(method.Name))),
                null, mods, TypeText(method.ReturnType), GenericParamsText(method.GenericParameters),
                ParamsText(method.Parameters), body);
        });
        sb.Append(attrs);
        sb.Append(Pad(indent));
        sb.Append(text);
        sb.AppendLine();
        sb.AppendLine();
    }

    private string ConstructorText(ConstructorDefinitionNode ctor, int indent, string className) {
        var baseText = ctor.BaseConstructorInvocation != null
            ? " " + Render("ctor-base", "base", ArgsText(ctor.BaseConstructorInvocation.Arguments))
            : ctor.BaseCall is { Count: > 0 } ? " " + Render("ctor-base", "base", ArgsText(ctor.BaseCall)) : null;
        return WithParameters(ctor.Parameters, () => {
            var body = ctor.Body switch {
                Block block => "\n" + BlockText(block, indent),
                null => " " + Render("ctor-body", "empty", Fills.Of(("open", "{ "), ("close", "}"))),
                _ => "\n" + BodyText(ctor.Body, indent),
            };
            return Pad(indent) + Render("member", "ctor", Fills.Of(("name", EscapeIdent(className))),
                null, AccessModifierText(ctor.AccessModifier).Trim(),
                ParamsText(ctor.Parameters), baseText, body);
        });
    }

    private string PropertyText(PropertyDefinitionNode prop, int indent) {
        if (prop.IndexParameters is { Count: > 0 } indexParameters)
            return IndexerText(prop, indent, indexParameters);
        var attrs = AttributesText(prop.Attributes, indent);
        var mods = AccessModifierText(prop.AccessModifier)
            + (prop.IsStatic ? "static " : "")
            + (prop.IsSealed ? "sealed " : "")
            + (prop.IsRequired ? "required " : "");
        var init = prop.Initializer?.Value is { } initializerValue ? " = " + Expr(initializerValue) + ";" : null;
        var isAuto = IsAutoProperty(prop);

        if (prop.IsExpressionBodied && prop.Getter?.Body is { } expressionBody) {
            var arrowBody = " " + Render("property-body", "arrow", Expr(expressionBody));
            return attrs + Pad(indent) + Render("member", "property", Fills.Of(("name", EscapeIdent(MemberName(prop.Name)))),
                null, mods.Trim(), TypeText(prop.MemberType), arrowBody, init);
        }

        if (isAuto || prop.Getter != null || prop.Setter != null) {
            string accessorsBody;
            if (isAuto) {
                var inline = new StringBuilder();
                if (prop.Getter != null) inline.Append("get; ");
                if (prop.Setter != null) {
                    if (prop.Setter.AccessModifier.HasValue)
                        inline.Append(AccessModifierText(prop.Setter.AccessModifier.Value));
                    inline.Append("set; ");
                }
                else if (prop.Initializer != null) {
                    inline.Append("init; ");
                }
                accessorsBody = " " + Render("property-body", "body", Braces(), " " + inline.ToString().TrimEnd() + " ");
            }
            else {
                var block = new StringBuilder();
                if (prop.Getter != null) {
                    block.Append('\n');
                    block.Append(Pad(indent + 1));
                    block.Append(prop.Getter.Body != null
                        ? Render("accessor", "get-arrow", Expr(prop.Getter.Body))
                        : Render("accessor", "get-semi"));
                }
                if (prop.Setter != null) {
                    block.Append('\n');
                    block.Append(Pad(indent + 1));
                    var setterMod = prop.Setter.AccessModifier.HasValue
                        ? AccessModifierText(prop.Setter.AccessModifier.Value).Trim()
                        : null;
                    block.Append(prop.Setter.Body != null
                        ? setterMod is null
                            ? Render("accessor", "set-arrow", Expr(prop.Setter.Body))
                            : Render("accessor", "set-mod-arrow", setterMod, Expr(prop.Setter.Body))
                        : setterMod is null
                            ? Render("accessor", "set-semi")
                            : Render("accessor", "set-mod-semi", setterMod));
                }
                block.Append('\n');
                block.Append(Pad(indent));
                accessorsBody = "\n" + Pad(indent) + Render("property-body", "body", Braces(), block.ToString());
            }
            return attrs + Pad(indent) + Render("member", "property", Fills.Of(("name", EscapeIdent(MemberName(prop.Name)))),
                null, mods.Trim(), TypeText(prop.MemberType), accessorsBody, init);
        }

        if (init != null) {
            // No accessors, initializer only: syntactically a field.
            return attrs + Pad(indent) + Render("member", "field", Fills.Of(("name", EscapeIdent(MemberName(prop.Name)))),
                null, mods.Trim(), TypeText(prop.MemberType), init);
        }
        var body = " " + Render("property-body", "body", Braces(), " get; set; ");
        return attrs + Pad(indent) + Render("member", "property", Fills.Of(("name", EscapeIdent(MemberName(prop.Name)))),
            null, mods.Trim(), TypeText(prop.MemberType), body, null);
    }

    private string IndexerText(PropertyDefinitionNode prop, int indent, IReadOnlyList<Parameter> indexParameters) {
        if (prop.IsStatic || prop.IsRequired || prop.Initializer is not null)
            throw new InvalidOperationException(
                $"Cannot print indexer '{prop.Name}': an indexer is an instance member and cannot be static, required or initialized.");
        if (prop.Getter is { Body: null } || prop.Setter is { Body: null })
            throw new InvalidOperationException(
                $"Cannot print indexer '{prop.Name}': an indexer accessor must have a body (CS0501).");
        var attrs = AttributesText(prop.Attributes, indent);
        var mods = AccessModifierText(prop.AccessModifier).Trim();
        var indexParams = Render("index-params", "list",
            Fills.Of(("open", "["), ("close", "]")), ParamListText(indexParameters));
        string accessorsBody;
        if (prop.IsExpressionBodied && prop.Getter?.Body is { } expressionBody) {
            accessorsBody = " " + Render("property-body", "arrow", Expr(expressionBody));
        }
        else if (prop.Getter is not null || prop.Setter is not null) {
            var block = new StringBuilder();
            if (prop.Getter is not null) {
                block.Append('\n');
                block.Append(Pad(indent + 1));
                block.Append(Render("accessor", "get-arrow", Expr(prop.Getter.Body!)));
            }
            if (prop.Setter is not null) {
                block.Append('\n');
                block.Append(Pad(indent + 1));
                var setterMod = prop.Setter.AccessModifier.HasValue
                    ? AccessModifierText(prop.Setter.AccessModifier.Value).Trim()
                    : null;
                block.Append(setterMod is null
                    ? Render("accessor", "set-arrow", Expr(prop.Setter.Body!))
                    : Render("accessor", "set-mod-arrow", setterMod, Expr(prop.Setter.Body!)));
            }
            block.Append('\n');
            block.Append(Pad(indent));
            accessorsBody = "\n" + Pad(indent) + Render("property-body", "body", Braces(), block.ToString());
        }
        else {
            throw new InvalidOperationException(
                $"Cannot print indexer '{prop.Name}': an indexer needs a get or set accessor.");
        }
        return attrs + Pad(indent) + Render("member", "indexer",
            new string?[] { null, mods, TypeText(prop.MemberType), indexParams, accessorsBody });
    }

    private static bool IsAutoProperty(PropertyDefinitionNode prop) =>
        (prop.Getter is null || prop.Getter.Body is null)
        && (prop.Setter is null || prop.Setter.Body is null)
        && (prop.Getter is not null || prop.Setter is not null);

    // ── expressions ──────────────────────────────────────────────────────────

    private string Expr(Node node) {
        if (_applyReplacements && _analysisResult?.GetEffectiveNode(node) is { } effective && !ReferenceEquals(effective, node))
            return Expr(effective);
        if (_simplifyGenerated && node is TypeCast { IsTypeAnnotation: true } annotation)
            return Expr(annotation.Operand);
        if (!_insideUnchecked && IsConstantIntegral(node) && FoldCanOverflow(node)) {
            _insideUnchecked = true;
            try {
                return "unchecked(" + Expr(node) + ")";
            }
            finally {
                _insideUnchecked = false;
            }
        }
        switch (node) {
            case Constant constant:
                return ConstantText(constant);
            case InterpolatedString interpolated:
                return InterpolatedText(interpolated);
            case Variable variable when variable.IsOut:
                return "out "
                    + (variable.OutVar ? "var " : variable.OutType is not null ? TypeText(variable.OutType) + " " : "")
                    + IdentText(LocalText(variable.Name));
            case Variable variable:
                return IdentText(LocalText(variable.Name));
            case Parameter parameter:
                return IdentText(LocalText(parameter.Name));
            case ThisReference:
                return Render("expr-primary", "this");
            case TypeOf typeOf:
                return Render("expr-primary", "typeof", TypeText(typeOf.Type));
            case TypeDefinitionReference { TypeDefinition: var ground } when CSharpTypeNames.SpellingOf(ground) is { } spelled:
                // A ground type is written as C# spells it: `string.Concat`, `long.MaxValue`, `DateTime.UtcNow`.
                return GroundTypeText((TypeDefinitionReference)node, spelled);
            case TypeDefinitionReference { TypeDefinition: IClrTypeDefinition { RuntimeType: var clr } }:
                // The receiver of a static call: `object.Equals`, not `System.Object.Equals`.
                return ClrTypeTextForContext(clr, asArgument: false);
            case TypeReference typeRef:
                // Callee position stays raw: nameof(...) and string.Concat, unless a member shadows the type.
                return TypeReferenceReceiverText(typeRef);
            case NamedTypeReference named:
                return NamedTypeText(named, asArgument: false);
            case OptionalTypeReference opt:
                return TypeText(opt.InnerType) + "?";
            case CollectionTypeReference coll:
                return coll.Kind == CollectionKind.Array
                    ? TypeText(coll.ElementType) + "[]"
                    : CollectionTypeText(coll.Kind == CollectionKind.Set ? "ISet" : "List",
                        coll.Kind == CollectionKind.Set ? "System.Collections.Generic.ISet" : "System.Collections.Generic.List",
                        coll.ElementType);
            case MapTypeReference map:
                return GenericTypeText("Dictionary", "System.Collections.Generic.Dictionary",
                    TypeText(map.KeyType), TypeText(map.ValueType));
            case UnaryMinus minus:
                return Render("expr-unary", "unary-minus", PrefixOperandText(minus.Operand));
            case Not { Value: Not inner } when _simplifyGenerated:
                return Expr(inner.Value);
            case Not { Value: Equal equal } when _simplifyGenerated:
                return Expr(new NotEqual(equal.LeftHandValue, equal.RightHandValue));
            case Not { Value: NotEqual notEqual } when _simplifyGenerated:
                return Expr(new Equal(notEqual.LeftHandValue, notEqual.RightHandValue));
            case Not not:
                return Render("expr-unary", "not", PrefixOperandText(not.Value));
            case NullForgiving nf:
                return ReceiverText(nf.Operand) + Render("postfix-tail", "forgiving");
            case Default def:
                return def.TargetType is not null
                    ? Render("expr-primary", "default-typed", TypeText(def.TargetType))
                    : Render("expr-primary", "default-bare");
            case Add add:
                return BinaryChain(add, "expr-additive", "additive", " + ");
            case Subtract sub:
                return BinaryChain(sub, "expr-additive", "additive", " - ");
            case Multiply mul:
                return BinaryChain(mul, "expr-multiplicative", "multiplicative", " * ");
            case Divide div:
                return BinaryChain(div, "expr-multiplicative", "multiplicative", " / ");
            case Modulo mod:
                return BinaryChain(mod, "expr-multiplicative", "multiplicative", " % ");
            case Equal eq:
                return BinaryChain(eq, "expr-equality", "equality", " == ");
            case NotEqual neq:
                return BinaryChain(neq, "expr-equality", "equality", " != ");
            case LessThan lt:
                return BinaryChain(lt, "expr-relational", "relational", " < ");
            case LessThanOrEqual lte:
                return BinaryChain(lte, "expr-relational", "relational", " <= ");
            case GreaterThan gt:
                return BinaryChain(gt, "expr-relational", "relational", " > ");
            case GreaterThanOrEqual gte:
                return BinaryChain(gte, "expr-relational", "relational", " >= ");
            case BitwiseAnd bitwiseAnd:
                return BinaryChain(bitwiseAnd, "expr-bitand", "bitand", " & ");
            case BitwiseOr bitwiseOr:
                return BinaryChain(bitwiseOr, "expr-bitor", "bitor", " | ");
            case BitwiseXor bitwiseXor:
                return BinaryChain(bitwiseXor, "expr-bitxor", "bitxor", " ^ ");
            case ShiftLeft shiftLeft:
                return BinaryChain(shiftLeft, "expr-shift", "shift", " << ");
            case ShiftRight shiftRight:
                return BinaryChain(shiftRight, "expr-shift", "shift", " >> ");
            case And and:
                return BinaryChain(and, "expr-and", "and", " && ");
            case Or or:
                if (_simplifyGenerated
                    && or.LeftHandValue is Equal { RightHandValue: Constant { Value: null }, LeftHandValue: var tested }
                    && or.RightHandValue is And {
                        LeftHandValue: NotEqual { RightHandValue: Constant { Value: null }, LeftHandValue: var again },
                        RightHandValue: var rest
                    }
                    && string.Equals(Expr(tested), Expr(again), StringComparison.Ordinal))
                    return Expr(new Or(or.LeftHandValue, rest));
                return BinaryChain(or, "expr-or", "or", " || ");
            case Coalesce coalesce:
                return CoalesceText(coalesce);
            case BitwiseNot bitwiseNot:
                return Render("expr-unary", "bitwise-not", PrefixOperandText(bitwiseNot.Operand));
            case ThrowExpression throwExpression:
                return Render("expr-conditional", "throw", " " + Expr(throwExpression.Value));
            case Conditional cond:
                return "(" + Render("expr-conditional", "conditional",
                    Expr(cond.Condition),
                    " ? " + Expr(cond.IfTrue) + " : " + Expr(cond.IfFalse)) + ")";
            case Assignment assign:
                return AssignmentText(assign);
            case Member member:
                return MemberAccessText(member);
            case IndexAccess index:
                return ReceiverText(index.Value, indexed: true) + Render("postfix-tail", "index",
                    Fills.Of(("open", "["), ("close", "]")), ArgListText(index.Arguments));
            case Await awaitNode:
                return Render("expr-unary", "await", Expr(awaitNode.Operand));
            case Invoke invoke:
                if (invoke.Delegate is Member {
                    MemberName: "IsDefined",
                    Value: var enumOwner
                }
                    && invoke.Arguments is [TypeOf { Type: var enumType }, var enumValue]
                    && Expr(enumOwner) is "Enum" or "System.Enum" or "global::System.Enum") {
                    var valueText = Expr(enumValue);
                    var resolved = _analysisResult?.GetResolvedType(enumValue)?.GetRuntimeType();
                    // A contract value member is printed nullable on its record even when the
                    // domain model requires it, and an optional enum parameter/local is nullable
                    // in C#; an explicit cast unifies both with the generic IsDefined<T>(T).
                    // A non-optional parameter is already declared as the enum type.
                    var needsCast = enumValue switch {
                        Member => true,
                        Parameter parameter => IsOptionalParameter(parameter.Name),
                        _ => resolved is null || Nullable.GetUnderlyingType(resolved) is not null,
                    };
                    if (needsCast)
                        valueText = $"({TypeText(enumType)}){valueText}";
                    return $"Enum.IsDefined<{TypeText(enumType)}>({valueText})";
                }
                var typeArgs = invoke.TypeArguments is { Count: > 0 }
                    ? Render("type-args", "list", Fills.Of(("open", "<"), ("close", ">")),
                        string.Join(", ", invoke.TypeArguments.Select(TypeText)))
                    : "";
                return InvokeCalleeText(invoke) + typeArgs + Render("postfix-tail", "invoke", InvocationArgsText(invoke.Arguments));
            case New @new:
                return Render("expr-primary", "new", TypeText(@new.Type), ArgsText(@new.Arguments));
            case TargetTypedNew targetTypedNew:
                return Render("expr-primary", "new-target", ArgsText(targetTypedNew.Arguments));
            case AnonymousObjectCreation anonymousObject: {
                    var members = string.Join(", ", anonymousObject.Members.Select(member =>
                        $"{EscapeIdent(member.Name)} = {Expr(member.Value)}"));
                    return Render("expr-primary", "anonymous-object",
                        Fills.Of(("open", " {"), ("close", " }")), " " + members);
                }
            case CollectionExpression collectionExpression:
                return Render("expr-primary", "collection",
                    Fills.Of(("open", "["), ("close", "]")),
                    CollectionElementsText(collectionExpression.Elements));
            case TypeCast cast:
                if (_simplifyGenerated
                    && cast.TargetTypeReference is OptionalTypeReference
                    && cast.Operand is NullForgiving forgiving)
                    return Expr(new TypeCast(forgiving.Operand, cast.TargetTypeReference));
                var operand = Expr(cast.Operand);
                var printedOperand = PrintedNode(cast.Operand);
                var type = TypeText(cast.TargetTypeReference);
                if (_memberNameMap is not null
                    && cast.Operand is Member { Value: ThisReference }
                    && cast.TargetTypeReference is NamedTypeReference {
                        FullName: "System.Collections.Generic.List"
                    }) {
                    return Expr(cast.Operand);
                }
                // (int)-7 is a cast. (Customer)-c is subtraction to the C# compiler.
                if ((operand.StartsWith('-') || operand.StartsWith('+'))
                    && CastOfSignedOperandIsSubtraction(type))
                    operand = "(" + operand + ")";
                // (Func<int>)(x => x + 1): without the brackets the cast takes `(x)`.
                else if (printedOperand is Lambda)
                    operand = "(" + operand + ")";
                // A cast is a unary operator: `(long)a + b` casts only `a`. A looser operand needs brackets.
                else if (printedOperand is not Conditional
                    && (BinaryNodePrecedence(printedOperand) < 10 || printedOperand is TypeIs or TypeAs or Assignment or ThrowExpression))
                    operand = "(" + operand + ")";
                return "(" + type + ")" + operand;
            case TypeIs typeIs:
                if (typeIs.VariableName is not null)
                    MarkShadowedValue(typeIs.VariableName);
                return Expr(typeIs.Operand) + " is " + TypeText(typeIs.TargetTypeReference)
                    + (typeIs.VariableName != null ? " " + EscapeIdent(typeIs.VariableName) : "");
            case IsPattern isPattern:
                return Expr(isPattern.Operand) + " is " + PatternText(isPattern.Pattern);
            case SwitchExpression switchExpression: {
                    var arms = switchExpression.Arms.Count == 0
                        ? ""
                        : " " + string.Join(", ", switchExpression.Arms.Select(ArmText)) + " ";
                    var body = Render("postfix-tail", "switch", Fills.Of(("open", " {"), ("close", "}")), arms);
                    return "(" + ReceiverText(switchExpression.Subject) + " " + body + ")";
                }
            case TypeAs typeAs:
                // `as` is a runtime try-cast in the VM; on a value-typed operand it only compiles
                // once the value is boxed, and then yields null where the cast cannot succeed.
                return BoxedOperandText(typeAs.Operand) + " as " + TypeText(typeAs.TargetTypeReference);
            case Lambda lambda:
                return LambdaText(lambda);
            case Block block:
                return BlockText(block, 0);
            case PopCount popCount:
                // Its only faithful spelling is the library call: the operand converted to the
                // parameter type, on the fully-qualified type the VM binds.
                return Expr(new Invoke(
                    new Member(new NamedTypeReference("BitOperations", "System.Numerics"), "PopCount"),
                    new TypeCast(popCount.Operand, TypeReference.To(typeof(ulong)))));
            case NewArray newArray:
                return Render("expr-primary", "new-array", Fills.Of(("open", "["), ("close", "]")),
                    TypeText(newArray.ElementType), Expr(newArray.Length));
            case WithExpression withExpression: {
                    var target = IsWithTargetPrimaryOrUnary(withExpression.Target)
                        ? Expr(withExpression.Target)
                        : "(" + Expr(withExpression.Target) + ")";
                    return "(" + target + " " + Render("postfix-tail", "with",
                        Fills.Of(("open", " {"), ("close", "}")),
                        withExpression.Assignments.Count == 0
                            ? null
                            : " " + string.Join(", ", withExpression.Assignments.Select(a => EscapeIdent(MemberName(a.Name)) + " = " + Expr(a.Value))) + " ") + ")";
                }
            case SuspendNode suspend:
                return Expr(suspend.Inner);
            case BaseConstructorInvocationNode baseCtor when baseCtor.Arguments.Count == 0:
                return Render("expr-primary", "base");
            case BaseConstructorInvocationNode baseCtor:
                return Render("ctor-base", "base", ArgsText(baseCtor.Arguments));
            case Comment comment:
                return $"/* {comment.Text} */";
            default:
                return Unprintable(node);
        }
    }

    /// <summary>Fails closed for a kind with no faithful C# surface form: naming the kind and
    /// its id beats printing the type name as source.</summary>
    private static string Unprintable(Node node, string? reason = null) =>
        throw UnprintableError(node, reason);

    private static InvalidOperationException UnprintableError(Node node, string? reason = null) =>
        new($"CSharpWriter rejected {node.GetType().Name} (NodeId {node.Id}): {reason ?? "no C# surface form"}.");

    private static string IdentText(string name) =>
        Render("expr-primary", "ident", Fills.Of(("name", EscapeIdent(name))));

    /// <summary>An assignment in statement position. At the top level an undeclared name's first
    /// assignment is its declaration (<c>var x = v;</c>); anywhere else it is the assignment it is.</summary>
    private string AssignmentStatementText(Assignment assign) {
        if (!assign.IsCompound && assign.Destination is Variable dest && _fuseUndeclaredName && !DeclaredHere(dest.Name)) {
            MarkDeclared(dest.Name);
            return FusedDeclarationText(dest, dest.Name, assign.Value);
        }
        if (!assign.IsCompound && IsIncrementOf(assign.Destination, assign.Value))
            return Expr(assign.Destination) + "++;";
        return Render("statement", "expr-stmt", Expr(assign));
    }

    private static bool IsIncrementOf(Node destination, Node value) =>
        value is Add add
        && add.RightHandValue is Constant { Value: 1 or 1L }
        && IsSameValue(add.LeftHandValue, destination);

    private static bool IsSameValue(Node left, Node right) =>
        ReferenceEquals(left, right)
        || (left, right) switch {
            (Variable a, Variable b) => string.Equals(a.Name, b.Name, StringComparison.Ordinal),
            (Parameter a, Parameter b) => string.Equals(a.Name, b.Name, StringComparison.Ordinal),
            (Member a, Member b) => string.Equals(a.MemberName, b.MemberName, StringComparison.Ordinal)
                && IsSameValue(a.Value, b.Value),
            (ThisReference, ThisReference) => true,
            _ => false,
        };

    private string AssignmentText(Assignment assign) {
        if (!assign.IsCompound)
            return Render("expr-assignment", "assign", Expr(assign.Destination), " = " + Expr(assign.Value));
        if (assign.Value is not BinaryOperation binary)
            throw UnprintableError(assign, "a compound assignment requires a binary operation over its destination");
        if (!SameAssignmentTarget(binary.LeftHandValue, assign.Destination))
            throw UnprintableError(assign, "a compound assignment's left operand must match its destination");
        if (CompoundAssignmentOperator(binary) is not { } op)
            throw UnprintableError(binary, "no compound assignment form for this operator");
        return Render("expr-assignment", "assign", Expr(assign.Destination), " " + op + "= " + Expr(binary.RightHandValue));
    }

    private static string? CompoundAssignmentOperator(BinaryOperation value) => value switch {
        Add => "+",
        Subtract => "-",
        Multiply => "*",
        Divide => "/",
        Modulo => "%",
        BitwiseAnd => "&",
        BitwiseOr => "|",
        BitwiseXor => "^",
        ShiftLeft => "<<",
        ShiftRight => ">>",
        _ => null,
    };

    private static bool SameAssignmentTarget(Node left, Node destination) {
        if (ReferenceEquals(left, destination))
            return true;
        return (left, destination) switch {
            (Variable a, Variable b) => string.Equals(a.Name, b.Name, StringComparison.Ordinal),
            (Parameter a, Parameter b) => string.Equals(a.Name, b.Name, StringComparison.Ordinal),
            (ThisReference, ThisReference) => true,
            (Constant a, Constant b) => Equals(a.Value, b.Value),
            (TypeReference a, TypeReference b) => string.Equals(a.TypeName, b.TypeName, StringComparison.Ordinal),
            (NamedTypeReference a, NamedTypeReference b) => string.Equals(a.FullName, b.FullName, StringComparison.Ordinal),
            (Member a, Member b) => string.Equals(a.MemberName, b.MemberName, StringComparison.Ordinal)
                && SameAssignmentTarget(a.Value, b.Value),
            (IndexAccess a, IndexAccess b) => a.Arguments.Length == b.Arguments.Length
                && SameAssignmentTarget(a.Value, b.Value)
                && a.Arguments.Zip(b.Arguments).All(pair => SameAssignmentTarget(pair.First, pair.Second)),
            _ => false,
        };
    }

    private bool TrySimplifiedLock(Block block, out Node gate, out Block body) {
        gate = null!;
        body = null!;
        if (block.Nodes is not [
                Invoke {
                    Delegate: Member { MemberName: "Enter", Value: var enterType },
                    Arguments: [var enterGate]
                },
                TryCatchFinally {
                    CatchClauses: null,
                    FinallyBlock: Block {
                        Nodes: [Invoke {
                            Delegate: Member { MemberName: "Exit", Value: var exitType },
                            Arguments: [var exitGate]
                        }]
                    },
                    TryBlock: var tryBlock
                }
            ])
            return false;
        if (!ReferenceEquals(enterGate, exitGate) || !IsMonitor(enterType) || !IsMonitor(exitType))
            return false;
        gate = enterGate;
        body = tryBlock as Block ?? new Block([tryBlock]);
        return true;
    }

    private static bool IsMonitor(Node type) => type switch {
        NamedTypeReference named => named.FullName is "System.Threading.Monitor" or "Monitor",
        TypeDefinitionReference definition => definition.TypeDefinition.FullName is "System.Threading.Monitor" or "Monitor",
        TypeReference reference => reference.TypeName is "System.Threading.Monitor" or "Monitor",
        _ => false,
    };

    private bool TrySimplifiedArgumentNull(IfStatement guard, out string text) {
        text = "";
        if (guard.ElseBranch is not null)
            return false;
        var value = guard.Condition switch {
            Equal { RightHandValue: Constant { Value: null } } equal => equal.LeftHandValue,
            Equal { LeftHandValue: Constant { Value: null } } equal => equal.RightHandValue,
            _ => null,
        };
        var thrown = guard.ThenBranch switch {
            ThrowStatement statement => statement,
            Block { Nodes: [ThrowStatement statement] } => statement,
            _ => null,
        };
        if (value is null
            || thrown?.Exception is not New { Type: var exceptionType, Arguments: [Constant { Value: string parameterName }] })
            return false;
        var typeName = exceptionType switch {
            NamedTypeReference named => named.FullName,
            TypeDefinitionReference definition => definition.TypeDefinition.FullName,
            TypeReference reference => reference.TypeName,
            _ => null,
        };
        if (typeName is not ("ArgumentNullException" or "System.ArgumentNullException"))
            return false;
        var expression = Expr(value);
        var name = value is Parameter or Variable ? $"nameof({expression})" : $"\"{parameterName}\"";
        text = $"{LocatedTypeName("ArgumentNullException", "System")}.ThrowIfNull({expression}, {name});";
        return true;
    }

    /// <summary>A type reference used in a hand-built spelling: short when nothing shadows its simple
    /// name, else namespace-qualified (absolute when the namespace root itself is shadowed).</summary>
    private string LocatedTypeName(string simpleName, string @namespace) =>
        IsShadowed(simpleName) ? MakeAbsolute(@namespace + "." + simpleName) : simpleName;

    /// <summary>A namespace prefix for a hand-built member access: <c>global::</c> only when a member
    /// or local shadows the namespace's root segment.</summary>
    private string NamespaceText(string @namespace) {
        var dot = @namespace.IndexOf('.');
        var root = dot >= 0 ? @namespace[..dot] : @namespace;
        return IsNamespaceRootShadowed(root) ? "global::" + @namespace : @namespace;
    }

    private string MemberAccessText(Member member) {
        if (member.Value is ParameterReference)
            return IdentText(MemberName(member.MemberName));
        if (member.Value is TypeCast cast && IsSuppressedListCast(cast))
            return Expr(cast.Operand) + Render("postfix-tail", "member", Fills.Of(("name", EscapeIdent(MemberName(member.MemberName)))));
        return ReceiverText(member.Value) + Render("postfix-tail", "member", Fills.Of(("name", EscapeIdent(MemberName(member.MemberName)))));
    }

    private bool IsSuppressedListCast(TypeCast cast) =>
        _memberNameMap is not null
        && cast.Operand is Member { Value: ThisReference }
        && (cast.TargetTypeReference is NamedTypeReference { FullName: "System.Collections.Generic.List" }
            || cast.TargetTypeReference switch {
                TypeReference { TypeName: "System.Collections.IList" or "IList" } => true,
                TypeDefinitionReference { TypeDefinition: { FullName: "System.Collections.IList" } } => true,
                _ => false,
            });

    private string ArmText(SwitchExpressionArm arm) {
        var pattern = PatternText(arm.Pattern);
        var guard = arm.Guard is null
            ? null
            : Render("switch-when", "when", " " + Expr(arm.Guard));
        return Render("switch-arm", "arm", pattern, guard, Expr(arm.Value));
    }

    private string PatternNodeText(Node pattern) => pattern is Pattern node ? PatternText(node) : Expr(pattern);

    private string PatternText(Pattern pattern) => pattern switch {
        DiscardPattern => Render("pattern-primary", "discard"),
        ConstantPattern constant => Render("pattern-primary", "constant", Expr(constant.Value)),
        RelationalPattern relational => Render("pattern-primary", relational.Operator switch {
            RelationalPatternOperator.LessThan => "relational-lt",
            RelationalPatternOperator.LessThanOrEqual => "relational-le",
            RelationalPatternOperator.GreaterThan => "relational-gt",
            RelationalPatternOperator.GreaterThanOrEqual => "relational-ge",
            _ => throw new ArgumentOutOfRangeException(nameof(pattern), relational.Operator, "Unknown relational pattern operator."),
        }, " " + Expr(relational.Value)),
        TypePattern typePattern when typePattern.VariableName is { Length: > 0 } name => PatternValue(
            Render("pattern-primary", "type-decl", Fills.Of(("name", EscapeIdent(name))), TypeText(typePattern.TargetTypeReference)), name),
        TypePattern typePattern => Render("pattern-primary", "type-only", TypeText(typePattern.TargetTypeReference)),
        VarPattern varPattern => PatternValue(
            Render("pattern-primary", "var", Fills.Of(("name", EscapeIdent(varPattern.VariableName)))), varPattern.VariableName),
        LogicalPattern logical => LogicalPatternText(logical),
        PropertyPattern property => PropertyPatternText(property),
        SlicePattern slice => slice.VariableName is { Length: > 0 } rest
            ? PatternValue(
                Render("list-pattern-item", "slice-var", " " + Render("pattern-primary", "var", Fills.Of(("name", EscapeIdent(rest))))),
                rest)
            : Render("list-pattern-item", "slice"),
        ListPattern list => Render("pattern-primary", "list",
            list.Elements.Count == 0 ? null : string.Join(", ", list.Elements.Select(PatternText))),
        _ => throw UnprintableError(pattern, "no C# pattern form"),
    };

    private string PatternValue(string text, string variableName) {
        MarkShadowedValue(variableName);
        return text;
    }

    private string LogicalPatternText(LogicalPattern logical) {
        if (logical.Kind == LogicalPatternKind.Not) {
            var inner = PatternText(logical.Left);
            if (logical.Left is LogicalPattern { Kind: LogicalPatternKind.And or LogicalPatternKind.Or })
                inner = Render("pattern-primary", "parenthesized", inner);
            return Render("pattern-not", "not", " " + inner);
        }
        var left = PatternText(logical.Left);
        if (logical.Left is LogicalPattern leftLogical && Precedence(leftLogical.Kind) < Precedence(logical.Kind))
            left = Render("pattern-primary", "parenthesized", left);
        var right = PatternText(logical.Right!);
        if (logical.Right is LogicalPattern rightLogical && Precedence(rightLogical.Kind) <= Precedence(logical.Kind))
            right = Render("pattern-primary", "parenthesized", right);
        var tail = Render(logical.Kind == LogicalPatternKind.And ? "pattern-and-tail" : "pattern-or-tail", "tail", " " + right);
        return left + " " + tail;
    }

    private static int Precedence(LogicalPatternKind kind) => kind switch {
        LogicalPatternKind.Or => 1,
        LogicalPatternKind.And => 2,
        LogicalPatternKind.Not => 3,
        _ => 0,
    };

    private string PropertyPatternText(PropertyPattern property) {
        var clause = Render("property-clause", "list",
            property.Properties.Count == 0
                ? " "
                : " " + string.Join(", ", property.Properties.Select(p =>
                    p.Name + ": " + PatternText(p.Pattern))) + " ");
        var name = property.VariableName is { Length: > 0 } binding
            ? PatternValue(EscapeIdent(binding), binding)
            : null;
        if (property.TargetTypeReference is not null) {
            var type = TypeText(property.TargetTypeReference);
            return name is not null
                ? Render("pattern-primary", "type-property-var", Fills.Of(("name", " " + name)), type, " " + clause)
                : Render("pattern-primary", "type-property", type, " " + clause);
        }
        return name is not null
            ? Render("pattern-primary", "property-var", Fills.Of(("name", " " + name)), clause)
            : Render("pattern-primary", "property", clause);
    }

    private string LambdaText(Lambda lambda) {
        _declScopes.Push(new LocalScope());
        var indent = _statementIndent;
        try {
            foreach (var parameter in lambda.Parameters)
                DeclareLocal(parameter.Name);
            var async = BodyContainsAwait(lambda.Body) ? Render("async-kw", "async") + " " : null;
            var block = lambda.Body as Block;
            string body;
            if (block is not null) {
                var text = BlockText(block, indent);
                var pad = Pad(indent);
                body = text.StartsWith(pad, StringComparison.Ordinal) ? text[pad.Length..] : text;
            }
            else {
                body = Expr(lambda.Body);
            }
            if (lambda.Parameters.Count == 1 && lambda.Parameters[0].TypeReference is null)
                return Render("expr-primary", block is null ? "lambda-ident" : "lambda-block-ident",
                    Fills.Of(("param", EscapeIdent(LocalText(lambda.Parameters[0].Name)))),
                    async, body);
            return Render("expr-primary", block is null ? "lambda-parens" : "lambda-block-parens",
                async, string.Join(", ", lambda.Parameters.Select(ParamText)), body);
        }
        finally {
            _statementIndent = indent;
            _declScopes.Pop();
        }
    }

    private static bool BodyContainsAwait(Node node) {
        if (node is Await) return true;
        return node.AnyChild(BodyContainsAwait);
    }

    private string BinaryChain(Node node, string rule, string pattern, string op) {
        var inner = BinaryOperand(LeftOperand(node), op, isRight: false)
            + op
            + BinaryOperand(RightOperand(node), op, isRight: true);
        // The shift row has an operand slot and a repeat-tail slot (the whole chain prints into the
        // operand); a LeftAssoc level has one chain slot.
        return rule == "expr-shift" ? Render(rule, pattern, inner, null) : Render(rule, pattern, inner);
    }

    private static Node LeftOperand(Node node) => node is BinaryOperation binary
        ? binary.LeftHandValue
        : throw new InvalidOperationException($"Node '{node.GetType().Name}' is not a binary chain.");

    private static Node RightOperand(Node node) => node is BinaryOperation binary
        ? binary.RightHandValue
        : throw new InvalidOperationException($"Node '{node.GetType().Name}' is not a binary chain.");

    private string BinaryOperand(Node node, string op, bool isRight) {
        if (isRight && op.Trim() is "/" or "%" && NonConstantZeroDivisor(node) is { } zero)
            return zero;
        var printed = PrintedNode(node);
        if (printed is Coalesce or Conditional or Assignment or Lambda)
            return "(" + Expr(node) + ")";

        var parentPrec = BinaryOpPrecedence(op);
        var childPrec = BinaryNodePrecedence(printed);
        var trimmed = op.Trim();
        var sameRank = childPrec == parentPrec;
        // Left-assoc: parenthesize a same-rank right child (`a << (b << c)`).
        // Right-assoc (`??`): parenthesize a same-rank left child.
        var parenthesize = childPrec < parentPrec
            || (trimmed is "||" && node is And)
            || (sameRank && isRight && trimmed is not "??")
            || (sameRank && !isRight && trimmed is "??");
        return parenthesize ? "(" + Expr(node) + ")" : Expr(node);
    }

    /// <summary>
    /// A constant zero divisor prints as a zero the compiler cannot fold: `x / 0` is CS0020 at
    /// compile time, while the VM divides at runtime and throws <see cref="DivideByZeroException"/>.
    /// A floating-point zero is left alone — it divides to ±∞ on both sides.
    /// </summary>
    private string? NonConstantZeroDivisor(Node divisor) {
        var convert = NamespaceText("System") + ".Convert.";
        return divisor switch {
            Constant { Value: int i and 0 } => convert + "ToInt32(0)",
            Constant { Value: long l and 0 } => convert + "ToInt64(0)",
            Constant { Value: uint ui and 0 } => convert + "ToUInt32(0)",
            Constant { Value: ulong ul and 0 } => convert + "ToUInt64(0)",
            Constant { Value: short s and 0 } => convert + "ToInt32(0)",
            Constant { Value: ushort us and 0 } => convert + "ToInt32(0)",
            Constant { Value: byte b and 0 } => convert + "ToInt32(0)",
            Constant { Value: sbyte sb and 0 } => convert + "ToInt32(0)",
            Constant { Value: decimal m and 0 } => convert + "ToDecimal(0)",
            _ => null,
        };
    }

    /// <summary>True when the node is arithmetic over nothing but integral constants — the shape
    /// C# folds at compile time.</summary>
    private static bool IsConstantIntegral(Node node) => node switch {
        Add n => IsConstantIntegralOperand(n.LeftHandValue) && IsConstantIntegralOperand(n.RightHandValue),
        Subtract n => IsConstantIntegralOperand(n.LeftHandValue) && IsConstantIntegralOperand(n.RightHandValue),
        Multiply n => IsConstantIntegralOperand(n.LeftHandValue) && IsConstantIntegralOperand(n.RightHandValue),
        Divide n => IsConstantIntegralOperand(n.LeftHandValue) && IsConstantIntegralOperand(n.RightHandValue),
        Modulo n => IsConstantIntegralOperand(n.LeftHandValue) && IsConstantIntegralOperand(n.RightHandValue),
        UnaryMinus n => IsConstantIntegralOperand(n.Operand),
        _ => false,
    };

    /// <summary>True when that fold can overflow its operand type, which is what a checked context
    /// refuses: <c>+</c>, <c>-</c> and <c>*</c> on integral constants. A negated literal cannot
    /// overflow, and neither can <c>/</c> or <c>%</c> except at <c>MinValue / -1</c>, which still
    /// fails loudly rather than silently.</summary>
    private static bool FoldCanOverflow(Node node) => node is Add or Subtract or Multiply;

    private static bool IsConstantIntegralOperand(Node node) =>
        node is Constant { Value: int or long or uint or ulong or short or ushort or byte or sbyte or char }
        || IsConstantIntegral(node);

    /// <summary>
    /// A prefix operator binds looser than anything but a primary: `-(a + b)` is not `-a + b`,
    /// and the negation of a negative literal is `- -99`, not the `--` decrement.
    /// </summary>
    private string PrefixOperandText(Node operand) {
        var text = Expr(operand);
        return BindsTighterThanAPrefix(operand) && !text.StartsWith('-') && !text.StartsWith('+')
            ? text
            : "(" + text + ")";
    }

    private bool IsWithTargetPrimaryOrUnary(Node node) => PrintedNode(node) is
        Constant or Variable or Parameter or ThisReference or Member or IndexAccess or Invoke
        or New or NewArray or TypeOf or Default or Await or NullForgiving or TypeCast
        or UnaryMinus or Not or BitwiseNot or Lambda;

    private bool BindsTighterThanAPrefix(Node node) => PrintedNode(node) is
        Constant or Variable or Parameter or ThisReference or Member or IndexAccess or Invoke
        or New or TypeCast or TypeIs or TypeAs or Await or NullForgiving or Default
        or UnaryMinus or Not or BitwiseNot;

    /// <summary>
    /// The node whose form <see cref="Expr"/> actually prints under simplification: a
    /// <c>Not</c> that rewrites to <c>!=</c>/<c>==</c> or unwraps a doubled negation prints as a
    /// binary comparison or as its inner node, so precedence and prefix parentheses follow the
    /// printed shape, not the original <c>Not</c>.
    /// </summary>
    private Node PrintedNode(Node node) {
        if (!_simplifyGenerated)
            return node;
        return node switch {
            Not { Value: Not inner } => PrintedNode(inner.Value),
            Not { Value: Equal equal } => new NotEqual(equal.LeftHandValue, equal.RightHandValue),
            Not { Value: NotEqual notEqual } => new Equal(notEqual.LeftHandValue, notEqual.RightHandValue),
            TypeCast { IsTypeAnnotation: true } annotation => PrintedNode(annotation.Operand),
            _ => node,
        };
    }

    /// <summary>A callee that is not a primary expression needs brackets, and a lambda needs more:
    /// a lambda has no type until something gives it one, so it prints as a cast to the delegate
    /// type its parameters and resolved result describe.</summary>
    private string InvokeCalleeText(Invoke invoke) => invoke.Delegate switch {
        Lambda lambda => LambdaCalleeText(lambda, invoke),
        // A direct TypeReference/NamedTypeReference callee is a method or local function
        // invocation (`H<T>()`), never a type reference: a static call on a type is a Member
        // whose Value is the type. Keep the callee's own head unqualified; its type arguments
        // are still type references.
        TypeReference reference => reference.TypeName,
        NamedTypeReference named => NamedTypeText(named, asArgument: false, qualifyHead: false),
        _ => ReceiverText(invoke.Delegate),
    };

    private string LambdaCalleeText(Lambda lambda, Invoke invoke) {
        var arguments = new List<string>();
        foreach (var parameter in lambda.Parameters) {
            if (parameter.TypeReference is null)
                return Unprintable(lambda,
                    "a lambda used as a callee needs a delegate type to cast to, and this one has an untyped parameter");
            arguments.Add(TypeText(parameter.TypeReference));
        }
        if (_analysisResult?.GetResolvedType(invoke)?.GetRuntimeType() is not { } result)
            return Unprintable(lambda,
                "a lambda used as a callee needs a delegate type to cast to, and its result type did not resolve");
        var @void = result == typeof(void);
        if (!@void)
            arguments.Add(RuntimeTypeText(result));
        var name = NamespaceText("System") + (@void ? ".Action" : ".Func");
        var delegateType = arguments.Count == 0 ? name : name + "<" + string.Join(", ", arguments) + ">";
        return "((" + delegateType + ")(" + Expr(lambda) + "))";
    }

    /// <summary>A primary-position receiver whose expression precedence is lower than a
    /// primary needs parentheses, or the postfix tail attaches to the wrong subexpression.</summary>
    /// <remarks>An array creation indexed directly reads as a further rank (<c>new int[5][0]</c>),
    /// and a negative literal prints with a prefix minus, so both need brackets too.</remarks>
    private string ReceiverText(Node receiver, bool indexed = false) {
        if (receiver is Conditional or WithExpression)
            return Expr(receiver);
        if (receiver is BaseConstructorInvocationNode { Arguments.Count: > 0 })
            return Unprintable(receiver, "a base constructor call has no C# expression form as a receiver");
        var text = Expr(receiver);
        var bracket = ExpressionPrecedence(receiver) < PrimaryPrecedence
            || (indexed && receiver is NewArray)
            || (receiver is Constant && text.StartsWith('-'));
        return bracket ? "(" + text + ")" : text;
    }

    private const int PrimaryPrecedence = 100;

    /// <summary>C# expression precedence, high to low, for primary-position receivers.
    /// A cast, await, prefix operator, binary operator, conditional, assignment, lambda
    /// or throw expression all print at or below the printed form's own parens; only
    /// primary/postfix forms — and forms that already print enclosed in parentheses —
    /// bind at primary precedence.</summary>
    private int ExpressionPrecedence(Node node) {
        node = PrintedNode(node);
        return node switch {
            UnaryMinus or Not or BitwiseNot or TypeCast or Await => 90,
            Multiply or Divide or Modulo or Add or Subtract or ShiftLeft or ShiftRight
                or LessThan or LessThanOrEqual or GreaterThan or GreaterThanOrEqual
                or Equal or NotEqual or BitwiseAnd or BitwiseOr or BitwiseXor
                or And or Or or Coalesce or Conditional => BinaryNodePrecedence(node) + 80,
            TypeIs or TypeAs or IsPattern => 86,
            Assignment or Lambda or ThrowExpression => 77,
            SuspendNode suspend => ExpressionPrecedence(suspend.Inner),
            Constant or InterpolatedString or Variable or Parameter or ThisReference or TypeOf
                or TypeDefinitionReference or TypeReference or NamedTypeReference or OptionalTypeReference
                or CollectionTypeReference or MapTypeReference or Default or NullForgiving or Member
                or IndexAccess or Invoke or New or TargetTypedNew or NewArray or CollectionExpression
                or PopCount or BaseConstructorInvocationNode or SwitchExpression
                => PrimaryPrecedence,
            _ => throw UnprintableError(node, "no expression form as a primary receiver"),
        };
    }

    /// <summary>
    /// <c>??</c> needs a nullable left operand. The VM's coalesce is a null test on whatever the
    /// left holds, so a non-nullable value type — or an untyped <c>null</c> whose right operand is
    /// one — prints through that type's nullable form.
    /// </summary>
    private string CoalesceText(Coalesce coalesce) {
        var left = Expr(coalesce.LeftHandValue);
        if (left is "null" && NullableTypeName(RuntimeTypeOf(coalesce.RightHandValue)) is { } rightNullable)
            left = $"({rightNullable})null";
        else if (NullableTypeName(RuntimeTypeOf(coalesce.LeftHandValue)) is { } nullable)
            left = $"({nullable}){left}";
        return Render("expr-coalesce", "coalesce",
            left + " ?? " + BinaryOperand(coalesce.RightHandValue, " ?? ", isRight: true));
    }

    /// <summary>A value-typed operand of <c>as</c> prints boxed: the VM's is a runtime try-cast,
    /// and `42 as string` is CS0039 while `(object)42 as string` yields null.</summary>
    private string BoxedOperandText(Node operand) =>
        RuntimeTypeOf(operand) is { IsValueType: true } ? "(object)" + Expr(operand) : Expr(operand);

    /// <summary>The nullable spelling of a non-nullable value type; null when the type already
    /// accepts <c>??</c> and <c>as</c> as it stands.</summary>
    private string? NullableTypeName(Type? type) =>
        type is { IsValueType: true } && Nullable.GetUnderlyingType(type) is null
            ? RuntimeTypeText(type) + "?"
            : null;

    private Type? RuntimeTypeOf(Node node) =>
        _analysisResult?.GetResolvedType(node)?.GetRuntimeType()
        ?? (node is Constant { Value: { } value } ? value.GetType() : null);

    private int BinaryNodePrecedence(Node node) => PrintedNode(node) switch {
        Multiply or Divide or Modulo => 9,
        Add or Subtract => 8,
        ShiftLeft or ShiftRight => 7,
        LessThan or LessThanOrEqual or GreaterThan or GreaterThanOrEqual => 6,
        Equal or NotEqual => 5,
        BitwiseAnd => 4,
        BitwiseXor => 3,
        BitwiseOr => 2,
        And => 1,
        Or => 0,
        Coalesce => -1,
        Conditional => -2,
        _ => 10,
    };

    private static int BinaryOpPrecedence(string op) => op.Trim() switch {
        "*" or "/" or "%" => 9,
        "+" or "-" => 8,
        "<<" or ">>" => 7,
        "<" or "<=" or ">" or ">=" => 6,
        "==" or "!=" => 5,
        "&" => 4,
        "^" => 3,
        "|" => 2,
        "&&" => 1,
        "||" => 0,
        "??" => -1,
        _ => 10,
    };

    private string ConstantText(Constant constant) {
        if (constant.Value == null)
            return Render("expr-primary", "null");
        if (constant.Value is bool b)
            return Render("expr-primary", b ? "true" : "false");
        if (constant.Value is string s)
            return Render("expr-primary", "string", Fills.Of(("value", StringLiteral(s))));
        if (constant.Value is char c)
            return Render("expr-primary", "char", Fills.Of(("value", CharLiteral(c))));
        return LiteralText(constant.Value)
            ?? Unprintable(constant, $"a {constant.Value.GetType().Name} constant has no faithful C# literal");
    }

    /// <summary>
    /// <c>long.MinValue</c> prints in its qualified form. The digits-plus-suffix spelling is a
    /// negated <em>positive</em> literal, and it does not re-read: <c>9223372036854775808</c> is
    /// outside a <c>long</c>, so the reader overflows on the text the writer just produced.
    /// </summary>
    private static string LongLiteral(long value) =>
        value == long.MinValue
            ? "long.MinValue"
            : value.ToString(CultureInfo.InvariantCulture) + "L";

    /// <summary>
    /// A constant's C# literal, or null when the value has no faithful one — the writer refuses
    /// rather than printing <c>ToString()</c>, which is source only by accident.
    /// </summary>
    private string? LiteralText(object value) => value switch {
        float f => FloatLiteral(f),
        double d => DoubleLiteral(d),
        decimal m => m.ToString(CultureInfo.InvariantCulture) + "m",
        long l => LongLiteral(l),
        ulong ul => ul.ToString(CultureInfo.InvariantCulture) + "UL",
        uint ui => ui.ToString(CultureInfo.InvariantCulture) + "u",
        int or short or sbyte or byte or ushort => Convert.ToString(value, CultureInfo.InvariantCulture),
        DateTime dateTime => DateTimeLiteral(dateTime),
        Array array => ArrayLiteral(array),
        System.Collections.IList list => CollectionLiteral(value.GetType(), list),
        _ => null,
    };

    /// <summary>
    /// A whole-valued <c>double</c> prints with its decimal point: <c>7</c> would re-read as an
    /// <c>int</c>, which turns division into integer division and silently changes the answer.
    /// The digits come from the round-trip format, so the literal re-reads as the same value.
    /// </summary>
    private static string DoubleLiteral(double value) {
        if (double.IsNaN(value))
            return "double.NaN";
        if (double.IsPositiveInfinity(value))
            return "double.PositiveInfinity";
        if (double.IsNegativeInfinity(value))
            return "double.NegativeInfinity";
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.AsSpan().IndexOfAny('.', 'E', 'e') >= 0 ? text : text + ".0";
    }

    private static string FloatLiteral(float value) {
        if (float.IsNaN(value))
            return "float.NaN";
        if (float.IsPositiveInfinity(value))
            return "float.PositiveInfinity";
        if (float.IsNegativeInfinity(value))
            return "float.NegativeInfinity";
        return value.ToString("R", CultureInfo.InvariantCulture) + "f";
    }

    private string DateTimeLiteral(DateTime value) {
        var system = NamespaceText("System");
        return $"new {system}.DateTime({value.Ticks.ToString(CultureInfo.InvariantCulture)}L, {system}.DateTimeKind.{value.Kind})";
    }

    private string? ArrayLiteral(Array array) {
        if (array.Rank != 1 || array.GetType().GetElementType() is not { } element)
            return null;
        return Elements(array) is { } items
            ? $"new {RuntimeTypeText(element)}[] {{ {items} }}"
            : null;
    }

    private string? CollectionLiteral(Type type, System.Collections.IList items) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)
        && Elements(items) is { } elements
            ? $"new {RuntimeTypeText(type)} {{ {elements} }}"
            : null;

    private string? Elements(System.Collections.IEnumerable items) {
        var printed = new List<string>();
        foreach (var item in items) {
            if (item is null) {
                printed.Add("null");
                continue;
            }
            if (LiteralText(item) is not { } text)
                return null;
            printed.Add(text);
        }
        return string.Join(", ", printed);
    }

    private static string StringLiteral(string value) {
        var sb = new StringBuilder("\"");
        foreach (var ch in value) {
            sb.Append(ch switch {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\0' => "\\0",
                _ when char.IsControl(ch) => "\\u" + ((int)ch).ToString("x4", CultureInfo.InvariantCulture),
                _ => ch.ToString(),
            });
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>Prints an interpolated string back as <c>$"…"</c> — the inverse of
    /// the reader's fold, so write→read→write is stable.</summary>
    private string InterpolatedText(InterpolatedString node) {
        var sb = new StringBuilder("$\"");
        for (var i = 0; i < node.Literals.Count; i++) {
            sb.Append(InterpolatedLiteral(node.Literals[i]));
            if (i < node.Holes.Count)
                sb.Append('{').Append(Expr(node.Holes[i])).Append('}');
        }
        sb.Append('"');
        return Render("expr-primary", "interpolated", Fills.Of(("value", sb.ToString())));
    }

    /// <summary>Encodes one literal segment: braces for the interpolation syntax and
    /// string escapes for the C# literal, in a single pass so the two do not interfere.</summary>
    private static string InterpolatedLiteral(string value) {
        var sb = new StringBuilder();
        foreach (var ch in value) {
            sb.Append(ch switch {
                '{' => "{{",
                '}' => "}}",
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\0' => "\\0",
                _ when char.IsControl(ch) => "\\u" + ((int)ch).ToString("x4", CultureInfo.InvariantCulture),
                _ => ch.ToString(),
            });
        }
        return sb.ToString();
    }

    private static string CharLiteral(char value) => value switch {
        '\\' => "'\\\\'",
        '\'' => "'\\''",
        '\n' => "'\\n'",
        '\r' => "'\\r'",
        '\t' => "'\\t'",
        '\0' => "'\\0'",
        _ when char.IsControl(value) => "'\\u" + ((int)value).ToString("x4", CultureInfo.InvariantCulture) + "'",
        _ => $"'{value}'",
    };

    // ── types / text helpers ─────────────────────────────────────────────────

    private string TypeText(Node type) => TypeText(type, asArgument: false);

    /// <summary>
    /// <paramref name="type"/> as C# text. <paramref name="asArgument"/> is the spelling a type gets inside a nullable,
    /// a collection or a generic's arguments: a keyword or short name there, the full name at the top level. Both are
    /// what a CLR reference prints as, so a stated definition prints the same. Inside a type whose member or a local
    /// in scope has the type's simple name, the reference is qualified with its namespace so the member cannot shadow it.
    /// </summary>
    private string TypeText(Node type, bool asArgument) => type switch {
        // A ground type is written as C# spells it in every position (`int`, `string`, `DateTime`); any other CLR type
        // follows the rule a named reference follows.
        TypeDefinitionReference t when CSharpTypeNames.SpellingOf(t.TypeDefinition) is { } spelled =>
            GroundTypeText(t, spelled),
        TypeDefinitionReference t when t.TypeDefinition is IClrTypeDefinition { RuntimeType: var clr } =>
            ClrTypeTextForContext(clr, asArgument),
        TypeDefinitionReference t => DefinitionTypeText(t),
        TypeReference t => TypeReferenceTypeText(t),
        NamedTypeReference n => NamedTypeText(n, asArgument),
        OptionalTypeReference o => TypeText(o.InnerType, asArgument: true) + "?",
        CollectionTypeReference { Kind: CollectionKind.Array } c => TypeText(c.ElementType, asArgument: true) + "[]",
        CollectionTypeReference c => CollectionTypeText(c.Kind == CollectionKind.Set ? "ISet" : "List",
            c.Kind == CollectionKind.Set ? "System.Collections.Generic.ISet" : "System.Collections.Generic.List",
            c.ElementType),
        MapTypeReference m => GenericTypeText("Dictionary", "System.Collections.Generic.Dictionary",
            TypeText(m.KeyType, asArgument: true), TypeText(m.ValueType, asArgument: true)),
        ResolvedTypeReference r => ResolvedDefinitionTypeText(r.TypeDefinition),
        _ => type.ToString() ?? "object",
    };

    /// <summary>A generic type's text, qualifying its head only when the enclosing class shadows the simple name.</summary>
    private string GenericTypeText(string shortHead, string fullName, params string[] arguments) {
        var head = IsShadowed(shortHead) ? QualifyShadowed(fullName, shortHead, null) : shortHead;
        return head + "<" + string.Join(", ", arguments) + ">";
    }

    private string CollectionTypeText(string shortHead, string fullName, Node elementType) =>
        GenericTypeText(shortHead, fullName, TypeText(elementType, asArgument: true));

    private string GroundTypeText(TypeDefinitionReference reference, string spelled) {
        if (spelled.Contains("[]", StringComparison.Ordinal) || CSharpKeywords.Contains(spelled))
            return spelled;
        var simple = SimpleTypeName(spelled);
        if (!IsShadowed(simple))
            return spelled;
        var full = TypeDefinitionFullName(reference.TypeDefinition);
        return QualifyShadowed(full.Contains('.') ? full : spelled, simple, reference);
    }

    private string DefinitionTypeText(TypeDefinitionReference reference) {
        if (CSharpKeywords.Contains(reference.TypeName))
            return EscapeTypeName(reference.TypeName);
        var simple = SimpleTypeName(reference.TypeName);
        if (!IsShadowed(simple))
            return EscapeTypeName(reference.TypeName);
        return QualifyShadowed(TypeDefinitionFullName(reference.TypeDefinition), simple, reference);
    }

    /// <summary>A <see cref="TypeReference"/> in receiver position. Product generators also use
    /// <c>TypeReference</c> for local variables (<c>modelBuilder</c>, <c>db</c>); only a name that
    /// denotes a type is qualified when a local of that name shadows it.</summary>
    private string TypeReferenceReceiverText(TypeReference reference) {
        var name = reference.TypeName;
        if (CSharpKeywords.Contains(name) || !LooksLikeTypeName(name))
            return name;
        var simple = SimpleTypeName(name);
        if (_simplifyGenerated && name.StartsWith("Poly.Runtime.", StringComparison.Ordinal)
            && !IsShortenedTypeShadowed(simple))
            return EscapeTypeName(simple);
        if (!IsShadowed(simple))
            return name;
        return QualifyShadowed(name, simple, reference);
    }

    private bool LooksLikeTypeName(string name) {
        var simple = SimpleTypeName(name);
        if (_domainTypeNames?.Contains(simple) == true)
            return true;
        if (KnownTypeNamespaces.ContainsKey(simple))
            return true;
        if (name.Contains('.', StringComparison.Ordinal))
            return true;
        return name.Length > 0 && char.IsUpper(name[0]);
    }

    private string TypeReferenceTypeText(TypeReference reference) {
        if (CSharpKeywords.Contains(reference.TypeName))
            return EscapeTypeName(reference.TypeName);
        var simple = SimpleTypeName(reference.TypeName);
        if (_simplifyGenerated
            && reference.TypeName.StartsWith("Poly.Runtime.", StringComparison.Ordinal)
            && !IsShortenedTypeShadowed(simple))
            return EscapeTypeName(simple);
        if (!IsShadowed(simple))
            return EscapeTypeName(reference.TypeName);
        return QualifyShadowed(reference.TypeName, simple, reference);
    }

    private string ResolvedDefinitionTypeText(ITypeDefinition definition) {
        var full = TypeDefinitionFullName(definition);
        var simple = SimpleTypeName(full);
        return IsShadowed(simple) ? QualifyShadowed(full, simple, null) : EscapeTypeName(full);
    }

    private string ClrTypeTextForContext(Type clr, bool asArgument) {
        if (clr.IsArray) {
            var element = clr.GetElementType();
            if (element is null || !IsShadowed(SimpleClrTypeName(element)))
                return asArgument ? ArgumentSpelling(ClrTypeName(clr)) : ClrTypeText(clr);
            return ClrTypeTextForContext(element, asArgument: true) + "[]";
        }
        var nullable = Nullable.GetUnderlyingType(clr);
        if (nullable is not null) {
            if (!IsShadowed(SimpleClrTypeName(nullable)))
                return asArgument ? ArgumentSpelling(ClrTypeName(clr)) : ClrTypeText(clr);
            return ClrTypeTextForContext(nullable, asArgument: true) + "?";
        }
        var simple = SimpleClrTypeName(clr);
        if (!IsShadowed(simple))
            return asArgument ? ArgumentSpelling(ClrTypeName(clr)) : ClrTypeText(clr);
        if (clr.IsGenericType) {
            var definition = clr.GetGenericTypeDefinition();
            var head = MakeAbsolute(StripGenericArity(ClrTypeName(definition)));
            var arguments = clr.GetGenericArguments().Select(argument => ClrTypeTextForContext(argument, asArgument: true));
            return head + "<" + string.Join(", ", arguments) + ">";
        }
        return MakeAbsolute(StripGenericArity(ClrTypeName(clr)));
    }

    /// <summary>The simple name a CLR type is written as (its generic head, nullable/array element unwrapped).</summary>
    private static string SimpleClrTypeName(Type type) {
        if (type.IsArray)
            return SimpleClrTypeName(type.GetElementType() ?? type);
        var nullable = Nullable.GetUnderlyingType(type);
        if (nullable is not null)
            return SimpleClrTypeName(nullable);
        var name = type.IsGenericType ? type.Name : (type.FullName ?? type.Name);
        return SimpleTypeName(name);
    }

    /// <summary>A named reference: a generic prints its short head and its arguments, a plain type its full name at the
    /// top level and its C# spelling as an argument. A shadowed name is qualified with its namespace.</summary>
    private string NamedTypeText(NamedTypeReference reference, bool asArgument, bool qualifyHead = true) {
        var simple = SimpleTypeName(reference.FullName);
        var shadowed = qualifyHead && IsShadowed(simple);
        if (_simplifyGenerated
            && string.Equals(reference.FullName, "System.Linq.Enumerable", StringComparison.Ordinal)
            && !IsShortenedTypeShadowed(simple))
            return "Enumerable";
        if (_simplifyGenerated
            && reference.FullName.StartsWith("Poly.Runtime.", StringComparison.Ordinal)
            && !IsShortenedTypeShadowed(simple)) {
            var shortHead = ShortTypeHead(reference.FullName);
            return reference.TypeArguments is { Count: > 0 } shortArguments
                ? EscapeTypeName(shortHead) + "<"
                    + string.Join(", ", shortArguments.Select(argument => TypeText(argument, asArgument: true))) + ">"
                : EscapeTypeName(shortHead);
        }
        if (reference.TypeArguments is { Count: > 0 } arguments) {
            // A CLR-erased generic name carries a backtick ("Func`2"); its head is the short name. A name already
            // written as C# ("System.Func") keeps its qualification, except the collection family whose using is
            // inferred from the printed text.
            var head = reference.FullName.Contains('`', StringComparison.Ordinal)
                ? ShortTypeHead(reference.FullName)
                : _shortenCollections && reference.FullName.StartsWith("System.Collections.Generic.", StringComparison.Ordinal)
                    ? ShortTypeHead(reference.FullName)
                    : string.Concat(ArgumentSpelling(reference.FullName));
            if (shadowed)
                head = QualifyShadowed(StripGenericArity(reference.FullName), simple, reference);
            return head + "<"
                + string.Join(", ", arguments.Select(argument => TypeText(argument, asArgument: true))) + ">";
        }
        if (_shortenCollections && reference.FullName.StartsWith("System.Collections.Generic.", StringComparison.Ordinal))
            return shadowed
                ? QualifyShadowed(StripGenericArity(reference.FullName), simple, reference)
                : EscapeTypeName(ShortTypeHead(reference.FullName));
        var text = asArgument ? ArgumentSpelling(reference.FullName) : EscapeTypeName(reference.FullName.Replace('+', '.'));
        if (!shadowed || CSharpKeywords.Contains(text))
            return text;
        return QualifyShadowed(StripGenericArity(reference.FullName), simple, reference);
    }

    /// <summary>True when a member of the enclosing type or a parameter/local in scope is spelled
    /// <paramref name="simpleName"/>, so a bare type name would bind to that value or member instead of the type.</summary>
    private bool IsShadowed(string simpleName) {
        if (simpleName.Length == 0)
            return false;
        foreach (var scope in _declScopes)
            if (scope.ShadowNames.Contains(simpleName))
                return true;
        foreach (var scope in _typeMemberScopes)
            if (scope.Contains(simpleName))
                return true;
        return false;
    }

    /// <summary>A simple generated-domain name also hides a shortened support/CLR type.</summary>
    private bool IsShortenedTypeShadowed(string simpleName) =>
        IsShadowed(simpleName) || _domainTypeNames?.Contains(simpleName) == true;

    private static string SimpleTypeName(string fullName) {
        var normalized = StripGenericArity(fullName.Replace('+', '.'));
        var dot = normalized.LastIndexOf('.');
        return dot >= 0 ? normalized[(dot + 1)..] : normalized;
    }

    /// <summary>A generic type's full name without its arity tick: <c>List`1</c> is <c>List</c>.</summary>
    private static string StripGenericArity(string fullName) {
        if (!fullName.Contains('`', StringComparison.Ordinal))
            return fullName;
        var sb = new StringBuilder(fullName.Length);
        for (var index = 0; index < fullName.Length; index++) {
            if (fullName[index] != '`') {
                sb.Append(fullName[index]);
                continue;
            }
            index++;
            while (index < fullName.Length && char.IsAsciiDigit(fullName[index]))
                index++;
            index--;
        }
        return sb.ToString();
    }

    /// <summary>A fully qualified reference with the namespace root made absolute when a member or local
    /// shadows that root; otherwise <paramref name="name"/> itself, escaped for C# keywords.</summary>
    private string MakeAbsolute(string name) {
        var normalized = name.Replace('+', '.').Replace("global::", "");
        var escaped = EscapeTypeName(normalized);
        var dot = normalized.IndexOf('.');
        var root = dot >= 0 ? normalized[..dot] : normalized;
        return IsNamespaceRootShadowed(root) ? "global::" + escaped : escaped;
    }

    /// <summary>True when the first segment of a qualified name would bind to a member, local or
    /// generated type instead of the namespace: a domain type named like its own namespace is the
    /// common case (inside <c>namespace Authoring</c>, <c>Authoring.Fine</c> binds type
    /// <c>Authoring.Authoring</c>).</summary>
    private bool IsNamespaceRootShadowed(string root) =>
        IsShadowed(root)
        || _domainTypeNames?.Contains(root) == true
        || _emittedTypeNames.Contains(root);

    /// <summary>The namespace-qualified spelling of a shadowed type reference. <paramref name="fullName"/>
    /// is the reference's own name when it already carries one; an unqualified name resolves through the
    /// referencing node's namespace, the known BCL/runtime namespaces, then the current generated namespace.</summary>
    private string QualifyShadowed(string fullName, string simpleName, Node? node) {
        var normalized = StripGenericArity(fullName.Replace('+', '.'));
        string qualified;
        if (normalized.Contains('.', StringComparison.Ordinal)) {
            qualified = normalized;
        }
        else {
            var ns = ResolveTypeNamespace(node, simpleName);
            // A bare reader/writer unit with no namespace context leaves an unknown type name
            // alone: inventing `global::Name` would point at the global namespace, not its using.
            if (string.IsNullOrEmpty(ns))
                return EscapeTypeName(normalized);
            qualified = ns + "." + normalized;
        }
        return MakeAbsolute(qualified);
    }

    private string? ResolveTypeNamespace(Node? node, string simpleName) {
        if (node is NamedTypeReference { Namespace: { Length: > 0 } ns })
            return ns;
        if (node is TypeDefinitionReference { TypeDefinition: var definition }) {
            if (definition.Namespace is { Length: > 0 } namespaceName)
                return namespaceName;
            var full = TypeDefinitionFullName(definition);
            var dot = full.LastIndexOf('.');
            if (dot > 0)
                return full[..dot];
        }
        if (node is ResolvedTypeReference { TypeDefinition: var resolved }) {
            if (resolved.Namespace is { Length: > 0 } namespaceName)
                return namespaceName;
            var full = TypeDefinitionFullName(resolved);
            var dot = full.LastIndexOf('.');
            if (dot > 0)
                return full[..dot];
        }
        var simple = RemoveArraySuffix(simpleName);
        if (_domainTypeNames?.Contains(simple) == true)
            return _currentNamespace ?? _defaultTypeNamespace;
        if (KnownTypeNamespaces.TryGetValue(simple, out var known))
            return known;
        return _currentNamespace ?? _defaultTypeNamespace;
    }

    private static string RemoveArraySuffix(string name) =>
        name.EndsWith("[]", StringComparison.Ordinal) ? name[..^2] : name;

    private static string TypeDefinitionFullName(ITypeDefinition definition) =>
        string.IsNullOrEmpty(definition.FullName) || string.Equals(definition.FullName, definition.Name, StringComparison.Ordinal)
            ? definition.Name
            : definition.FullName;

    /// <summary>The unqualified, tick-stripped head of a generic type's full name: <c>List`1</c> is <c>List</c>.</summary>
    private static string ShortTypeHead(string fullName) {
        var name = fullName.Replace('+', '.');
        var dot = name.LastIndexOf('.');
        var head = dot >= 0 ? name[(dot + 1)..] : name;
        var tick = head.IndexOf('`');
        return tick >= 0 ? head[..tick] : head;
    }

    /// <summary>The C# spelling of a type named in an argument position: a keyword for a primitive, an array's
    /// element spelling, or the full name.</summary>
    private static string ArgumentSpelling(string fullName) {
        if (fullName.EndsWith("[]", StringComparison.Ordinal))
            return ArgumentSpelling(fullName[..^2]) + "[]";
        return fullName switch {
            "System.Boolean" => "bool",
            "System.Byte" => "byte",
            "System.SByte" => "sbyte",
            "System.Int16" => "short",
            "System.UInt16" => "ushort",
            "System.Int32" => "int",
            "System.UInt32" => "uint",
            "System.Int64" => "long",
            "System.UInt64" => "ulong",
            "System.Single" => "float",
            "System.Double" => "double",
            "System.Decimal" => "decimal",
            "System.Char" => "char",
            "System.String" => "string",
            "System.Object" => "object",
            _ => EscapeTypeName(fullName.Replace('+', '.'))
        };
    }

    private string ParamsText(IReadOnlyList<Parameter>? parameters) =>
        Render("params", "list", ParamListText(parameters));

    private string PrimaryParamsText(IReadOnlyList<Parameter>? parameters) =>
        parameters is { Count: > 0 } ? ParamsText(parameters) : "";

    private string ParamListText(IReadOnlyList<Parameter>? parameters) =>
        parameters is null ? "" : string.Join(", ", parameters.Select(ParamText));

    private string ParamText(Parameter param) {
        var attributes = param.Attributes.Count == 0
            ? ""
            : string.Concat(param.Attributes.Select(attribute => AttributeText(attribute, 0))) + " ";
        var modifierText = param.Modifier switch {
            ParameterModifier.Out => "out ",
            ParameterModifier.Params => "params ",
            ParameterModifier.This => "this ",
            _ => "",
        };
        return attributes
            + modifierText
            + (param.TypeReference != null ? TypeText(param.TypeReference) + " " : "")
            + EscapeIdent(LocalText(param.Name))
            + (param.DefaultValue != null ? " = " + Expr(param.DefaultValue) : "");
    }

    private string ArgsText(IReadOnlyList<Node> arguments) =>
        Render("args", "list", ArgListText(arguments));

    private string InvocationArgsText(IReadOnlyList<Node> arguments) =>
        Render("args", "list", arguments.Count == 0
            ? ""
            : string.Join(", ", arguments.Select(argument =>
                _simplifyGenerated
                && argument is TypeCast { Operand: Constant { Value: null }, TargetTypeReference: OptionalTypeReference }
                    ? "null"
                    : Expr(argument))));

    private string ArgListText(IReadOnlyList<Node> arguments) =>
        arguments.Count == 0 ? "" : string.Join(", ", arguments.Select(Expr));

    private string CollectionElementsText(IReadOnlyList<CollectionElement> elements) =>
        elements.Count == 0
            ? ""
            : string.Join(", ", elements.Select(element =>
                (element.IsSpread ? ".. " : "") + Expr(element.Value)));

    private string GenericParamsText(IReadOnlyList<Parameter>? parameters) =>
        parameters is { Count: > 0 }
            ? Render("generic-params", "list", Fills.Of(("open", "<"), ("close", ">")),
                string.Join(", ", parameters.Select(p => EscapeIdent(p.Name))))
            : "";

    private string LineageText(TypeDefinitionNode typeDef) {
        var lineage = Enumerable.Empty<Node>()
            .Concat(typeDef.BaseType is null ? [] : [typeDef.BaseType])
            .Concat(typeDef.Interfaces ?? [])
            .ToArray();
        return lineage.Length == 0 ? "" : " : " + string.Join(", ", lineage.Select(TypeText));
    }

    private string AttributesText(IReadOnlyList<AttributeNode> attributes, int indent) {
        if (attributes.Count == 0)
            return "";
        var sb = new StringBuilder();
        foreach (var attr in attributes)
            sb.AppendLine(AttributeText(attr, indent));
        return sb.ToString();
    }

    private string AttributeText(AttributeNode attr, int indent) =>
        Pad(indent) + (attr.Arguments.Count > 0
            ? Render("attribute", "args", Fills.Of(("open", "["), ("close", "]")),
                attr.Name, Render("args", "list", string.Join(", ", attr.Arguments.Select(Expr))))
            : Render("attribute", "bare", Fills.Of(("open", "["), ("close", "]")), attr.Name));

    private void WriteAttributes(StringBuilder sb, IReadOnlyList<AttributeNode> attributes, int indent) {
        foreach (var attr in attributes)
            sb.AppendLine(AttributeText(attr, indent));
    }

    private static string AccessModifierText(AccessModifier modifier) => modifier switch {
        AccessModifier.Public => "public ",
        AccessModifier.Private => "private ",
        AccessModifier.Internal => "internal ",
        AccessModifier.Protected => "protected ",
        _ => "",
    };

    /// <summary>
    /// A bare or dotted name before a signed operand is a binary operator:
    /// <c>(Customer)-c</c>. Keyword and constructed types stay casts:
    /// <c>(int)-7</c>, <c>(List&lt;int&gt;)-x</c>.
    /// </summary>
    private static bool CastOfSignedOperandIsSubtraction(string type) {
        if (type.IndexOfAny(['<', '>', '?', '[', ']']) >= 0)
            return false;
        var head = type.Split('.')[0];
        return !CSharpKeywords.Contains(head);
    }

    /// <summary>Escapes a type name that is a keyword. <c>void</c> stays bare:
    /// actions return <c>TypeReference("void")</c> and there is no void primitive.
    /// A dotted name escapes only its last segment.</summary>
    private static string EscapeTypeName(string name) {
        if (name == "void")
            return name;
        var dot = name.LastIndexOf('.');
        if (dot < 0)
            return EscapeIdent(name);
        return name[..(dot + 1)] + EscapeIdent(name[(dot + 1)..]);
    }

    private static bool UsesSystem(string text) =>
        ContainsIdentifier(text, "DateOnly")
        || ContainsIdentifier(text, "DateTime")
        || ContainsIdentifier(text, "DateTimeOffset")
        || ContainsIdentifier(text, "TimeSpan")
        || ContainsIdentifier(text, "TimeOnly")
        || ContainsIdentifier(text, "Guid")
        || ContainsIdentifier(text, "ArgumentNullException")
        || ContainsIdentifier(text, "Enum")
        || ContainsIdentifier(text, "InvalidOperationException");

    private static readonly string[] CollectionTypeNames = [
        "Comparer", "Dictionary", "EqualityComparer", "HashSet", "KeyValuePair", "LinkedList",
        "List", "PriorityQueue", "Queue", "ReferenceEqualityComparer", "SortedDictionary",
        "SortedList", "SortedSet", "Stack", "ICollection", "IComparer", "IDictionary",
        "IEnumerable", "IEnumerator", "IEqualityComparer", "IList", "IReadOnlyCollection",
        "IReadOnlyDictionary", "IReadOnlyList", "ISet",
    ];

    /// <summary>Simple names the generated code references without a qualification, mapped to the
    /// namespace they live in so a shadowed reference can be qualified without blanket-qualifying the rest.</summary>
    private static readonly FrozenDictionary<string, string> KnownTypeNamespaces = BuildKnownTypeNamespaces();

    private static FrozenDictionary<string, string> BuildKnownTypeNamespaces() {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in RuntimeSupport.Types)
            if (type.Name is not ("Frame" or "CreatedInstance"))
                map.TryAdd(type.Name, "Poly.Runtime");
        // The HTTP support unit's types (Poly.Runtime.Http.cs) live in the same namespace.
        map.TryAdd("DomainFailureStatus", "Poly.Runtime");
        map.TryAdd("FailureProblem", "Poly.Runtime");
        foreach (var name in CollectionTypeNames)
            map.TryAdd(name, "System.Collections.Generic");
        foreach (var name in new[] {
            "DateTime", "DateOnly", "TimeOnly", "TimeSpan", "Guid", "DateTimeOffset",
            "Exception", "ArgumentException", "ArgumentNullException", "ArgumentOutOfRangeException",
            "InvalidOperationException", "NotSupportedException", "OverflowException", "DivideByZeroException",
            "FormatException", "TimeoutException", "Object", "String", "Math", "Convert", "StringComparer",
            "IFormattable", "Action", "Func", "Nullable", "Array", "Enum", "Type", "Activator", "IDisposable",
            "IAsyncDisposable",
        })
            map.TryAdd(name, "System");
        map.TryAdd("Task", "System.Threading.Tasks");
        map.TryAdd("CancellationToken", "System.Threading");
        map.TryAdd("CancellationTokenSource", "System.Threading");
        map.TryAdd("Monitor", "System.Threading");
        map.TryAdd("BitOperations", "System.Numerics");
        map.TryAdd("Regex", "System.Text.RegularExpressions");
        foreach (var name in new[] {
            "DbSet", "DbContext", "DbContextOptions", "EntityState", "ModelBuilder",
            "DbUpdateException", "DbUpdateConcurrencyException", "PropertyAccessMode", "DeleteBehavior",
        })
            map.TryAdd(name, "Microsoft.EntityFrameworkCore");
        foreach (var name in new[] { "EntityTrackedEventArgs", "EntityEntry" })
            map.TryAdd(name, "Microsoft.EntityFrameworkCore.ChangeTracking");
        foreach (var name in new[] { "Results", "IResult", "HttpContext", "IHttpContextAccessor" })
            map.TryAdd(name, "Microsoft.AspNetCore.Http");
        foreach (var name in new[] { "WebApplication", "WebApplicationBuilder" })
            map.TryAdd(name, "Microsoft.AspNetCore.Builder");
        foreach (var name in new[] { "ReferenceHandler", "JsonStringEnumConverter" })
            map.TryAdd(name, "System.Text.Json.Serialization");
        foreach (var name in new[] { "JsonSerializer", "JsonSerializerOptions" })
            map.TryAdd(name, "System.Text.Json");
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static bool UsesCollections(string text) =>
        CollectionTypeNames.Any(name => ContainsIdentifier(text, name));

    /// <summary>The shared result family's namespace: the type the printed members
    /// return and call.</summary>
    private static bool UsesDomainResult(string text) =>
        ContainsIdentifier(text, "DomainResult");

    private static readonly string[] RuntimeTypeNames = BuildRuntimeTypeNames();

    private static string[] BuildRuntimeTypeNames() {
        string[] names = [.. RuntimeSupport.Types.Select(type => type.Name), "IStoragePort", "DateTimeInstant", "ArithmeticOverflow", "FailureProblem"];
        return [.. names.Distinct(StringComparer.Ordinal)];
    }

    private static bool UsesRuntimeType(string text) =>
        RuntimeTypeNames.Any(name => ContainsIdentifier(text, name));

    private static bool UsesLinq(string text) =>
        ContainsIdentifier(text, "Enumerable")
        || text.Contains(".Any(", StringComparison.Ordinal)
        || text.Contains(".All(", StringComparison.Ordinal)
        || text.Contains(".Count(", StringComparison.Ordinal);

    /// <summary>The shared fail-closed exception's namespace: the type a void printed
    /// body throws.</summary>
    private static bool UsesConstraintFailure(string text) =>
        ContainsIdentifier(text, "ConstraintFailureException");

    private static bool ContainsIdentifier(string text, string identifier) {
        for (var index = text.IndexOf(identifier, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(identifier, index + 1, StringComparison.Ordinal)) {
            var before = index == 0
                || !(char.IsLetterOrDigit(text[index - 1]) || text[index - 1] == '_');
            if (index > 0 && text[index - 1] == '.') {
                index = index + identifier.Length - 1;
                continue;
            }
            var afterIndex = index + identifier.Length;
            var after = afterIndex == text.Length
                || !(char.IsLetterOrDigit(text[afterIndex]) || text[afterIndex] == '_');
            if (before && after) {
                // An enum member or member name (`List = 0, List,`) is not a type use.
                var next = afterIndex;
                while (next < text.Length && char.IsWhiteSpace(text[next]))
                    next++;
                if (next < text.Length && (text[next] == '=' || text[next] == ',' || text[next] == '}')) {
                    index = afterIndex - 1;
                    continue;
                }
                return true;
            }
        }
        return false;
    }

    private static string EscapeIdent(string name) =>
        CSharpKeywords.Contains(name) ? "@" + name : name;

    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal) {
        "abstract","as","base","bool","break","byte","case","catch","char","checked",
        "class","const","continue","decimal","default","delegate","do","double","else",
        "enum","event","explicit","extern","false","finally","fixed","float","for",
        "foreach","goto","if","implicit","in","int","interface","internal","is","lock",
        "long","namespace","new","null","object","operator","out","override","params",
        "private","protected","public","readonly","ref","return","sbyte","sealed","short",
        "sizeof","stackalloc","static","string","struct","switch","this","throw","true",
        "try","typeof","uint","ulong","unchecked","unsafe","ushort","using","virtual",
        "void","volatile","while","add","and","alias","ascending","async","await",
        "by","descending","dynamic","equals","file","from","get","global","group","init",
        "into","join","let","managed","nameof","nint","not","notnull","nuint","on",
        "or","orderby","partial","record","remove","required","scoped","select","set",
        "unmanaged","var","when","where","with","yield",
    };
}