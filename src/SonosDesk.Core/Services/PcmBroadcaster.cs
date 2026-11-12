using System.Threading.Channels;
using SonosDesk.Core.Interfaces;

namespace SonosDesk.Core.Services;

/// <summary>
/// Hands captured audio to every listener (each HTTP connection of a speaker gets its own reader).
/// A reader that falls behind loses its oldest blocks instead of holding up the capture.
/// </summary>
public sealed class PcmBroadcaster(int sampleRate) : IPcmSink, IPcmSource
{
    // About 2 s of audio in 10 ms blocks.
    private const int ReaderCapacity = 200;

    private readonly Lock _gate = new();
    private readonly List<Reader> _readers = [];
    private bool _completed;

    public int SampleRate { get; } = sampleRate > 0 ? sampleRate : throw new ArgumentOutOfRangeException(nameof(sampleRate));

    public int ReaderCount
    {
        get
        {
            lock (_gate)
            {
                return _readers.Count;
            }
        }
    }

    public void Write(ReadOnlySpan<short> interleavedStereo)
    {
        if (interleavedStereo.IsEmpty)
        {
            return;
        }

        Reader[] readers;
        lock (_gate)
        {
            if (_completed || _readers.Count == 0)
            {
                return;
            }

            readers = [.. _readers];
        }

        // One copy for all readers; nobody writes to a block after it was handed out.
        var block = interleavedStereo.ToArray();
        foreach (var reader in readers)
        {
            reader.Channel.Writer.TryWrite(block);
        }
    }

    public IPcmReader Subscribe()
    {
        var reader = new Reader(this);
        lock (_gate)
        {
            if (_completed)
            {
                reader.Channel.Writer.TryComplete();
            }
            else
            {
                _readers.Add(reader);
            }
        }

        return reader;
    }

    /// <summary>Ends the stream for all readers.</summary>
    public void Complete()
    {
        Reader[] readers;
        lock (_gate)
        {
            _completed = true;
            readers = [.. _readers];
            _readers.Clear();
        }

        foreach (var reader in readers)
        {
            reader.Channel.Writer.TryComplete();
        }
    }

    private void Remove(Reader reader)
    {
        lock (_gate)
        {
            _readers.Remove(reader);
        }
    }

    private sealed class Reader(PcmBroadcaster owner) : IPcmReader
    {
        public Channel<short[]> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<short[]>(
            new BoundedChannelOptions(ReaderCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });

        public async ValueTask<short[]?> ReadAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await Channel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            owner.Remove(this);
            Channel.Writer.TryComplete();
        }
    }
}
