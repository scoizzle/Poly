using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Interpretation.Analysis.Semantics;

internal sealed partial class TypeAndMemberResolver {
    private void ResolveIsPattern(AnalysisContext context, IsPattern isPattern) {
        Analyze(context, isPattern.Operand);
        var subject = context.GetResolvedType(isPattern.Operand) ?? ResolveNodeType(context, isPattern.Operand);
        if (subject is not null && context.GetResolvedType(isPattern.Operand) is null)
            context.SetResolvedType(isPattern.Operand, subject);
        ResolvePattern(context, isPattern.Pattern, subject);
        if (context.TypeSystem.ClrDefinitionOf(typeof(bool)) is { } boolType)
            context.SetResolvedType(isPattern, boolType);
    }

    private void ResolveSwitchStatement(AnalysisContext context, SwitchStatement switchStatement) {
        Analyze(context, switchStatement.Value);
        var subject = context.GetResolvedType(switchStatement.Value) ?? ResolveNodeType(context, switchStatement.Value);
        if (subject is not null && context.GetResolvedType(switchStatement.Value) is null)
            context.SetResolvedType(switchStatement.Value, subject);
        foreach (var c in switchStatement.Cases) {
            ResolvePattern(context, c.Pattern, subject);
            if (c.Guard is not null)
                Analyze(context, c.Guard);
            Analyze(context, c.Body);
        }
        if (switchStatement.DefaultCase is not null)
            Analyze(context, switchStatement.DefaultCase);
        if (ResolveSwitchType(context, switchStatement) is { } switchType) {
            context.SetResolvedType(switchStatement, switchType);
            UpdateResolutionMemo(context, switchStatement, switchType);
        }
    }

    private void ResolveSwitchExpression(AnalysisContext context, SwitchExpression switchExpression) {
        Analyze(context, switchExpression.Subject);
        var subject = context.GetResolvedType(switchExpression.Subject) ?? ResolveNodeType(context, switchExpression.Subject);
        if (subject is not null && context.GetResolvedType(switchExpression.Subject) is null)
            context.SetResolvedType(switchExpression.Subject, subject);
        foreach (var arm in switchExpression.Arms) {
            ResolvePattern(context, arm.Pattern, subject);
            if (arm.Guard is not null)
                Analyze(context, arm.Guard);
            Analyze(context, arm.Value);
        }
        var arms = new List<ITypeDefinition>();
        foreach (var arm in switchExpression.Arms) {
            if ((ResolveNodeType(context, arm.Value) ?? context.GetResolvedType(arm.Value)) is { } armType)
                arms.Add(armType);
        }
        if (arms.Count > 0) {
            var common = arms.Select(arm => PeelNullable(context, arm)).ToList().GetCommonType(context.TypeSystem) ?? arms[0];
            var switchType = Lift(context, common, arms.Any(IsNullableType));
            context.SetResolvedType(switchExpression, switchType);
            UpdateResolutionMemo(context, switchExpression, switchType);
        }
    }

    private void ResolvePattern(AnalysisContext context, Node patternNode, ITypeDefinition? subjectType) {
        if (patternNode is not Pattern pattern) {
            Analyze(context, patternNode);
            return;
        }
        if (subjectType is not null)
            context.SetMetadata(pattern, new PatternSubjectMetadata(subjectType));
        if (subjectType is null && pattern is not DiscardPattern)
            context.ReportError(pattern, "cannot resolve the subject type of the pattern.");

        switch (pattern) {
            case DiscardPattern:
                return;
            case ConstantPattern constant:
                ResolveConstantPattern(context, constant, subjectType);
                return;
            case RelationalPattern relational:
                ResolveRelationalPattern(context, relational, subjectType);
                return;
            case TypePattern typePattern:
                ResolveTypePattern(context, typePattern, subjectType);
                return;
            case VarPattern varPattern:
                if (PatternDeclarations.DeclarationOf(context, varPattern) is { } varDeclaration && subjectType is not null)
                    context.SetResolvedType(varDeclaration, subjectType);
                return;
            case LogicalPattern logical:
                ResolveLogicalPattern(context, logical, subjectType);
                return;
            case PropertyPattern propertyPattern:
                ResolvePropertyPattern(context, propertyPattern, subjectType);
                return;
            case ListPattern listPattern:
                ResolveListPattern(context, listPattern, subjectType);
                return;
            default:
                context.ReportError(pattern, $"pattern kind '{pattern.GetType().Name}' is not supported.");
                return;
        }
    }

