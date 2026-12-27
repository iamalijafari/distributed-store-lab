using StoreLab.Domain;

Check(State.Reserving, Signal.Reserved, State.Paying, "Charge");
Check(State.Paying, Signal.Reserved, State.Paying, null);
Check(State.Paying, Signal.PaymentUnknown, State.Paying, null);
Check(State.Paying, Signal.PaymentDeclined, State.Releasing, "Release");
Check(State.Releasing, Signal.ReservationReleased, State.PaymentFailed, "Notify");
Check(State.PaymentFailed, Signal.ReservationReleased, State.PaymentFailed, null);
Check(State.Paying, Signal.PaymentSucceeded, State.Paid, "Notify");
Check(State.Paid, Signal.PaymentDeclined, State.Paid, null);
Console.WriteLine("PASS eight checkout transition checks");

static void Check(State initial, Signal signal, State expected, string? command)
{
    var next = Checkout.Apply(initial, signal);
    if (next.State != expected || next.Command != command) throw new InvalidOperationException($"{initial} + {signal}: {next}");
}
