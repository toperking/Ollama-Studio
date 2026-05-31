using OllamaModelCreator.Core;
using Xunit;

namespace OllamaModelCreator.Tests;

public class NdjsonStreamReaderTests
{
    [Fact]
    public async Task ReadLinesAsync_YieldsNonEmptyLines_AndSkipsBlanks()
    {
        using var reader = new StringReader("{\"a\":1}\n\n{\"b\":2}\n");

        var lines = new List<string>();
        await foreach (var line in NdjsonStreamReader.ReadLinesAsync(reader))
            lines.Add(line);

        Assert.Equal(new[] { "{\"a\":1}", "{\"b\":2}" }, lines);
    }

    [Fact]
    public async Task ReadLinesAsync_EmptyStream_YieldsNothing()
    {
        using var reader = new StringReader("");

        var lines = new List<string>();
        await foreach (var line in NdjsonStreamReader.ReadLinesAsync(reader))
            lines.Add(line);

        Assert.Empty(lines);
    }

    [Fact]
    public async Task ReadLinesAsync_HonorsCancellation_DoesNotHangOnStalledStream()
    {
        // Reproduces the cold-load hang mechanism: the underlying read never produces data.
        // A correct reader must observe the cancellation token; the old `EndOfStream` pattern
        // would block here forever and this test would time out (the failing signal).
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        using var reader = new StallingTextReader();

        async Task Drain()
        {
            await foreach (var _ in NdjsonStreamReader.ReadLinesAsync(reader, cts.Token))
            {
            }
        }

        // WaitAsync fails fast (TimeoutException) if Drain hangs, so a regression cannot
        // silently pass. A correct implementation cancels well within this budget.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Drain().WaitAsync(TimeSpan.FromSeconds(2)));
    }

    // A reader whose async line read never completes until cancelled — models an Ollama
    // response that has sent headers but no body yet (model still loading).
    private sealed class StallingTextReader : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return null;
        }

        // The pre-fix code called the parameterless overload, which cannot observe the token.
        public override async Task<string?> ReadLineAsync()
        {
            await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
            return null;
        }
    }
}
