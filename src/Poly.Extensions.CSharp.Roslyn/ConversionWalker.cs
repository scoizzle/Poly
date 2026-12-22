using System.Globalization;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// Walks every operation of one document once and records the conversions the compiler states: those with an operation of
/// their own, and those it states only as a property of another operation or through the semantic model.
/// </summary>
internal sealed class ConversionWalker(
    string document, SemanticModel model, CSharpCompilation compilation, IReadOnlySet<string> membersWithErrors,
    bool includeExplicit) {
    private readonly ConversionClassifier _classifier = new(compilation);
    private readonly HashSet<IOperation> _visited = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(string? Member, string Construct, string Code)> _uncovered = [];
    private string? _member;

    public List<ConversionFact> Facts { get; } = [];
    public List<CoverageLedgerEntry> Ledger { get; } = [];
    public HashSet<string> Members { get; } = new(StringComparer.Ordinal);

    public void Walk(CancellationToken cancellationToken) {
        foreach (var node in model.SyntaxTree.GetRoot(cancellationToken).DescendantNodesAndSelf()) {
            cancellationToken.ThrowIfCancellationRequested();
            IOperation? operation;
            try {
                operation = model.GetOperation(node, cancellationToken);
            }
            catch (InsufficientExecutionStackException) {
                _member = Enter(node);
                NotWalked(node, "too-complex");
                continue;
            }
            if (operation is null || _visited.Contains(operation))
                continue;
            // Normally the root itself. An operation its parent does not list as a child is entered from here instead.
            while (operation.Parent is { } parent && !_visited.Contains(parent))
                operation = parent;
            _member = Enter(operation.Syntax);
            WalkTree(operation, cancellationToken);
        }
    }

    private string? Enter(SyntaxNode node) {
        var member = CSharpSpelling.MemberOf(node, model);
        if (member is not null)
            Members.Add(member);
        return member;
    }

    // An explicit stack: generated source nests deeper than the thread's.
    private void WalkTree(IOperation root, CancellationToken cancellationToken) {
        var pending = new Stack<IOperation>([root]);
        while (pending.TryPop(out var operation)) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_visited.Add(operation))
                continue;
            // nameof evaluates nothing, so its operand converts nothing; a type there has no operation of its own.
            if (OperationCoverage.ExclusionOf(operation.Kind) is { } exclusion
                && !(operation.Kind is OperationKind.None && (IsStackAlloc(operation.Syntax) || IsInNameOf(operation))))
                NotWalked(operation.Syntax, exclusion);
            Collect(operation);
            foreach (var child in operation.ChildOperations)
                pending.Push(child);
        }
    }

    // Its size and elements are children, and Collect states the one conversion of its own.
    private static bool IsStackAlloc(SyntaxNode syntax) =>
        syntax is StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax;

    private static bool IsInNameOf(IOperation operation) {
        for (var parent = operation.Parent; parent is not null; parent = parent.Parent) {
            if (parent is INameOfOperation)
                return true;
        }
        return false;
    }

    private void Collect(IOperation operation) {
        AddReceiver(operation);
        switch (operation) {
            case IConversionOperation conversion:
                AddOperation(conversion);
                break;
            // A lambda or method group converted to a delegate has this operation in place of a conversion.
            // new Action(other) converts nothing: it makes a delegate that calls other (C# standard §12.8.17.6).
            case IDelegateCreationOperation { Target: IAnonymousFunctionOperation or IMethodReferenceOperation } creation:
                AddTargetTyped(creation, creation.Type, creation.IsImplicit, creation.Target is IAnonymousFunctionOperation
                    ? ("lambda", CSharpConversionNames.Lambda) : ("method group", CSharpConversionNames.MethodGroup));
                break;
            case IAddressOfOperation { Reference: IMethodReferenceOperation } address:
                AddTargetTyped(address, address.Type, address.Syntax is not CastExpressionSyntax,
                    ("method group", CSharpConversionNames.MethodGroup));
                break;
            case IInterpolatedStringHandlerCreationOperation handler:
                AddTargetTyped(handler, handler.Type, handler.IsImplicit,
                    ("interpolated string", CSharpConversionNames.InterpolatedStringHandler));
                break;
            // Roslyn has no operation for stackalloc and states no conversion, but the pointer becomes a span here.
            case { Kind: OperationKind.None, Type: INamedTypeSymbol span } when IsStackAlloc(operation.Syntax):
                AddTargetTyped(operation, span, isImplicit: true, ("stackalloc", CSharpConversionNames.StackAlloc));
                break;
            case ICompoundAssignmentOperation compound:
                AddCompound(compound);
                break;
            // A predefined ++ takes and returns its own type, byte included (C# standard §12.8.16), so only a declared one converts.
            case IIncrementOrDecrementOperation { OperatorMethod: { Parameters: [var parameter] } method } increment:
                AddClassified(increment.Target.Type, Lift(parameter.Type, increment.IsLifted), increment.Syntax, ConversionSites.Operand);
                AddClassified(Lift(method.ReturnType, increment.IsLifted), increment.Target.Type, increment.Syntax, ConversionSites.Assignment);
                break;
            case ICoalesceOperation coalesce:
                AddApplied(ConversionClassifier.UnderlyingOf(coalesce.Value.Type) ?? coalesce.Value.Type, coalesce.Type,
                    coalesce.GetValueConversion(), coalesce.Value.Syntax, SiteOf(coalesce));
                break;
            // x ??= 1 on an int? is an int, which is stored back as an int?.
            case ICoalesceAssignmentOperation assignment
                when SymbolEqualityComparer.Default.Equals(ConversionClassifier.UnderlyingOf(assignment.Target.Type), assignment.Type):
                AddClassified(assignment.Type, assignment.Target.Type, assignment.Value.Syntax, ConversionSites.Assignment);
                break;
            case ISpreadOperation spread:
                AddApplied(spread.ElementType, SpreadTargetOf(spread), spread.GetElementConversion(),
                    spread.Syntax, SiteOf(spread));
                break;
            case IDeconstructionAssignmentOperation { Syntax: AssignmentExpressionSyntax assignment } deconstruction:
                AddDeconstruction(model.GetDeconstructionInfo(assignment), deconstruction.Value.Type,
                    deconstruction.Target.Type, assignment.Left, ConversionSites.Assignment);
                break;
            case IForEachLoopOperation { Syntax: CommonForEachStatementSyntax loop }:
                AddForEach(loop);
                break;
        }
    }

    /// <summary>Roslyn states no conversion for a receiver, but a value whose member is declared in a class is boxed to
    /// call it (C# standard §12.6.6.2). A type parameter is boxed only for some arguments, so it is left out.</summary>
    private void AddReceiver(IOperation operation) {
        var (receiver, method) = operation switch {
            IInvocationOperation invocation => (invocation.Instance, invocation.TargetMethod),
            IMethodReferenceOperation reference => (reference.Instance, reference.Method),
            _ => default,
        };
        if (receiver?.Type is { IsValueType: true, TypeKind: not TypeKind.TypeParameter } source
            && method is { ContainingType: { TypeKind: TypeKind.Class } declaring })
            AddClassified(source, declaring, receiver.Syntax, ConversionSites.Operand);
    }

    private void AddOperation(IConversionOperation operation) {
        var conversion = operation.GetConversion();
        var source = operation.Operand.Type;
        var literal = operation.Operand is ITupleOperation;
        // The operand already carries the target's element types; the source wrote the natural ones.
        if (literal)
            source = model.GetTypeInfo(operation.Operand.Syntax).Type;
        // "as" to or from a type parameter is legal where no conversion exists for every argument (C# standard §12.12.13).
        if (operation is { IsTryCast: true, Type: { } target } && !conversion.Exists && source is not null
            && (source is ITypeParameterSymbol || target is ITypeParameterSymbol)) {
            Record(source.ToDisplayString(CSharpSpelling.Type), target,
                new(ConversionKind.ExplicitReference, CSharpConversionNames.ExplicitReference, ConversionTraits.MayFail),
                operation.Syntax, ConversionSites.Cast, isImplicit: false, ConstantOf(operation.Operand));
            return;
        }
        Add(source, operation.Type, conversion, CSharpSpelling.SourceOf(conversion, operation.Operand, source),
            operation.Syntax, SiteOf(operation), operation.IsImplicit, ConstantOf(operation.Operand), literal,
            classifiedSource: source ?? (literal ? operation.Operand.Type : null));
    }

    private void AddCompound(ICompoundAssignmentOperation compound) {
        var (into, back) = (compound.GetInConversion(), compound.GetOutConversion());
        // The binder of a dynamic operator converts at run time; the compiler applies nothing.
        if (compound.Target.Type is IDynamicTypeSymbol || into.IsIdentity && back.IsIdentity)
            return;
        var method = compound.OperatorMethod ?? model.GetSymbolInfo(compound.Syntax).Symbol as IMethodSymbol;
        // A dynamic right side also leaves the operator to run time; only its result is converted here.
        if (into.Exists || compound.Value.Type is not IDynamicTypeSymbol)
            AddApplied(compound.Target.Type, Lift(method?.Parameters.FirstOrDefault()?.Type, compound.IsLifted), into,
                compound.Target.Syntax, ConversionSites.Operand);
        AddApplied(Lift(method?.ReturnType, compound.IsLifted), compound.Target.Type, back, compound.Syntax,
            ConversionSites.Assignment);
    }

    private void AddForEach(CommonForEachStatementSyntax loop) {
        var info = model.GetForEachStatementInfo(loop);
        SyntaxNode variable = loop is ForEachVariableStatementSyntax deconstructing ? deconstructing.Variable : ((ForEachStatementSyntax)loop).Type;
        // Over an array the model describes IEnumerator, but the compiler indexes the array: its elements are never unboxed.
        if (model.GetTypeInfo(loop.Expression).Type is not IArrayTypeSymbol)
            AddApplied(info.CurrentProperty?.Type, info.ElementType, info.CurrentConversion, variable, ConversionSites.ForEach);
        if (loop is ForEachVariableStatementSyntax tuple)
            AddDeconstruction(model.GetDeconstructionInfo(tuple), info.ElementType, model.GetTypeInfo(tuple.Variable).Type,
                tuple.Variable, ConversionSites.ForEach);
        else
            AddApplied(info.ElementType, (model.GetDeclaredSymbol((ForEachStatementSyntax)loop) as ILocalSymbol)?.Type,
                info.ElementConversion, variable, ConversionSites.ForEach);
    }

    /// <summary>The conversions of a deconstruction the elements do not state themselves: a tuple literal's elements are
    /// conversion operations, and are identities here.</summary>
    private void AddDeconstruction(
        DeconstructionInfo info, ITypeSymbol? source, ITypeSymbol? target, SyntaxNode variable, string site) {
        if (info.Conversion is { } conversion) {
            AddApplied(source, target, conversion, variable, site);
            return;
        }
        // An extension Deconstruct's first parameter is the receiver.
        var sources = info.Method is { } method
            ? [.. method.Parameters.Skip(method.Parameters.Length - info.Nested.Length).Select(static parameter => parameter.Type)]
            : ElementsOf(source);
        var targets = ElementsOf(target);
        var variables = VariablesOf(variable);
        for (var i = 0; i < info.Nested.Length; i++)
            AddDeconstruction(info.Nested[i], sources.ElementAtOrDefault(i), targets.ElementAtOrDefault(i),
                variables.ElementAtOrDefault(i) ?? variable, site);

        static ITypeSymbol[] ElementsOf(ITypeSymbol? type) => type is INamedTypeSymbol { IsTupleType: true } tuple
            ? [.. tuple.TupleElements.Select(static element => element.Type)] : [];

        static SyntaxNode[] VariablesOf(SyntaxNode variable) => variable switch {
            TupleExpressionSyntax tuple => [.. tuple.Arguments.Select(static argument => argument.Expression)],
            DeclarationExpressionSyntax { Designation: ParenthesizedVariableDesignationSyntax names } => [.. names.Variables],
            ParenthesizedVariableDesignationSyntax names => [.. names.Variables],
            _ => [],
        };
    }

    private void AddClassified(ITypeSymbol? source, ITypeSymbol? target, SyntaxNode syntax, string site) {
        if (source is not null && target is not null)
            AddApplied(source, target, compilation.ClassifyConversion(source, target), syntax, site);
    }

    /// <summary>A conversion with no operation of its own. One through a user-defined operator is stated whole, so the
    /// standard conversions around the operator are taken apart here; the operation tree nests them.</summary>
    private void AddApplied(ITypeSymbol? source, ITypeSymbol? target, Conversion conversion, SyntaxNode syntax, string site) {
        if (conversion is { IsUserDefined: true, MethodSymbol: { Parameters: [var parameter] } method } && source is not null && target is not null) {
            var lifted = ConversionClassifier.UnderlyingOf(source) is not null && ConversionClassifier.UnderlyingOf(target) is not null
                && ConversionClassifier.UnderlyingOf(parameter.Type) is null;
            var (operand, result) = (Lift(parameter.Type, lifted)!, Lift(method.ReturnType, lifted)!);
            AddClassified(source, operand, syntax, site);
            Add(operand, result, conversion, operand.ToDisplayString(CSharpSpelling.Type), syntax, site, true, null, false, operand);
            AddClassified(result, target, syntax, site);
            return;
        }
        Add(source, target, conversion, source?.ToDisplayString(CSharpSpelling.Type) ?? "expression", syntax, site, true, null, false, source);
    }

    private void AddTargetTyped(IOperation operation, ITypeSymbol? target, bool isImplicit, (string Source, string Category) described) {
        if (target is null || HasError(target))
            NotWalked(operation.Syntax, "error-type");
        else
            Record(described.Source, target, new(ConversionKind.BuiltIn, described.Category), operation.Syntax,
                isImplicit ? SiteOf(operation) : ConversionSites.Cast, isImplicit, null);
    }

    private void Add(
        ITypeSymbol? source, ITypeSymbol? target, Conversion conversion, string spelledSource, SyntaxNode syntax, string site,
        bool isImplicit, string? constant, bool elementsReported, ITypeSymbol? classifiedSource) {
        if (conversion.IsIdentity)
            return;
        if (target is null || HasError(target) || HasError(source)) {
            NotWalked(syntax, target is null ? "unknown-target" : "error-type");
            return;
        }
        if (!conversion.Exists) {
            NotWalked(syntax, "no-conversion");
            return;
        }
        var classification = _classifier.Classify(classifiedSource, target, conversion, isImplicit, elementsReported);
        if (!classification.IsKnown)
            NotWalked(syntax, "unknown-conversion");
        Record(spelledSource, target, classification, syntax, site, isImplicit, constant);
    }

    private void Record(
        string source, ITypeSymbol target, Classification classification, SyntaxNode syntax, string site, bool isImplicit,
        string? constant) {
        if (!isImplicit && !includeExplicit)
            return;
        var traits = classification.Traits;
        if (_member is not null && membersWithErrors.Contains(_member))
            traits |= ConversionTraits.UnsoundRegion;
        Facts.Add(new ConversionFact(
            RoslynCSharpFrontEnd.LanguageName, SpanOf(document, syntax.GetLocation()), source,
            target.ToDisplayString(CSharpSpelling.Type), classification.Kind, isImplicit, site, classification.Inner,
            classification.Category, traits, classification.Method, _member, constant));
    }

    private void NotWalked(SyntaxNode syntax, string code) {
        var construct = syntax.Kind().ToString();
        if (_uncovered.Add((_member, construct, code)))
            Ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, construct, code, document,
                SpanOf(document, syntax.GetLocation()), _member));
    }

    /// <summary>The range in the file itself: a <c>#line</c> directive names a file the package may not hold.</summary>
    public static SourceSpan SpanOf(string document, Location location) {
        var span = location.GetLineSpan();
        return new(document, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
    }

    private static string? ConstantOf(IOperation operand) =>
        operand.ConstantValue is { HasValue: true, Value: { } value } ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;

    private ITypeSymbol? Lift(ITypeSymbol? type, bool isLifted) =>
        isLifted && type is { IsValueType: true } && ConversionClassifier.UnderlyingOf(type) is null
            ? compilation.GetSpecialType(SpecialType.System_Nullable_T).Construct(type) : type;

    private static bool HasError(ITypeSymbol? type) => type switch {
        null => false,
        { TypeKind: TypeKind.Error } => true,
        IArrayTypeSymbol array => HasError(array.ElementType),
        IPointerTypeSymbol pointer => HasError(pointer.PointedAtType),
        INamedTypeSymbol named => named.TypeArguments.Any(HasError) || HasError(named.ContainingType),
        _ => false,
    };

    /// <summary>What a spread's elements convert to: what the collection holds, or what its Add takes when the compiler's
    /// conversion is not to that. Null when more than one Add fits, since the model does not say which it calls.</summary>
    private ITypeSymbol? SpreadTargetOf(ISpreadOperation spread) {
        var (source, collection, conversion) = (spread.ElementType, spread.Parent?.Type, spread.GetElementConversion());
        if (source is null || collection is null || conversion.IsIdentity || ElementTypeOf(collection) is { } element && Fits(element))
            return ElementTypeOf(collection);
        var candidates = model.LookupSymbols(spread.Syntax.SpanStart, collection, "Add", includeReducedExtensionMethods: true)
            .OfType<IMethodSymbol>().Where(static method => method.Parameters.Length == 1)
            .Select(static method => method.Parameters[0].Type).Where(Fits).ToHashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        return candidates.Count == 1 ? candidates.Single() : null;

        // Conversion's own equality is false for two equal user-defined ones.
        bool Fits(ITypeSymbol target) => compilation.ClassifyConversion(source, target) is var candidate
            && candidate.ToString() == conversion.ToString()
            && SymbolEqualityComparer.Default.Equals(candidate.MethodSymbol, conversion.MethodSymbol);
    }

    /// <summary>What a collection expression of the type holds (C# standard, collection expression conversions).</summary>
    private static ITypeSymbol? ElementTypeOf(ITypeSymbol? collection) {
        if (collection is IArrayTypeSymbol array)
            return array.ElementType;
        if (ConversionClassifier.UnderlyingOf(collection) is { } underlying)
            return ElementTypeOf(underlying);
        if (collection is not INamedTypeSymbol)
            return null;
        for (var type = collection; type is not null; type = type.BaseType) {
            foreach (var enumerator in type.GetMembers("GetEnumerator").OfType<IMethodSymbol>()) {
                if (enumerator is { IsStatic: false, Parameters: [], DeclaredAccessibility: Accessibility.Public }
                    && CurrentOf(enumerator.ReturnType) is { } current)
                    return current;
            }
        }
        var interfaces = collection.AllInterfaces;
        return interfaces.FirstOrDefault(static candidate =>
                candidate.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T)?.TypeArguments[0]
            ?? interfaces.SelectMany(static candidate => candidate.GetMembers("GetEnumerator").OfType<IMethodSymbol>())
                .Select(static method => CurrentOf(method.ReturnType)).FirstOrDefault(static current => current is not null);

        static ITypeSymbol? CurrentOf(ITypeSymbol enumerator) {
            for (var type = enumerator; type is not null; type = type.BaseType) {
                if (type.GetMembers("Current").OfType<IPropertySymbol>().FirstOrDefault() is { } current)
                    return current.Type;
            }
            return null;
        }
    }

    /// <summary>Where the converted value goes: the first ancestor that uses it and does not only pass it on.</summary>
    private static string SiteOf(IOperation operation) {
        if (operation is IConversionOperation { IsImplicit: false })
            return ConversionSites.Cast;
        for (var (child, parent) = (operation, operation.Parent); parent is not null; (child, parent) = (parent, parent.Parent)) {
            switch (parent) {
                case IConversionOperation { IsImplicit: false }:
                    return ConversionSites.Cast;
                case IConversionOperation or ICoalesceOperation or ITupleOperation or IParenthesizedOperation:
                case IConditionalOperation conditional when child != conditional.Condition:
                case ISwitchExpressionArmOperation arm when child == arm.Value:
                case ISwitchExpressionOperation choice when child != choice.Value:
                // The compiler's own array or collection around a params argument.
                case IArrayInitializerOperation { IsImplicit: true } or IArrayCreationOperation { IsImplicit: true }
                    or ICollectionExpressionOperation { IsImplicit: true }:
                    continue;
                // { 1, 2 } calls Add for each element.
                case IArgumentOperation { Parent: IInvocationOperation { Parent: IObjectOrCollectionInitializerOperation } }:
                case ISymbolInitializerOperation or IArrayInitializerOperation or ICollectionExpressionOperation
                    or IObjectOrCollectionInitializerOperation or IMemberInitializerOperation:
                case ISimpleAssignmentOperation { Parent: IObjectOrCollectionInitializerOperation or IAnonymousObjectCreationOperation }:
                case { Kind: OperationKind.None } when child.Syntax.Parent is InitializerExpressionSyntax:
                    return ConversionSites.Initializer;
                case IArgumentOperation:
                    return ConversionSites.Argument;
                case IReturnOperation:
                    return ConversionSites.Return;
                case IForEachLoopOperation:
                    return ConversionSites.ForEach;
                case IAssignmentOperation and not ICompoundAssignmentOperation or IEventAssignmentOperation:
                    return ConversionSites.Assignment;
                default:
                    return ConversionSites.Operand;
            }
        }
        return ConversionSites.Operand;
    }
}
