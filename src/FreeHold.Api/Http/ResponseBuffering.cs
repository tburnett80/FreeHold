namespace FreeHold.Api.Http;

/// <summary>
/// Keeps Kestrel from holding an answer in its own buffers before the answer has started. Its HTTP/1.1 writer (10.0,
/// Http1OutputProducer) gives such a buffer's pooled blocks back twice when memory runs out while it sends them: it
/// returns them one by one and empties its list only afterwards, and returns what is in the list again when the
/// connection ends. A block that is in the pool twice is handed to two requests at once, and from then on answers
/// hold each other's bytes, with status 200, until the server is restarted.
/// </summary>
public static class ResponseBuffering
{
    public static IApplicationBuilder UseOwnResponseBuffers(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            // With another stream in place, BodyWriter buffers in this process and hands Kestrel finished bytes,
            // which starts the answer at once.
            var server = context.Response.Body;
            context.Response.Body = new PassThrough(server);
            try
            {
                await next(context);

                // Only when something waits: flushing nothing would start an answer that is still to be written.
                if (context.Response.BodyWriter.UnflushedBytes > 0)
                {
                    await context.Response.BodyWriter.FlushAsync(context.RequestAborted);
                }
            }
            finally
            {
                context.Response.Body = server;
            }
        });

    private sealed class PassThrough(Stream server) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => server.FlushAsync(cancellationToken);

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            server.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            server.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        // Kestrel refuses these unless the server allows synchronous writes.
        public override void Flush() => server.Flush();

        public override void Write(byte[] buffer, int offset, int count) => server.Write(buffer, offset, count);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
