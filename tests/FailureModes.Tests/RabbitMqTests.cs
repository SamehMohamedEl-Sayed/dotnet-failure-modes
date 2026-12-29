using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace FailureModes.Tests;

/// <summary>docs/distributed-failures.md#6-rabbitmq-publishing-and-poison-messages</summary>
public sealed class RabbitMqTests(RabbitMqFixture rabbit) : IClassFixture<RabbitMqFixture>
{
    private static readonly CreateChannelOptions Confirms = new(
        publisherConfirmationsEnabled: true,
        publisherConfirmationTrackingEnabled: true);

    [Fact]
    public async Task Broken_publisher_confirms_alone_accept_a_message_that_goes_nowhere()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(Confirms);
        var exchange = $"orders-{Guid.NewGuid():N}";
        await channel.ExchangeDeclareAsync(exchange, ExchangeType.Direct);

        // No queue is bound. The broker drops the message and confirms it, so this does not throw.
        await channel.BasicPublishAsync(exchange, "created", mandatory: false, body: "order"u8.ToArray());
    }

    [Fact]
    public async Task Fixed_by_mandatory_plus_confirms_which_surfaces_the_unroutable_message()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(Confirms);
        var exchange = $"orders-{Guid.NewGuid():N}";
        await channel.ExchangeDeclareAsync(exchange, ExchangeType.Direct);

        var error = await Assert.ThrowsAnyAsync<PublishException>(async () =>
            await channel.BasicPublishAsync(exchange, "created", mandatory: true, body: "order"u8.ToArray()));

        Assert.True(error.IsReturn);
    }

    [Fact]
    public async Task Broken_requeueing_a_poison_message_on_a_classic_queue_never_ends()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(Confirms);
        var queue = $"classic-{Guid.NewGuid():N}";
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "classic" });
        await channel.BasicPublishAsync("", queue, mandatory: true, body: "poison"u8.ToArray());

        Assert.Equal(200, await RejectUntilGoneAsync(channel, queue, limit: 200));
    }

    [Fact]
    public async Task Fixed_by_a_quorum_queue_delivery_limit_that_dead_letters_the_message()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(Confirms);
        var queue = $"quorum-{Guid.NewGuid():N}";
        var deadLetters = $"{queue}-dead";
        await channel.QueueDeclareAsync(deadLetters, durable: true, exclusive: false, autoDelete: false);
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-delivery-limit"] = 3,
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = deadLetters,
            });
        await channel.BasicPublishAsync("", queue, mandatory: true, body: "poison"u8.ToArray());

        Assert.Equal(4, await RejectUntilGoneAsync(channel, queue, limit: 200)); // One delivery plus three redeliveries.
        Assert.NotNull(await GetAsync(channel, deadLetters));
    }

    private static async Task<int> RejectUntilGoneAsync(IChannel channel, string queue, int limit)
    {
        var deliveries = 0;
        while (deliveries < limit && await GetAsync(channel, queue) is { } message)
        {
            deliveries++;
            await channel.BasicNackAsync(message.DeliveryTag, multiple: false, requeue: true);
        }

        return deliveries;
    }

    private static async Task<BasicGetResult?> GetAsync(IChannel channel, string queue)
    {
        // Requeueing and dead-lettering are asynchronous, so an empty answer only counts after a short wait.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (await channel.BasicGetAsync(queue, autoAck: false) is { } message)
            {
                return message;
            }

            await Task.Delay(25);
        }

        return null;
    }

    private Task<IConnection> ConnectAsync() => new ConnectionFactory { Uri = rabbit.Uri }.CreateConnectionAsync();
}
