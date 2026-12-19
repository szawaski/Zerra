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
using Zerra.CQRS.Network;

namespace Zerra.CQRS.RabbitMQ
{
    public sealed partial class RabbitMQConsumer
    {
        private sealed class CommandConsumer : IDisposable
        {
            public bool IsOpen { get; private set; }

            private readonly int maxConcurrent;
            private readonly CommandCounter commandCounter;
            private readonly string topic;
            private readonly SymmetricConfig? symmetricConfig;
            private readonly HandleRemoteCommandDispatch handlerAsync;
            private readonly HandleRemoteCommandDispatch handlerAwaitAsync;
            private readonly HandleRemoteCommandWithResultDispatch handlerWithResultAwaitAsync;
            private readonly CancellationTokenSource canceller;
            private readonly object isOpenLock = new object();

            private IModel? channel = null;
            private readonly SemaphoreSlim throttle;
            //a delivery being handled when closing finishes before the channel closes, disposing waits for these
            private int receiving;
            private readonly TaskCompletionSource<bool> receivingStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private string? cancelledConsumerTag = null;
            private readonly object cancelLock = new();
            private volatile bool receiveLimitReached = false;

            public CommandConsumer(int maxConcurrent, CommandCounter commandCounter, string topic, SymmetricConfig? symmetricConfig, string? environment, HandleRemoteCommandDispatch handlerAsync, HandleRemoteCommandDispatch handlerAwaitAsync, HandleRemoteCommandWithResultDispatch handlerWithResultAwaitAsync)
            {
                if (maxConcurrent < 1) throw new ArgumentException("cannot be less than 1", nameof(maxConcurrent));

                this.maxConcurrent = commandCounter.ReceiveCountBeforeExit.HasValue ? Math.Min(commandCounter.ReceiveCountBeforeExit.Value, maxConcurrent) : maxConcurrent;
                this.commandCounter = commandCounter;

                if (!String.IsNullOrWhiteSpace(environment))
                    this.topic = StringExtensions.Join(RabbitMQCommon.TopicMaxLength, "_", environment, topic);
                else
                    this.topic = topic.Truncate(RabbitMQCommon.TopicMaxLength);
                this.symmetricConfig = symmetricConfig;
                this.handlerAsync = handlerAsync;
                this.handlerAwaitAsync = handlerAwaitAsync;
                this.handlerWithResultAwaitAsync = handlerWithResultAwaitAsync;
                this.canceller = new CancellationTokenSource();
                //one throttle for the life of the consumer, reconnecting keeps the permits held by commands still being handled
                this.throttle = new SemaphoreSlim(this.maxConcurrent, this.maxConcurrent);
            }

