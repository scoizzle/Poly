using System.Reflection;

using Poly.DomainModeling.Lowering;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// Ports the behavioural assertions of <c>Poly.Tests.Runtime.DomainResultTests</c> onto the
/// two-sided harness, with independent expected values for <c>DomainFailure.At</c> and the
/// record text, plus the shape pins over the printed support assembly.
/// </summary>
public class DomainResultSupportTests {
    static readonly string[] Factories = Enum.GetNames<FailureKind>();

    [Test]
    public async Task Factory_CarriesKindMessageElementPathGuardAndCode() {
        var run = SupportSides.Start();
        foreach (var factory in Factories) {
            foreach (var side in new[] { run.A, run.B }) {
                var failure = side.Failure(factory, "bad value", "Reservation.Qty", "QtyInRange", "Lab.Reservation.Qty.Range");
                await Assert.That(failure.Threw).IsFalse().Because(side.Name + " " + factory + ": " + (failure.Message ?? ""));
                var f = failure.Value!;
                await Assert.That((f.Kind).Value).IsEqualTo(factory);
                await Assert.That((f.Message).Value).IsEqualTo("bad value");
                await Assert.That((f.ElementPath).Value).IsEqualTo("Reservation.Qty");
                await Assert.That((f.Guard).Value).IsEqualTo("QtyInRange");
                await Assert.That((f.Code).Value).IsEqualTo("Lab.Reservation.Qty.Range");
            }
        }
    }

