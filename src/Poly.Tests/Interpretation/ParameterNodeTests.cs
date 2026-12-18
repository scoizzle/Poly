using Poly.Interpretation;
using Poly.Extensions.CSharp;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Unit tests for Parameter AST nodes and their LINQ expression compilation.
/// </summary>
public class ParameterNodeTests {
    [Test]
    public async Task Parameter_IntType_CompilesAndExecutesWithValue() {
        // Arrange
        var param = new Parameter("x", TypeReference.To<int>());

        // Act
        var program = CSharpInterpreter.Compile(param);
        using var exec42 = CSharpInterpreter.Execute(program, s => s.SetArgs(42));
        using var exec100 = CSharpInterpreter.Execute(program, s => s.SetArgs(100));

        // Assert
        await Assert.That(exec42.GetValue<long>()).IsEqualTo(42L);
        await Assert.That(exec100.GetValue<long>()).IsEqualTo(100L);
    }

    [Test]
    public async Task Parameter_StringType_CompilesAndExecutesWithValue() {
        // Arrange
        var param = new Parameter("name", TypeReference.To<string>());

        // Act
        var program = CSharpInterpreter.Compile(param);
        using var execHello = CSharpInterpreter.Execute(program, s => s.SetArgs("hello"));
        using var execWorld = CSharpInterpreter.Execute(program, s => s.SetArgs("world"));

        // Assert
        await Assert.That(execHello.GetValue<string>()).IsEqualTo("hello");
        await Assert.That(execWorld.GetValue<string>()).IsEqualTo("world");
    }

    [Test]
    public async Task Parameter_DoubleType_CompilesAndExecutesWithValue() {
        // Arrange
        var param = new Parameter("value", TypeReference.To<double>());

        // Act
        var program = CSharpInterpreter.Compile(param);
        using var execPi = CSharpInterpreter.Execute(program, s => s.SetArgs(3.14));
        using var execE = CSharpInterpreter.Execute(program, s => s.SetArgs(2.71));

        // Assert
        await Assert.That(execPi.GetValue<double>()).IsEqualTo(3.14);
        await Assert.That(execE.GetValue<double>()).IsEqualTo(2.71);
    }

    [Test]
    public async Task Parameter_BoolType_CompilesAndExecutesWithValue() {
        // Arrange
        var param = new Parameter("flag", TypeReference.To<bool>());

        // Act
        var program = CSharpInterpreter.Compile(param);
        using var execTrue = CSharpInterpreter.Execute(program, s => s.SetArgs(true));
        using var execFalse = CSharpInterpreter.Execute(program, s => s.SetArgs(false));

        // Assert
        await Assert.That(execTrue.GetValue<bool>()).IsTrue();
        await Assert.That(execFalse.GetValue<bool>()).IsFalse();
    }

    [Test]
    public async Task Parameter_MultipleParameters_CompilesAndExecutes() {
        // Arrange
        var x = new Parameter("x", TypeReference.To<int>());
        var y = new Parameter("y", TypeReference.To<int>());

        // Act - Just return the first parameter
        var program = CSharpInterpreter.Compile(x);
        using var exec10 = CSharpInterpreter.Execute(program, s => s.SetArgs(10));
        using var exec5 = CSharpInterpreter.Execute(program, s => s.SetArgs(5));

        // Assert
        await Assert.That(exec10.GetValue<long>()).IsEqualTo(10L);
        await Assert.That(exec5.GetValue<long>()).IsEqualTo(5L);
    }

    [Test]
    public async Task Parameter_WithoutTypeHint_CompilesAsObject() {
        // Arrange
        var param = new Parameter("value");

        // Act
        var program = CSharpInterpreter.Compile(param);
        using var execInt = CSharpInterpreter.Execute(program, s => s.SetArgs(42));
        using var execStr = CSharpInterpreter.Execute(program, s => s.SetArgs("test"));

        // Assert - Can accept any object
        await Assert.That(execInt.GetValue<long>()).IsEqualTo(42L);
        await Assert.That(execStr.GetValue<string>()).IsEqualTo("test");
    }

    [Test]
    public async Task Parameter_SameParameterTwice_UsesSameArgument() {
        // Arrange
        var param = new Parameter("x", TypeReference.To<int>());
        var node = new Add(param, param);

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node), s => s.SetArgs(7));

        // Assert - both uses of the parameter resolve to the one argument
        await Assert.That(exec.GetValue<long>()).IsEqualTo(14L);
    }
}