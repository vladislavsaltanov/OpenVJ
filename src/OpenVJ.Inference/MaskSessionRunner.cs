using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace OpenVJ.Inference;

/// <summary>
/// Pre-allocated inference runner shared by <see cref="OrtMaskSource"/> and <see cref="EpBenchmark"/>:
/// runs one initial RVM warmup (<c>r1i..r4i = [1,1,1,1]</c>) to discover static output shapes, then creates both
/// ping-pong <see cref="FixedBufferOnnxValue"/> banks once so steady-state steps and <see cref="Reset"/> incur zero
/// managed/ORT wrapper allocations and never re-trigger DirectML shape recompilation.
/// </summary>
internal sealed class MaskSessionRunner : IDisposable
{
    private readonly InferenceSession _session;
    private readonly ModelContract _contract;
    private readonly int _inputSize;
    private readonly int _pixels;

    private readonly float[] _srcBuffer;
    private readonly float[] _dsBuffer;
    private readonly float[] _phaBuffer;
    private readonly FixedBufferOnnxValue _srcValue;
    private readonly FixedBufferOnnxValue? _dsValue;
    private readonly FixedBufferOnnxValue _phaValue;

    private readonly string[] _inputNames;
    private readonly string[] _outputNames;
    private readonly FixedBufferOnnxValue[] _inputsEven;
    private readonly FixedBufferOnnxValue[] _outputsEven;
    private readonly FixedBufferOnnxValue[]? _inputsOdd;
    private readonly FixedBufferOnnxValue[]? _outputsOdd;

    private readonly float[][]? _rBankA;
    private readonly float[][]? _rBankB;
    private readonly FixedBufferOnnxValue[]? _rInputsA;
    private readonly FixedBufferOnnxValue[]? _rInputsB;
    private readonly FixedBufferOnnxValue[]? _rOutputsA;
    private readonly FixedBufferOnnxValue[]? _rOutputsB;

    private int _bankParity;
    private bool _disposed;

    public MaskSessionRunner(InferenceSession session, int inputSize, float downsampleRatio)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        if (inputSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(inputSize), inputSize, "Input size must be positive.");

        _contract = ModelContract.Detect(session);
        _inputSize = inputSize;
        _pixels = inputSize * inputSize;

        _srcBuffer = new float[_pixels * 3];
        _phaBuffer = new float[_pixels];
        _srcValue = FixedBufferOnnxValue.CreateFromTensor(
            new DenseTensor<float>(_srcBuffer.AsMemory(), new[] { 1, 3, inputSize, inputSize }));
        _phaValue = FixedBufferOnnxValue.CreateFromTensor(
            new DenseTensor<float>(_phaBuffer.AsMemory(), new[] { 1, 1, inputSize, inputSize }));

