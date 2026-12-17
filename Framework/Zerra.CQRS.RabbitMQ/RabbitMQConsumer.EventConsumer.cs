// Copyright © KaKush LLC
// Written By Steven Zawaski
// Licensed to you under the MIT license

using Zerra.Collections;
using System.Security.Claims;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Zerra.Compression;
using Zerra.Encryption;
using Zerra.Logging;
using System.Collections.Concurrent;
using Zerra.CQRS.Network;

namespace Zerra.CQRS.RabbitMQ
{
    public sealed partial class RabbitMQConsumer
    {
        private sealed class EventConsumer : IDisposable, IAsyncDisposable
        {
            public bool IsOpen { get; private set; }

            private readonly int maxConcurrent;
            private readonly string topic;
            private readonly ConcurrentDictionary<string, Type> eventTypes;
            private readonly INetworkSerializer serializer;
            private readonly IEncryptor? encryptor;
            private readonly ICompressor? compressor;
            private readonly ILogger? log;
            private readonly HandleRemoteEventDispatch handlerAsync;
            private readonly CancellationTokenSource canceller;
            private readonly string? queue;

            private IChannel? channel = null;
            private string? consumerTag = null;
            private readonly SemaphoreSlim throttle;
            private readonly ConcurrentHashSet<Task> handling = new();
            private static readonly Action<Task, object?> removeHandling = static (task, state) => _ = ((ConcurrentHashSet<Task>)state!).Remove(task);
            //a delivery that started before Close can still ack after it, disposing waits for these before it looks at what is being handled
            private int receiving;
            private readonly TaskCompletionSource<bool> receivingStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public EventConsumer(int maxConcurrent, string topic, ConcurrentDictionary<string, Type> eventTypes, INetworkSerializer serializer, IEncryptor? encryptor, ICompressor? compressor, ILogger? log, string? environment, string serviceName, EventConsumerMode eventConsumerMode, HandleRemoteEventDispatch handlerAsync)
            {
                if (maxConcurrent < 1) throw new ArgumentException("cannot be less than 1", nameof(maxConcurrent));

                this.maxConcurrent = maxConcurrent;

                bool truncated;
                if (!String.IsNullOrWhiteSpace(environment))
                    this.topic = StringExtensions.Join(RabbitMQCommon.TopicMaxLength, "_", environment, topic, out truncated);
                else
                    this.topic = topic.Truncate(RabbitMQCommon.TopicMaxLength, out truncated);
                if (truncated)
                    log?.Warn($"{nameof(RabbitMQConsumer)} truncated the event exchange to {RabbitMQCommon.TopicMaxLength} characters: {this.topic}. Another exchange truncating to the same name would be consumed as this one.");
                if (eventConsumerMode == EventConsumerMode.PerService)
                {
                    this.queue = StringExtensions.Join(RabbitMQCommon.TopicMaxLength, "_", this.topic, serviceName, out truncated);
                    if (truncated)
                        log?.Warn($"{nameof(RabbitMQConsumer)} truncated the {EventConsumerMode.PerService} queue to {RabbitMQCommon.TopicMaxLength} characters: {this.queue}. Another service truncating to the same queue would compete with this one for the events.");
                }
                else
                {
                    this.queue = null;
                }
                this.eventTypes = eventTypes;
                this.serializer = serializer;
                this.encryptor = encryptor;
                this.compressor = compressor;
                this.log = log;
                this.handlerAsync = handlerAsync;
                this.canceller = new CancellationTokenSource();
                this.throttle = new SemaphoreSlim(this.maxConcurrent, this.maxConcurrent);
            }

            public void Open(Func<Task<IConnection>> getConnection)
            {
                if (IsOpen)
                    return;
                IsOpen = true;
                _ = Task.Run(() => ListeningThread(getConnection));
            }

            private async Task ListeningThread(Func<Task<IConnection>> getConnection)
            {
            retry:

                try
                {
                    var connection = await getConnection();
                    if (canceller.IsCancellationRequested)
                        return;

                    if (this.channel is null)
                    {
                        this.channel = await connection.CreateChannelAsync();
                        await this.channel.BasicQosAsync(0, (ushort)maxConcurrent, false);
                    }
                    await this.channel.ExchangeDeclareAsync(this.topic, ExchangeType.Fanout);

                    //a PerService queue isn't auto-deleted so events sent while no replica is connected, such as during a reconnect, wait in the queue
                    var queue = this.queue is null
                        ? await this.channel.QueueDeclareAsync(String.Empty, false, true, true)
                        : await this.channel.QueueDeclareAsync(this.queue, true, false, false);
                    await this.channel.QueueBindAsync(queue.QueueName, this.topic, String.Empty);

                    var consumer = new AsyncEventingBasicConsumer(this.channel);

                    consumer.ReceivedAsync += async (sender, e) =>
                    {
                        _ = Interlocked.Increment(ref receiving);
                        try
                        {
                            //not acked, the broker sends it again once the channel closes
                            if (canceller.IsCancellationRequested)
                                return;

                            try
                            {
                                await throttle.WaitAsync(canceller.Token);
                            }
                            catch (OperationCanceledException)
                            {
                                return;
                            }

                            try
                            {
                                await consumer.Channel.BasicAckAsync(e.DeliveryTag, false);
                            }
                            catch (Exception ex)
                            {
                                log?.Error(topic, ex);
                                _ = throttle.Release();
                                return;
                            }

                            var body = e.Body.ToArray();
                            var handleTask = Task.Run(() => HandleMessage(body));
                            _ = handling.Add(handleTask);
                            _ = handleTask.ContinueWith(removeHandling, handling, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref receiving) == 0 && canceller.IsCancellationRequested)
                                _ = receivingStopped.TrySetResult(true);
                        }
                    };

                    //raised for a cancel from the broker, such as the queue being deleted, as well as for the one made by Close
                    consumer.UnregisteredAsync += (sender, e) =>
                    {
                        if (!canceller.IsCancellationRequested && consumer.Channel.IsOpen)
                            _ = Task.Run(() => ListeningThread(getConnection));
                        return Task.CompletedTask;
                    };

                    this.consumerTag = await this.channel.BasicConsumeAsync(queue.QueueName, false, consumer);
                }
                catch (Exception ex)
                {
                    if (!canceller.IsCancellationRequested)
                    {
                        log?.Error(topic, ex);

                        if (channel is not null)
                        {
                            //disposing closes the channel, ignoring one the broker already closed
                            await channel.DisposeAsync();
                            channel = null;
                        }
                        await Task.Delay(RabbitMQCommon.RetryDelay);
                        goto retry;
                    }
                }
            }

