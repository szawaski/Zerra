// Copyright © KaKush LLC
// Written By Steven Zawaski
// Licensed to you under the MIT license

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Xunit;
using Zerra.CQRS;
using Zerra.CQRS.Network;
using Zerra.Encryption;
using Zerra.Serialization;
using Zerra.Web;

namespace Zerra.Test.Web
{
    public class KestrelCqrsClientTests
    {
        private const int timeout = 10000;
        private const string source = "test-source";

        private static readonly INetworkSerializer serializer = new NetworkByteSerializer();
        private static readonly IEncryptor encryptor = new ZerraEncryptor("test", SymmetricAlgorithmType.AES_GCM);

        [Theory(Timeout = timeout)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CallTaskGeneric_CanBeCalledRepeatedly(bool encrypt)
        {
            var enc = encrypt ? encryptor : null;
            using var server = new FakeServer(enc, _ => FakeResponse.Model(42));
            using var client = CreateClient(server, enc);

            //the client is shared by every request so one call must not leave it unusable
            for (var i = 0; i < 3; i++)
                Assert.Equal(42, await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, TestContext.Current.CancellationToken));

            Assert.Equal(3, server.Requests.Count);
            var request = server.Requests.First();
            Assert.Equal(typeof(ITestQueryHandler).Name, request.Data.ProviderType);
            Assert.Equal(nameof(ITestQueryHandler.GetThings), request.Data.ProviderMethod);
            Assert.Equal(21, serializer.Deserialize<int>(request.Data.ProviderArguments![0]));
            Assert.Equal(source, request.Data.Source);
            Assert.Equal("localhost", request.OriginHeader); //the service host like HttpCqrsClient, so a server with allowed origins accepts it
        }

        [Fact(Timeout = timeout)]
        public async Task Call_CanBeCalledRepeatedly()
        {
            using var server = new FakeServer(null, _ => FakeResponse.Model(42));
            using var client = CreateClient(server, null);

            for (var i = 0; i < 3; i++)
                Assert.Equal(42, await Task.Run(() => ((IQueryClient)client).Call<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null), TestContext.Current.CancellationToken));
        }