    [Test]
    public async Task Factory_WithoutCode_UsesTheKindLevelCode_AndAtPreservesIt() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var failure = (side.Failure("Required", "missing name")).Value!;
            await Assert.That((failure.Code).Value).IsEqualTo("Required").Because(side.Name);
            var nested = (failure.At("Order.submit")).Value!;
            await Assert.That((nested.Code).Value).IsEqualTo("Required").Because(side.Name);
        }
    }

    [Test]
    public async Task Failure_Equality_IsStructural_OnBothSides() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var left = (side.Failure("Range", "qty out of range", "Reservation.Qty", "QtyInRange")).Value!;
            var same = (side.Failure("Range", "qty out of range", "Reservation.Qty", "QtyInRange")).Value!;
            var otherPath = (side.Failure("Range", "qty out of range", "Reservation.Total", "QtyInRange")).Value!;
            await Assert.That((left.EqualsTo(same)).Value).IsTrue().Because(side.Name);
            await Assert.That((left.OperatorEquals(same)).Value).IsTrue().Because(side.Name);
            await Assert.That((left.OperatorNotEquals(same)).Value).IsFalse().Because(side.Name);
            await Assert.That((left.Hash).Value).IsEqualTo((same.Hash).Value).Because(side.Name);
            await Assert.That((left.EqualsTo(otherPath)).Value).IsFalse().Because(side.Name);
            await Assert.That((left.OperatorEquals(otherPath)).Value).IsFalse().Because(side.Name);
            await Assert.That((left.OperatorNotEquals(otherPath)).Value).IsTrue().Because(side.Name);
        }
    }

    [Test]
    public async Task At_PrefixesElementPath_AndKeepsLeafKind() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var leaf = (side.Failure("Range", "qty out of range", "Reservation.Qty", "QtyInRange")).Value!;
            var nested = ((leaf.At("Product.hold")).Value!.At("Order.submit")).Value!;
            await Assert.That((nested.Kind).Value).IsEqualTo("Range").Because(side.Name);
            await Assert.That((nested.ElementPath).Value).IsEqualTo("Order.submit.Product.hold.Reservation.Qty").Because(side.Name);
            await Assert.That((nested.Message).Value).IsEqualTo("qty out of range").Because(side.Name);
            await Assert.That((nested.Guard).Value).IsEqualTo("QtyInRange").Because(side.Name);
        }
    }

    [Test]
    public async Task At_OnPathlessFailure_DoesNotLeaveTrailingDot() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var fromNull = ((side.Failure("Required", "m")).Value!.At("Order.submit")).Value!;
            var fromEmpty = ((side.Failure("Required", "m", "")).Value!.At("Order.submit")).Value!;
            await Assert.That((fromNull.ElementPath).Value).IsEqualTo("Order.submit").Because(side.Name);
            await Assert.That((fromEmpty.ElementPath).Value).IsEqualTo("Order.submit").Because(side.Name);
        }
    }

    [Test]
    public async Task At_NullOrEmptySegment_Throws() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var leaf = (side.Failure("Required", "m", "Leaf")).Value!;
            var fromNull = leaf.At(null);
            var fromEmpty = leaf.At("");
            var leafless = (side.Failure("Required", "m")).Value!;
            var pathlessNull = leafless.At(null);
            foreach (var outcome in new[] { fromNull, fromEmpty, pathlessNull }) {
                await Assert.That(outcome.ExceptionType).IsEqualTo("ArgumentException").Because(side.Name);
                await Assert.That(outcome.ParamName).IsEqualTo("elementPath").Because(side.Name);
            }
        }
    }

    public static IEnumerable<(string Factory, string Message, string? Path, string? Guard, string[] Segments)> AtTable() {
        yield return ("Required", "missing", null, null, ["Order.submit"]);
        yield return ("Required", "missing", "", null, ["Order.submit"]);
        yield return ("Range", "qty out of range", "Reservation.Qty", "QtyInRange", ["Order.submit", "Product.hold"]);
        yield return ("Length", "too long", "Item.Name", null, ["Cart"]);
        yield return ("Pattern", "bad format", "Account.Code", "CodePattern", ["Customer"]);
        yield return ("Enum", "bad member", "Visit.State", null, ["Clinic", "Visit"]);
        yield return ("Unique", "duplicate", "Patron.Email", null, ["Registration"]);
        yield return ("Stage", "wrong stage", "Visit.CheckIn", "Active", ["Clinic"]);
        yield return ("Policy", "blocked", "Order.Place", "Approved", ["Order"]);
        yield return ("Link", "occupied", "Order.Patron", null, ["Order"]);
        yield return ("Arithmetic", "overflow", "Invoice.Total", null, ["Invoice"]);
        yield return ("Argument", "bad arg", null, null, ["Order.Place"]);
        yield return ("Cascade", "depth", "Network.Notify", null, ["Network"]);
        yield return ("Conflict", "stale", "Order.Version", null, ["Order"]);
        yield return ("Constraint", "equality", "Order.Total", null, ["Order", "Line"]);
    }

    [Test]
    public async Task At_MatchesTheExpectedPathTable_OnBothSides() {
        var run = SupportSides.Start();
        foreach (var (factory, message, path, guard, segments) in AtTable()) {
            var expectedPath = path;
            foreach (var segment in segments)
                expectedPath = string.IsNullOrEmpty(expectedPath) ? segment : segment + "." + expectedPath;
            var printed = (run.A.Failure(factory, message, path, guard)).Value!;
            var vm = (run.B.Failure(factory, message, path, guard)).Value!;
            foreach (var segment in segments) {
                printed = (printed.At(segment)).Value!;
                vm = (vm.At(segment)).Value!;
            }
            foreach (var side in new[] { printed, vm }) {
                await Assert.That((side.Kind).Value).IsEqualTo(factory);
                await Assert.That((side.ElementPath).Value).IsEqualTo(expectedPath);
                await Assert.That((side.Message).Value).IsEqualTo(message);
                await Assert.That((side.Guard).Value).IsEqualTo(guard);
            }
        }
    }

    [Test]
    public async Task Factories_NullMessageAndEmptyPath_Normalise() {
        var run = SupportSides.Start();
        foreach (var factory in Factories) {
            foreach (var side in new[] { run.A, run.B }) {
                var nullMessage = side.Failure(factory, null, "Leaf", "Guard");
                await Assert.That(nullMessage.ExceptionType).IsEqualTo("ArgumentNullException").Because(side.Name + " " + factory);
                await Assert.That(nullMessage.ParamName).IsEqualTo("message").Because(side.Name + " " + factory);
            }
        }
        foreach (var side in new[] { run.A, run.B }) {
            var fromDefault = (side.Failure("Required", "m")).Value!;
            var fromEmpty = (side.Failure("Required", "m", "")).Value!;
            await Assert.That((fromEmpty.ElementPath).Value).IsNull();
            await Assert.That((fromEmpty.EqualsTo(fromDefault)).Value).IsTrue().Because(side.Name);
            await Assert.That((fromEmpty.Hash).Value).IsEqualTo((fromDefault.Hash).Value).Because(side.Name);
        }
    }

    [Test]
    public async Task Failures_OfDifferentKind_AreNotEqual() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var required = (side.Failure("Required", "m")).Value!;
            var range = (side.Failure("Range", "m")).Value!;
            await Assert.That((required.EqualsTo(range)).Value).IsFalse().Because(side.Name);
            await Assert.That((required.OperatorEquals(range)).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task Failure_Render_ReturnsMessage() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var failure = (side.Failure("Range", "qty out of range", "Reservation.Qty")).Value!;
            await Assert.That((failure.Render()).Value).IsEqualTo("qty out of range").Because(side.Name);
        }
    }

    [Test]
    public async Task Success_HasNoError_OnBothSides() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var voidResult = (side.ResultVoid("Success")).Value!;
            await Assert.That((voidResult.IsSuccess).Value).IsTrue().Because(side.Name);
            await Assert.That((voidResult.HasError).Value).IsFalse().Because(side.Name);
            await Assert.That((voidResult.ErrorMessage).Value).IsNull().Because(side.Name);

            var generic = (side.ResultString("Success", value: "ok")).Value!;
            await Assert.That((generic.IsSuccess).Value).IsTrue().Because(side.Name);
            await Assert.That((generic.HasError).Value).IsFalse().Because(side.Name);
            await Assert.That((generic.ErrorMessage).Value).IsNull().Because(side.Name);
            await Assert.That((generic.ValueString).Value).IsEqualTo("ok").Because(side.Name);
        }
    }

    [Test]
    public async Task Failure_String_ProducesConstraintKindWithMessage() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var voidResult = (side.ResultVoid("FailureString", message: "flat message")).Value!;
            await Assert.That((voidResult.IsSuccess).Value).IsFalse().Because(side.Name);
            await Assert.That((voidResult.HasError).Value).IsTrue().Because(side.Name);
            var voidError = (voidResult.Error).Value!;
            await Assert.That((voidError.Kind).Value).IsEqualTo("Constraint").Because(side.Name);
            await Assert.That((voidError.Message).Value).IsEqualTo("flat message").Because(side.Name);
            await Assert.That((voidError.Render()).Value).IsEqualTo("flat message").Because(side.Name);
            await Assert.That((voidResult.ErrorMessage).Value).IsEqualTo("flat message").Because(side.Name);

            var generic = (side.ResultInt("FailureString", message: "flat message")).Value!;
            await Assert.That((generic.IsSuccess).Value).IsFalse().Because(side.Name);
            await Assert.That((generic.HasError).Value).IsTrue().Because(side.Name);
            var genericError = (generic.Error).Value!;
            await Assert.That((genericError.Kind).Value).IsEqualTo("Constraint").Because(side.Name);
            await Assert.That((genericError.Message).Value).IsEqualTo("flat message").Because(side.Name);
            await Assert.That((generic.ErrorMessage).Value).IsEqualTo("flat message").Because(side.Name);
        }
    }

    [Test]
    public async Task Failure_Null_Throws() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            foreach (var method in new[] { "ResultVoid", "ResultString", "ResultInt", "ResultBool" }) {
                var nullError = method switch {
                    "ResultVoid" => side.ResultVoid("FailureNullError"),
                    "ResultString" => side.ResultString("FailureNullError"),
                    "ResultInt" => side.ResultInt("FailureNullError"),
                    _ => side.ResultBool("FailureNullError"),
                };
                var nullMessage = method switch {
                    "ResultVoid" => side.ResultVoid("FailureNullString"),
                    "ResultString" => side.ResultString("FailureNullString"),
                    "ResultInt" => side.ResultInt("FailureNullString"),
                    _ => side.ResultBool("FailureNullString"),
                };
                foreach (var outcome in new[] { nullError, nullMessage }) {
                    await Assert.That(outcome.ExceptionType).IsEqualTo("ArgumentNullException").Because(side.Name + " " + method);
                    await Assert.That(outcome.ParamName).IsEqualTo(outcome == nullError ? "error" : "message").Because(side.Name + " " + method);
                }
            }
        }
    }

    [Test]
    public async Task Generic_Failure_ToString_NamesKindAndDoesNotReadValue() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var failure = (side.Failure("Range", "qty out of range", "Reservation.Qty", "QtyInRange")).Value!;
            var generic = (side.ResultString("FailureError", failure: failure)).Value!;
            var text = (generic.Text).Value!;
            await Assert.That(text).Contains("Kind = Range").Because(side.Name);
            await Assert.That(text).Contains("Reservation.Qty").Because(side.Name);
            await Assert.That(text).Contains("QtyInRange").Because(side.Name);
            await Assert.That(text).DoesNotContain("Value").Because(side.Name);

            var missing = (side.Failure("Required", "missing name")).Value!;
            var missingResult = (side.ResultString("FailureError", failure: missing)).Value!;
            var missingText = (missingResult.Text).Value!;
            await Assert.That(missingText).Contains("missing name").Because(side.Name);
            await Assert.That(missingText).DoesNotContain("Value").Because(side.Name);
        }
    }

    [Test]
    public async Task Generic_Failure_Equality_And_HashCode_DoNotThrow() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var failure = (side.Failure("Required", "missing name")).Value!;
            var otherFailure = (side.Failure("Required", "other")).Value!;
            var left = (side.ResultString("FailureError", failure: failure)).Value!;
            var same = (side.ResultString("FailureError", failure: (side.Failure("Required", "missing name")).Value!)).Value!;
            var other = (side.ResultString("FailureError", failure: otherFailure)).Value!;
            await Assert.That((left.EqualsTo(same)).Value).IsTrue().Because(side.Name);
            await Assert.That((left.OperatorEquals(same)).Value).IsTrue().Because(side.Name);
            await Assert.That((left.Hash).Value).IsEqualTo((same.Hash).Value).Because(side.Name);
            await Assert.That((left.EqualsTo(other)).Value).IsFalse().Because(side.Name);
            await Assert.That((left.OperatorNotEquals(other)).Value).IsTrue().Because(side.Name);
        }
    }

    [Test]
    public async Task Failure_Value_Throws_InvalidOperation() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var failure = (side.Failure("Required", "missing name")).Value!;
            var result = (side.ResultString("FailureError", failure: failure)).Value!;
            var value = result.ValueString;
            await Assert.That(value.ExceptionType).IsEqualTo("InvalidOperationException").Because(side.Name);

            var intFailure = (side.ResultInt("FailureString", message: "out of range")).Value!;
            var intValue = intFailure.ValueInt;
            await Assert.That(intValue.ExceptionType).IsEqualTo("InvalidOperationException").Because(side.Name);
        }
    }

    [Test]
    public async Task Success_ToString_ContainsValue() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var result = (side.ResultString("Success", value: "ok")).Value!;
            var text = (result.Text).Value!;
            await Assert.That(text).Contains("Value = ok").Because(side.Name);
        }
    }

    [Test]
    public async Task RecordToString_FollowsTheRecordSemantics_OnBothSides() {
        const string failureText = "DomainFailure { Kind = Range, Message = qty out of range, ElementPath = Reservation.Qty, Guard = QtyInRange, Code = Range, MessageKey = , MessageTemplate = , Arguments =  }";
        const string resultText = "DomainResult { IsSuccess = False, Error = DomainFailure { Kind = Range, Message = qty out of range, ElementPath = Reservation.Qty, Guard = QtyInRange, Code = Range, MessageKey = , MessageTemplate = , Arguments =  } }";
        const string voidText = "DomainResult { IsSuccess = False, Error = DomainFailure { Kind = Constraint, Message = flat, ElementPath = , Guard = , Code = Constraint, MessageKey = , MessageTemplate = , Arguments =  }, ErrorMessage = flat }";
        const string successText = "DomainResult { IsSuccess = True, Value = ok }";
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var failure = (side.Failure("Range", "qty out of range", "Reservation.Qty", "QtyInRange")).Value!;
            var result = (side.ResultString("FailureError", failure: failure)).Value!;
            var voidResult = (side.ResultVoid("FailureString", message: "flat")).Value!;
            var success = (side.ResultString("Success", value: "ok")).Value!;
            await Assert.That((failure.Text).Value).IsEqualTo(failureText).Because(side.Name + " failure");
            await Assert.That((result.Text).Value).IsEqualTo(resultText).Because(side.Name + " result");
            await Assert.That((voidResult.Text).Value).IsEqualTo(voidText).Because(side.Name + " void");
            await Assert.That((success.Text).Value).IsEqualTo(successText).Because(side.Name + " success");
        }
    }

    [Test]
    public async Task Results_AreIDomainResult_AndSealedInterfacePropertyAgrees() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var success = (side.ResultVoid("Success")).Value!;
            var failure = (side.ResultVoid("FailureString", message: "bad")).Value!;
            await Assert.That((success.IsDomainResult).Value).IsTrue().Because(side.Name);
            await Assert.That((failure.IsDomainResult).Value).IsTrue().Because(side.Name);
            await Assert.That((success.IsSuccessViaInterface).Value).IsTrue().Because(side.Name);
            await Assert.That((failure.IsSuccessViaInterface).Value).IsFalse().Because(side.Name);
            var generic = (side.ResultInt("Success", value: 7)).Value!;
            await Assert.That((generic.IsSuccessViaInterface).Value).IsTrue().Because(side.Name);
        }
    }


    [Test]
    public async Task TryGetValue_OnFailure_ReturnsFalse() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var failure = (side.ResultString("FailureError", failure: (side.Failure("Required", "missing name")).Value!)).Value!;
            var outcome = failure.TryGetValueString();
            await Assert.That(outcome.Threw).IsFalse().Because(side.Name + ": " + (outcome.Message ?? ""));
            await Assert.That(outcome.Value!.Ok).IsFalse().Because(side.Name);
            await Assert.That(outcome.Value!.Value).IsNull().Because(side.Name);
            var thrown = failure.ValueString;
            await Assert.That(thrown.ExceptionType).IsEqualTo("InvalidOperationException").Because(side.Name);
        }
    }

    [Test]
    public async Task TryGetValue_OnFailure_LeavesDefault() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var number = (side.ResultInt("FailureString", message: "out of range")).Value!;
            var numberOutcome = number.TryGetValueInt();
            await Assert.That(numberOutcome.Threw).IsFalse().Because(side.Name + ": " + (numberOutcome.Message ?? ""));
            await Assert.That(numberOutcome.Value!.Ok).IsFalse().Because(side.Name);
            await Assert.That(numberOutcome.Value!.Value).IsEqualTo(0).Because(side.Name);

            var booleanResult = (side.ResultBool("FailureString", message: "not allowed")).Value!;
            var boolOutcome = booleanResult.TryGetValueBool();
            await Assert.That(boolOutcome.Threw).IsFalse().Because(side.Name + ": " + (boolOutcome.Message ?? ""));
            await Assert.That(boolOutcome.Value!.Ok).IsFalse().Because(side.Name);
            await Assert.That(boolOutcome.Value!.Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task TryGetValue_OnSuccess_ReturnsTrueAndValue() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var result = (side.ResultString("Success", value: "ok")).Value!;
            var outcome = result.TryGetValueString();
            await Assert.That(outcome.Threw).IsFalse().Because(side.Name + ": " + (outcome.Message ?? ""));
            await Assert.That(outcome.Value!.Ok).IsTrue().Because(side.Name);
            await Assert.That(outcome.Value!.Value).IsEqualTo("ok").Because(side.Name);
        }
    }

    [Test]
    public async Task TryGetValue_OnSuccess_IntValue_ReturnsTrueAndValue() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var result = (side.ResultInt("Success", 41)).Value!;
            var outcome = result.TryGetValueInt();
            await Assert.That(outcome.Threw).IsFalse().Because(side.Name + ": " + (outcome.Message ?? ""));
            await Assert.That(outcome.Value!.Ok).IsTrue().Because(side.Name);
            await Assert.That(outcome.Value!.Value).IsEqualTo(41).Because(side.Name);
        }
    }

    [Test]
    public async Task TryGetValue_PrintsMaybeNullWhenAnnotation_OnParameter() {
        var printed = SupportSides.SupportAssembly.GetType("Poly.Runtime.DomainResult`1")!;
        var parameter = printed.GetMethod("TryGetValue", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!
            .GetParameters()[0];
        var annotation = parameter.GetCustomAttribute<System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute>();
        await Assert.That(annotation).IsNotNull().Because("TryGetValue(out T value) is annotated [MaybeNullWhen(false)]");
        await Assert.That(annotation!.ReturnValue).IsFalse();
    }

    [Test]
    public async Task Generic_Values_Success_CarryTypedValue() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var stringResult = (side.ResultString("Success", value: "ok")).Value!;
            await Assert.That((stringResult.ValueString).Value).IsEqualTo("ok").Because(side.Name);
            var intResult = (side.ResultInt("Success", value: 42)).Value!;
            await Assert.That((intResult.ValueInt).Value).IsEqualTo(42).Because(side.Name);
            var boolResult = (side.ResultBool("Success", value: true)).Value!;
            await Assert.That((boolResult.ValueBool).Value).IsTrue().Because(side.Name);
        }
    }

    const System.Reflection.BindingFlags EveryMember =
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance |
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy;

    [Test]
    public async Task Void_DomainResult_HasNoValueMember() {
        var assembly = SupportSides.SupportAssembly;
        var voidType = assembly.GetType("Poly.Runtime.DomainResult")!;
        var interfaceType = assembly.GetType("Poly.Runtime.IDomainResult")!;
        await Assert.That(voidType.GetMember("Value", EveryMember)).IsEmpty();
        await Assert.That(interfaceType.GetMember("Value", EveryMember)).IsEmpty();
    }

    [Test]
    public async Task Properties_HaveNoSetterOrInitAccessor() {
        var assembly = SupportSides.SupportAssembly;
        Type[] types = [
            assembly.GetType("Poly.Runtime.DomainFailure")!,
            assembly.GetType("Poly.Runtime.DomainResult")!,
            assembly.GetType("Poly.Runtime.DomainResult`1")!,
            assembly.GetType("Poly.Runtime.IDomainResult")!,
        ];
        var mutable = types
            .SelectMany(type => type.GetProperties(EveryMember))
            .Where(property => property.SetMethod is not null)
            .Select(property => $"{property.DeclaringType?.Name}.{property.Name}")
            .ToArray();
        await Assert.That(mutable).IsEmpty();
    }

    [Test]
    public async Task Records_AreSealed_WithNoPublicConstructors_AndNoInnerMember() {
        var assembly = SupportSides.SupportAssembly;
        Type[] types = [
            assembly.GetType("Poly.Runtime.DomainFailure")!,
            assembly.GetType("Poly.Runtime.DomainResult")!,
            assembly.GetType("Poly.Runtime.DomainResult`1")!,
        ];
        foreach (var type in types) {
            await Assert.That(type.IsSealed).IsTrue().Because($"{type.Name} is a sealed record");
            await Assert.That(type.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)).IsEmpty()
                .Because($"{type.Name} exposes no public constructor");
        }
        await Assert.That(types[0].GetMember("Inner", EveryMember)).IsEmpty();
    }

    [Test]
    public async Task Factories_DefaultParametersAreNull() {
        var failureType = SupportSides.SupportAssembly.GetType("Poly.Runtime.DomainFailure")!;
        foreach (var kind in Enum.GetNames<FailureKind>()) {
            var factory = failureType.GetMethod(kind, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
            var parameters = factory.GetParameters();
            await Assert.That(parameters[1].HasDefaultValue).IsTrue().Because(kind);
            await Assert.That(parameters[1].DefaultValue).IsNull().Because(kind);
            await Assert.That(parameters[2].HasDefaultValue).IsTrue().Because(kind);
            await Assert.That(parameters[2].DefaultValue).IsNull().Because(kind);
        }
    }
}
