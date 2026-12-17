namespace CalculatorApi;

// DTOs
/// <summary>
/// A simple arithmetic request with two operands.
/// </summary>
/// <param name="A">First operand.</param>
/// <param name="B">Second operand.</param>
public record CalculationRequest(double A, double B);

/// <summary>
/// Standard operation result.
/// </summary>
/// <param name="Operation">Name of the operation ("add", "multiply", "divide").</param>
/// <param name="A">First operand echoed back.</param>
/// <param name="B">Second operand echoed back.</param>
/// <param name="Result">Computed value.</param>
/// <param name="Note">Optional extra information (e.g., precision notes).</param>
public record CalculationResult(string Operation, double A, double B, double Result, string? Note = null);