        if (_contract.Kind == MaskModelKind.Rvm)
        {
            _dsBuffer = [downsampleRatio];
            _dsValue = FixedBufferOnnxValue.CreateFromTensor(
                new DenseTensor<float>(_dsBuffer.AsMemory(), new[] { 1 }));

            int[][] stateShapes = WarmupDiscoverStateShapes(session, inputSize, downsampleRatio);
            _rBankA = new float[4][];
            _rBankB = new float[4][];
            _rInputsA = new FixedBufferOnnxValue[4];
            _rInputsB = new FixedBufferOnnxValue[4];
            _rOutputsA = new FixedBufferOnnxValue[4];
            _rOutputsB = new FixedBufferOnnxValue[4];

            for (int i = 0; i < 4; i++)
            {
                int count = ElementCount(stateShapes[i]);
                _rBankA[i] = new float[count];
                _rBankB[i] = new float[count];
                _rInputsA[i] = FixedBufferOnnxValue.CreateFromTensor(new DenseTensor<float>(_rBankA[i].AsMemory(), stateShapes[i]));
                _rInputsB[i] = FixedBufferOnnxValue.CreateFromTensor(new DenseTensor<float>(_rBankB[i].AsMemory(), stateShapes[i]));
                _rOutputsA[i] = FixedBufferOnnxValue.CreateFromTensor(new DenseTensor<float>(_rBankA[i].AsMemory(), stateShapes[i]));
                _rOutputsB[i] = FixedBufferOnnxValue.CreateFromTensor(new DenseTensor<float>(_rBankB[i].AsMemory(), stateShapes[i]));
            }

            _inputNames = ModelContract.RvmInputNames;
            _outputNames = ModelContract.RvmOutputNames;
            _inputsEven = [_srcValue, _rInputsA[0], _rInputsA[1], _rInputsA[2], _rInputsA[3], _dsValue];
            _outputsEven = [_phaValue, _rOutputsB[0], _rOutputsB[1], _rOutputsB[2], _rOutputsB[3]];
            _inputsOdd = [_srcValue, _rInputsB[0], _rInputsB[1], _rInputsB[2], _rInputsB[3], _dsValue];
            _outputsOdd = [_phaValue, _rOutputsA[0], _rOutputsA[1], _rOutputsA[2], _rOutputsA[3]];
        }
        else
        {
            _dsBuffer = Array.Empty<float>();
            _inputNames = [_contract.ImageInputName];
            _outputNames = [_contract.AlphaOutputName];
            _inputsEven = [_srcValue];
            _outputsEven = [_phaValue];
        }
    }

    public ModelContract Contract => _contract;

    public float[] SrcBuffer => _srcBuffer;

    /// <summary>[Command] Clears both recurrent state banks in place while preserving static tensor shapes.</summary>
    public void ResetState()
    {
        if (_rBankA is not null && _rBankB is not null)
        {
            for (int i = 0; i < 4; i++)
            {
                Array.Clear(_rBankA[i]);
                Array.Clear(_rBankB[i]);
            }
        }

        _bankParity = 0;
    }

    /// <summary>[Command] Runs one inference step into the reused output buffer with zero heap allocations.</summary>
    public ReadOnlySpan<float> RunStep(bool resetState = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (resetState)
            ResetState();

        if (_contract.Kind == MaskModelKind.Rvm && _inputsOdd is not null && _outputsOdd is not null)
        {
            FixedBufferOnnxValue[] inputs = _bankParity == 0 ? _inputsEven : _inputsOdd;
            FixedBufferOnnxValue[] outputs = _bankParity == 0 ? _outputsEven : _outputsOdd;
            _session.Run(_inputNames, inputs, _outputNames, outputs);
            _bankParity ^= 1;
        }
        else
        {
            _session.Run(_inputNames, _inputsEven, _outputNames, _outputsEven);
        }

        return _phaBuffer.AsSpan(0, _pixels);
    }

    /// <summary>[Query] True when all alpha pixels and active recurrent outputs are finite (no NaN/Inf).</summary>
    public bool AreOutputsFinite()
    {
        for (int i = 0; i < _phaBuffer.Length; i++)
        {
            if (!float.IsFinite(_phaBuffer[i]))
                return false;
        }

        if (_rBankA is null || _rBankB is null)
            return true;

        // After flipping _bankParity at end of RunStep, _bankParity == 1 means _outputsEven just wrote to _rBankB.
        float[][] lastOutputs = _bankParity == 1 ? _rBankB : _rBankA;
        for (int s = 0; s < 4; s++)
        {
            float[] state = lastOutputs[s];
            for (int i = 0; i < state.Length; i++)
            {
                if (!float.IsFinite(state[i]))
                    return false;
            }
        }

        return true;
    }

    /// <summary>[Query] Computes variance across active R8/alpha and recurrent outputs to detect collapsed dead models.</summary>
    public bool HasNonZeroResponse()
    {
        if (HasSpread(_phaBuffer))
            return true;

        if (_rBankA is null || _rBankB is null)
            return false;

        float[][] lastOutputs = _bankParity == 1 ? _rBankB : _rBankA;
        for (int s = 0; s < 4; s++)
        {
            if (HasSpread(lastOutputs[s]))
                return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _srcValue.Dispose();
        _dsValue?.Dispose();
        _phaValue.Dispose();

        DisposeBank(_rInputsA);
        DisposeBank(_rInputsB);
        DisposeBank(_rOutputsA);
        DisposeBank(_rOutputsB);
    }

    private static int[][] WarmupDiscoverStateShapes(InferenceSession session, int inputSize, float downsampleRatio)
    {
        float[] zeroSrc = new float[inputSize * inputSize * 3];
        for (int i = 0; i < zeroSrc.Length; i++)
            zeroSrc[i] = (i % 251) * (1f / 250f);

        float[] zeroState = [0f];
        float[] ds = [downsampleRatio];
        int[] initShape = [1, 1, 1, 1];

        NamedOnnxValue[] warmupInputs =
        [
            NamedOnnxValue.CreateFromTensor("src", new DenseTensor<float>(zeroSrc, [1, 3, inputSize, inputSize])),
            NamedOnnxValue.CreateFromTensor("r1i", new DenseTensor<float>(zeroState, initShape)),
            NamedOnnxValue.CreateFromTensor("r2i", new DenseTensor<float>(zeroState, initShape)),
            NamedOnnxValue.CreateFromTensor("r3i", new DenseTensor<float>(zeroState, initShape)),
            NamedOnnxValue.CreateFromTensor("r4i", new DenseTensor<float>(zeroState, initShape)),
            NamedOnnxValue.CreateFromTensor("downsample_ratio", new DenseTensor<float>(ds, [1])),
        ];

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> warmupOutputs =
            session.Run(warmupInputs, ModelContract.RvmOutputNames);

        int[][] shapes = new int[4][];
        for (int i = 0; i < 4; i++)
        {
            Tensor<float> t = warmupOutputs.ElementAt(i + 1).AsTensor<float>();
            shapes[i] = [.. t.Dimensions];
        }

        return shapes;
    }

    private static int ElementCount(int[] shape)
    {
        int total = 1;
        for (int i = 0; i < shape.Length; i++)
            total = checked(total * Math.Max(1, shape[i]));
        return total;
    }

    private static bool HasSpread(float[] values)
    {
        if (values.Length == 0)
            return false;

        float min = values[0];
        float max = values[0];
        for (int i = 1; i < values.Length; i++)
        {
            float v = values[i];
            if (v < min) min = v;
            if (v > max) max = v;
            if (max - min > 1e-4f)
                return true;
        }

        return false;
    }

    private static void DisposeBank(FixedBufferOnnxValue[]? bank)
    {
        if (bank is null)
            return;

        for (int i = 0; i < bank.Length; i++)
            bank[i].Dispose();
    }
}
