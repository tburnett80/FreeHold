using FreeHold.Core.Accessors.Disk;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;

namespace FreeHold.Api.Http;

/// <summary>
/// Lets only as many requests that hold whole records in memory work at once as the memory allows, so that a small
/// server stays up. The others wait their turn. No turn is held while the client is sending or receiving: what is on
/// the way is kept in a folder on the storage disk. Register it as a singleton.
/// </summary>
public sealed class LargeRequestGate : IDisposable
{
    // What one such request takes at its largest, with room to spare.
    private const long MemoryPerRequest = 160L * 1024 * 1024;

    private readonly SemaphoreSlim _turns;

    public LargeRequestGate(DiskStorageSettings storage, long availableMemory)
    {
        // The limit of the container, where there is one.
        Turns = (int)Math.Clamp(availableMemory / MemoryPerRequest, 1, 8);
        _turns = new SemaphoreSlim(Turns);
        Folder = Path.Combine(Path.GetFullPath(storage.RootPath), "spool");
    }

    public int Turns { get; }

    /// <summary>Where bodies are kept on the way. Nothing in it is of use after a restart.</summary>
    public string Folder { get; }

    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _turns.WaitAsync(cancellationToken);
        return new Turn(_turns);
    }

    public void Clear()
    {
        if (Directory.Exists(Folder))
        {
            Directory.Delete(Folder, recursive: true);
        }
    }

    public void Dispose() => _turns.Dispose();

    private sealed class Turn(SemaphoreSlim turns) : IDisposable
    {
        private SemaphoreSlim? _turns = turns;

        public void Dispose() => Interlocked.Exchange(ref _turns, null)?.Release();
    }
}

/// <summary>
/// For an action whose request or answer can hold whole records. A request with a small body that answers little is
/// not made to wait.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class LargeContentAttribute : Attribute, IAsyncResourceFilter
{
    private const int Small = 1024 * 1024;

    // What stays in memory of a body on the way.
    private const int Buffered = 64 * 1024;

    // A client that sends nothing for this long is given up on, as with files.
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(60);

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        var response = context.HttpContext.Response;
        if (HttpMethods.IsPut(request.Method) && request.ContentLength is <= Small)
        {
            await next();
            return;
        }

        var gate = context.HttpContext.RequestServices.GetRequiredService<LargeRequestGate>();
        var cancellationToken = context.HttpContext.RequestAborted;
        Directory.CreateDirectory(gate.Folder);

        var body = request.Body;
        await using var received = new FileBufferingReadStream(body, Buffered, bufferLimit: null, () => gate.Folder);
        if (HttpMethods.IsPut(request.Method) || HttpMethods.IsPost(request.Method))
        {
            if (!await ReceiveAsync(received, cancellationToken))
            {
                response.StatusCode = StatusCodes.Status408RequestTimeout;
                return;
            }

            request.Body = received;
        }

        var answer = response.Body;
        await using var held = new FileBufferingWriteStream(Buffered, bufferLimit: null, () => gate.Folder);
        try
        {
            using (await gate.EnterAsync(cancellationToken))
            {
                response.Body = held;
                await next();
                await response.BodyWriter.FlushAsync(cancellationToken);
            }

            response.Body = answer;
            await held.DrainBufferAsync(answer, cancellationToken);
        }
        finally
        {
            request.Body = body;
            response.Body = answer;
        }
    }

    private static async Task<bool> ReceiveAsync(Stream body, CancellationToken cancellationToken)
    {
        var buffer = new byte[Buffered];
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            do
            {
                stall.CancelAfter(Stall);
            }
            while (await body.ReadAsync(buffer, stall.Token) > 0);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        body.Position = 0;
        return true;
    }
}