    private void ResolveConstantPattern(AnalysisContext context, ConstantPattern pattern, ITypeDefinition? subjectType) {
        Analyze(context, pattern.Value);
        var valueType = context.GetResolvedType(pattern.Value) ?? ResolveNodeType(context, pattern.Value);
        if (valueType is not null && context.GetResolvedType(pattern.Value) is null)
            context.SetResolvedType(pattern.Value, valueType);
        if (subjectType is null)
            return;
        var rule = context.TypeSystem.Rule<IPatternRules>();
        var constant = ConstantFoldingPass.EvaluateConstant(context, pattern.Value);
        if (constant is null && pattern.Value is not Constant { Value: null })
            constant = ConstantFoldingPass.EvaluateConstant(context, pattern.Value);
        if (rule is null) {
            context.ReportError(pattern, "pattern matching requires a type system pattern rule.");
            return;
        }
        if (valueType is null && constant is not null)
            valueType = context.TypeSystem.ClrDefinitionOf(constant.GetType());
        if (valueType is null) {
            if (pattern.Value is not Constant { Value: null })
                context.ReportError(pattern, "cannot resolve the constant pattern's type.");
            return;
        }
        if (!rule.ConstantPatternCompatible(context.TypeSystem, subjectType, valueType, constant))
            context.ReportError(pattern,
                $"a constant of type '{valueType.Name}' cannot be matched against '{subjectType.Name}'.");
    }

    private void ResolveRelationalPattern(AnalysisContext context, RelationalPattern pattern, ITypeDefinition? subjectType) {
        Analyze(context, pattern.Value);
        var valueType = context.GetResolvedType(pattern.Value) ?? ResolveNodeType(context, pattern.Value);
        if (valueType is not null && context.GetResolvedType(pattern.Value) is null)
            context.SetResolvedType(pattern.Value, valueType);
        if (subjectType is null)
            return;
        var rule = context.TypeSystem.Rule<IPatternRules>();
        if (rule is null) {
            context.ReportError(pattern, "pattern matching requires a type system pattern rule.");
            return;
        }
        if (valueType is null) {
            context.ReportError(pattern, "cannot resolve the relational pattern's operand type.");
            return;
        }
        var kind = pattern.Operator switch {
            RelationalPatternOperator.LessThan => OperatorKind.LessThan,
            RelationalPatternOperator.LessThanOrEqual => OperatorKind.LessThanOrEqual,
            RelationalPatternOperator.GreaterThan => OperatorKind.GreaterThan,
            RelationalPatternOperator.GreaterThanOrEqual => OperatorKind.GreaterThanOrEqual,
            _ => throw new InvalidOperationException("Unknown relational pattern operator."),
        };
        var constant = ConstantFoldingPass.EvaluateConstant(context, pattern.Value);
        if (!rule.RelationalPatternSupported(context.TypeSystem, kind, subjectType, valueType, constant))
            context.ReportError(pattern,
                $"a relational pattern '{kind}' is not defined for '{subjectType.Name}' and '{valueType.Name}'.");
    }

    private void ResolveTypePattern(AnalysisContext context, TypePattern pattern, ITypeDefinition? subjectType) {
        Analyze(context, pattern.TargetTypeReference);
        var targetType = context.GetResolvedType(pattern.TargetTypeReference) ?? ResolveNodeType(context, pattern.TargetTypeReference);
        if (targetType is not null && context.GetResolvedType(pattern.TargetTypeReference) is null)
            context.SetResolvedType(pattern.TargetTypeReference, targetType);
        if (targetType is null) {
            context.ReportError(pattern, "cannot resolve a type pattern's target type.");
        }
        else if (targetType.Name == "Void" && targetType.Namespace == "System") {
            context.ReportError(pattern, "a type pattern cannot target 'void'.");
        }
        else if (subjectType is not null) {
            var rule = context.TypeSystem.Rule<IPatternRules>();
            if (rule is null)
                context.ReportError(pattern, "pattern matching requires a type system pattern rule.");
            else if (!rule.TypePatternCanMatch(context.TypeSystem, subjectType, targetType))
                context.ReportError(pattern,
                    $"a value of static type '{subjectType.Name}' can never match type pattern '{targetType.Name}'.");
        }
        if (targetType is not null && PatternDeclarations.DeclarationOf(context, pattern) is { } declaration)
            context.SetResolvedType(declaration, targetType);
    }

