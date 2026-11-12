using System.Buffers.Binary;

namespace SonosDesk.Infrastructure.Audio;

// Header of an endless 16-bit stereo PCM stream. A live stream has no length, so the sizes say "as much as
// fits": about 2 GB (some players read them as signed numbers). At 48 kHz that lasts a bit over 3 hours;
// PcAudioService starts the stream again when a speaker reaches the end.
internal static class WavHeader
{
    public const int Size = 44;
    public const int Channels = 2;
    public const int BitsPerSample = 16;
    public const int BlockAlign = Channels * BitsPerSample / 8;

    public static readonly long MaxDataBytes = (int.MaxValue - Size) / BlockAlign * BlockAlign;

    public static byte[] Create(int sampleRate)
    {
        var header = new byte[Size];
        var span = header.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)(MaxDataBytes + Size - 8));
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..], (uint)(sampleRate * BlockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..], BlockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..], BitsPerSample);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..], (uint)MaxDataBytes);
        return header;
    }
}
