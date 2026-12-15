using System.Diagnostics;
using AndroidCamera.Core.Video;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;

namespace AndroidCamera.App;

internal sealed class SelfieSegmenter : IPersonSegmenter
{
    private const int MaskWidth = 256, MaskHeight = 144, ExpectedPixels = MaskWidth * MaskHeight;
    private static readonly string[] Inputs = ["pixel_values"], Outputs = ["alphas"];
    private static readonly long[] InputShape = [1, 3, MaskHeight, MaskWidth];
    private static readonly long[] OutputShape = [1, 1, MaskHeight, MaskWidth];

    private readonly ILogger<SelfieSegmenter> _log;
    private readonly object _gate = new();
    private readonly InferenceSession _session;
    private readonly RunOptions _run;
    private bool _disposed;

    public SelfieSegmenter(ILogger<SelfieSegmenter> log)
    {
        _log = log;
        var modelPath = Path.Combine(AppContext.BaseDirectory, "Models", "landscape.onnx");
        var sw = Stopwatch.StartNew();
        try
        {
            var env = OrtEnv.Instance();
            var ortVersion = env.GetVersionString();
            var availableProviders = string.Join(", ", env.GetAvailableProviders());
            _log.LogInformation(
                "Loading background segmentation model {ModelPath} (ONNX Runtime {OrtVersion}, available providers: {AvailableProviders})",
                modelPath, ortVersion, availableProviders);

            using var options = new SessionOptions
            {
                IntraOpNumThreads = 1,
                InterOpNumThreads = 1,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            };
            options.AppendExecutionProvider_CPU(1);
            var session = new InferenceSession(modelPath, options);
            try
            {
                _run = new RunOptions();
                _session = session;
            }
            catch
            {
                session.Dispose();
                throw;
            }

            _log.LogInformation(
                "Background segmentation model loaded in {ElapsedMs:0} ms (provider: CPUExecutionProvider)",
                sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception e)
        {
            _log.LogError(e, "Failed to load background segmentation model from {ModelPath}", modelPath);
            throw;
        }
    }

    public void Predict(float[] rgb, float[] foreground)
    {
        ArgumentNullException.ThrowIfNull(rgb);
        ArgumentNullException.ThrowIfNull(foreground);
        if (rgb.Length < 3 * ExpectedPixels)
            throw new ArgumentException($"Expected at least {3 * ExpectedPixels} RGB floats, got {rgb.Length}.", nameof(rgb));
        if (foreground.Length < ExpectedPixels)
            throw new ArgumentException($"Expected at least {ExpectedPixels} foreground floats, got {foreground.Length}.", nameof(foreground));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var input = OrtValue.CreateTensorValueFromMemory(rgb, InputShape);
            using var output = OrtValue.CreateTensorValueFromMemory(foreground, OutputShape);
            _session.Run(_run, Inputs, [input], Outputs, [output]);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _session.Dispose();
            _run.Dispose();
            _log.LogInformation("Background segmentation session disposed");
        }
    }
}
