// Copyright © KaKush LLC
// Written By Steven Zawaski
// Licensed to you under the MIT license

using Azure.Messaging.ServiceBus;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Zerra.Encryption;
using Zerra.Logging;

namespace Zerra.CQRS.AzureServiceBus
{
    public sealed partial class AzureServiceBusConsumer : ICommandConsumer, IEventConsumer, IDisposable, IAsyncDisposable
    {
        private readonly AzureServiceBusCommonNamespace commonNamespace;
        private readonly SymmetricConfig? symmetricConfig;
        private readonly string? environment;

        private readonly Dictionary<string, CommandConsumer> commandExchanges;
        private readonly Dictionary<string, EventConsumer> eventExchanges;
        private readonly HashSet<Type> commandTypes;
        private readonly HashSet<Type> eventTypes;
        private readonly ServiceBusClient client;

        private bool isOpen;
        private HandleRemoteCommandDispatch? commandHandlerAsync = null;
        private HandleRemoteCommandDispatch? commandHandlerAwaitAsync = null;
        private HandleRemoteCommandWithResultDispatch? commandHandlerWithResultAwaitAsync;
        private HandleRemoteEventDispatch? eventHandlerAsync = null;

        private CommandCounter? commandCounter = null;

        private static readonly ServiceBusReceiverOptions receiverOptions = new()
        {
            ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete,
        };

        public AzureServiceBusConsumer(string host, SymmetricConfig? symmetricConfig, string? environment)
        {
            if (String.IsNullOrWhiteSpace(host)) throw new ArgumentNullException(nameof(host));

            this.commonNamespace = AzureServiceBusCommon.GetNamespace(host);
            this.symmetricConfig = symmetricConfig;
            this.environment = environment;
            this.commandExchanges = new();
            this.eventExchanges = new();
            this.commandTypes = new();
            this.eventTypes = new();

            this.client = new ServiceBusClient(host);
        }

        string ICommandConsumer.MessageHost => "[Host has Secrets]";
        string IEventConsumer.MessageHost => "[Host has Secrets]";

        void ICommandConsumer.Setup(CommandCounter commandCounter, HandleRemoteCommandDispatch handlerAsync, HandleRemoteCommandDispatch handlerAwaitAsync, HandleRemoteCommandWithResultDispatch handlerWithResultAwaitAsync)
        {
            if (commandHandlerAsync is not null)
                throw new InvalidOperationException("Command consumer already setup");
            this.commandCounter = commandCounter;
            this.commandHandlerAsync = handlerAsync;
            this.commandHandlerAwaitAsync = handlerAwaitAsync;
            this.commandHandlerWithResultAwaitAsync = handlerWithResultAwaitAsync;
        }
        void IEventConsumer.Setup(HandleRemoteEventDispatch handlerAsync)
        {
            if (eventHandlerAsync is not null)
                throw new InvalidOperationException("Event consumer already setup");
            this.eventHandlerAsync = handlerAsync;
        }

        void ICommandConsumer.Open()
        {
            Open();
            _ = Log.InfoAsync($"{nameof(AzureServiceBusConsumer)} Command Consumer Listening");
        }
        void IEventConsumer.Open()
        {
            Open();
            _ = Log.InfoAsync($"{nameof(AzureServiceBusConsumer)} Event Consumer Listening");
        }
        private void Open()
        {
            isOpen = true;

            lock (commandExchanges)
            {
                lock (eventExchanges)
                {
                    OpenExchanges();
                }
            }
        }

        private void OpenExchanges()
        {
            if (!isOpen)
                return;

            foreach (var exchange in commandExchanges.Values.Where(x => !x.IsOpen))
                exchange.Open(this.commonNamespace, this.client);

            foreach (var exchange in eventExchanges.Values.Where(x => !x.IsOpen))
                exchange.Open(this.commonNamespace, this.client);
        }

        void ICommandConsumer.Close()
        {
            Close();
            _ = Log.InfoAsync($"{nameof(AzureServiceBusConsumer)} Command Consumer Closed");
        }
        void IEventConsumer.Close()
        {
            Close();
            _ = Log.InfoAsync($"{nameof(AzureServiceBusConsumer)} Event Consumer Closed");
        }
        private void Close()
        {
            if (isOpen)
            {
                //stops the listeners, the messages already received keep going until they finish
                foreach (var exchange in commandExchanges.Values.Where(x => x.IsOpen))
                    exchange.Close();
                foreach (var exchange in eventExchanges.Values.Where(x => x.IsOpen))
                    exchange.Close();
                isOpen = false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            this.Close();
            //each exchange waits for the messages it is still handling
            foreach (var exchange in commandExchanges.Values)
                exchange.Dispose();
            foreach (var exchange in eventExchanges.Values)
                exchange.Dispose();
            this.commandExchanges.Clear();
            this.eventExchanges.Clear();
            await client.DisposeAsync();
        }

        public void Dispose()
        {
            this.Close();
            //each exchange waits for the messages it is still handling
            foreach (var exchange in commandExchanges.Values)
                exchange.Dispose();
            foreach (var exchange in eventExchanges.Values)
                exchange.Dispose();
            this.commandExchanges.Clear();
            this.eventExchanges.Clear();
            _ = client.DisposeAsync().AsTask();
        }

        void ICommandConsumer.RegisterCommandType(int maxConcurrent, string topic, Type type)
        {
            if (commandCounter is null || commandHandlerAsync is null || commandHandlerAwaitAsync is null || commandHandlerWithResultAwaitAsync is null)
                throw new Exception($"{nameof(AzureServiceBusConsumer)} is not setup");

            lock (commandExchanges)
            {
                if (!commandTypes.Add(type))
                    return;
                if (commandExchanges.ContainsKey(topic))
                    return;
                commandExchanges.Add(topic, new CommandConsumer(maxConcurrent, commandCounter, topic, symmetricConfig, environment, commandHandlerAsync, commandHandlerAwaitAsync, commandHandlerWithResultAwaitAsync));
                OpenExchanges();
            }
        }

        void IEventConsumer.RegisterEventType(int maxConcurrent, string topic, Type type)
        {
            if (eventHandlerAsync is null)
                throw new Exception($"{nameof(AzureServiceBusConsumer)} is not setup");

            lock (eventExchanges)
            {
                if (!eventTypes.Add(type))
                    return;
                if (eventExchanges.ContainsKey(topic))
                    return;           
                eventExchanges.Add(topic, new EventConsumer(maxConcurrent, topic, symmetricConfig, environment, eventHandlerAsync));
                OpenExchanges();
            }
        }
    }
}
