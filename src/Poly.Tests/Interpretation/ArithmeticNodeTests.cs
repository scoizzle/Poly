using Poly.Interpretation;
using Poly.Extensions.CSharp;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Unit tests for arithmetic operation AST nodes (Add, Subtract, Multiply, Divide, Modulo).
/// </summary>
public class ArithmeticNodeTests {
    // Add Tests
    [Test]
    public async Task Add_TwoIntegers_ReturnsSum() {
        // Arrange
        var node = new Add(new Constant(5), new Constant(3));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(8L);
    }

    [Test]
    public async Task Add_WithParameter_ReturnsCorrectSum() {
        // Arrange
        var param = new Parameter("x", TypeReference.To<int>());
        var node = new Add(param, new Constant(10));

        // Act
        var program = CSharpInterpreter.Compile(node);
        using var exec5 = CSharpInterpreter.Execute(program, s => s.SetArgs(5));
        using var exec20 = CSharpInterpreter.Execute(program, s => s.SetArgs(20));

        // Assert
        await Assert.That(exec5.GetValue<long>()).IsEqualTo(15L);
        await Assert.That(exec20.GetValue<long>()).IsEqualTo(30L);
    }

    [Test]
    public async Task Add_TwoDoubles_ReturnsSum() {
        // Arrange
        var node = new Add(new Constant(3.5), new Constant(2.5));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<double>()).IsEqualTo(6.0);
    }

    [Test]
    public async Task Add_IntAndDouble_PromotesToDouble() {
        // Arrange
        var node = new Add(new Constant(5), new Constant(3.5));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<double>()).IsEqualTo(8.5);
    }

    // Subtract Tests
    [Test]
    public async Task Subtract_TwoIntegers_ReturnsDifference() {
        // Arrange
        var node = new Subtract(new Constant(10), new Constant(3));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(7L);
    }

    [Test]
    public async Task Subtract_WithParameter_ReturnsCorrectDifference() {
        // Arrange
        var param = new Parameter("x", TypeReference.To<int>());
        var node = new Subtract(param, new Constant(5));

        // Act
        var program = CSharpInterpreter.Compile(node);
        using var exec15 = CSharpInterpreter.Execute(program, s => s.SetArgs(15));
        using var exec8 = CSharpInterpreter.Execute(program, s => s.SetArgs(8));

        // Assert
        await Assert.That(exec15.GetValue<long>()).IsEqualTo(10L);
        await Assert.That(exec8.GetValue<long>()).IsEqualTo(3L);
    }

    [Test]
    public async Task Subtract_ResultingInNegative_ReturnsNegativeNumber() {
        // Arrange
        var node = new Subtract(new Constant(5), new Constant(10));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(-5L);
    }

    // Multiply Tests
    [Test]
    public async Task Multiply_TwoIntegers_ReturnsProduct() {
        // Arrange
        var node = new Multiply(new Constant(6), new Constant(7));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(42L);
    }

    [Test]
    public async Task Multiply_WithParameter_ReturnsCorrectProduct() {
        // Arrange
        var param = new Parameter("x", TypeReference.To<int>());
        var node = new Multiply(param, new Constant(3));

        // Act
        var program = CSharpInterpreter.Compile(node);
        using var exec4 = CSharpInterpreter.Execute(program, s => s.SetArgs(4));
        using var exec10 = CSharpInterpreter.Execute(program, s => s.SetArgs(10));

        // Assert
        await Assert.That(exec4.GetValue<long>()).IsEqualTo(12L);
        await Assert.That(exec10.GetValue<long>()).IsEqualTo(30L);
    }

    [Test]
    public async Task Multiply_IntAndDouble_PromotesToDouble() {
        // Arrange
        var node = new Multiply(new Constant(4), new Constant(2.5));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<double>()).IsEqualTo(10.0);
    }

    // Divide Tests
    [Test]
    public async Task Divide_TwoIntegers_ReturnsQuotient() {
        // Arrange
        var node = new Divide(new Constant(20), new Constant(4));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(5L);
    }

    [Test]
    public async Task Divide_IntegerDivision_TruncatesResult() {
        // Arrange
        var node = new Divide(new Constant(7), new Constant(2));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(3L);
    }

    [Test]
    public async Task Divide_TwoDoubles_ReturnsDecimalQuotient() {
        // Arrange
        var node = new Divide(new Constant(7.0), new Constant(2.0));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<double>()).IsEqualTo(3.5);
    }

    [Test]
    public async Task Divide_WithParameter_ReturnsCorrectQuotient() {
        // Arrange
        var param = new Parameter("x", TypeReference.To<int>());
        var node = new Divide(param, new Constant(2));

        // Act
        var program = CSharpInterpreter.Compile(node);
        using var exec10 = CSharpInterpreter.Execute(program, s => s.SetArgs(10));
        using var exec21 = CSharpInterpreter.Execute(program, s => s.SetArgs(21));

        // Assert
        await Assert.That(exec10.GetValue<long>()).IsEqualTo(5L);
        await Assert.That(exec21.GetValue<long>()).IsEqualTo(10L);
    }

    // Modulo Tests
    [Test]
    public async Task Modulo_TwoIntegers_ReturnsRemainder() {
        // Arrange
        var node = new Modulo(new Constant(10), new Constant(3));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(1L);
    }

    [Test]
    public async Task Modulo_ExactDivision_ReturnsZero() {
        // Arrange
        var node = new Modulo(new Constant(15), new Constant(5));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(0L);
    }

    [Test]
    public async Task Modulo_WithParameter_ReturnsCorrectRemainder() {
        // Arrange
        var param = new Parameter("x", TypeReference.To<int>());
        var node = new Modulo(param, new Constant(7));

        // Act
        var program = CSharpInterpreter.Compile(node);
        using var exec15 = CSharpInterpreter.Execute(program, s => s.SetArgs(15));
        using var exec20 = CSharpInterpreter.Execute(program, s => s.SetArgs(20));

        // Assert
        await Assert.That(exec15.GetValue<long>()).IsEqualTo(1L);
        await Assert.That(exec20.GetValue<long>()).IsEqualTo(6L);
    }

    // Nested Operations Tests
    [Test]
    public async Task NestedOperations_AddAndMultiply_EvaluatesCorrectly() {
        // Arrange - (5 + 3) * 2 = 16
        var add = new Add(new Constant(5), new Constant(3));
        var node = new Multiply(add, new Constant(2));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(16L);
    }

    [Test]
    public async Task NestedOperations_MultiplyAndAdd_EvaluatesCorrectly() {
        // Arrange - 2 * 3 + 4 = 10
        var multiply = new Multiply(new Constant(2), new Constant(3));
        var node = new Add(multiply, new Constant(4));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(10L);
    }

    [Test]
    public async Task ComplexExpression_MultipleOperations_EvaluatesCorrectly() {
        // Arrange - ((10 + 5) * 2) - 3 = 27
        var add = new Add(new Constant(10), new Constant(5));
        var multiply = new Multiply(add, new Constant(2));
        var node = new Subtract(multiply, new Constant(3));

        // Act
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));

        // Assert
        await Assert.That(exec.GetValue<long>()).IsEqualTo(27L);
    }
}