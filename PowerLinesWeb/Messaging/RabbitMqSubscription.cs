using System.Text;
using Newtonsoft.Json;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace PowerLinesWeb.Messaging;

public sealed class RabbitMqSubscription : IDisposable
{
    readonly IModel channel;
    readonly string queue;
    readonly string deadQueue;
    readonly int maxProcessingAttempts;
    volatile bool returned;
    readonly Func<string, CancellationToken, Task> process;
    readonly ILogger logger;
    readonly TimeSpan retryDelay;
    readonly CancellationToken stoppingToken;
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Stopped => stopped.Task;

    public RabbitMqSubscription(IConnection connection, string exchange, string queue,
        Func<string, CancellationToken, Task> process, ILogger logger, TimeSpan retryDelay, CancellationToken stoppingToken, int maxProcessingAttempts = 3)
    {
        this.queue = queue;
        deadQueue = queue + ".dead";
        this.maxProcessingAttempts = maxProcessingAttempts;
        this.process = process;
        this.logger = logger;
        this.retryDelay = retryDelay;
        this.stoppingToken = stoppingToken;
        channel = connection.CreateModel();
        try
        {
            channel.ModelShutdown += (_, _) => stopped.TrySetResult();
            channel.CallbackException += (_, args) => RequestReconnect(args.Exception);
            // Keep the existing durable fanout exchanges and subscription queues compatible.
            channel.ExchangeDeclare(exchange, ExchangeType.Fanout, durable: true, autoDelete: false);
            channel.QueueDeclare(queue, durable: true, exclusive: false, autoDelete: false);
            channel.QueueBind(queue, exchange, "");
            channel.QueueDeclare(deadQueue, durable: true, exclusive: false, autoDelete: false);
            // Prefetch one permits only one outstanding mandatory publish on this channel.
            channel.ConfirmSelect();
            channel.BasicReturn += (_, _) => returned = true;
            channel.BasicQos(prefetchSize: 0, prefetchCount: 1, global: false);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.Received += Receive;
            consumer.ConsumerCancelled += (_, _) =>
            {
                stopped.TrySetResult();
                return Task.CompletedTask;
            };
            channel.BasicConsume(queue, autoAck: false, consumer);
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    async Task Receive(object sender, BasicDeliverEventArgs delivery)
    {
        var message = Encoding.UTF8.GetString(delivery.Body.Span);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                stoppingToken.ThrowIfCancellationRequested();
                try
                {
                    await process(message, stoppingToken);
                    break;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    var reason = LogFailure(message, ex, attempt, delivery.Redelivered);
                    if (attempt >= maxProcessingAttempts)
                    {
                        // A failed handoff leaves the original unacknowledged until reconnect.
                        PublishDeadLetter(delivery, reason, attempt);
                        logger.LogWarning("Moved delivery {DeliveryTag} from {Queue} to {DeadQueue} after {Attempts} attempts",
                            delivery.DeliveryTag, queue, deadQueue, attempt);
                        break;
                    }
                    await Task.Delay(retryDelay, stoppingToken);
                }
            }
            if (!stoppingToken.IsCancellationRequested)
                channel.BasicAck(delivery.DeliveryTag, multiple: false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { RequestReconnect(ex); }
    }

    sealed record MatchContext(string Division, DateTime? Date, string HomeTeam, string AwayTeam, string SourceMatchId);

    string LogFailure(string message, Exception error, int attempt, bool redelivered)
    {
        MatchContext match = null;
        try { match = JsonConvert.DeserializeObject<MatchContext>(message); }
        catch (JsonException) { /* Malformed payloads must still reach the dead-letter queue. */ }

        var cause = error.GetBaseException();
        var pg = cause as PostgresException;
        // Parser and database exception messages may contain the payload or connection details.
        var reason = cause switch
        {
            PostgresException => $"PostgreSQL {pg.SqlState} {pg.ConstraintName}",
            JsonException => "Invalid JSON payload",
            InvalidOperationException or FormatException => cause.Message,
            _ => cause.GetType().Name
        };
        logger.LogError("Failed {Queue} attempt {Attempt}/{Limit}, redelivered={Redelivered}: {Division} {MatchDate} {HomeTeam} v {AwayTeam}, source {SourceMatchId}, SQLSTATE {SqlState}, constraint {Constraint}: {Reason}",
            queue, attempt, maxProcessingAttempts, redelivered, match?.Division, match?.Date, match?.HomeTeam, match?.AwayTeam,
            match?.SourceMatchId, pg?.SqlState, pg?.ConstraintName, reason);
        return reason;
    }

    void PublishDeadLetter(BasicDeliverEventArgs delivery, string reason, int attempts)
    {
        var original = delivery.BasicProperties;
        var properties = channel.CreateBasicProperties();
        properties.Persistent = true;
        properties.ContentType = original.ContentType;
        properties.ContentEncoding = original.ContentEncoding;
        properties.MessageId = original.MessageId;
        properties.CorrelationId = original.CorrelationId;
        properties.Type = original.Type;
        properties.AppId = original.AppId;
        properties.ReplyTo = original.ReplyTo;
        if (original.IsTimestampPresent()) properties.Timestamp = original.Timestamp;
        // Never inherit expiration or a publisher-specific user ID on the retained copy.
        properties.Headers = original.Headers == null ? new Dictionary<string, object>() : new Dictionary<string, object>(original.Headers);
        properties.Headers["x-original-queue"] = queue;
        properties.Headers["x-failure-reason"] = reason;
        properties.Headers["x-processing-attempts"] = attempts;
        properties.Headers["x-failed-at"] = DateTimeOffset.UtcNow.ToString("O");
        try
        {
            returned = false;
            channel.BasicPublish("", deadQueue, mandatory: true, properties, delivery.Body);
            channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
            // The broker returns an unroutable mandatory message BEFORE confirming it.
            if (returned) throw new InvalidOperationException($"Dead-letter queue {deadQueue} was unroutable.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to publish to {DeadQueue}. Retaining original delivery on {Queue}", deadQueue, queue);
            throw;
        }
    }

    void RequestReconnect(Exception error)
    {
        logger.LogError(error, "RabbitMQ subscription {Queue} failed; unacknowledged deliveries will be redelivered after reconnect", queue);
        stopped.TrySetResult();
    }

    public void Dispose()
    {
        // Closing the channel requeues deliveries whose handlers have not acknowledged them.
        try { channel.Abort(); }
        finally { channel.Dispose(); }
    }
}
