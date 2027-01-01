using System.Globalization;

using Poly.DomainModeling.Lowering;

namespace Poly.DomainModeling.Runtime;

// Messages partial (#1982): localizes a module failure by running the domain's lowered FailureMessages.Localize.
public sealed partial class ModuleInstanceExecutor {
    /// <summary>
    /// The failure's message in <paramref name="culture"/>: the domain's lowered <c>FailureMessages.Localize</c>
    /// run on the module's failure, so the simulator renders exactly what a generated host does (the catalog
    /// template for the culture or a parent culture, else the catalog locale, else the inline template, each
    /// formatted in the culture). A failure with no authored message, or one the host raised, keeps
    /// <see cref="ModuleFailure.Message"/>.
    /// </summary>
    public string LocalizeFailure(ModuleFailure failure, CultureInfo culture) {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentNullException.ThrowIfNull(culture);
        if (failure.Source is null || (failure.MessageKey is null && failure.MessageTemplate is null))
            return failure.Message;
        lock (_gate) {
            var typeName = FailureMessageCatalogLowering.TypeName(_domain);
            var method = FindMethod(typeName, "Localize", isStatic: true)
                ?? throw new InvalidOperationException($"The module has no '{typeName}.Localize' for an authored failure message.");
            var ran = RequireRan(TryRun(typeName, method, self: null, [failure.Source, culture]),
                $"Localizing failure '{failure.Code}' ran out of stack.");
            return ran.Value as string ?? failure.Message;
        }
    }
}