        [Theory(Timeout = timeout)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CallTaskGeneric_StreamResult_IsReadable(bool encrypt)
        {
            var enc = encrypt ? encryptor : null;
            using var server = new FakeServer(enc, _ => new FakeResponse(200, [1, 2, 3, 4, 5]));
            using var client = CreateClient(server, enc);

            //the response stays open for the stream after the call returns
            await using var stream = await ((IQueryClient)client).CallTaskGeneric<Stream>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetStream), [], [], source, null, null, TestContext.Current.CancellationToken);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, TestContext.Current.CancellationToken);

            Assert.Equal([1, 2, 3, 4, 5], ms.ToArray());
        }

        [Fact(Timeout = timeout)]
        public async Task Call_StreamResult_IsReadable()
        {
            using var server = new FakeServer(null, _ => new FakeResponse(200, [1, 2, 3, 4, 5]));
            using var client = CreateClient(server, null);

            using var stream = await Task.Run(() => ((IQueryClient)client).Call<Stream>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetStream), [], [], source, null, null), TestContext.Current.CancellationToken);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);

            Assert.Equal([1, 2, 3, 4, 5], ms.ToArray());
        }

        [Theory(Timeout = timeout)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CallTaskGeneric_ErrorResponse_ThrowsCqrsServiceException(bool encrypt)
        {
            var enc = encrypt ? encryptor : null;
            using var server = new FakeServer(enc, _ => FakeResponse.Error("query failed"));
            using var client = CreateClient(server, enc);

            var exception = await Assert.ThrowsAsync<CqrsServiceException>(() =>
                ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, TestContext.Current.CancellationToken));

            Assert.Equal("query failed", exception.Message);
            Assert.Equal(nameof(InvalidOperationException), exception.ErrorType);

            //a failed call doesn't leave the client unusable either
            server.Respond = _ => FakeResponse.Model(42);
            Assert.Equal(42, await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, TestContext.Current.CancellationToken));
        }

        //an error without a body, such as the middleware's 401 or 400, can only report its status
        [Theory(Timeout = timeout)]
        [InlineData(401, "401 Unauthorized", false)]
        [InlineData(401, "401 Unauthorized", true)]
        [InlineData(400, "400 Bad Request", false)]
        public async Task CallTaskGeneric_EmptyErrorResponse_ThrowsWithStatus(int statusCode, string status, bool encrypt)
        {
            var enc = encrypt ? encryptor : null;
            using var server = new FakeServer(enc, _ => new FakeResponse(statusCode, []));
            using var client = CreateClient(server, enc);

            var exception = await Assert.ThrowsAsync<CqrsNetworkException>(() =>
                ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, TestContext.Current.CancellationToken));

            Assert.Contains(status, exception.Message);
            Assert.EndsWith($"for {nameof(ITestQueryHandler)}.{nameof(ITestQueryHandler.GetThings)}", exception.Message);
        }

        [Fact(Timeout = timeout)]
        public async Task Call_EmptyErrorResponse_ThrowsWithStatus()
        {
            using var server = new FakeServer(null, _ => new FakeResponse(401, []));
            using var client = CreateClient(server, null);

            var exception = await Assert.ThrowsAsync<CqrsNetworkException>(() => Task.Run(() =>
                ((IQueryClient)client).Call<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null), TestContext.Current.CancellationToken));

            Assert.Contains("401 Unauthorized", exception.Message);
            Assert.EndsWith($"for {nameof(ITestQueryHandler)}.{nameof(ITestQueryHandler.GetThings)}", exception.Message);
        }

        //messages have no method so the error names just the type, the short name rather than the assembly qualified one sent as the message type
        [Fact(Timeout = timeout)]
        public async Task DispatchAwaitAsync_EmptyErrorResponse_ThrowsWithStatusAndTypeName()
        {
            using var server = new FakeServer(null, _ => new FakeResponse(401, []));
            using var client = CreateClient(server, null);

            var exception = await Assert.ThrowsAsync<CqrsNetworkException>(() =>
                ((ICommandProducer)client).DispatchAwaitAsync(new TestCommand { Value = 5 }, source, TestContext.Current.CancellationToken));

            Assert.Contains("401 Unauthorized", exception.Message);
            Assert.EndsWith($"for {nameof(TestCommand)}", exception.Message);
        }

        [Fact(Timeout = timeout)]
        public async Task DispatchAsync_Event_EmptyErrorResponse_ThrowsWithStatusAndTypeName()
        {
            using var server = new FakeServer(null, _ => new FakeResponse(401, []));
            using var client = CreateClient(server, null);

            var exception = await Assert.ThrowsAsync<CqrsNetworkException>(() =>
                ((IEventProducer)client).DispatchAsync(new TestEvent { Value = 7 }, source, TestContext.Current.CancellationToken));

            Assert.Contains("401 Unauthorized", exception.Message);
            Assert.EndsWith($"for {nameof(TestEvent)}", exception.Message);
        }

        [Theory(Timeout = timeout)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DispatchAwaitAsync_CommandWithResult_RequestsResult(bool encrypt)
        {
            var enc = encrypt ? encryptor : null;
            using var server = new FakeServer(enc, _ => FakeResponse.Model(42));
            using var client = CreateClient(server, enc);

            var result = await ((ICommandProducer)client).DispatchAwaitAsync(new TestCommandWithResult { Value = 21 }, source, TestContext.Current.CancellationToken);

            Assert.Equal(42, result);
            var request = Assert.Single(server.Requests);
            Assert.Equal(typeof(TestCommandWithResult).Name, request.Data.MessageType);
            Assert.True(request.Data.MessageAwait);
            Assert.True(request.Data.MessageResult); //the server only responds with the result when asked for it
            Assert.Equal(21, ((TestCommandWithResult)serializer.Deserialize(request.Data.MessageData!, typeof(TestCommandWithResult))!).Value);
        }

        [Theory(Timeout = timeout)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Dispatch_Command_SendsMessageAwait(bool messageAwait)
        {
            using var server = new FakeServer(null, _ => new FakeResponse(200, []));
            using var client = CreateClient(server, null);

            if (messageAwait)
                await ((ICommandProducer)client).DispatchAwaitAsync(new TestCommand { Value = 5 }, source, TestContext.Current.CancellationToken);
            else
                await ((ICommandProducer)client).DispatchAsync(new TestCommand { Value = 5 }, source, TestContext.Current.CancellationToken);

            var request = Assert.Single(server.Requests);
            Assert.Equal(typeof(TestCommand).Name, request.Data.MessageType);
            Assert.Equal(messageAwait, request.Data.MessageAwait);
            Assert.False(request.Data.MessageResult);
        }

        [Fact(Timeout = timeout)]
        public async Task DispatchAsync_Event_SendsMessage()
        {
            using var server = new FakeServer(null, _ => new FakeResponse(200, []));
            using var client = CreateClient(server, null);

            await ((IEventProducer)client).DispatchAsync(new TestEvent { Value = 7 }, source, TestContext.Current.CancellationToken);

            var request = Assert.Single(server.Requests);
            Assert.Equal(typeof(TestEvent).Name, request.Data.MessageType);
            Assert.Equal(7, ((TestEvent)serializer.Deserialize(request.Data.MessageData!, typeof(TestEvent))!).Value);
        }

        private sealed class SyncAsyncAuthorizer : ICqrsAuthorizer
        {
            public void Authorize(Dictionary<string, List<string?>> headers) { }
            public ValueTask<Dictionary<string, List<string?>>> GetAuthorizationHeadersAsync(CancellationToken cancellationToken = default)
                => ValueTask.FromResult(new Dictionary<string, List<string?>>() { ["Authorization"] = ["Bearer async"] });
            public Dictionary<string, List<string?>> GetAuthorizationHeaders(CancellationToken cancellationToken = default)
                => new() { ["Authorization"] = ["Bearer sync"] };
        }

        [Theory(Timeout = timeout)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task JsonSerializerRouteAndAuthorizer_SentWithEachRequest(bool nameless)
        {
            var json = new NetworkJsonSerializer(new Zerra.Serialization.Json.JsonSerializerOptions() { Nameless = nameless });
            using var listener = Zerra.Test.CQRS.TestNetwork.StartHttpListener("", out var baseUrl);
            var requests = new ConcurrentQueue<(string Path, string? ContentType, string? Authorization)>();
            var serving = Task.Run(async () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    var context = await listener.GetContextAsync();
                    requests.Enqueue((context.Request.Url!.AbsolutePath, context.Request.ContentType, context.Request.Headers["Authorization"]));
                    var body = json.SerializeBytes(42);
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            }, TestContext.Current.CancellationToken);
            using var client = new KestrelCqrsClient(baseUrl, json, null, null, null, new SyncAsyncAuthorizer(), "cqrs");
            ((IQueryClient)client).RegisterInterfaceType(typeof(ITestQueryHandler));

            Assert.Equal(42, await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, TestContext.Current.CancellationToken));
            Assert.Equal(42, await Task.Run(() => ((IQueryClient)client).Call<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null), TestContext.Current.CancellationToken));
            await serving;

            var contentType = nameless ? HttpCommon.ContentTypeJsonNameless : HttpCommon.ContentTypeJson;
            Assert.Equal([("/cqrs", contentType, "Bearer async"), ("/cqrs", contentType, "Bearer sync")], requests.ToArray());
        }

        [Theory(Timeout = timeout)]
        [InlineData("cqrs")]
        [InlineData("/cqrs")]
        public async Task Route_JoinedToTheEndpointWithOneSlash(string route)
        {
            using var listener = Zerra.Test.CQRS.TestNetwork.StartHttpListener("", out var baseUrl);
            string? path = null;
            var serving = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                path = context.Request.RawUrl;
                var body = serializer.SerializeBytes(42);
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }, TestContext.Current.CancellationToken);
            using var client = new KestrelCqrsClient(baseUrl, serializer, null, null, null, null, route);
            ((IQueryClient)client).RegisterInterfaceType(typeof(ITestQueryHandler));

            Assert.Equal(42, await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, TestContext.Current.CancellationToken));
            await serving;

            Assert.Equal("/cqrs", path);
        }

        [Theory(Timeout = timeout)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OverrideServiceUrl_CallsThatServer(bool encrypt)
        {
            var enc = encrypt ? encryptor : null;
            using var configured = new FakeServer(enc, _ => FakeResponse.Model(1));
            using var other = new FakeServer(enc, _ => FakeResponse.Model(2));
            using var client = CreateClient(configured, enc);

            Assert.Equal(2, await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, other.Url, null, TestContext.Current.CancellationToken));
            Assert.Equal(2, await Task.Run(() => ((IQueryClient)client).Call<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, other.Url, null), TestContext.Current.CancellationToken));
            Assert.Equal(1, await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, TestContext.Current.CancellationToken));

            Assert.Single(configured.Requests);
            Assert.Equal(2, other.Requests.Count);
        }

        [Fact(Timeout = timeout)]
        public async Task OverrideServiceUrl_SendsItsHostAsOrigin()
        {
            using var server = new FakeServer(null, _ => FakeResponse.Model(42));
            //the configured address is never called
            using var client = new KestrelCqrsClient("http://unused.invalid:1", serializer, null, null, null, null, null);
            ((IQueryClient)client).RegisterInterfaceType(typeof(ITestQueryHandler));

            Assert.Equal(42, await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, server.Url, null, TestContext.Current.CancellationToken));
            Assert.Equal(42, await Task.Run(() => ((IQueryClient)client).Call<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, server.Url, null), TestContext.Current.CancellationToken));

            Assert.Equal(["localhost", "localhost"], server.Requests.Select(x => x.OriginHeader));
        }

        [Fact(Timeout = timeout)]
        public async Task OverrideEncryptor_UsesThatKey()
        {
            var otherKey = new ZerraEncryptor("other", SymmetricAlgorithmType.AES_GCM);
            using var configured = new FakeServer(encryptor, _ => FakeResponse.Model(1));
            using var other = new FakeServer(otherKey, _ => FakeResponse.Model(2));
            using var client = CreateClient(configured, encryptor);

            Assert.Equal(2, await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, other.Url, otherKey, TestContext.Current.CancellationToken));
            Assert.Equal(2, await Task.Run(() => ((IQueryClient)client).Call<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, other.Url, otherKey), TestContext.Current.CancellationToken));
            Assert.Equal(1, await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, TestContext.Current.CancellationToken));
        }

        [Fact(Timeout = timeout)]
        public async Task PrincipalClaims_SentWithEachRequest()
        {
            //the server makes the claims the handler's principal when it has no authorizer
            using var server = new FakeServer(null, request => request.Data.MessageResult || request.Data.ProviderType is not null ? FakeResponse.Model(42) : new FakeResponse(200, []));
            using var client = CreateClient(server, null);
            var previous = Thread.CurrentPrincipal;
            Thread.CurrentPrincipal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("name", "tester")], "test"));
            try
            {
                var cancellationToken = TestContext.Current.CancellationToken;
                _ = ((IQueryClient)client).Call<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null);
                _ = await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, cancellationToken);
                await ((ICommandProducer)client).DispatchAsync(new TestCommand { Value = 1 }, source, cancellationToken);
                _ = await ((ICommandProducer)client).DispatchAwaitAsync(new TestCommandWithResult { Value = 1 }, source, cancellationToken);
                await ((IEventProducer)client).DispatchAsync(new TestEvent { Value = 1 }, source, cancellationToken);
            }
            finally
            {
                Thread.CurrentPrincipal = previous;
            }

            Assert.Equal(5, server.Requests.Count);
            foreach (var request in server.Requests)
            {
                var claim = Assert.Single(request.Data.Claims!);
                Assert.Equal(["name", "tester"], claim);
            }
        }

        [Fact(Timeout = timeout)]
        public async Task TraceParent_SentWithEachRequest()
        {
            using var server = new FakeServer(null, request => request.Data.MessageResult || request.Data.ProviderType is not null ? FakeResponse.Model(42) : new FakeResponse(200, []));
            using var client = CreateClient(server, null);
            string activityId;
            using (var activity = new Activity("test").Start())
            {
                activityId = activity.Id!;
                var cancellationToken = TestContext.Current.CancellationToken;
                _ = ((IQueryClient)client).Call<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null);
                _ = await ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.GetThings), [typeof(int)], [21], source, null, null, cancellationToken);
                await ((ICommandProducer)client).DispatchAsync(new TestCommand { Value = 1 }, source, cancellationToken);
                _ = await ((ICommandProducer)client).DispatchAwaitAsync(new TestCommandWithResult { Value = 1 }, source, cancellationToken);
                await ((IEventProducer)client).DispatchAsync(new TestEvent { Value = 1 }, source, cancellationToken);
            }

            Assert.Equal(5, server.Requests.Count);
            foreach (var request in server.Requests)
                Assert.Equal(activityId, request.Data.TraceParent);
        }

        [Fact(Timeout = timeout)]
        public async Task TwoStreamArguments_Throws()
        {
            using var server = new FakeServer(null, _ => FakeResponse.Model(42));
            using var client = CreateClient(server, null);

            _ = Assert.Throws<ArgumentException>(() => ((IQueryClient)client).Call<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.TwoStreams), [typeof(Stream), typeof(Stream)], [new MemoryStream(), new MemoryStream()], source, null, null));
            _ = await Assert.ThrowsAsync<ArgumentException>(() => ((IQueryClient)client).CallTaskGeneric<int>(typeof(ITestQueryHandler), nameof(ITestQueryHandler.TwoStreams), [typeof(Stream), typeof(Stream)], [new MemoryStream(), new MemoryStream()], source, null, null, TestContext.Current.CancellationToken));
            Assert.Empty(server.Requests);
        }

        private static KestrelCqrsClient CreateClient(FakeServer server, IEncryptor? encryptor)
        {
            var client = new KestrelCqrsClient(server.Url, serializer, encryptor, null, null, null, null);
            ((IQueryClient)client).RegisterInterfaceType(typeof(ITestQueryHandler));
            ((ICommandProducer)client).RegisterCommandType("test", typeof(TestCommand));
            ((ICommandProducer)client).RegisterCommandType("test", typeof(TestCommandWithResult));
            ((IEventProducer)client).RegisterEventType("test", typeof(TestEvent));
            return client;
        }

        private sealed record FakeRequest(string? OriginHeader, CqrsRequestData Data);

        private sealed record FakeResponse(int StatusCode, byte[] Body)
        {
            public static FakeResponse Model(object model) => new(200, serializer.SerializeBytes(model));
            public static FakeResponse Error(string message) => new(500, ExceptionSerializer.Serialize(serializer, new InvalidOperationException(message)));
        }

        //Stands in for the Kestrel server, answering every request with the response from the responder
        private sealed class FakeServer : IDisposable
        {
            private readonly HttpListener listener;
            private readonly IEncryptor? encryptor;

            public Func<FakeRequest, FakeResponse> Respond { get; set; }
            public ConcurrentQueue<FakeRequest> Requests { get; } = new();
            public string Url { get; }

            public FakeServer(IEncryptor? encryptor, Func<FakeRequest, FakeResponse> respond)
            {
                this.encryptor = encryptor;
                this.Respond = respond;

                listener = Zerra.Test.CQRS.TestNetwork.StartHttpListener("", out var baseUrl);
                Url = baseUrl;
                _ = HandleRequests();
            }

            private async Task HandleRequests()
            {
                try
                {
                    for (; ; )
                    {
                        var context = await listener.GetContextAsync();

                        //read the whole body first, Linux's managed HttpListener closes the connection when a chunked body isn't read to the end
                        var buffered = new MemoryStream();
                        await context.Request.InputStream.CopyToAsync(buffered);
                        buffered.Position = 0;
                        Stream body = buffered;
                        if (encryptor is not null)
                            body = encryptor.Decrypt(body, false);
                        var data = await serializer.DeserializeAsync<CqrsRequestData>(body, default);
                        var request = new FakeRequest(context.Request.Headers[HttpCommon.OriginHeader], data!);
                        Requests.Enqueue(request);

                        var response = Respond(request);
                        context.Response.StatusCode = response.StatusCode;
                        if (encryptor is not null && response.Body.Length > 0) //the middleware sends nothing to decrypt for an empty response, such as a 401
                        {
                            var cryptoStream = encryptor.Encrypt(context.Response.OutputStream, true);
                            await cryptoStream.WriteAsync(response.Body);
                            await cryptoStream.FlushFinalBlockAsync();
                            await cryptoStream.DisposeAsync();
                        }
                        else
                        {
                            context.Response.ContentLength64 = response.Body.Length;
                            await context.Response.OutputStream.WriteAsync(response.Body);
                        }
                        context.Response.Close();
                    }
                }
                catch { } //stopped
            }

            public void Dispose() => listener.Close();
        }

        public interface ITestQueryHandler : IQueryHandler
        {
            int GetThings(int value);
            Stream GetStream();
            int TwoStreams(Stream first, Stream second);
        }

        public sealed class TestCommand : ICommand
        {
            public int Value { get; set; }
        }

        public sealed class TestCommandWithResult : ICommand<int>
        {
            public int Value { get; set; }
        }

        public sealed class TestEvent : IEvent
        {
            public int Value { get; set; }
        }
    }
}
