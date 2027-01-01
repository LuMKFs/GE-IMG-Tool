using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace GE_IMG_Tool.Lpgs.Neural;

internal sealed record Features(int Width, int Height, int Channels, float[] Values)
{
    // Overlapping 3x3 max pool, stride 2, no padding.
    internal Features Pool(CancellationToken ct)
    {
        int w = (Width - 1) / 2, h = (Height - 1) / 2, c = Channels;
        var result = new float[w * h * c];
        int row = Width * c;
        ref float src = ref MemoryMarshal.GetArrayDataReference(Values);
        ref float dst = ref MemoryMarshal.GetArrayDataReference(result);
        for (int y = 0; y < h; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int start = 2 * (y * row + x * c);
                for (int channel = 0; channel < c; channel += 8)
                {
                    var best = Vector256<float>.Zero;
                    for (int k = 0; k < 3; k++)
                    {
                        int i = start + channel + k * row;
                        best = Vector256.Max(best, Vector256.LoadUnsafe(ref src, (nuint)i));
                        best = Vector256.Max(best, Vector256.LoadUnsafe(ref src, (nuint)(i + c)));
                        best = Vector256.Max(best, Vector256.LoadUnsafe(ref src, (nuint)(i + 2 * c)));
                    }
                    best.StoreUnsafe(ref dst, (nuint)((y * w + x) * c + channel));
                }
            }
        }
        return new Features(w, h, c, result);
    }

    // Compute the weighted squared distance between unit feature vectors at every position.
    internal double Distance(Features other, float[] linear, CancellationToken ct)
    {
        double total = 0;
        ref float a = ref MemoryMarshal.GetArrayDataReference(Values);
        ref float b = ref MemoryMarshal.GetArrayDataReference(other.Values);
        ref float w = ref MemoryMarshal.GetArrayDataReference(linear);
        for (int i = 0; i < Width * Height * Channels; i += Channels)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            var aa = Vector256<float>.Zero;
            var bb = Vector256<float>.Zero;
            for (int p = i; p < i + Channels; p += 8)
            {
                var x = Vector256.LoadUnsafe(ref a, (nuint)p);
                var y = Vector256.LoadUnsafe(ref b, (nuint)p);
                aa = Vector256.MultiplyAddEstimate(x, x, aa);
                bb = Vector256.MultiplyAddEstimate(y, y, bb);
            }
            var ia = Vector256.Create(1f / (MathF.Sqrt(Vector256.Sum(aa)) + 1e-10f));
            var ib = Vector256.Create(1f / (MathF.Sqrt(Vector256.Sum(bb)) + 1e-10f));
            var sum = Vector256<float>.Zero;
            for (int k = 0; k < Channels; k += 8)
            {
                var d = Vector256.LoadUnsafe(ref a, (nuint)(i + k)) * ia
                      - Vector256.LoadUnsafe(ref b, (nuint)(i + k)) * ib;
                sum = Vector256.MultiplyAddEstimate(d * d, Vector256.LoadUnsafe(ref w, (nuint)k), sum);
            }
            total += Vector256.Sum(sum);
        }
        return total / (Width * Height);
    }
}

/// <summary>Fixed AlexNet convolution followed by ReLU. All layers output a multiple of 16 channels.</summary>
internal sealed class ConvLayer
{
    private const int Tile = 16;
    private readonly int _kernel, _stride, _padding, _depth, _channels;
    private readonly float[] _kernelBlocks, _bias;
    internal float[] Linear { get; }

    internal ConvLayer(BinaryReader file, int inputs, int outputs, int kernel, int stride, int padding)
    {
        _kernel = kernel;
        _stride = stride;
        _padding = padding;
        _depth = inputs * kernel * kernel;
        _channels = outputs;
        _kernelBlocks = new float[_depth * outputs];
        var raw = Read(file, _kernelBlocks.Length);
        // Block by 16 output channels. A matrix row contains one input pixel/channel
        // multiplied into two vectors of outputs. Reuse it for four spatial points.
        for (int k = 0; k < outputs; k += 16)
            for (int d = 0; d < _depth; d++)
                raw.AsSpan(d * outputs + k, 16).CopyTo(_kernelBlocks.AsSpan(k * _depth + d * 16));
        _bias = Read(file, outputs);
        Linear = Read(file, outputs);
    }

    private static float[] Read(BinaryReader reader, int count)
    {
        var values = new float[count];
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }

