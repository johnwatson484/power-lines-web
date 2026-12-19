#:package RabbitMQ.Client@6.8.1
using System.Text;
using RabbitMQ.Client;

// Replay directly to one subscription, never the fanout exchange.
if (args.Length != 2 || args[0].EndsWith(".dead", StringComparison.Ordinal) ||
    !int.TryParse(args[1], out var limit) || limit <= 0)
    throw new ArgumentException("Expected the original subscription name and a positive message limit.");

var queue = args[0];
var dead = queue + ".dead";
var factory = new ConnectionFactory
{
    Uri = new Uri(Environment.GetEnvironmentVariable("RABBITMQ_URI") ?? throw new ArgumentException("Set RABBITMQ_URI.")),
    AutomaticRecoveryEnabled = false
};
using var connection = factory.CreateConnection("power-lines-dead-letter-replay");
using var channel = connection.CreateModel();
channel.QueueDeclarePassive(queue);
var available = channel.QueueDeclarePassive(dead).MessageCount;
channel.ConfirmSelect();
var returned = false;
channel.BasicReturn += (_, _) => Volatile.Write(ref returned, true);
for (var i = 0; i < Math.Min((long)available, limit); i++)
{
    var delivery = channel.BasicGet(dead, autoAck: false);
    if (delivery == null) break;
    var properties = delivery.BasicProperties;
    if (properties.Headers == null || !properties.Headers.TryGetValue("x-original-queue", out var source) ||
        source is not byte[] name || Encoding.UTF8.GetString(name) != queue)
        throw new InvalidOperationException("Unexpected original queue. Leaving this message unacknowledged.");
    channel.BasicPublish("", queue, mandatory: true, properties, delivery.Body);
    channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
    if (Volatile.Read(ref returned)) throw new InvalidOperationException("Replay unroutable. Retaining the dead letter.");
    channel.BasicAck(delivery.DeliveryTag, multiple: false);
    Console.WriteLine($"Replayed {i + 1} to {queue}");
}
