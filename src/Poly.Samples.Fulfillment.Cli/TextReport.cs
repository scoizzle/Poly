namespace Poly.Samples.Fulfillment.Cli;

/// <summary>The readable rendering of a <see cref="Result"/>. The caller sets the invariant culture.</summary>
internal static class TextReport {
    public static void Write(TextWriter output, Result result) {
        foreach (var rejection in result.Rejections)
            output.WriteLine($"{rejection.Subject} rejected at {rejection.Step}: {rejection.Kind}: {rejection.Message}");
        foreach (var entry in result.Orders) {
            if (entry is UncreatedOrderResult uncreated) {
                output.WriteLine($"Order {uncreated.Reference ?? "(no reference)"}");
                WriteRejection(output, uncreated.Rejection);
            }
            else if (entry is OrderResult order) {
                output.WriteLine($"Order {order.Reference}: {order.Stage}, {order.Level}{(order.Tracking is null ? "" : $", tracking {order.Tracking}")}");
                foreach (var line in order.Lines)
                    output.WriteLine($"  {line.Sku} {line.Quantity} x {line.UnitPrice:0.00} = {line.Amount:0.00}");
                output.WriteLine($"  subtotal {order.Subtotal:0.00}, discount {order.Discount:0.00}, shipping {order.Shipping:0.00}, total {order.Total:0.00}");
                if (order.Rejection is not null)
                    WriteRejection(output, order.Rejection);
            }
        }
        foreach (var customer in result.Customers)
            output.WriteLine($"Customer {customer.Code}: owes {customer.Owed:0.00} of {customer.CreditLimit:0.00}");
        foreach (var item in result.Stock)
            output.WriteLine($"Stock {item.Sku}: {item.Available} available, {item.Reserved} reserved{(item.NeedsReorder ? ", reorder" : "")}");
    }

    private static void WriteRejection(TextWriter output, Rejection rejection) =>
        output.WriteLine($"  rejected at {rejection.Step}: {rejection.Kind}: {rejection.Message}");
}
