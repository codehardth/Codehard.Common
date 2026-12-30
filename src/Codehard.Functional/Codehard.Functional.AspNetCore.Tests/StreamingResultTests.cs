using System.Net;
using LanguageExt;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using static LanguageExt.Prelude;

namespace Codehard.Functional.AspNetCore.Tests;

public sealed class StreamingResultTests : IAsyncLifetime
{
    private readonly WebApplication app;
    private readonly StreamProbe probe = new();
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
    private readonly HttpClient client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        // Disposing an incomplete response should close the connection immediately.
        MaxResponseDrainSize = 0,
    });

    public StreamingResultTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(probe);
        builder.Services.AddControllers().AddApplicationPart(typeof(StreamingTestController).Assembly);
        app = builder.Build();
        app.MapControllers();
    }

    public async Task InitializeAsync()
    {
        await app.StartAsync(timeout.Token);
        client.BaseAddress = new Uri(app.Urls.Single());
    }

    public async Task DisposeAsync()
    {
        probe.ContinueWriting.TrySetResult();
        client.Dispose();
        await app.DisposeAsync();
        timeout.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepsResourceAliveUntilStreamingCompletesOrFails(bool failWrite)
    {
        using var response = await client.GetAsync(
            $"/stream?failWrite={failWrite}", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[1];
        await body.ReadExactlyAsync(buffer, timeout.Token);
        Assert.Equal((byte)'A', buffer[0]);
        Assert.Equal(0, probe.Disposals);

        probe.ContinueWriting.SetResult();
        if (failWrite)
        {
            // Headers have been sent, so Kestrel must terminate the incomplete response.
            await Assert.ThrowsAnyAsync<IOException>(() => body.CopyToAsync(Stream.Null, timeout.Token));
        }
        else
        {
            await body.ReadExactlyAsync(buffer, timeout.Token);
            Assert.Equal((byte)'B', buffer[0]);
            Assert.Equal(0, await body.ReadAsync(buffer, timeout.Token));
        }

        await probe.Released.Task.WaitAsync(timeout.Token);
        Assert.Equal(1, probe.Disposals);
    }

    [Fact]
    public async Task ReleasesResourceAndPreservesHttpErrorOnEffectFailure()
    {
        using var response = await client.GetAsync("/fail", timeout.Token);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("missing-file", response.Headers.GetValues("x-error-code").Single());
        await probe.Released.Task.WaitAsync(timeout.Token);
        Assert.Equal(1, probe.Disposals);
    }

    [Fact]
    public async Task ClientDisconnectCancelsEffectTokenAndReleasesResource()
    {
        using (var response = await client.GetAsync("/stream", HttpCompletionOption.ResponseHeadersRead, timeout.Token))
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal(0, probe.Disposals);
        }

        await probe.Cancelled.Task.WaitAsync(timeout.Token);
        await probe.Released.Task.WaitAsync(timeout.Token);
        Assert.Equal(1, probe.Disposals);
    }
}

public sealed class StreamProbe
{
    public TaskCompletionSource ContinueWriting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposals;
    public int Disposals => Volatile.Read(ref disposals);

    public void RecordDisposal()
    {
        Interlocked.Increment(ref disposals);
        Released.TrySetResult();
    }
}

public sealed class StreamingTestController(StreamProbe probe) : ControllerBase
{
    [HttpGet("/stream")]
    public Task<IActionResult> StreamBody(bool failWrite = false)
    {
        var effect = Eff<ChunkedResult>.LiftIO(use(() => new Source(probe)).Bind(source =>
            IO.lift(env => new ChunkedResult(source, probe, env.Token, failWrite))));

        return effect.RunToStreamingResultAsync(HttpContext);
    }

    [HttpGet("/fail")]
    public Task<IActionResult> Fail()
    {
        var error = HttpResultError.New(HttpStatusCode.NotFound, "Missing", "missing-file");
        var effect = Eff<IActionResult>.LiftIO(use(() => new Source(probe)).Bind(_ =>
            IO.fail<IActionResult>(error)));

        return effect.RunToStreamingResultAsync(HttpContext);
    }

    private sealed class Source(StreamProbe probe) : MemoryStream("AB"u8.ToArray())
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            probe.RecordDisposal();
        }
    }

    private sealed class ChunkedResult(
        Source source, StreamProbe probe, CancellationToken token, bool failWrite) : IActionResult
    {
        public async Task ExecuteResultAsync(ActionContext context)
        {
            var body = context.HttpContext.Response.Body;
            var buffer = new byte[1];
            try
            {
                await source.ReadExactlyAsync(buffer, token);
                await body.WriteAsync(buffer, token);
                await body.FlushAsync(token);
                await probe.ContinueWriting.Task.WaitAsync(token);

                if (failWrite)
                {
                    throw new IOException("Simulated streaming failure");
                }

                await source.CopyToAsync(body, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                probe.Cancelled.TrySetResult();
            }
        }
    }
}
