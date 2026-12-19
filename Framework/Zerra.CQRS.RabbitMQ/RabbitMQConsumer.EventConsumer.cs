// Copyright © KaKush LLC
// Written By Steven Zawaski
// Licensed to you under the MIT license

using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Zerra.Encryption;
using Zerra.Logging;

namespace Zerra.CQRS.RabbitMQ
{
    public sealed partial class RabbitMQConsumer
    {
        private sealed class EventConsumer : IDisposable
        {
            public bool IsOpen { get; private set; }

            private readonly int maxConcurrent;
            private readonly string topic;
            private readonly SymmetricConfig? symmetricConfig;
            private readonly HandleRemoteEventDispatch handlerAsync;
            private readonly CancellationTokenSource canceller;

            private IModel? channel = null;
            private readonly SemaphoreSlim throttle;
            //a delivery being handled when closing finishes before the channel closes, disposing waits for these
            private int receiving;
            private readonly TaskCompletionSource<bool> receivingStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public EventConsumer(int maxConcurrent, string topic, SymmetricConfig? symmetricConfig, string? environment, HandleRemoteEventDispatch handlerAsync)
            {
                if (maxConcurrent < 1) throw new ArgumentException("cannot be less than 1", nameof(maxConcurrent));

                this.maxConcurrent = maxConcurrent;

                if (!String.IsNullOrWhiteSpace(environment))
                    this.topic = StringExtensions.Join(RabbitMQCommon.TopicMaxLength, "_", environment, topic);
                else
                    this.topic = topic.Truncate(RabbitMQCommon.TopicMaxLength);
                this.symmetricConfig = symmetricConfig;
                this.handlerAsync = handlerAsync;
                this.canceller = new CancellationTokenSource();
                //one throttle for the life of the consumer, reconnecting keeps the permits held by events still being handled
                this.throttle = new SemaphoreSlim(this.maxConcurrent, this.maxConcurrent);
            }

            public void Open(IConnection connection)
            {
                if (IsOpen)
                    return;
                IsOpen = true;
                _ = Task.Run(() => ListeningThread(connection));
            }

            private async Task ListeningThread(IConnection connection)
            {
            retry:

                try
                {
                    if (this.channel is not null)
                        throw new Exception("Exchange already open");

                    this.channel = connection.CreateModel();
                    this.channel.BasicQos(0, (ushort)maxConcurrent, false);
                    this.channel.ExchangeDeclare(this.topic, ExchangeType.Fanout);

                    var queue = this.channel.QueueDeclare(String.Empty, false, true, true);
                    this.channel.QueueBind(queue.QueueName, this.topic, String.Empty);

                    var consumer = new AsyncEventingBasicConsumer(this.channel);

                    consumer.Received += async (sender, e) =>
                    {
                        _ = Interlocked.Increment(ref receiving);
                        try
                        {
                            //not acknowledged, the broker sends it again once the channel closes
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
                                //delivery tags belong to the channel that delivered, a reconnect may have replaced this.channel while waiting on the throttle
                                consumer.Model.BasicAck(e.DeliveryTag, false);
                            }
                            catch (Exception ex)
                            {
                                //the channel closed, the broker redelivers the unacknowledged message after reconnecting
                                _ = Log.ErrorAsync(topic, ex);
                                _ = throttle.Release();
                                return;
                            }

                            var inHandlerContext = false;
                            try
                            {
                                RabbitMQMessage? message;
                                if (symmetricConfig is not null)
                                    message = RabbitMQCommon.Deserialize<RabbitMQMessage>(SymmetricEncryptor.Decrypt(symmetricConfig, e.Body.Span));
                                else
                                    message = RabbitMQCommon.Deserialize<RabbitMQMessage>(e.Body.Span);

                                if (message is null || message.MessageType is null || message.MessageData is null || message.Source is null)
                                    throw new Exception("Invalid Message");

                                var @event = RabbitMQCommon.Deserialize(message.MessageData, message.MessageType) as IEvent;
                                if (@event is null)
                                    throw new Exception("Invalid Message");

                                if (message.Claims is not null)
                                {
                                    var claimsIdentity = new ClaimsIdentity(message.Claims.Select(x => new Claim(x[0], x[1])), "CQRS");
                                    Thread.CurrentPrincipal = new ClaimsPrincipal(claimsIdentity);
                                }

                                inHandlerContext = true;
                                await handlerAsync(@event, message.Source, false);
                                inHandlerContext = false;
                            }
                            catch (Exception ex)
                            {
                                if (!inHandlerContext)
                                    _ = Log.ErrorAsync(topic, ex);
                            }
                            finally
                            {
                                throttle.Release();
                            }
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref receiving) == 0 && canceller.IsCancellationRequested)
                                _ = receivingStopped.TrySetResult(true);
                        }
                    };

                    _ = this.channel.BasicConsume(queue.QueueName, false, consumer);
                }
                catch (Exception ex)
                {
                    if (!canceller.IsCancellationRequested)
                    {
                        _ = Log.ErrorAsync(topic, ex);

                        if (channel is not null)
                        {
                            channel.Close();
                            channel.Dispose();
                            channel = null;
                        }
                        await Task.Delay(RabbitMQCommon.RetryDelay);
                        goto retry;
                    }
                }
            }

            public void Close()
            {
                canceller.Cancel();
            }

            public void Dispose()
            {
                canceller.Cancel();

                //waits for the deliveries still being handled, the ones that arrive after closing aren't acknowledged
                if (Volatile.Read(ref receiving) != 0)
                    receivingStopped.Task.Wait();

                //the throttle is not disposed: handlers still running after Dispose release it, and a disposed SemaphoreSlim throws ObjectDisposedException on Release
                //this isn't a leak, SemaphoreSlim.Dispose only frees the wait handle that AvailableWaitHandle creates on first use, which nothing reads,
                //the rest is managed memory with no finalizer that the GC reclaims once nothing references it
                //if AvailableWaitHandle is ever used, dispose it once every handler that could release it has finished

                if (channel is not null)
                {
                    channel.Close();
                    channel.Dispose();
                    channel = null;
                }

                canceller.Dispose();

                GC.SuppressFinalize(this);
            }
        }
    }
}
