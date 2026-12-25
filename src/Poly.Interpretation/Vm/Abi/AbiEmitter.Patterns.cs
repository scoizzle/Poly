using System.Linq.Expressions;
using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;

using AstSwitchExpression = Poly.AbstractSyntax.Nodes.SwitchExpression;

namespace Poly.Interpretation.Vm.Abi;

public static partial class AbiEmitter {
    private sealed record PatternSubject(Expression Word, Type Clr, ITypeDefinition? Definition);

    private static readonly MethodInfo StringCharGetter =
        typeof(string).GetProperty("Chars")!.GetGetMethod()!;
    private static readonly PropertyInfo ArrayLengthProperty = typeof(Array).GetProperty(nameof(Array.Length))!;
    private static readonly PropertyInfo CollectionCountProperty = typeof(System.Collections.ICollection).GetProperty(nameof(System.Collections.ICollection.Count))!;
    private static readonly ConstructorInfo SwitchExpressionExceptionCtor =
        Ref.Constructor(() => new System.Runtime.CompilerServices.SwitchExpressionException());

    private static Type? StaticPatternClr(Node node, Context ctx) =>
        ctx.StaticClrTypeOf(node)
        ?? (ctx.Analysis?.GetResolvedType(node)?.GetRuntimeType())
        ?? (node is Constant { Value: { } value } ? value.GetType()
            : node is Constant { Value: null } ? typeof(object) : null);

    private static Expression EmitIsPattern(IsPattern isPattern, Context ctx) {
        var subjectValue = CompileValue(isPattern.Operand, ctx);
        var subjectClr = StaticPatternClr(isPattern.Operand, ctx)
            ?? throw new VmCompileRejectedException(
                $"cannot resolve the type of '{isPattern.Operand}' in '{isPattern}'.", at: isPattern);
        var subjectDef = ctx.Analysis?.GetResolvedType(isPattern.Operand);
        var declarations = PatternDeclarations.All(ctx.Analysis, isPattern.Pattern)
            .Distinct<Variable>(ReferenceEqualityComparer.Instance).ToList();
        var ownScope = declarations.Any(d => !ctx.IsDeclared(d));
        if (ownScope) {
            ctx.PushScope();
            DeclarePatternVariables(declarations, ctx);
        }
        try {
            var ring = ctx.OpenRing();
            var subjectSlotValue = ring.AddValue(subjectValue);
            var subjectSlot = subjectSlotValue.RingSlot;
            var subjectWord = subjectSlotValue.Read;
            Expression condition;
            using (ctx.OpenRingScope()) {
                condition = EmitPatternMatch(isPattern.Pattern, new PatternSubject(subjectWord, subjectClr, subjectDef), ctx);
            }
            ctx.RingDepth = subjectSlot + 1;
            var result = Condition(condition, Constant(1L), Constant(0L));
            return ring.Then(Assign(ctx.RingVar(subjectSlot), result));
        }
        finally {
            if (ownScope)
                ctx.PopScope();
        }
    }

    private static List<Expression> DeclarePatternVariables(IEnumerable<Variable> declarations, Context ctx) {
        var inits = new List<Expression>();
        var seen = new HashSet<Variable>((IEqualityComparer<Variable>)ReferenceEqualityComparer.Instance);
        foreach (var declaration in declarations) {
            if (!seen.Add(declaration) || ctx.IsDeclared(declaration))
                continue;
            ctx.DeclareVariable(declaration);
            if (ctx.NeedsCell(declaration))
                inits.Add(EmitUpvalueCellInit(declaration, ctx));
        }
        return inits;
    }

