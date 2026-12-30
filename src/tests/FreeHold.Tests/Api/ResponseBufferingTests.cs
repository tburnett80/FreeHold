using System.Buffers;
using FreeHold.Api.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FreeHold.Tests.Api;

/// <summary>
/// Runs a real Kestrel with a memory pool that runs out on demand and notes what is given back twice.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class ResponseBufferingTests
{
    private const int Pieces = 100;
    private const int PieceSize = 1000;

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // If this fails, Kestrel no longer has the fault and UseOwnResponseBuffers can go.
    [TestMethod]
    public async Task Kestrel_OutOfMemoryWhileSendingWhatItBuffered_GivesBlocksBackTwice() =>
        Assert.IsGreaterThan(0, await DoubleReturnsAsync(app => { }));

    [TestMethod]
    public async Task UseOwnResponseBuffers_OutOfMemory_GivesEachBlockBackOnce() =>
        Assert.AreEqual(0, await DoubleReturnsAsync(app => app.UseOwnResponseBuffers()));

    [TestMethod]
    public async Task UseOwnResponseBuffers_AnyWayOfWriting_ArrivesWhole()
    {
        var pool = new FailingPool();
        await using var app = await StartAsync(pool, app => app.UseOwnResponseBuffers());
        using var client = new HttpClient { BaseAddress = Address(app) };

        Assert.HasCount(Pieces * PieceSize, await client.GetByteArrayAsync("/writer", Token));
        Assert.HasCount(PieceSize, await client.GetByteArrayAsync("/stream", Token));
        using var empty = await client.GetAsync("/empty", Token);
        Assert.AreEqual(System.Net.HttpStatusCode.NotFound, empty.StatusCode);
    }

    [TestMethod]
    public async Task UseOwnResponseBuffers_FailureAfterWriting_SendsOnlyTheError()
    {
        await using var app = await StartAsync(new FailingPool(), app =>
        {
            app.UseExceptionHandler(failed => failed.Run(context => context.Response.WriteAsync("error")));
            app.UseOwnResponseBuffers();
        });
        using var client = new HttpClient { BaseAddress = Address(app) };

        using var answer = await client.GetAsync("/throws", Token);

        Assert.AreEqual(System.Net.HttpStatusCode.InternalServerError, answer.StatusCode);
        Assert.AreEqual("error", await answer.Content.ReadAsStringAsync(Token));
    }

    private async Task<int> DoubleReturnsAsync(Action<WebApplication> use)
    {
        var pool = new FailingPool();
        await using (var app = await StartAsync(pool, use))
        {
            using var client = new HttpClient { BaseAddress = Address(app) };
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetByteArrayAsync("/fails", Token));
        }

        return pool.DoubleReturns;
    }

    private async Task<WebApplication> StartAsync(FailingPool pool, Action<WebApplication> use)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IMemoryPoolFactory<byte>>(new Factory(pool));
        var app = builder.Build();
        use(app);

        // As a JSON answer is written: into the writer, before anything has been sent.
        app.MapGet("/writer", context => WriteAsync(context, () => { }));
        app.MapGet("/fails", context => WriteAsync(context, () => pool.FailAfter(3)));
        app.MapGet("/throws", context => WriteAsync(context, () => throw new InvalidOperationException()));
        app.MapGet("/stream", context => context.Response.Body.WriteAsync(new byte[PieceSize]).AsTask());
        app.MapGet("/empty", context =>
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });
        await app.StartAsync(Token);
        return app;
    }

    private static async Task WriteAsync(HttpContext context, Action beforeSending)
    {
        var writer = context.Response.BodyWriter;
        for (var i = 0; i < Pieces; i++)
        {
            writer.GetSpan(PieceSize)[..PieceSize].Fill((byte)i);
            writer.Advance(PieceSize);
        }

        beforeSending();
        await writer.FlushAsync(context.RequestAborted);
    }

    private static Uri Address(WebApplication app) => new(
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());

    private sealed class Factory(FailingPool pool) : IMemoryPoolFactory<byte>
    {
        public MemoryPool<byte> Create(MemoryPoolOptions? options = null) => pool;
    }

    private sealed class FailingPool : MemoryPool<byte>
    {
        private int _rentsLeft = int.MaxValue;
        private int _doubleReturns;

        public int DoubleReturns => _doubleReturns;

        public override int MaxBufferSize => 4096;

        public void FailAfter(int rents) => _rentsLeft = rents;

        // Fails once, as a full heap does until the next collection.
        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            if (Interlocked.Decrement(ref _rentsLeft) == 0)
            {
                throw new OutOfMemoryException("Made up for the test.");
            }

            return new Block(this);
        }

        protected override void Dispose(bool disposing)
        {
        }

        private sealed class Block(FailingPool pool) : IMemoryOwner<byte>
        {
            private int _returns;

            public Memory<byte> Memory { get; } = new byte[4096];

            public void Dispose()
            {
                if (Interlocked.Increment(ref _returns) > 1)
                {
                    Interlocked.Increment(ref pool._doubleReturns);
                }
            }
        }
    }
}
