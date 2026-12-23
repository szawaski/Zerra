// Copyright © KaKush LLC
// Written By Steven Zawaski
// Licensed to you under the MIT license

using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Zerra.CQRS;
using Zerra.CQRS.Network;
using Zerra.Reflection;

namespace Zerra.Test
{
    [ServiceExposed]
    public interface IQueryTaskProvider
    {
        Task RunAsync(int value);
        Task<int> DoubleAsync(int value);
        void Run(int value);
    }

    public class QueryTaskProvider : IQueryTaskProvider
    {
        public static int Received;
        public Task RunAsync(int value) { Received = value; return Task.CompletedTask; }
        public Task<int> DoubleAsync(int value) => Task.FromResult(value * 2);
        public void Run(int value) => Received = value;
    }

    public class QueryTaskTests
    {
        private const string tcpUrl = "localhost:59871";
        private const string httpUrl = "localhost:59872";

        static QueryTaskTests()
        {
            Config.LoadConfiguration();
            Discovery.DiscoverType(typeof(IQueryTaskProvider));
            Discovery.DiscoverType(typeof(QueryTaskProvider));
            Bus.AddQueryServer<IQueryTaskProvider>(new TcpRawCqrsServer(null, tcpUrl, null));
            Bus.AddQueryServer<IQueryTaskProvider>(new HttpCqrsServer(null, httpUrl, null, null, null));
        }

        [Fact]
        public async Task Local()
        {
            await Bus.Call<IQueryTaskProvider>().RunAsync(1);
            Assert.Equal(1, QueryTaskProvider.Received);

            Bus.Call<IQueryTaskProvider>().Run(2);
            Assert.Equal(2, QueryTaskProvider.Received);
        }

        [Theory]
        [InlineData(ContentType.Bytes)]
        [InlineData(ContentType.Json)]
        [InlineData(ContentType.JsonNameless)]
        public Task Tcp(ContentType contentType) => CallRemote(new TcpRawCqrsClient(contentType, tcpUrl, null));

        [Theory]
        [InlineData(ContentType.Bytes)]
        [InlineData(ContentType.Json)]
        [InlineData(ContentType.JsonNameless)]
        public Task Http(ContentType contentType) => CallRemote(new HttpCqrsClient(contentType, httpUrl, null, null));

        private static async Task CallRemote(IQueryClient client)
        {
            client.RegisterInterfaceType(1, typeof(IQueryTaskProvider));

            Assert.Equal(8, await client.Call<Task<int>>(typeof(IQueryTaskProvider), nameof(IQueryTaskProvider.DoubleAsync), [4], "test", CancellationToken.None)!);

            await client.Call<Task>(typeof(IQueryTaskProvider), nameof(IQueryTaskProvider.RunAsync), [5], "test", CancellationToken.None)!;
            Assert.Equal(5, QueryTaskProvider.Received);

            _ = client.Call<object>(typeof(IQueryTaskProvider), nameof(IQueryTaskProvider.Run), [6], "test", CancellationToken.None);
            Assert.Equal(6, QueryTaskProvider.Received);
        }
    }
}