            public void Open(IConnection connection)
            {
                lock (isOpenLock)
                {
                    if (IsOpen)
                        return;
                    IsOpen = true;
                }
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
                    this.channel.ExchangeDeclare(this.topic, ExchangeType.Direct);

                    //named for the topic so every replica consumes the same queue and each command is handled once.
                    //durable because a broker refuses a transient queue that isn't exclusive, it only makes the queue survive a restart and
                    //the messages are still transient; auto delete still takes the queue with the last replica to disconnect
                    var queue = this.channel.QueueDeclare(this.topic, true, false, true);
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

                            if (receiveLimitReached)
                            {
                                //waits for a cancel in progress so the command put back can't be sent here again
                                StopReceiving(consumer, e.ConsumerTag);
                                Requeue(consumer, e.DeliveryTag);
                                return;
                            }

                            try
                            {
                                await throttle.WaitAsync(canceller.Token);
                            }
                            catch (OperationCanceledException)
                            {
                                return;
                            }

                            if (!commandCounter.BeginReceive())
                            {
                                _ = throttle.Release();
                                StopReceiving(consumer, e.ConsumerTag);
                                Requeue(consumer, e.DeliveryTag);
                                return; //don't receive anymore, externally will be shutdown
                            }

                            //cancelled before the ack, otherwise the broker keeps sending commands here that would have to be put back
                            if (commandCounter.ReceiveLimitReached)
                                StopReceiving(consumer, e.ConsumerTag);

                            try
                            {
                                //delivery tags belong to the channel that delivered, a reconnect may have replaced this.channel while waiting on the throttle
                                consumer.Model.BasicAck(e.DeliveryTag, false);
                            }
                            catch (Exception ex)
                            {
                                //the channel closed, the broker redelivers the unacknowledged message after reconnecting
                                _ = Log.ErrorAsync(topic, ex);
                                commandCounter.CancelReceive(throttle);
                                //the consumer was cancelled for this command, which can be received again
                                if (receiveLimitReached)
                                {
                                    receiveLimitReached = false;
                                    _ = Task.Run(() => ListeningThread(connection));
                                }
                                return;
                            }

                            object? result = null;
                            Exception? error = null;
                            var awaitResponse = !String.IsNullOrWhiteSpace(e.BasicProperties.ReplyTo);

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

                                var command = RabbitMQCommon.Deserialize(message.MessageData, message.MessageType) as ICommand;
                                if (command is null)
                                    throw new Exception("Invalid Message");

                                if (message.Claims is not null)
                                {
                                    var claimsIdentity = new ClaimsIdentity(message.Claims.Select(x => new Claim(x[0], x[1])), "CQRS");
                                    Thread.CurrentPrincipal = new ClaimsPrincipal(claimsIdentity);
                                }

                                inHandlerContext = true;
                                if (message.HasResult)
                                    result = await handlerWithResultAwaitAsync(command, message.Source, false, CancellationToken.None); //closing lets it finish instead of cancelling it
                                else if (awaitResponse)
                                    await handlerAwaitAsync(command, message.Source, false, CancellationToken.None); //closing lets it finish instead of cancelling it
                                else
                                    await handlerAsync(command, message.Source, false, default);
                                inHandlerContext = false;
                            }
                            catch (Exception ex)
                            {
                                if (!inHandlerContext)
                                    _ = Log.ErrorAsync(topic, ex);

                                error = ex;
                            }
                            finally
                            {
                                if (!awaitResponse)
                                    commandCounter.CompleteReceive(throttle);
                            }

                            if (!awaitResponse)
                                return;

                            try
                            {
                                var replyProperties = this.channel.CreateBasicProperties();
                                replyProperties.CorrelationId = e.BasicProperties.CorrelationId;

                                var acknowledgement = new Acknowledgement(result, error);

                                var acknowledgmentBody = RabbitMQCommon.Serialize(acknowledgement);
                                if (symmetricConfig is not null)
                                    acknowledgmentBody = SymmetricEncryptor.Encrypt(symmetricConfig, acknowledgmentBody);

                                this.channel.BasicPublish(String.Empty, e.BasicProperties.ReplyTo, replyProperties, acknowledgmentBody);
                            }
                            catch (Exception ex)
                            {
                                _ = Log.ErrorAsync(topic, ex);
                            }
                            finally
                            {
                                commandCounter.CompleteReceive(throttle);
                            }
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref receiving) == 0 && canceller.IsCancellationRequested)
                                _ = receivingStopped.TrySetResult(true);
                        }
                    };

                    consumer.ConsumerCancelled += (sender, e) =>
                    {
                        //disposing closes the channel which also cancels the consumer, that shouldn't start listening again, nor should cancelling at the limit
                        if (!canceller.IsCancellationRequested && !e.ConsumerTags.Contains(Volatile.Read(ref cancelledConsumerTag)))
                            _ = Task.Run(() => ListeningThread(connection));
                        return Task.CompletedTask;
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

            private void StopReceiving(AsyncEventingBasicConsumer consumer, string consumerTag)
            {
                receiveLimitReached = true;
                //only cancelled once, a second caller waits for the broker to confirm it
                lock (cancelLock)
                {
                    if (cancelledConsumerTag == consumerTag)
                        return;
                    try
                    {
                        consumer.Model.BasicCancel(consumerTag);
                    }
                    catch (Exception ex)
                    {
                        _ = Log.ErrorAsync(topic, ex);
                    }
                    Volatile.Write(ref cancelledConsumerTag, consumerTag);
                }
            }

            private void Requeue(AsyncEventingBasicConsumer consumer, ulong deliveryTag)
            {
                try
                {
                    consumer.Model.BasicNack(deliveryTag, false, true);
                }
                catch (Exception ex)
                {
                    _ = Log.ErrorAsync(topic, ex);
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