    internal Features Forward(Features input, CancellationToken ct)
    {
        int w = 1 + (input.Width + 2 * _padding - _kernel) / _stride;
        int h = 1 + (input.Height + 2 * _padding - _kernel) / _stride;
        int n = w * h;
        // Only complete 4-point blocks are computed. Ignore the final padding on return.
        var data = new float[((n + 3) & ~3) * _channels];
        int tiles = (n + Tile - 1) / Tile;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = n <= 256 ? 1 : Math.Min(Environment.ProcessorCount, 12),
            CancellationToken = ct
        };
        Parallel.For(0, tiles, options, () => ArrayPool<float>.Shared.Rent(Tile * _depth),
            (t, _, work) =>
            {
                int start = t * Tile;
                int count = Math.Min(Tile, n - start);
                for (int p = 0; p < count; p++)
                    Gather(input, (start+p) % w, (start+p) / w, work.AsSpan(p * _depth, _depth));
                if (count % 4 != 0) work.AsSpan(count * _depth, (4 - count % 4) * _depth).Clear();
                for (int k = 0; k < _channels; k += 16)
                {
                    ct.ThrowIfCancellationRequested();
                    for (int p = 0; p < count; p += 4)
                        Multiply4(work, p * _depth, data, (start + p) * _channels, k);
                }
                return work;
            }, work => ArrayPool<float>.Shared.Return(work));
        return new Features(w, h, _channels, data);
    }

    private void Gather(Features input, int x, int y, Span<float> patch)
    {
        int left = x * _stride - _padding, top = y * _stride - _padding;
        int skip = Math.Max(-left, 0), start = Math.Max(left, 0);
        int count = Math.Min(input.Width, left + _kernel) - start;
        int c = input.Channels, row = _kernel * c;
        if (count != _kernel || top < 0 || top + _kernel > input.Height) patch.Clear();
        for (int k = 0; k < _kernel; k++)
        {
            int sy = top + k;
            if ((uint)sy >= (uint)input.Height) continue;
            input.Values.AsSpan((sy * input.Width + start) * c, count * c)
                .CopyTo(patch.Slice(k * row + skip * c));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Multiply4(float[] patches, int offset, float[] output, int dst, int k)
    {
        int depth = _depth;
        ref float x = ref patches[offset];
        ref float w = ref _kernelBlocks[k * depth];
        ref float y = ref output[dst + k];
        var a0 = Vector256.LoadUnsafe(ref _bias[k]);
        var a1 = Vector256.LoadUnsafe(ref _bias[k + 8]);
        var b0 = a0; var c0 = a0; var d0 = a0;
        var b1 = a1; var c1 = a1; var d1 = a1;
        for (int i = 0; i < depth; i++)
        {
            var lo = Vector256.LoadUnsafe(ref w, (nuint)(16 * i));
            var hi = Vector256.LoadUnsafe(ref w, (nuint)(16 * i + 8));
            var a = Vector256.Create(Unsafe.Add(ref x, i));
            a0 = Vector256.MultiplyAddEstimate(a, lo, a0);
            a1 = Vector256.MultiplyAddEstimate(a, hi, a1);
            var b = Vector256.Create(Unsafe.Add(ref x, i + depth));
            b0 = Vector256.MultiplyAddEstimate(b, lo, b0);
            b1 = Vector256.MultiplyAddEstimate(b, hi, b1);
            var c = Vector256.Create(Unsafe.Add(ref x, i + depth * 2));
            c0 = Vector256.MultiplyAddEstimate(c, lo, c0);
            c1 = Vector256.MultiplyAddEstimate(c, hi, c1);
            var d = Vector256.Create(Unsafe.Add(ref x, i + depth * 3));
            d0 = Vector256.MultiplyAddEstimate(d, lo, d0);
            d1 = Vector256.MultiplyAddEstimate(d, hi, d1);
        }
        Store(ref y, 0, a0, a1);
        Store(ref y, _channels, b0, b1);
        Store(ref y, 2 * _channels, c0, c1);
        Store(ref y, 3 * _channels, d0, d1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(ref float data, int offset, Vector256<float> low, Vector256<float> high)
    {
        Vector256.Max(low, Vector256<float>.Zero).StoreUnsafe(ref data, (nuint)offset);
        Vector256.Max(high, Vector256<float>.Zero).StoreUnsafe(ref data, (nuint)(offset + 8));
    }
}
