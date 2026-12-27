using StoreLab.Domain;

namespace StoreLab.Application;

public record CheckoutRequest(string Product, int Quantity, string Payment);
public record Order(Guid Id, Guid Owner, string Product, int Quantity, string Payment, string State, string? Error);
public record CheckoutResult(Order? Order, string? Error);

public interface ICheckoutStore
{
    Order Accept(Guid owner, Guid token, CheckoutRequest request);
    Order? Find(Guid owner, Guid id);
}

public sealed class CheckoutHandler(ICheckoutStore store)
{
    public CheckoutResult Submit(Guid owner, string? idempotencyKey, CheckoutRequest input)
    {
        if (!Guid.TryParse(idempotencyKey, out var token) || token == Guid.Empty ||
            string.IsNullOrWhiteSpace(input.Product) || input.Product.Length > 40 ||
            input.Quantity is < 1 or > 99 || input.Payment is not ("approve" or "decline" or "ambiguous"))
            return new(null, "invalid_checkout");

        var order = store.Accept(owner, token, input);
        return order.Product == input.Product && order.Quantity == input.Quantity && order.Payment == input.Payment
            ? new(order, null) : new(null, "idempotency_conflict");
    }

    public Order? Get(Guid owner, Guid id) => store.Find(owner, id);

    public static Transition Advance(string state, string kind)
    {
        if (!Enum.TryParse<Signal>(kind, out var signal) || !Enum.IsDefined(signal))
            throw new InvalidDataException("Unexpected order event");
        return Checkout.Apply(Enum.Parse<State>(state), signal);
    }
}
