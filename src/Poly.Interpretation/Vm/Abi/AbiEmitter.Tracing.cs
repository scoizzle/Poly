using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Vm;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;

namespace Poly.Interpretation.Vm.Abi;

public static partial class AbiEmitter {
    private static readonly MethodInfo VmTracerIsEnabledInfo =
        Ref.Method((Expression<Func<bool>>)(() => VmTracer.IsEnabled()));

    private static readonly MethodInfo VmTracerEnterCallInfo = Ref.Method(
        (Expression<Func<VmState, string, string?[], object?[]?, Activity?>>)(
            (state, method, names, args) => VmTracer.EnterCall(state, method, names, args)));

    private static readonly MethodInfo VmTracerCallFaultedInfo = Ref.Method(
        (Expression<Action<Activity?, Exception>>)(
            (activity, exception) => VmTracer.CallFaulted(activity, exception)));

    private static readonly MethodInfo VmTracerExitCallInfo = Ref.Method(
        (Expression<Action<Activity?>>)(activity => VmTracer.ExitCall(activity)));

    /// <summary>Wraps one VM call in a child <c>vm.call</c> Activity in Normal mode.
    /// The call runs exactly as before (same words, same exceptions); the wrapper
    /// only starts the child before it, marks Error on a throw, and disposes the
    /// child in finally. With no listener the guard starts no activity and the
    /// fault/exit helpers are no-ops. NoDebug emits the call with no wrapper.</summary>
    private static Expression TraceCall(
        Expression call,
        string methodName,
        IReadOnlyList<string?> parameterNames,
        IReadOnlyList<Expression> arguments,
        Context ctx) {
        if (ctx.DebugHookProp is null)
            return call;
        var activity = ctx.DeclareTemporary(typeof(Activity), "traceCall");
        var exception = Parameter(typeof(Exception), "_traceEx");
        var argumentArray = NewArrayInit(typeof(object),
            arguments.Select(argument => Convert(argument, typeof(object))));
        var nameArray = NewArrayInit(typeof(string),
            parameterNames.Select(name => Constant(name, typeof(string))));
        var enter = Call(null, VmTracerEnterCallInfo,
            ctx.State, Constant(methodName), nameArray, argumentArray);
        var guard = AndAlso(
            NotEqual(ctx.DebugHookProp, Constant(null, ctx.DebugHookProp.Type)),
            Call(VmTracerIsEnabledInfo));
        var fault = Call(null, VmTracerCallFaultedInfo, activity, exception);
        var exit = Call(null, VmTracerExitCallInfo, activity);
        Expression rethrow = call.Type == typeof(void) ? Rethrow() : Rethrow(call.Type);
        var catchBody = Block(fault, rethrow);
        var tryBody = call;
        return Block(
            new[] { activity },
            IfThen(guard, Assign(activity, enter)),
            TryCatchFinally(tryBody, Block(exit, Empty()), new[] { Catch(exception, catchBody) }));
    }

    /// <summary>Evaluates call words into temporaries in Normal mode so the same
    /// values feed both the call frame and the trace argument tags without
    /// evaluating a side-effecting word (a default allocation, a params pack)
    /// twice. NoDebug leaves the words inline.</summary>
    private static List<Expression> SpillCallWords(
        IReadOnlyList<Expression> words, List<Expression> seq, Context ctx) {
        if (ctx.DebugHookProp is null)
            return [.. words];
        var spilt = new List<Expression>(words.Count);
        foreach (var word in words) {
            var local = ctx.DeclareTemporary(word.Type, "arg");
            seq.Add(Assign(local, word));
            spilt.Add(local);
        }
        return spilt;
    }
}