    private static Expression EmitPatternMatch(Pattern pattern, PatternSubject subject, Context ctx) => pattern switch {
        DiscardPattern => Constant(true),
        ConstantPattern constant => EmitConstantPattern(constant, subject, ctx),
        RelationalPattern relational => EmitRelationalPattern(relational, subject, ctx),
        TypePattern typePattern => EmitTypePattern(typePattern, subject, ctx),
        VarPattern varPattern => EmitVarPattern(varPattern, subject, ctx),
        LogicalPattern logical => EmitLogicalPattern(logical, subject, ctx),
        PropertyPattern property => EmitPropertyPattern(property, subject, ctx),
        ListPattern list => EmitListPattern(list, subject, ctx),
        SlicePattern slice => throw new VmCompileRejectedException(
            $"slice pattern '{slice}' is only valid inside a list pattern.", at: slice),
        _ => throw new VmCompileRejectedException(
            $"pattern kind '{pattern.GetType().Name}' is not supported by the VM.", at: pattern),
    };

    private static Expression EmitLogicalPattern(LogicalPattern logical, PatternSubject subject, Context ctx) => logical.Kind switch {
        LogicalPatternKind.Not => Not(EmitPatternMatch(logical.Left, subject, ctx)),
        LogicalPatternKind.And => AndAlso(
            EmitPatternMatch(logical.Left, subject, ctx),
            EmitPatternMatch(logical.Right!, subject, ctx)),
        LogicalPatternKind.Or => OrElse(
            EmitPatternMatch(logical.Left, subject, ctx),
            EmitPatternMatch(logical.Right!, subject, ctx)),
        _ => throw new VmCompileRejectedException(
            $"logical pattern kind '{logical.Kind}' is not supported by the VM.", at: logical),
    };

