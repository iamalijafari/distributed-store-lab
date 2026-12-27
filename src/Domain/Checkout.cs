namespace StoreLab.Domain;

public enum State { Reserving, Paying, Releasing, Paid, PaymentFailed, Rejected }
public enum Signal { Reserved, ReservationRejected, PaymentSucceeded, PaymentDeclined, PaymentUnknown, ReservationReleased }
public readonly record struct Transition(State State, string? Command, string? Destination);

public static class Checkout
{
    public static Transition Apply(State state, Signal signal) => (state, signal) switch
    {
        (State.Reserving, Signal.Reserved) => new(State.Paying, "Charge", "wallet"),
        (State.Reserving, Signal.ReservationRejected) => new(State.Rejected, "Notify", "notifications"),
        (State.Paying, Signal.PaymentSucceeded) => new(State.Paid, "Notify", "notifications"),
        (State.Paying, Signal.PaymentDeclined) => new(State.Releasing, "Release", "inventory"),
        (State.Releasing, Signal.ReservationReleased) => new(State.PaymentFailed, "Notify", "notifications"),
        _ => new(state, null, null)
    };
}
