using Fulfillment;

using Poly.Runtime;

namespace Poly.Samples.Fulfillment.Cli;

internal sealed record Rejection(string Step, DomainFailureKind Kind, string Message, string? ElementPath, string? Guard) {
    public static Rejection? Of(string step, DomainFailure? failure) =>
        failure is null ? null : new(step, failure.Kind, failure.Message, failure.ElementPath, failure.Guard);
}

/// <summary>A customer or stock entry the domain refused; <paramref name="Subject"/> is its place in the request.</summary>
internal sealed record SetupRejection(string Subject, string Step, DomainFailureKind Kind, string Message, string? ElementPath, string? Guard);

internal sealed record LineResult(string? Sku, long Quantity, decimal UnitPrice, decimal Amount);

internal sealed record OrderResult(
    string Reference, OrderStage Stage, ServiceLevel Level, decimal Subtotal, decimal Discount, decimal Shipping, decimal Total,
    string? Tracking, IReadOnlyList<LineResult> Lines, Rejection? Rejection);

/// <summary>An order the domain refused to create, so it has no state to show.</summary>
internal sealed record UncreatedOrderResult(string? Reference, Rejection Rejection);

internal sealed record CustomerResult(string Code, decimal CreditLimit, decimal Owed);

internal sealed record StockResult(string Sku, long Available, long Reserved, bool NeedsReorder);

/// <summary><paramref name="Orders"/> holds <see cref="OrderResult"/> and <see cref="UncreatedOrderResult"/>.</summary>
internal sealed record Result(
    IReadOnlyList<object> Orders, IReadOnlyList<CustomerResult> Customers, IReadOnlyList<StockResult> Stock,
    IReadOnlyList<SetupRejection> Rejections) {
    internal bool HasRejection => Rejections.Count > 0 || Orders.Any(order => order is not OrderResult { Rejection: null });
}

/// <summary>Drives the generated library. Every price, limit and stage rule lives in fulfillment.poly, none here.</summary>
internal static class Fulfiller {
    public static Result Run(Request request) {
        var rejections = new List<SetupRejection>();
        var customers = CreateAll(request.Customers, "customers", rejections,
            customer => customer.CreditLimit is { } creditLimit
                ? Customer.Create(customer.Code!, creditLimit, customer.Owed)
                : Missing<Customer>("Customer", "CreditLimit"));
        var stock = CreateAll(request.Stock, "stock", rejections, item =>
            item.UnitPrice is not { } unitPrice
                ? Missing<StockItem>("StockItem", "UnitPrice")
                : item.Available is not { } available
                    ? Missing<StockItem>("StockItem", "Available")
                    : StockItem.Create(item.Sku!, unitPrice, available, reorderPoint: item.ReorderPoint));

        var orders = new List<object>();
        if (rejections.Count == 0) {
            var customersByCode = customers.ToDictionary(customer => customer.Code, StringComparer.Ordinal);
            var stockBySku = stock.ToDictionary(item => item.Sku, StringComparer.Ordinal);
            foreach (var order in request.Orders)
                orders.Add(Process(order, customersByCode, stockBySku, customers, stock));
        }
        return new(
            orders,
            [.. customers.Select(customer => new CustomerResult(customer.Code, customer.CreditLimit, customer.Owed))],
            [.. stock.Select(item => new StockResult(item.Sku, item.Available, item.Reserved, item.NeedsReorder()))],
            rejections);
    }

    private static DomainResult<T> Missing<T>(string entity, string property) =>
        DomainResult<T>.Failure(DomainFailure.Required(
            $"'{property}' is required.", $"{entity}.{property}"));

    private static List<TEntity> CreateAll<TRequest, TEntity>(
        IReadOnlyList<TRequest> requests, string name, List<SetupRejection> rejections, Func<TRequest, DomainResult<TEntity>> create) {
        var created = new List<TEntity>();
        for (var i = 0; i < requests.Count; i++) {
            var result = create(requests[i]);
            if (result.Error is { } failure)
                rejections.Add(new($"{name}[{i}]", "create", failure.Kind, failure.Message, failure.ElementPath, failure.Guard));
            else
                created.Add(result.Value);
        }
        return created;
    }

    private static object Process(
        OrderRequest request,
        Dictionary<string, Customer> customers,
        Dictionary<string, StockItem> stock,
        List<Customer> customerList,
        List<StockItem> stockList) {
        var committedCustomers = customers.ToDictionary(
            pair => pair.Key, pair => CloneCustomer(pair.Value), StringComparer.Ordinal);
        var committedStock = stock.ToDictionary(
            pair => pair.Key, pair => CloneStock(pair.Value), StringComparer.Ordinal);
        var customer = request.Customer is null ? null : committedCustomers[request.Customer];
        var created = Order.Create(request.Reference!, customer!, request.Level);
        if (Rejection.Of("create", created.Error) is { } refused)
            return new UncreatedOrderResult(request.Reference, refused);

        var order = created.Value;
        var rejection = Advance(order, request, committedStock);
        if (rejection is not null) {
            // Discard the failed aggregate and rebuild the order from its unmodified inputs; the
            // shared customers and stock were never mutated (Advance ran on the clones).
            var rebuilt = Order.Create(request.Reference!, customers[request.Customer!], request.Level).Value!;
            return ResultOf(rebuilt, rejection);
        }
        Commit(customers, customerList, committedCustomers);
        Commit(stock, stockList, committedStock);
        return ResultOf(order, null);
    }

    private static void Commit<T>(Dictionary<string, T> shared, List<T> list, Dictionary<string, T> updated)
        where T : notnull {
        foreach (var (key, value) in updated) {
            shared[key] = value;
            var index = list.FindIndex(item => item is Customer customer && key == customer.Code
                || item is StockItem stock && key == stock.Sku);
            if (index >= 0)
                list[index] = value;
        }
    }

    private static Customer CloneCustomer(Customer source) =>
        Customer.Create(source.Code, source.CreditLimit, source.Owed).Value;

    private static StockItem CloneStock(StockItem source) =>
        StockItem.Create(source.Sku, source.UnitPrice, source.Available, source.Reserved, source.ReorderPoint).Value;

    private static OrderResult ResultOf(Order order, Rejection? rejection) =>
        new(order.Reference, order.CurrentStage, order.Level, order.Subtotal, order.Discount, order.Shipping, order.Total, order.Tracking,
            [.. order.Lines.Select(line => new LineResult(line.Item?.Sku, line.Quantity, line.UnitPrice, line.Amount))],
            rejection);

    /// <summary>Adds the lines, then takes the steps, up to the first failure.</summary>
    private static Rejection? Advance(Order order, OrderRequest request, Dictionary<string, StockItem> stock) {
        foreach (var line in request.Lines)
            if (Rejection.Of("addLine", order.AddLine(stock[line.Sku], line.Quantity).Error) is { } refused)
                return refused;
        foreach (var step in request.Steps) {
            var rejection = step switch {
                Step.Submit => Rejection.Of("submit", order.Submit().Error),
                Step.Ship => Rejection.Of("ship", order.Ship(request.Tracking!).Error),
                Step.Cancel => Rejection.Of("cancel", order.Cancel().Error),
                _ => throw new System.Diagnostics.UnreachableException(),
            };
            if (rejection is not null)
                return rejection;
        }
        return null;
    }
}
