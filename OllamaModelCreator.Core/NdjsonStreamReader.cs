using System.Runtime.CompilerServices;

namespace OllamaModelCreator.Core;

public static class NdjsonStreamReader
{
    // Reads non-empty NDJSON lines from a streaming response, honoring cancellation.
    //
    // The previous inline loops used `while (!reader.EndOfStream)`. `EndOfStream` performs a
    // SYNCHRONOUS blocking read on the network socket that ignores the cancellation token.
    // After `HttpCompletionOption.ResponseHeadersRead`, HttpClient.Timeout no longer guards
    // body reads, so during an Ollama model cold-load (headers sent, body idle) the loop
    // blocked in `EndOfStream` forever — and the per-request timeout never fired because
    // `ReadLineAsync(token)` was never reached. Driving the loop with `ReadLineAsync(token)`
    // returning null at end-of-stream observes cancellation on every iteration.
    public static async IAsyncEnumerable<string> ReadLinesAsync(
        TextReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                yield break;
            if (line.Length == 0)
                continue;

            yield return line;
        }
    }
}
