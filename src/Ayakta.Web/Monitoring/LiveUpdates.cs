using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Ayakta.Web.Monitoring;

/// <summary>
/// Tells open browser pages that something changed. The message carries no data; the page fetches itself again,
/// so there is one way to render and nothing to keep in sync. Works within one app instance.
/// </summary>
public sealed class LiveUpdates
{
    private readonly ConcurrentDictionary<Channel<bool>, int> _listeners = new();

    public void Publish(int userId)
    {
        foreach (var (channel, listener) in _listeners)
            if (listener == userId) channel.Writer.TryWrite(true);
    }

    public async IAsyncEnumerable<string> ListenAsync(int userId, [EnumeratorCancellation] CancellationToken ct)
    {
        // Room for one: many changes while the browser is busy collapse into a single refresh.
        var channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        _listeners[channel] = userId;
        try
        {
            yield return "ready";
            await foreach (var _ in channel.Reader.ReadAllAsync(ct)) yield return "changed";
        }
        finally { _listeners.TryRemove(channel, out _); }
    }
}
