using System.Text.Json;
using Dapper;
using Npgsql;
using StoreLab.Domain;
using StoreLab.Application;

namespace StoreLab.Infrastructure;

record Message(Guid Id, Guid OrderId, string Kind, Guid Owner = default, string Product = "",
    int Quantity = 0, string Payment = "", string? Value = null);
record Outgoing(Guid Id, string Destination, string Body);
record Reservation(string Product, int Quantity);

public sealed class Store(string role, string connection) : ICheckoutStore, IServiceData
{
    public string Role => role;
    internal NpgsqlConnection Open()
    {
        var db = new NpgsqlConnection(connection);
        db.Open();
        return db;
    }

    public void Initialize()
    {
        using var db = Open();
        db.Execute("""
            CREATE TABLE IF NOT EXISTS inbox(id uuid PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS outbox(id uuid PRIMARY KEY, destination text NOT NULL, body text NOT NULL,
                sequence bigint GENERATED ALWAYS AS IDENTITY);
            """);
        db.Execute(role switch
        {
            "orders" => """
                CREATE TABLE IF NOT EXISTS orders(id uuid PRIMARY KEY, owner uuid NOT NULL, token uuid NOT NULL,
                    product text NOT NULL, quantity integer NOT NULL, payment text NOT NULL, state text NOT NULL,
                    error text, due timestamptz, UNIQUE(owner,token));
                """,
            "inventory" => """
                CREATE TABLE IF NOT EXISTS products(id text PRIMARY KEY, name text NOT NULL, cents int NOT NULL CHECK(cents>0),
                    stock int NOT NULL CHECK(stock>=0));
                CREATE TABLE IF NOT EXISTS reservations(id uuid PRIMARY KEY, product text NOT NULL,
                    quantity int NOT NULL, state text NOT NULL);
                INSERT INTO products VALUES ('field','Field notebook',1200,3),('pencil','Graphite set',800,8),
                    ('folio','Paper folio',1800,5) ON CONFLICT DO NOTHING;
                """,
            "wallet" => "CREATE TABLE IF NOT EXISTS charges(id uuid PRIMARY KEY,owner uuid NOT NULL,outcome text NOT NULL);",
            "notifications" => "CREATE TABLE IF NOT EXISTS notices(id uuid PRIMARY KEY,owner uuid NOT NULL,state text NOT NULL);",
            "identity" => "CREATE TABLE IF NOT EXISTS accounts(id uuid PRIMARY KEY,name text UNIQUE NOT NULL,role text NOT NULL,hash text NOT NULL);",
            _ => throw new ArgumentException("Invalid role")
        });
    }

    internal static void Send(NpgsqlTransaction tx, string destination, Message message) =>
        tx.Connection!.Execute("INSERT INTO outbox(id,destination,body) VALUES(@Id,@destination,@body)",
            new { message.Id, destination, body = JsonSerializer.Serialize(message) }, tx);

