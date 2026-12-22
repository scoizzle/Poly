using System.Text.Json;
using System.Text.Json.Serialization;

using Fulfillment;

namespace Poly.Samples.Fulfillment.Cli;

/// <summary>The request cannot be read as one. Domain rules never raise this: they answer with a rejection.</summary>
internal sealed class InputException(string message) : Exception(message);

internal enum Step { Submit, Ship, Cancel }

// A nullable member may be absent and reaches the generated Create as null, so the domain answers for it.
internal sealed record CustomerRequest(string? Code = null, decimal? CreditLimit = null, decimal? Owed = null);

internal sealed record StockRequest(string? Sku = null, decimal? UnitPrice = null, long? Available = null, long? ReorderPoint = null);

// The generated AddLine takes a non-null item and quantity, so a line must carry both to be a request at all.
internal sealed record LineRequest(string Sku, long Quantity);

internal sealed record OrderRequest(
    string? Reference = null, string? Customer = null, ServiceLevel? Level = null, string? Tracking = null,
    IReadOnlyList<LineRequest>? Lines = null, IReadOnlyList<Step>? Steps = null) {
    public IReadOnlyList<LineRequest> Lines { get; } = Lines ?? [];
    public IReadOnlyList<Step> Steps { get; } = Steps ?? [];
}

internal sealed record Request(
    IReadOnlyList<CustomerRequest>? Customers = null, IReadOnlyList<StockRequest>? Stock = null, IReadOnlyList<OrderRequest>? Orders = null) {
    public IReadOnlyList<CustomerRequest> Customers { get; } = Customers ?? [];
    public IReadOnlyList<StockRequest> Stock { get; } = Stock ?? [];
    public IReadOnlyList<OrderRequest> Orders { get; } = Orders ?? [];

    /// <summary>Checks only that the request is well formed: every name resolves, once.</summary>
    public void Validate() {
        NoNulls(Customers, "customers");
        NoNulls(Stock, "stock");
        NoNulls(Orders, "orders");
        var codes = Distinct(Customers.Select(customer => customer.Code), "customer code");
        var skus = Distinct(Stock.Select(item => item.Sku), "sku");
        Distinct(Orders.Select(order => order.Reference), "order reference");
        foreach (var order in Orders) {
            NoNulls(order.Lines, "lines");
            if (order.Customer is not null && !codes.Contains(order.Customer))
                throw new InputException($"order '{order.Reference}' names unknown customer '{order.Customer}'");
            if (order.Lines.FirstOrDefault(line => !skus.Contains(line.Sku)) is { } unknown)
                throw new InputException($"order '{order.Reference}' names unknown sku '{unknown.Sku}'");
            if (order.Tracking is null && order.Steps.Contains(Step.Ship))
                throw new InputException($"order '{order.Reference}' has a ship step but no tracking");
        }
    }

    private static void NoNulls<T>(IReadOnlyList<T> items, string name) where T : class {
        if (items.Any(item => item is null))
            throw new InputException($"'{name}' contains null");
    }

    private static HashSet<string> Distinct(IEnumerable<string?> names, string what) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
            if (name is not null && !seen.Add(name))
                throw new InputException($"duplicate {what} '{name}'");
        return seen;
    }
}

/// <summary>Reads one exact member name. The built-in string converter also accepts a list such as "submit, ship".</summary>
internal sealed class ExactEnumConverter<TEnum>(Func<string, string> spelling) : JsonConverter<TEnum> where TEnum : struct, Enum {
    private readonly Dictionary<string, TEnum> _members = Enum.GetValues<TEnum>()
        .ToDictionary(member => spelling(member.ToString()), StringComparer.Ordinal);

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && _members.TryGetValue(reader.GetString()!, out var member) ? member : throw new JsonException();

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WriteStringValue(spelling(value.ToString()));
}
