using System.Buffers;

namespace SonosDesk.Infrastructure.Audio;

// Streaming FLAC encoder for 16-bit stereo (https://www.rfc-editor.org/rfc/rfc9639). Small on purpose:
// fixed block size, fixed predictors of order 0–4 with partitioned Rice residuals, CONSTANT subframes for
// silence and the stereo decorrelation (left/side, side/right, mid/side) that gives the smallest frame.
// About half the size of WAV for music, nearly nothing for silence.
internal sealed class FlacEncoder
{
    public const int BlockSize = 4096;
    private const int BitsPerSample = 16;
    private const int MaxFixedOrder = 4;
    private const int MaxPartitionOrder = 6;
    private const int MaxRiceParameter = 14;

    private readonly int _sampleRate;
    private readonly int _sampleRateCode;
    private readonly short[] _pending = new short[BlockSize * 2];
    private readonly int[][] _channels = [new int[BlockSize], new int[BlockSize], new int[BlockSize], new int[BlockSize]];
    private readonly int[] _residual = new int[BlockSize];
    private readonly BitWriter _bits = new(BlockSize * 2 * 3 + 64);
    private int _pendingFrames;
    private long _frameNumber;

    public FlacEncoder(int sampleRate)
    {
        if (sampleRate is <= 0 or > 655_350)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        _sampleRate = sampleRate;
        _sampleRateCode = SampleRateCode(sampleRate);
    }

    /// <summary>"fLaC" and STREAMINFO with unknown length; every player can start with the next frame.</summary>
    public byte[] StreamHeader()
    {
        var bits = new BitWriter(64);
        bits.Write(0x664C6143, 32);
        bits.Write(1, 1);
        bits.Write(0, 7);
        bits.Write(34, 24);
        bits.Write(BlockSize, 16);
        bits.Write(BlockSize, 16);
        bits.Write(0, 24);
        bits.Write(0, 24);
        bits.Write((uint)_sampleRate, 20);
        bits.Write(2 - 1, 3);
        bits.Write(BitsPerSample - 1, 5);
        bits.Write(0, 4);
        bits.Write(0, 32);
        for (var i = 0; i < 4; i++)
        {
            bits.Write(0, 32);
        }

        return bits.ToArray();
    }

    /// <summary>Adds interleaved stereo samples; every completed frame is written to <paramref name="output"/>.</summary>
    public void Encode(ReadOnlySpan<short> interleaved, IBufferWriter<byte> output)
    {
        while (interleaved.Length >= 2)
        {
            var take = Math.Min(BlockSize - _pendingFrames, interleaved.Length / 2);
            interleaved[..(take * 2)].CopyTo(_pending.AsSpan(_pendingFrames * 2));
            interleaved = interleaved[(take * 2)..];
            _pendingFrames += take;
            if (_pendingFrames == BlockSize)
            {
                WriteFrame(BlockSize, output);
                _pendingFrames = 0;
            }
        }
    }

    /// <summary>Writes the samples of an incomplete block as a last, shorter frame.</summary>
    public void Flush(IBufferWriter<byte> output)
    {
        if (_pendingFrames > 0)
        {
            WriteFrame(_pendingFrames, output);
            _pendingFrames = 0;
        }
    }

    private void WriteFrame(int count, IBufferWriter<byte> output)
    {
        var left = _channels[0];
        var right = _channels[1];
        var mid = _channels[2];
        var side = _channels[3];
        for (var i = 0; i < count; i++)
        {
            int l = _pending[i * 2];
            int r = _pending[(i * 2) + 1];
            left[i] = l;
            right[i] = r;
            mid[i] = (l + r) >> 1;
            side[i] = l - r;
        }

        var planL = Plan(left, count, BitsPerSample);
        var planR = Plan(right, count, BitsPerSample);
        var planM = Plan(mid, count, BitsPerSample);
        var planS = Plan(side, count, BitsPerSample + 1);

        // Channel assignment 1: left/right, 8: left/side, 9: side/right, 10: mid/side.
        (int assignment, int first, SubframePlan a, int second, SubframePlan b) best = (1, 0, planL, 1, planR);
        var bestBits = planL.Bits + planR.Bits;
        if (planL.Bits + planS.Bits < bestBits)
        {
            best = (8, 0, planL, 3, planS);
            bestBits = planL.Bits + planS.Bits;
        }

        if (planS.Bits + planR.Bits < bestBits)
        {
            best = (9, 3, planS, 1, planR);
            bestBits = planS.Bits + planR.Bits;
        }

        if (planM.Bits + planS.Bits < bestBits)
        {
            best = (10, 2, planM, 3, planS);
        }

        var bits = _bits;
        bits.Reset();
        bits.Write(0xFFF8, 16);
        bits.Write(count == BlockSize ? 12u : 7u, 4);
        bits.Write((uint)_sampleRateCode, 4);
        bits.Write((uint)best.assignment, 4);
        bits.Write(0b100, 3);
        bits.Write(0, 1);
        WriteUtf8Number(bits, _frameNumber++);
        if (count != BlockSize)
        {
            bits.Write((uint)(count - 1), 16);
        }

        bits.Write(Crc8(bits.Written), 8);
        WriteSubframe(_channels[best.first], count, best.a, best.first == 3 ? BitsPerSample + 1 : BitsPerSample);
        WriteSubframe(_channels[best.second], count, best.b, best.second == 3 ? BitsPerSample + 1 : BitsPerSample);
        bits.AlignToByte();
        bits.Write(Crc16(bits.Written), 16);
        output.Write(bits.Written);
    }

