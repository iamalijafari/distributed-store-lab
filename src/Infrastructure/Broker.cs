using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using RabbitMQ.Client;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace StoreLab.Infrastructure;

public sealed class Broker(Store store, string uri, bool testRedelivery, ILogger<Broker> log) : BackgroundService
{
    Guid? interruptedMessage;
    static readonly string[] Roles = ["orders", "inventory", "wallet", "notifications"];

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        await Task.Yield();
        var delay = 500;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var factory = new ConnectionFactory { Uri = new Uri(uri), AutomaticRecoveryEnabled = false,
                    RequestedConnectionTimeout = TimeSpan.FromSeconds(3) };
                using var connection = factory.CreateConnection();
                using var channel = connection.CreateModel();
                foreach (var role in Roles)
                {
                    channel.QueueDeclare(role + ".dead", true, false, false);
                    channel.QueueDeclare(role, true, false, false, new Dictionary<string,object>
                    {
                        ["x-queue-type"] = "quorum", ["x-delivery-limit"] = 5,
                        ["x-dead-letter-exchange"] = "", ["x-dead-letter-routing-key"] = role + ".dead"
                    });
                }
                channel.ConfirmSelect();
                while (!token.IsCancellationRequested)
                {
                    if (!channel.IsOpen) throw new IOException("RabbitMQ channel closed");
                    store.Reconcile();
                    using (var db = store.Open())
                    {
                        foreach (var row in db.Query<Outgoing>("SELECT id,destination,body FROM outbox ORDER BY sequence LIMIT 20"))
                        {
                            var props = channel.CreateBasicProperties();
                            props.Persistent = true;
                            props.MessageId = row.Id.ToString();
                            var returned = 0;
                            EventHandler<RabbitMQ.Client.Events.BasicReturnEventArgs> onReturn =
                                (_, _) => Interlocked.Exchange(ref returned, 1);
                            channel.BasicReturn += onReturn;
                            try
                            {
                                channel.BasicPublish("", row.Destination, true, props, Encoding.UTF8.GetBytes(row.Body));
                                channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(4));
                                if (Volatile.Read(ref returned) != 0) throw new IOException("Unroutable outbox message");
                            }
                            finally { channel.BasicReturn -= onReturn; }
                            db.Execute("DELETE FROM outbox WHERE id=@Id", row);
                        }
                    }
                    var delivery = channel.BasicGet(store.Role, autoAck: false);
                    if (delivery is null) await Task.Delay(150, token);
                    else await Consume(channel, delivery, token);
                    delay = 500;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning("Worker reconnecting after {Error}; committed outbox rows remain", ex.GetType().Name);
                await Task.Delay(delay + Random.Shared.Next(200), token);
                delay = Math.Min(delay * 2, 10000);
            }
        }
    }

    async Task Consume(IModel channel, BasicGetResult delivery, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var message = JsonSerializer.Deserialize<Message>(delivery.Body.Span);
                if (message is null || message.Id == Guid.Empty || message.OrderId == Guid.Empty || message.Owner == Guid.Empty)
                    throw new InvalidDataException("Invalid event envelope");
                store.Consume(message);
                if (testRedelivery && store.Role == "inventory" && message.Kind == "Reserve")
                {
                    if (interruptedMessage is null)
                    {
                        interruptedMessage = message.Id;
                        log.LogInformation("Test fault after commit before ACK: {MessageId}", message.Id);
                        channel.Abort();
                        throw new IOException("Controlled test channel interruption");
                    }
                    if (message.Id == interruptedMessage && delivery.Redelivered)
                        log.LogInformation("Test redelivery observed after commit: {MessageId}", message.Id);
                }
                channel.BasicAck(delivery.DeliveryTag, false);
                return;
            }
            catch (NpgsqlException ex) when ((ex.IsTransient || ex is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable }) && attempt < 3)
            {
                await Task.Delay((125 << attempt) + Random.Shared.Next(100), token);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or NpgsqlException)
            {
                log.LogWarning("Dead-lettering {MessageId} ({Error})", delivery.BasicProperties.MessageId, ex.GetType().Name);
                channel.BasicReject(delivery.DeliveryTag, false);
                return;
            }
        }
    }
}
