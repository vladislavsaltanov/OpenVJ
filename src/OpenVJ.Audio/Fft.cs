using System.Numerics;

namespace OpenVJ.Audio;

/// <summary>
/// Radix-2 iterative complex FFT for the §13 analysis window (2048 points). Twiddle factors and the
/// bit-reversal permutation are derived once per instance, so <see cref="Forward"/> allocates nothing and
/// touches only the two caller-owned spans. Pure arithmetic: no SIMD intrinsics, no device, headless-testable.
/// </summary>
public sealed class Fft
{
    private readonly int _size;
    private readonly float[] _cosine;
    private readonly float[] _sine;
    private readonly int[] _bitReverse;

    /// <param name="size">Transform length; must be a power of two of at least 2.</param>
    public Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(size), size, "The FFT size must be a power of two of at least 2.");

        _size = size;
        int half = size >> 1;
        _cosine = new float[half];
        _sine = new float[half];

        // Forward transform twiddles: e^(-2*pi*i*k/N), k in [0, N/2). Every butterfly stage reuses them
        // with a stage-dependent index step, so one table serves all log2(N) stages.
        for (int k = 0; k < half; k++)
        {
            double angle = -2.0 * Math.PI * k / size;
            _cosine[k] = (float)Math.Cos(angle);
            _sine[k] = (float)Math.Sin(angle);
        }

        int bitCount = BitOperations.Log2((uint)size);
        _bitReverse = new int[size];
        for (int index = 0; index < size; index++)
            _bitReverse[index] = ReverseBits(index, bitCount);
    }

    /// <summary>[Query] Transform length; both spans handed to <see cref="Forward"/> must match it.</summary>
    public int Size => _size;

    /// <summary>
    /// [Command] In-place forward transform of complex input. The caller fills the bins itself; nothing is
    /// scaled, so a full-scale N-point DC input lands as N in bin 0.
    /// </summary>
    public void Forward(Span<float> real, Span<float> imaginary)
    {
        if (real.Length != _size)
            throw new ArgumentException($"The real span must hold exactly {_size} samples.", nameof(real));
        if (imaginary.Length != _size)
            throw new ArgumentException($"The imaginary span must hold exactly {_size} samples.", nameof(imaginary));

        Decimate(real, imaginary);
        Butterflies(real, imaginary);
    }

    // [Command] Bit-reversal permutation, applied as pairwise swaps so the permutation table is read once.
    private void Decimate(Span<float> real, Span<float> imaginary)
    {
        int[] bitReverse = _bitReverse;
        for (int index = 0; index < _size; index++)
        {
            int partner = bitReverse[index];
            if (partner <= index)
                continue;

            float temporary = real[index];
            real[index] = real[partner];
            real[partner] = temporary;

            temporary = imaginary[index];
            imaginary[index] = imaginary[partner];
            imaginary[partner] = temporary;
        }
    }

    // [Command] Iterative Cooley-Tukey: stage length doubles, twiddle stride halves, one pass over memory.
    // Bottleneck: N/2 * log2(N) butterflies (11 264 at N = 2048). At the analyzer's 93.75 frames/s that is
    // ~1.06 M butterflies/s, small against a 60 fps budget but the only loop in this library worth vectorising
    // (Vector<float> over the k index, or TensorPrimitives once the dependency is accepted).
    private void Butterflies(Span<float> real, Span<float> imaginary)
    {
        float[] cosine = _cosine;
        float[] sine = _sine;

        for (int length = 2; length <= _size; length <<= 1)
        {
            int half = length >> 1;
            int stride = _size / length;

            for (int start = 0; start < _size; start += length)
            {
                for (int k = 0; k < half; k++)
                {
                    int twiddle = k * stride;
                    float cosineValue = cosine[twiddle];
                    float sineValue = sine[twiddle];

                    int low = start + k;
                    int high = low + half;
                    float highReal = real[high];
                    float highImaginary = imaginary[high];

                    float productReal = cosineValue * highReal - sineValue * highImaginary;
                    float productImaginary = cosineValue * highImaginary + sineValue * highReal;

                    real[high] = real[low] - productReal;
                    imaginary[high] = imaginary[low] - productImaginary;
                    real[low] += productReal;
                    imaginary[low] += productImaginary;
                }
            }
        }
    }

    private static int ReverseBits(int value, int bitCount)
    {
        int reversed = 0;
        for (int bit = 0; bit < bitCount; bit++)
        {
            reversed = (reversed << 1) | (value & 1);
            value >>= 1;
        }

        return reversed;
    }
}