    private SubframePlan Plan(int[] samples, int count, int bps)
    {
        var verbatim = 8 + ((long)count * bps);
        var first = samples[0];
        var constant = true;
        for (var i = 1; i < count && constant; i++)
        {
            constant = samples[i] == first;
        }

        if (constant)
        {
            return new SubframePlan(SubframeKind.Constant, 0, 0, [], 8 + bps);
        }

        // The predictor order with the smallest sum of residuals, as in the FLAC reference encoder.
        var maxOrder = Math.Min(MaxFixedOrder, count - 1);
        var order = 0;
        var bestSum = long.MaxValue;
        for (var o = 0; o <= maxOrder; o++)
        {
            long sum = 0;
            for (var i = o; i < count; i++)
            {
                sum += Math.Abs(Residual(samples, i, o));
            }

            if (sum < bestSum)
            {
                bestSum = sum;
                order = o;
            }
        }

        var residual = _residual;
        for (var i = order; i < count; i++)
        {
            residual[i] = Residual(samples, i, order);
        }

        var (partitionOrder, parameters, riceBits) = PlanRice(residual, count, order);
        var fixedBits = 8 + ((long)order * bps) + 6 + riceBits;
        return fixedBits < verbatim
            ? new SubframePlan(SubframeKind.Fixed, order, partitionOrder, parameters, fixedBits)
            : new SubframePlan(SubframeKind.Verbatim, 0, 0, [], verbatim);
    }

    private static (int PartitionOrder, int[] Parameters, long Bits) PlanRice(int[] residual, int count, int order)
    {
        var bestBits = long.MaxValue;
        var bestOrder = 0;
        int[] bestParameters = [];
        for (var p = 0; p <= MaxPartitionOrder; p++)
        {
            var partitions = 1 << p;
            if (count % partitions != 0 || (count >> p) <= order)
            {
                break;
            }

            var size = count >> p;
            var parameters = new int[partitions];
            long bits = 0;
            for (var part = 0; part < partitions; part++)
            {
                var start = part == 0 ? order : part * size;
                var end = (part + 1) * size;
                var (k, partBits) = BestParameter(residual, start, end);
                parameters[part] = k;
                bits += 4 + partBits;
            }

            if (bits < bestBits)
            {
                bestBits = bits;
                bestOrder = p;
                bestParameters = parameters;
            }
        }

        return (bestOrder, bestParameters, bestBits);
    }

    private static (int Parameter, long Bits) BestParameter(int[] residual, int start, int end)
    {
        var n = end - start;
        long sum = 0;
        for (var i = start; i < end; i++)
        {
            sum += ZigZag(residual[i]);
        }

        // The parameter where n·2^k is closest to the sum, then its neighbours checked exactly.
        var estimate = 0;
        while (estimate < MaxRiceParameter && ((long)n << (estimate + 1)) < sum)
        {
            estimate++;
        }

        var bestK = estimate;
        var bestBits = long.MaxValue;
        for (var k = Math.Max(0, estimate - 1); k <= Math.Min(MaxRiceParameter, estimate + 1); k++)
        {
            long bits = (long)n * (k + 1);
            for (var i = start; i < end; i++)
            {
                bits += ZigZag(residual[i]) >> k;
            }

            if (bits < bestBits)
            {
                bestBits = bits;
                bestK = k;
            }
        }

        return (bestK, bestBits);
    }