    private static Expression EnsureSubject(PatternSubject subject, Type targetClr, Context ctx) {
        if (LocalType.Of(subject.Clr).Kind == ValueRepresentationKind.StackScalar) {
            var typed = LocalType.Of(subject.Clr).FromWord(subject.Word, subject.Clr, ctx.HeapLocal);
            return typed.Type == targetClr ? typed : Convert(typed, targetClr);
        }
        if (LocalType.Of(targetClr).Kind == ValueRepresentationKind.StackScalar) {
            var heapObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(subject.Word, typeof(int)));
            return Convert(heapObj, targetClr);
        }
        return LocalType.Of(subject.Clr).FromWord(subject.Word, targetClr, ctx.HeapLocal);
    }

    private static Expression WithPatternVariables(Node node, Context ctx, Func<Expression> emit) {
        var declarations = PatternVariablesIn(node, ctx);
        var added = declarations.Where(declaration => !ctx.IsDeclared(declaration)).ToList();
        if (added.Count == 0)
            return emit();
        ctx.PushScope();
        DeclarePatternVariables(added, ctx);
        try {
            return emit();
        }
        finally {
            ctx.PopScope();
        }
    }

    private static Expression NotNullTest(PatternSubject subject) {
        if (Nullable.GetUnderlyingType(subject.Clr) is not null)
            return NotEqual(subject.Word, Constant(0L));
        if (!subject.Clr.IsValueType)
            return NotEqual(subject.Word, Constant(0L));
        return Constant(true);
    }

    private static Expression BindingValue(PatternSubject subject, Type targetClr, Context ctx) {
        if (LocalType.Of(targetClr).Kind == ValueRepresentationKind.StackScalar)
            return EnsureSubject(subject, targetClr, ctx);
        if (LocalType.Of(subject.Clr).Kind == ValueRepresentationKind.StackScalar) {
            var typed = EnsureSubject(subject, subject.Clr, ctx);
            return RingCodec.Box(Convert(typed, typeof(object)), ctx.HeapLocal);
        }
        return subject.Word;
    }

    private static Expression ApplyBinding(Node patternNode, PatternSubject subject, Type bindingClr, Expression test, Context ctx) {
        if (PatternDeclarations.DeclarationOf(ctx.Analysis, patternNode) is not { } declaration)
            return test;
        var write = ctx.VariableWrite(declaration, BindingValue(subject, bindingClr, ctx));
        return Condition(test, Block(write, Constant(true)), Constant(false));
    }

    private static Expression EmitTypePattern(TypePattern pattern, PatternSubject subject, Context ctx) {
        var targetDef = ctx.Analysis?.GetResolvedType(pattern.TargetTypeReference)
            ?? (pattern.TargetTypeReference as TypeDefinitionReference)?.TypeDefinition
            ?? throw new VmCompileRejectedException(
                $"cannot resolve the target type of pattern '{pattern}'.", at: pattern);
        var targetClr = targetDef.GetRuntimeType();
        var syntaxTarget = targetDef is AstTypeDefinition ast && ast.Form != TypeDeclarationForm.Enum ? ast : null;
        Expression test;
        if (LocalType.Of(subject.Clr).Kind == ValueRepresentationKind.StackScalar) {
            test = Constant(syntaxTarget is null && targetClr is not null
                && Poly.AbstractSyntax.Nodes.TypeIs.StaticTypeIsMatch(subject.Clr, targetClr));
        }
        else if (LocalType.Of(subject.Clr).Kind == ValueRepresentationKind.HeapRef) {
            var heapObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(subject.Word, typeof(int)));
            if (syntaxTarget is not null)
                test = Call(SyntaxIsInstanceInfo, heapObj, Constant(syntaxTarget, typeof(AstTypeDefinition)));
            else if (targetClr is not null && targetClr != typeof(void))
                test = Expression.TypeIs(heapObj, targetClr);
            else
                throw new VmCompileRejectedException(
                    $"cannot resolve the target type of pattern '{pattern}'.", at: pattern);
        }
        else {
            throw new VmCompileRejectedException(
                $"cannot tell whether the subject of '{pattern}' is a scalar or a reference.", at: pattern);
        }
        if (targetClr is null)
            targetClr = syntaxTarget?.RuntimeType ?? typeof(object);
        return ApplyBinding(pattern, subject, targetClr, test, ctx);
    }

    private static Expression EmitVarPattern(VarPattern pattern, PatternSubject subject, Context ctx) {
        var declaration = PatternDeclarations.DeclarationOf(ctx.Analysis, pattern);
        if (declaration is null)
            return Constant(true);
        var write = ctx.VariableWrite(declaration, BindingValue(subject, subject.Clr, ctx));
        return Block(write, Constant(true));
    }

    private sealed record CompiledPatternValue(Expression Code, Expression ClrValue, Type Clr);

    private static CompiledPatternValue CompilePatternValue(Node valueNode, Context ctx) {
        Value compiled;
        using (ctx.OpenRingScope()) {
            compiled = CompileValue(valueNode, ctx);
        }
        var clr = StaticPatternClr(valueNode, ctx) ?? typeof(object);
        var clrValue = compiled.ReadAs(clr, ctx);
        return new CompiledPatternValue(compiled.Code, clrValue, clr);
    }

    private static Expression EmitConstantPattern(ConstantPattern pattern, PatternSubject subject, Context ctx) {
        if (pattern.Value is Constant { Value: null }) {
            var canBeNull = Nullable.GetUnderlyingType(subject.Clr) is not null || !subject.Clr.IsValueType;
            return canBeNull ? Equal(subject.Word, Constant(0L)) : Constant(false);
        }
        var value = CompilePatternValue(pattern.Value, ctx);
        var subjectBase = Nullable.GetUnderlyingType(subject.Clr) ?? subject.Clr;
        var common = PatternCompareType(subjectBase, value.Clr, OperatorKind.Equal)
            ?? throw new VmCompileRejectedException(
                $"cannot compare constant pattern value of type '{value.Clr.Name}' with subject '{subject.Clr.Name}'.", at: pattern);
        var valueLocal = Variable(common, "_pat_constant");
        var valueExpr = ConvertPatternScalar(value.ClrValue, value.Clr, common);
        var subjectExpr = PatternSubjectValue(subject, subjectBase, common, ctx);
        var compare = EmitEquality(common, subjectExpr, valueExpr);
        if (Nullable.GetUnderlyingType(subject.Clr) is not null || !subject.Clr.IsValueType)
            compare = AndAlso(NotNullTest(subject), compare);
        return Block([valueLocal], value.Code, Assign(valueLocal, valueExpr), compare);
    }

    private static Expression EmitExpressionPattern(Node patternExpr, PatternSubject subject, Context ctx) {
        // A raw expression in a switch case keeps the legacy word comparison semantics.
        Value compiled;
        using (ctx.OpenRingScope()) {
            compiled = CompileValue(patternExpr, ctx);
        }
        var valueClr = StaticPatternClr(patternExpr, ctx) ?? typeof(object);
        var patternWord = LocalType.Of(valueClr).Kind == ValueRepresentationKind.StackScalar
            ? RingCodec.ToWord(compiled.ReadAs(valueClr, ctx))
            : compiled.Word(ctx);
        Expression compare;
        if (patternExpr is Constant { Value: null })
            compare = Equal(subject.Word, Constant(0L));
        else
            compare = Equal(subject.Word, patternWord);
        return Block(compiled.Code, compare);
    }

    private static Expression EmitRelationalPattern(RelationalPattern pattern, PatternSubject subject, Context ctx) {
        var value = CompilePatternValue(pattern.Value, ctx);
        var subjectBase = Nullable.GetUnderlyingType(subject.Clr) ?? subject.Clr;
        var kind = pattern.Operator switch {
            RelationalPatternOperator.LessThan => OperatorKind.LessThan,
            RelationalPatternOperator.LessThanOrEqual => OperatorKind.LessThanOrEqual,
            RelationalPatternOperator.GreaterThan => OperatorKind.GreaterThan,
            RelationalPatternOperator.GreaterThanOrEqual => OperatorKind.GreaterThanOrEqual,
            _ => throw new VmCompileRejectedException(
                $"unsupported relational pattern operator '{pattern.Operator}'.", at: pattern),
        };
        var common = PatternCompareType(subjectBase, value.Clr, kind)
            ?? throw new VmCompileRejectedException(
                $"cannot compare relational pattern value of type '{value.Clr.Name}' with subject '{subject.Clr.Name}'.", at: pattern);
        var valueLocal = Variable(common, "_pat_constant");
        var valueExpr = ConvertPatternScalar(value.ClrValue, value.Clr, common);
        var subjectExpr = PatternSubjectValue(subject, subjectBase, common, ctx);
        var compare = EmitOrdering(kind, common, subjectExpr, valueExpr, pattern, ctx);
        if (Nullable.GetUnderlyingType(subject.Clr) is not null || !subject.Clr.IsValueType)
            compare = AndAlso(NotNullTest(subject), compare);
        return Block([valueLocal], value.Code, Assign(valueLocal, valueExpr), compare);
    }

    private static Expression PatternSubjectValue(
        PatternSubject subject, Type subjectBase, Type common, Context ctx) {
        if (Nullable.GetUnderlyingType(subject.Clr) is not null) {
            var decoded = LocalType.Of(subject.Clr).FromWord(subject.Word, subjectBase, ctx.HeapLocal);
            return ConvertPatternScalar(decoded, subjectBase, common);
        }
        var typed = EnsureSubject(subject, subjectBase, ctx);
        return ConvertPatternScalar(typed, subjectBase, common);
    }

    private static Type? PatternCompareType(Type left, Type right, OperatorKind kind) {
        left = Nullable.GetUnderlyingType(left) ?? left;
        right = Nullable.GetUnderlyingType(right) ?? right;
        if (left == right) {
            if (left.IsEnum)
                return Enum.GetUnderlyingType(left);
            if (left == typeof(char))
                return typeof(int);
            return left;
        }
        if (left == typeof(object) || right == typeof(object))
            return typeof(object);
        var equality = kind is OperatorKind.Equal or OperatorKind.NotEqual;
        if (left == typeof(string) || right == typeof(string))
            return equality && left == typeof(string) && right == typeof(string) ? typeof(string) : null;
        if (left.IsEnum || right.IsEnum) {
            if (left.IsEnum && right.IsEnum && left != right)
                return null;
            var enumType = left.IsEnum ? left : right;
            var other = left.IsEnum ? right : left;
            if (other == typeof(string))
                return equality ? typeof(object) : null;
            if (!IsIntegral(other) && !IsFloating(other) && other != typeof(char))
                return null;
            return Enum.GetUnderlyingType(enumType);
        }
        if (IsNumericOrChar(left) && IsNumericOrChar(right)) {
            if (!equality && (left == typeof(bool) || right == typeof(bool)))
                return null;
            if (left == typeof(decimal) || right == typeof(decimal)) {
                if (IsFloating(left) || IsFloating(right))
                    return null;
                return typeof(decimal);
            }
            if (left == typeof(double) || right == typeof(double))
                return typeof(double);
            if (left == typeof(float) || right == typeof(float))
                return typeof(float);
            if (left == typeof(ulong) || right == typeof(ulong))
                return IsPatternUnsignedOrChar(left) && IsPatternUnsignedOrChar(right) ? typeof(ulong) : typeof(decimal);
            if (left == typeof(uint) || right == typeof(uint)
                || left == typeof(long) || right == typeof(long)
                || left == typeof(nint) || right == typeof(nint))
                return typeof(long);
            return typeof(int);
        }
        if (left == typeof(bool) && right == typeof(bool))
            return typeof(bool);
        if (!left.IsValueType && !right.IsValueType)
            return equality ? typeof(object) : null;
        return equality && left == typeof(bool) && right == typeof(bool) ? typeof(bool) : null;
    }

    private static bool IsIntegral(Type type) =>
        type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort)
        || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong)
        || type == typeof(nint) || type == typeof(nuint) || type == typeof(char);

    private static bool IsPatternUnsignedOrChar(Type type) =>
        type == typeof(byte) || type == typeof(ushort) || type == typeof(uint) || type == typeof(ulong)
        || type == typeof(nuint) || type == typeof(char);

    private static bool IsFloating(Type type) =>
        type == typeof(float) || type == typeof(double);

    private static bool IsNumericOrChar(Type type) =>
        IsIntegral(type) || IsFloating(type) || type == typeof(decimal) || type == typeof(bool);

    private static Expression ConvertPatternScalar(Expression value, Type from, Type to) {
        if (from == to)
            return value;
        if (from.IsEnum) {
            value = Convert(value, Enum.GetUnderlyingType(from));
            from = Enum.GetUnderlyingType(from);
            if (from == to)
                return value;
        }
        if (to.IsEnum)
            to = Enum.GetUnderlyingType(to);
        if (from == typeof(char) && to != typeof(char))
            value = Convert(value, typeof(int));
        if (to == typeof(object))
            return Convert(value, typeof(object));
        if (from == typeof(object))
            return Convert(value, to);
        if (to == typeof(decimal) || from == typeof(decimal) || to == typeof(double) || to == typeof(float)
            || to == typeof(long) || to == typeof(int) || to == typeof(uint) || to == typeof(ulong)
            || to == typeof(short) || to == typeof(byte) || to == typeof(sbyte) || to == typeof(ushort)
            || to == typeof(nint) || to == typeof(nuint) || to == typeof(char))
            return Convert(value, to);
        return Convert(value, to);
    }

    private static Expression EmitEquality(Type common, Expression left, Expression right) {
        if (common == typeof(string) || common == typeof(object) || !common.IsValueType)
            return Call(ObjectEquals, Convert(left, typeof(object)), Convert(right, typeof(object)));
        if (common == typeof(decimal))
            return Call(ObjectEquals, Convert(left, typeof(object)), Convert(right, typeof(object)));
        if (common.IsEnum)
            return Equal(Convert(left, Enum.GetUnderlyingType(common)), Convert(right, Enum.GetUnderlyingType(common)));
        return Equal(left, right);
    }

    private static Expression EmitOrdering(
        OperatorKind kind, Type common, Expression left, Expression right, Node at, Context ctx) {
        if (common == typeof(string) || common == typeof(object) || !common.IsValueType || common == typeof(bool))
            throw new VmCompileRejectedException(
                $"ordering comparison is not supported for type '{common.Name}'.", at: at);
        if (common == typeof(decimal)) {
            var cmp = Call(VmHeapCompare, Convert(left, typeof(object)), Convert(right, typeof(object)));
            return kind switch {
                OperatorKind.LessThan => LessThan(cmp, Constant(0)),
                OperatorKind.LessThanOrEqual => LessThanOrEqual(cmp, Constant(0)),
                OperatorKind.GreaterThan => GreaterThan(cmp, Constant(0)),
                OperatorKind.GreaterThanOrEqual => GreaterThanOrEqual(cmp, Constant(0)),
                _ => throw new VmCompileRejectedException($"unsupported ordering operator '{kind}'.", at: at),
            };
        }
        if (common.IsEnum)
            common = Enum.GetUnderlyingType(common);
        return kind switch {
            OperatorKind.LessThan => LessThan(ConvertOrd(left, common), ConvertOrd(right, common)),
            OperatorKind.LessThanOrEqual => LessThanOrEqual(ConvertOrd(left, common), ConvertOrd(right, common)),
            OperatorKind.GreaterThan => GreaterThan(ConvertOrd(left, common), ConvertOrd(right, common)),
            OperatorKind.GreaterThanOrEqual => GreaterThanOrEqual(ConvertOrd(left, common), ConvertOrd(right, common)),
            _ => throw new VmCompileRejectedException($"unsupported ordering operator '{kind}'.", at: at),
        };
    }

    private static Expression ConvertOrd(Expression value, Type common) =>
        common == typeof(char) ? Convert(value, typeof(int)) : value;

    private static Expression EmitPropertyPattern(PropertyPattern pattern, PatternSubject subject, Context ctx) {
        var targetDef = pattern.TargetTypeReference is null ? null : ctx.Analysis?.GetResolvedType(pattern.TargetTypeReference);
        Expression baseTest;
        Type effectiveClr;
        if (targetDef is not null) {
            baseTest = EmitTypePatternTest(subject, targetDef, pattern, ctx);
            effectiveClr = targetDef.GetRuntimeType() ?? subject.Clr;
        }
        else {
            baseTest = NotNullTest(subject);
            effectiveClr = subject.Clr;
        }
        baseTest = ApplyBinding(pattern, subject, effectiveClr, baseTest, ctx);
        if (pattern.Properties.Count == 0)
            return baseTest;
        if (LocalType.Of(subject.Clr).Kind != ValueRepresentationKind.HeapRef)
            throw new VmCompileRejectedException(
                $"property patterns on subject '{pattern}' require a reference or heap value.", at: pattern);
        var metadata = ctx.Analysis?.GetMetadata<PropertyPatternMetadata>(pattern)
            ?? throw new VmCompileRejectedException(
                $"property pattern '{pattern}' has no resolved members.", at: pattern);
        Expression aggregate = baseTest;
        for (var i = 0; i < pattern.Properties.Count && i < metadata.Properties.Count; i++) {
            var property = pattern.Properties[i];
            var resolved = metadata.Properties[i];
            var childWord = Variable(typeof(long), "_pat_member");
            var memberRead = EmitPatternPropertyWord(subject, resolved, ctx, pattern);
            var memberTypeClr = resolved.MemberType.GetRuntimeType() ?? typeof(object);
            var childSubject = new PatternSubject(childWord, memberTypeClr, resolved.MemberType);
            var childTest = EmitPatternMatch(property.Pattern, childSubject, ctx);
            Expression childBlock = Block([childWord], Assign(childWord, memberRead), childTest);
            aggregate = AndAlso(aggregate, childBlock);
        }
        return aggregate;
    }

    private static Expression EmitTypePatternTest(PatternSubject subject, ITypeDefinition targetDef, Node at, Context ctx) {
        var targetClr = targetDef.GetRuntimeType();
        var syntaxTarget = targetDef is AstTypeDefinition ast && ast.Form != TypeDeclarationForm.Enum ? ast : null;
        if (LocalType.Of(subject.Clr).Kind == ValueRepresentationKind.StackScalar)
            return Constant(syntaxTarget is null && targetClr is not null
                && Poly.AbstractSyntax.Nodes.TypeIs.StaticTypeIsMatch(subject.Clr, targetClr));
        if (LocalType.Of(subject.Clr).Kind == ValueRepresentationKind.HeapRef) {
            var heapObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(subject.Word, typeof(int)));
            if (syntaxTarget is not null)
                return Call(SyntaxIsInstanceInfo, heapObj, Constant(syntaxTarget, typeof(AstTypeDefinition)));
            if (targetClr is not null && targetClr != typeof(void))
                return Expression.TypeIs(heapObj, targetClr);
        }
        throw new VmCompileRejectedException(
            $"cannot test pattern type '{targetDef.Name}'.", at: at);
    }

    private static Expression EmitPatternPropertyWord(
        PatternSubject subject, ResolvedPatternProperty property, Context ctx, Node at) {
        Expression current = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(subject.Word, typeof(int)));
        for (var i = 0; i < property.Members.Count; i++) {
            var member = property.Members[i];
            if (member is AstPropertyDefinition astProperty && HasComputedGetter(astProperty))
                throw new VmCompileRejectedException(
                    $"property pattern on computed property '{member.Name}' is not supported.", at: at);
            var read = EmitMemberRead(member, current)
                ?? throw new VmCompileRejectedException(
                    $"member '{member.Name}' has no readable storage on the VM.", at: at);
            if (i == property.Members.Count - 1)
                return ConvertMemberResult(read, member, ctx);
            current = Convert(read, typeof(object));
        }
        throw new VmCompileRejectedException(
            $"property pattern path '{property.Name}' has no members.", at: at);
    }

    private static Expression EmitListPattern(ListPattern pattern, PatternSubject subject, Context ctx) {
        var metadata = ctx.Analysis?.GetMetadata<ListPatternMetadata>(pattern)
            ?? throw new VmCompileRejectedException(
                $"list pattern '{pattern}' has no resolved element type.", at: pattern);
        if (Nullable.GetUnderlyingType(subject.Clr) is not null)
            throw new VmCompileRejectedException(
                $"list pattern on nullable subject '{subject.Clr.Name}' is not supported.", at: pattern);
        var elementDef = metadata.ElementType;
        var elementClr = elementDef.GetRuntimeType() ?? typeof(object);
        var subjectDef = ctx.Analysis?.GetMetadata<PatternSubjectMetadata>(pattern)?.SubjectType;
        var isString = subject.Clr == typeof(string);
        var isArray = subject.Clr.IsArray
            || subjectDef is AstCollectionTypeDefinition { Kind: CollectionKind.Array };
        var isList = !isString && !isArray
            && (IsListStorageType(subjectDef) || typeof(System.Collections.IList).IsAssignableFrom(subject.Clr));

        Func<Expression, Expression>? readElement = null;
        Expression lengthExpr;
        if (isString) {
            var str = EnsureSubject(subject, typeof(string), ctx);
            lengthExpr = Property(str, nameof(string.Length));
            readElement = index => LocalType.Encode(
                Call(str, StringCharGetter, Convert(index, typeof(int))), typeof(char), ctx.HeapLocal);
        }
        else if (isArray) {
            var heapObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(subject.Word, typeof(int)));
            lengthExpr = Property(Convert(heapObj, typeof(Array)), ArrayLengthProperty);
            var elementClrForRead = elementDef is ClrTypeDefinition clrElement ? clrElement.RuntimeType : null;
            readElement = index => RingCodec.ArrayElementRead(
                ctx.HeapLocal, subject.Word, Convert(index, typeof(int)), elementClrForRead);
        }
        else if (isList) {
            var heapObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(subject.Word, typeof(int)));
            lengthExpr = Convert(Property(Convert(heapObj, typeof(System.Collections.ICollection)), CollectionCountProperty), typeof(int));
            readElement = index => CollectionElementWord(
                Call(CollectionItemReadInfo, heapObj, Convert(index, typeof(int))), elementDef, ctx);
        }
        else {
            throw new VmCompileRejectedException(
                $"list pattern is not supported for subject type '{subject.Clr.Name}'.", at: pattern);
        }
        if (readElement is null)
            throw new VmCompileRejectedException($"list pattern '{pattern}' has no element reader.", at: pattern);

        var sliceIndex = -1;
        for (var i = 0; i < pattern.Elements.Count; i++) {
            if (pattern.Elements[i] is SlicePattern slice) {
                if (slice.VariableName is { Length: > 0 } and not "_")
                    throw new VmCompileRejectedException(
                        "slice pattern variable binding is not supported by the VM.", at: slice);
                if (sliceIndex >= 0)
                    throw new VmCompileRejectedException(
                        "a list pattern can contain only one slice pattern.", at: slice);
                sliceIndex = i;
            }
        }
        var total = pattern.Elements.Count;
        var fixedCount = sliceIndex >= 0 ? total - 1 : total;
        var length = Variable(typeof(int), "_pat_length");
        Expression test = sliceIndex >= 0
            ? GreaterThanOrEqual(length, Constant(fixedCount))
            : Equal(length, Constant(fixedCount));
        for (var k = 0; k < total; k++) {
            if (pattern.Elements[k] is SlicePattern)
                continue;
            Expression indexExpr = sliceIndex >= 0 && k > sliceIndex
                ? Add(length, Constant(k - total))
                : Constant(k);
            var childWord = Variable(typeof(long), "_pat_element");
            var elementWord = readElement(indexExpr);
            var childSubject = new PatternSubject(childWord, elementClr, elementDef);
            var childTest = EmitPatternMatch(pattern.Elements[k], childSubject, ctx);
            Expression childBlock = Block([childWord], Assign(childWord, elementWord), childTest);
            test = AndAlso(test, childBlock);
        }
        return AndAlso(NotNullTest(subject), Block([length], Assign(length, lengthExpr), test));
    }

    private static Expression EmitSwitchExpression(AstSwitchExpression switchExpression, Context ctx) {
        var ring = ctx.OpenRing();
        var val = ring.AddValue(CompileValue(switchExpression.Subject, ctx));
        int savedDepth = val.RingSlot + 1;
        var subjectWord = val.Read;
        var subjectClr = StaticPatternClr(switchExpression.Subject, ctx)
            ?? throw new VmCompileRejectedException(
                $"cannot resolve the switch expression subject's type in '{switchExpression}'.", at: switchExpression);
        var subjectDef = ctx.Analysis?.GetResolvedType(switchExpression.Subject);
        var outValue = ctx.Reserve();
        var armDepth = outValue.RingSlot + 1;
        ctx.RingDepth = armDepth;
        Expression rest = Throw(New(SwitchExpressionExceptionCtor), typeof(long));
        for (int i = switchExpression.Arms.Count - 1; i >= 0; i--) {
            var arm = switchExpression.Arms[i];
            var declarations = PatternVariablesIn(arm.Pattern, ctx);
            ctx.PushScope();
            try {
                ctx.RingDepth = armDepth;
                var cellInits = DeclarePatternVariables(declarations, ctx);
                var testDepth = ctx.RingDepth;
                Expression patternTest;
                using (ctx.OpenRingScope()) {
                    patternTest = EmitPatternMatch(arm.Pattern, new PatternSubject(subjectWord, subjectClr, subjectDef), ctx);
                    if (arm.Guard is { } guard)
                        patternTest = AndAlso(patternTest, CompileConditionAsBool(guard, ctx));
                }
                ctx.RingDepth = testDepth;
                CompiledNode value;
                using (ctx.OpenRingScope()) {
                    value = Compile(arm.Value, ctx);
                }
                var armSteps = new List<Expression>(cellInits.Count + 1);
                armSteps.AddRange(cellInits);
                armSteps.Add(IfThenElse(
                    patternTest,
                    Block(value.Code,
                        Assign(outValue.Read,
                            RingCodec.ToWord(value.RequireResult(arm.Value).Read(ctx)))),
                    rest));
                ctx.RingDepth = armDepth;
                rest = Block(armSteps);
            }
            finally {
                ctx.PopScope();
            }
        }
        ctx.RingDepth = outValue.RingSlot + 1;
        return ring.Then(Block(rest, outValue.Read));
    }

    private static List<Variable> PatternVariablesIn(Node node, Context ctx) =>
        PatternDeclarations.All(ctx.Analysis, node)
            .Distinct<Variable>((IEqualityComparer<Variable>)ReferenceEqualityComparer.Instance)
            .ToList();
}