    internal void Consume(Message m)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        db.Execute("SET LOCAL lock_timeout = '1s'", transaction: tx);
        if (db.Execute("INSERT INTO inbox VALUES(@Id) ON CONFLICT DO NOTHING", m, tx) == 1)
        {
            switch (role)
            {
                case "orders": Advance(tx, m); break;
                case "inventory": Inventory(tx, m); break;
                case "wallet": Wallet(tx, m); break;
                case "notifications" when m.Kind == "Notify":
                    db.Execute("INSERT INTO notices VALUES(@OrderId,@Owner,@Value) ON CONFLICT DO NOTHING", m, tx);
                    break;
                default: throw new InvalidDataException("Unexpected message");
            }
        }
        tx.Commit();
    }

    static void Inventory(NpgsqlTransaction tx, Message m)
    {
        var db = tx.Connection!;
        if (m.Kind == "Reserve" && m.Quantity is > 0 and <= 99)
        {
            if (db.Execute("INSERT INTO reservations VALUES(@OrderId,@Product,@Quantity,'Rejected') ON CONFLICT DO NOTHING", m, tx) == 0) return;
            var claimed = db.Execute("UPDATE products SET stock=stock-@Quantity WHERE id=@Product AND stock>=@Quantity", m, tx) == 1;
            if (claimed) db.Execute("UPDATE reservations SET state='Held' WHERE id=@OrderId", m, tx);
            var exists = claimed || db.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM products WHERE id=@Product)", m, tx);
            Send(tx, "orders", m with { Id = Guid.NewGuid(), Kind = claimed ? "Reserved" : "ReservationRejected",
                Value = claimed ? null : exists ? "insufficient_stock" : "unknown_product" });
        }
        else if (m.Kind == "Release")
        {
            var held = db.QuerySingleOrDefault<Reservation>("""
                UPDATE reservations SET state='Released' WHERE id=@OrderId AND state='Held' RETURNING product,quantity
                """, m, tx);
            if (held is { } item)
                db.Execute("UPDATE products SET stock=stock+@Quantity WHERE id=@Product", new { item.Product, item.Quantity }, tx);
            else if (db.QuerySingleOrDefault<string>("SELECT state FROM reservations WHERE id=@OrderId", m, tx) != "Released")
                throw new InvalidDataException("Release references a reservation that was never held");
            Send(tx, "orders", m with { Id = Guid.NewGuid(), Kind = "ReservationReleased" });
        }
        else throw new InvalidDataException("Unexpected inventory message");
    }

    static void Wallet(NpgsqlTransaction tx, Message m)
    {
        var db = tx.Connection!;
        if (m.Kind is not ("Charge" or "Reconcile")) throw new InvalidDataException("Unexpected wallet message");
        if (m.Kind == "Charge")
        {
            var outcome = m.Payment == "decline" ? "PaymentDeclined" : "PaymentSucceeded";
            if (db.Execute("INSERT INTO charges VALUES(@OrderId,@Owner,@outcome) ON CONFLICT DO NOTHING",
                    new { m.OrderId, m.Owner, outcome }, tx) == 0) return;
        }
        var actual = db.QuerySingleOrDefault<string>("SELECT outcome FROM charges WHERE id=@OrderId AND owner=@Owner", m, tx);
        var signal = m.Kind == "Charge" && m.Payment == "ambiguous" ? "PaymentUnknown" : actual ?? "PaymentUnknown";
        Send(tx, "orders", m with { Id = Guid.NewGuid(), Kind = signal });
    }

    public Order Accept(Guid owner, Guid token, CheckoutRequest input)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        var id = Guid.NewGuid();
        var written = db.Execute("""
            INSERT INTO orders(id,owner,token,product,quantity,payment,state)
            VALUES(@id,@owner,@token,@Product,@Quantity,@Payment,'Reserving') ON CONFLICT(owner,token) DO NOTHING
            """, new { id, owner, token, input.Product, input.Quantity, input.Payment }, tx);
        var order = db.QuerySingle<Order>($"SELECT {OrderFields} FROM orders WHERE owner=@owner AND token=@token",
            new { owner, token }, tx);
        if (written == 1)
            Send(tx, "inventory", new(Guid.NewGuid(), id, "Reserve", owner, input.Product, input.Quantity, input.Payment));
        tx.Commit();
        return order;
    }

    public Order? Find(Guid owner, Guid id)
    {
        using var db = Open();
        return db.QuerySingleOrDefault<Order>($"SELECT {OrderFields} FROM orders WHERE id=@id AND owner=@owner",
            new { id, owner });
    }

    public IReadOnlyList<Product> Catalog()
    {
        using var db = Open();
        return db.Query<Product>("SELECT id,name,cents,stock FROM products ORDER BY id").AsList();
    }

    public void SaveProduct(string id, ProductEdit edit)
    {
        using var db = Open();
        db.Execute("""
            INSERT INTO products VALUES(@id,@Name,@Cents,@AddStock) ON CONFLICT(id) DO UPDATE
                SET name=excluded.name,cents=excluded.cents,stock=products.stock+excluded.stock
            """, new { id, edit.Name, edit.Cents, edit.AddStock });
    }

    public WalletSummary WalletSummary(Guid owner)
    {
        using var db = Open();
        var outcomes = db.Query<string>("SELECT outcome FROM charges WHERE owner=@owner", new { owner }).AsList();
        return new(outcomes.Count(x => x == "PaymentSucceeded"), outcomes.Count(x => x == "PaymentDeclined"));
    }

    public string? Notice(Guid owner, Guid id)
    {
        using var db = Open();
        return db.QuerySingleOrDefault<string>("SELECT state FROM notices WHERE id=@id AND owner=@owner", new { id, owner });
    }

    public Account? FindAccount(string name)
    {
        using var db = Open();
        return db.QuerySingleOrDefault<Account>("SELECT id,name,role,hash FROM accounts WHERE name=@name", new { name });
    }

    public void SeedAccount(Account account)
    {
        using var db = Open();
        db.Execute("INSERT INTO accounts VALUES(@Id,@Name,@Role,@Hash) ON CONFLICT DO NOTHING", account);
    }

    private const string OrderFields = "id,owner,product,quantity,payment,state,error";

    static void Advance(NpgsqlTransaction tx, Message m)
    {
        var db = tx.Connection!;
        var order = db.QuerySingleOrDefault<Order>($"SELECT {OrderFields} FROM orders WHERE id=@OrderId AND owner=@Owner FOR UPDATE", m, tx)
            ?? throw new InvalidDataException("Order missing");
        var current = Enum.Parse<State>(order.State);
        var next = CheckoutHandler.Advance(order.State, m.Kind);
        if (next.State == current) return;
        var state = next.State.ToString();
        db.Execute("""
            UPDATE orders SET state=@state,error=COALESCE(@Value,error),
                due=CASE WHEN @state IN ('Paying','Releasing') THEN now()+interval '5 seconds' END WHERE id=@OrderId
            """, new { state, m.Value, m.OrderId }, tx);
        Send(tx, next.Destination!, new(Guid.NewGuid(), order.Id, next.Command!, order.Owner,
            order.Product, order.Quantity, order.Payment, state));
    }

    public void Reconcile()
    {
        if (role != "orders") return;
        using var db = Open();
        using var tx = db.BeginTransaction();
        var orders = db.Query<Order>($"""
            SELECT {OrderFields} FROM orders WHERE state IN ('Paying','Releasing') AND due<=now()
            LIMIT 20 FOR UPDATE SKIP LOCKED
            """, transaction: tx);
        foreach (var order in orders)
        {
            db.Execute("UPDATE orders SET due=now()+interval '15 seconds' WHERE id=@Id", order, tx);
            if (order.State == "Releasing")
                Send(tx, "inventory", new(Guid.NewGuid(), order.Id, "Release", order.Owner));
            else
                Send(tx, "wallet", new(Guid.NewGuid(), order.Id, "Reconcile", order.Owner));
        }
        tx.Commit();
    }
}