    private void WriteSubframe(int[] samples, int count, SubframePlan plan, int bps)
    {
        var bits = _bits;
        bits.Write(0, 1);
        switch (plan.Kind)
        {
            case SubframeKind.Constant:
                bits.Write(0b000000, 6);
                bits.Write(0, 1);
                bits.WriteSigned(samples[0], bps);
                return;
            case SubframeKind.Verbatim:
                bits.Write(0b000001, 6);
                bits.Write(0, 1);
                for (var i = 0; i < count; i++)
                {
                    bits.WriteSigned(samples[i], bps);
                }

                return;
            default:
                bits.Write((uint)(0b001000 | plan.Order), 6);
                bits.Write(0, 1);
                for (var i = 0; i < plan.Order; i++)
                {
                    bits.WriteSigned(samples[i], bps);
                }

                bits.Write(0, 2);
                bits.Write((uint)plan.PartitionOrder, 4);
                var size = count >> plan.PartitionOrder;
                for (var part = 0; part < plan.Parameters.Length; part++)
                {
                    var k = plan.Parameters[part];
                    bits.Write((uint)k, 4);
                    var start = part == 0 ? plan.Order : part * size;
                    var end = (part + 1) * size;
                    for (var i = start; i < end; i++)
                    {
                        var u = ZigZag(Residual(samples, i, plan.Order));
                        bits.WriteUnary(u >> k);
                        if (k > 0)
                        {
                            bits.Write(u & ((1u << k) - 1), k);
                        }
                    }
                }

                return;
        }
    }

    internal static int Residual(int[] x, int i, int order) => order switch
    {
        0 => x[i],
        1 => x[i] - x[i - 1],
        2 => x[i] - (2 * x[i - 1]) + x[i - 2],
        3 => x[i] - (3 * x[i - 1]) + (3 * x[i - 2]) - x[i - 3],
        _ => x[i] - (4 * x[i - 1]) + (6 * x[i - 2]) - (4 * x[i - 3]) + x[i - 4],
    };

    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    internal static int SampleRateCode(int sampleRate) => sampleRate switch
    {
        88_200 => 1,
        176_400 => 2,
        192_000 => 3,
        8_000 => 4,
        16_000 => 5,
        22_050 => 6,
        24_000 => 7,
        32_000 => 8,
        44_100 => 9,
        48_000 => 10,
        96_000 => 11,
        _ => 0,
    };

    // Frame numbers use the UTF-8 pattern (up to 36 bits).
    private static void WriteUtf8Number(BitWriter bits, long value)
    {
        if (value < 0x80)
        {
            bits.Write((uint)value, 8);
            return;
        }

        var length = value < 0x800 ? 2 : value < 0x10000 ? 3 : value < 0x200000 ? 4 : value < 0x4000000 ? 5 : value < 0x80000000 ? 6 : 7;
        var shift = 6 * (length - 1);
        var lead = (uint)(0xFF00 >> length) & 0xFF;
        bits.Write(lead | (uint)(value >> shift), 8);
        for (shift -= 6; shift >= 0; shift -= 6)
        {
            bits.Write(0x80 | (uint)((value >> shift) & 0x3F), 8);
        }
    }

    internal static uint Crc8(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x80) != 0 ? ((crc << 1) ^ 0x07) & 0xFF : (crc << 1) & 0xFF;
            }
        }

        return crc;
    }

    internal static uint Crc16(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        foreach (var b in data)
        {
            crc ^= (uint)b << 8;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x8005) & 0xFFFF : (crc << 1) & 0xFFFF;
            }
        }

        return crc;
    }

    private enum SubframeKind
    {
        Constant,
        Verbatim,
        Fixed,
    }

    private sealed record SubframePlan(SubframeKind Kind, int Order, int PartitionOrder, int[] Parameters, long Bits);

    // MSB-first bit writer into a byte buffer that grows when needed.
    private sealed class BitWriter(int capacity)
    {
        private byte[] _buffer = new byte[capacity];
        private int _length;
        private ulong _accumulator;
        private int _accumulated;

        public ReadOnlySpan<byte> Written
        {
            get
            {
                if (_accumulated % 8 != 0)
                {
                    throw new InvalidOperationException("Not byte aligned.");
                }

                Drain();
                return _buffer.AsSpan(0, _length);
            }
        }

        public void Reset()
        {
            _length = 0;
            _accumulator = 0;
            _accumulated = 0;
        }

        public void Write(uint value, int count)
        {
            if (count == 0)
            {
                return;
            }

            _accumulator = (_accumulator << count) | (value & (count == 32 ? 0xFFFFFFFFu : (1u << count) - 1));
            _accumulated += count;
            if (_accumulated >= 32)
            {
                Drain();
            }
        }

        public void WriteSigned(int value, int count) => Write((uint)value, count);

        public void WriteUnary(uint zeros)
        {
            while (zeros >= 32)
            {
                Write(0, 32);
                zeros -= 32;
            }

            Write(1, (int)zeros + 1);
        }

        public void AlignToByte()
        {
            var pad = (8 - (_accumulated % 8)) % 8;
            Write(0, pad);
        }

        public byte[] ToArray() => Written.ToArray();

        private void Drain()
        {
            while (_accumulated >= 8)
            {
                if (_length == _buffer.Length)
                {
                    Array.Resize(ref _buffer, _buffer.Length * 2);
                }

                _accumulated -= 8;
                _buffer[_length++] = (byte)(_accumulator >> _accumulated);
            }

            _accumulator &= _accumulated == 0 ? 0 : (1UL << _accumulated) - 1;
        }
    }
}
