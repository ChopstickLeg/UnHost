using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Unhost.Infrastructure.Docker;

public sealed record DockerLogEntry(string Stream, string Text);

public static class DockerLogReader
{
    public static async IAsyncEnumerable<DockerLogEntry> ReadAsync(
        Stream body, bool multiplexed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var chars = new char[8192];
        var bytes = new byte[4096];
        if (!multiplexed)
        {
            var decoder = Encoding.UTF8.GetDecoder();
            int size;
            do
            {
                size = await body.ReadAsync(bytes.AsMemory(), cancellationToken);
                var count = decoder.GetChars(bytes, 0, size, chars, 0, flush: size == 0);
                if (count != 0)
                {
                    yield return new("combined", new string(chars, 0, count));
                }
            } while (size != 0);
            yield break;
        }

        var header = new byte[8];
        var stdout = Encoding.UTF8.GetDecoder();
        var stderr = Encoding.UTF8.GetDecoder();
        while (await body.ReadAsync(header.AsMemory(0, 1), cancellationToken) != 0)
        {
            await body.ReadExactlyAsync(header.AsMemory(1), cancellationToken);
            var remaining = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            if (header[0] == 3)
            {
                var captured = new StringBuilder();
                var errorDecoder = Encoding.UTF8.GetDecoder();
                const int maximumErrorCharacters = 4096;
                while (remaining != 0)
                {
                    var size = (int)Math.Min(remaining, (uint)bytes.Length);
                    await body.ReadExactlyAsync(bytes.AsMemory(0, size), cancellationToken);
                    remaining -= (uint)size;
                    var count = errorDecoder.GetChars(bytes, 0, size, chars, 0, flush: remaining == 0);
                    if (count != 0 && captured.Length < maximumErrorCharacters)
                    {
                        captured.Append(chars, 0, Math.Min(count, maximumErrorCharacters - captured.Length));
                    }
                }

                var message = captured.ToString().Trim();
                yield return new("error", string.IsNullOrEmpty(message)
                    ? "Docker reported an error while reading service logs."
                    : message);
                continue;
            }

            var (name, decoder) = header[0] switch
            {
                1 => ("stdout", stdout),
                2 => ("stderr", stderr),
                _ => throw new IOException("Docker returned an unknown log stream.")
            };
            while (remaining != 0)
            {
                var size = (int)Math.Min(remaining, (uint)bytes.Length);
                await body.ReadExactlyAsync(bytes.AsMemory(0, size), cancellationToken);
                remaining -= (uint)size;
                var count = decoder.GetChars(bytes, 0, size, chars, 0, flush: false);
                if (count != 0)
                {
                    yield return new(name, new string(chars, 0, count));
                }
            }
        }
    }
}