    private void ResolveLogicalPattern(AnalysisContext context, LogicalPattern pattern, ITypeDefinition? subjectType) {
        if (pattern.Kind is LogicalPatternKind.Not or LogicalPatternKind.Or) {
            var declarations = PatternDeclarations.All(context, pattern.Left).ToList();
            if (pattern.Right is not null)
                declarations.AddRange(PatternDeclarations.All(context, pattern.Right));
            if (declarations.Count > 0)
                context.ReportError(pattern,
                    $"pattern variables are not supported inside a '{pattern.Kind.ToString().ToLowerInvariant()}' pattern.");
        }
        ResolvePattern(context, pattern.Left, subjectType);
        if (pattern.Right is not null)
            ResolvePattern(context, pattern.Right, subjectType);
    }

    private void ResolvePropertyPattern(AnalysisContext context, PropertyPattern pattern, ITypeDefinition? subjectType) {
        ITypeDefinition? effectiveType = subjectType;
        if (pattern.TargetTypeReference is not null) {
            Analyze(context, pattern.TargetTypeReference);
            var target = context.GetResolvedType(pattern.TargetTypeReference) ?? ResolveNodeType(context, pattern.TargetTypeReference);
            if (target is not null && context.GetResolvedType(pattern.TargetTypeReference) is null)
                context.SetResolvedType(pattern.TargetTypeReference, target);
            if (target is null) {
                context.ReportError(pattern, "cannot resolve a property pattern's target type.");
            }
            else if (subjectType is not null) {
                var rule = context.TypeSystem.Rule<IPatternRules>();
                if (rule is null)
                    context.ReportError(pattern, "pattern matching requires a type system pattern rule.");
                else if (!rule.TypePatternCanMatch(context.TypeSystem, subjectType, target))
                    context.ReportError(pattern,
                        $"a value of static type '{subjectType.Name}' can never match type pattern '{target.Name}'.");
            }
            effectiveType = target ?? subjectType;
        }
        if (PatternDeclarations.DeclarationOf(context, pattern) is { } declaration && effectiveType is not null)
            context.SetResolvedType(declaration, effectiveType);
        var resolved = new List<ResolvedPatternProperty>();
        foreach (var property in pattern.Properties) {
            if (effectiveType is not null && ResolvePropertyPath(context, pattern, effectiveType, property.Name) is { } path) {
                resolved.Add(path);
                ResolvePattern(context, property.Pattern, path.MemberType);
            }
            else {
                ResolvePattern(context, property.Pattern, null);
            }
        }
        if (effectiveType is not null)
            context.SetMetadata(pattern, new PropertyPatternMetadata(resolved));
    }

    private static ResolvedPatternProperty? ResolvePropertyPath(
        AnalysisContext context, Node at, ITypeDefinition owner, string name) {
        var chain = new List<ITypeMember>();
        var current = owner;
        foreach (var segment in name.Split('.', StringSplitOptions.RemoveEmptyEntries)) {
            var member = current.Members.WithName(segment).FirstOrDefault(static member => member is not ITypeConstructor);
            if (member is null) {
                context.ReportError(at, $"Type '{current.Name}' does not contain a member named '{segment}'.");
                return null;
            }
            chain.Add(member);
            current = member.MemberTypeDefinition;
        }
        return chain.Count == 0 ? null : new ResolvedPatternProperty(name, chain, current);
    }

    private void ResolveListPattern(AnalysisContext context, ListPattern pattern, ITypeDefinition? subjectType) {
        if (subjectType is null) {
            foreach (var element in pattern.Elements)
                if (element is not SlicePattern)
                    ResolvePattern(context, element, null);
            return;
        }
        var rule = context.TypeSystem.Rule<IPatternRules>();
        if (rule is null) {
            context.ReportError(pattern, "pattern matching requires a type system pattern rule.");
            return;
        }
        var elementType = rule.ListElementType(context.TypeSystem, subjectType);
        if (elementType is null) {
            context.ReportError(pattern, $"a list pattern is not supported for '{subjectType.Name}'.");
            return;
        }
        context.SetMetadata(pattern, new ListPatternMetadata(elementType));
        var slices = 0;
        foreach (var element in pattern.Elements) {
            if (element is SlicePattern slice) {
                slices++;
                if (slices > 1)
                    context.ReportError(slice, "a list pattern can contain only one slice pattern.");
                if (slice.VariableName is { Length: > 0 } and not "_")
                    context.ReportError(slice, "a slice pattern variable binding is not supported by the exported C# subset.");
                if (PatternDeclarations.DeclarationOf(context, slice) is { } sliceDeclaration)
                    context.SetResolvedType(sliceDeclaration, subjectType);
                context.SetMetadata(slice, new PatternSubjectMetadata(subjectType));
                continue;
            }
            ResolvePattern(context, element, elementType);
        }
    }
}