            private async Task HandleMessage(byte[] body)
            {
                var inHandlerContext = false;
                try
                {
                    if (encryptor is not null)
                        body = encryptor.Decrypt(body);
                    if (compressor is not null)
                        body = compressor.Decompress(body);

                    var message = serializer.Deserialize<RabbitMQMessage>(body);
                    if (message is null || message.MessageType is null || message.MessageData is null || message.Source is null)
                        throw new Exception("Invalid Message");

                    if (!eventTypes.TryGetValue(message.MessageType, out var eventType))
                        throw new Exception($"Unhandled Message Type {message.MessageType}");
                    var @event = serializer.Deserialize(message.MessageData, eventType) as IEvent;
                    if (@event is null)
                        throw new Exception("Invalid Message");

                    CqrsTrace.TraceParent = message.TraceParent;
                    if (message.Claims is not null)
                    {
                        var claimsIdentity = new ClaimsIdentity(message.Claims.Select(x => new Claim(x[0], x[1])), "CQRS");
                        Thread.CurrentPrincipal = new ClaimsPrincipal(claimsIdentity);
                    }

                    inHandlerContext = true;
                    await handlerAsync(@event, message.Source);
                    inHandlerContext = false;
                }
                catch (Exception ex)
                {
                    if (!inHandlerContext)
                        log?.Error(topic, ex);
                }
                finally
                {
                    _ = throttle.Release();
                }
            }

            public void Close()
            {
                if (canceller.IsCancellationRequested)
                    return;
                canceller.Cancel();
                var channel = this.channel;
                var consumerTag = this.consumerTag;
                if (channel is not null && consumerTag is not null)
                    _ = CancelConsumerAsync(channel, consumerTag);
            }

            private async Task CancelConsumerAsync(IChannel channel, string consumerTag)
            {
                try
                {
                    await channel.BasicCancelAsync(consumerTag);
                }
                catch (Exception ex)
                {
                    //Dispose closes the channel without waiting for the cancel
                    if (channel.IsOpen)
                        log?.Error(topic, ex);
                }
            }

            public void Dispose()
            {
                Close();

                if (Volatile.Read(ref receiving) != 0)
                    receivingStopped.Task.Wait();

                //waits for the messages already received, the ones that completed were already removed
                for (; ; )
                {
                    var pending = handling.Where(x => !x.IsCompleted).ToArray();
                    if (pending.Length == 0)
                        break;
                    try
                    {
                        Task.WaitAll(pending);
                    }
                    catch (AggregateException ex)
                    {
                        log?.Error(topic, ex.InnerException ?? ex);
                    }
                }

                canceller.Dispose();

                //the throttle is not disposed: handlers still running after Dispose release it, and a disposed SemaphoreSlim throws ObjectDisposedException on Release
                //this isn't a leak, SemaphoreSlim.Dispose only frees the wait handle that AvailableWaitHandle creates on first use, which nothing reads,
                //the rest is managed memory with no finalizer that the GC reclaims once nothing references it
                //if AvailableWaitHandle is ever used, dispose it once every handler that could release it has finished

                if (channel is not null)
                {
                    channel.Dispose();
                    channel = null;
                }

                GC.SuppressFinalize(this);
            }

            public async ValueTask DisposeAsync()
            {
                Close();

                if (Volatile.Read(ref receiving) != 0)
                    await receivingStopped.Task;

                //waits for the messages already received, the ones that completed were already removed
                for (; ; )
                {
                    var pending = handling.Where(x => !x.IsCompleted).ToArray();
                    if (pending.Length == 0)
                        break;
                    try
                    {
                        await Task.WhenAll(pending);
                    }
                    catch (Exception ex)
                    {
                        log?.Error(topic, ex);
                    }
                }

                canceller.Dispose();

                //the throttle is not disposed, see Dispose

                if (channel is not null)
                {
                    await channel.DisposeAsync();
                    channel = null;
                }

                GC.SuppressFinalize(this);
            }
        }
    }
}
