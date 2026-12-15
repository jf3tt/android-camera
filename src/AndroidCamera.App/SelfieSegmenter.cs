using AndroidCamera.Core.Video;
using Microsoft.ML.OnnxRuntime;

namespace AndroidCamera.App;

internal sealed class SelfieSegmenter : IPersonSegmenter
{
    private static readonly string[] Inputs = ["pixel_values"], Outputs = ["alphas"];
    private readonly InferenceSession _session;
    private readonly RunOptions _run = new();

    public SelfieSegmenter()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        _session = new InferenceSession(Path.Combine(AppContext.BaseDirectory, "Models", "landscape.onnx"), options);
    }

    public void Predict(float[] rgb, float[] foreground)
    {
        using var input = OrtValue.CreateTensorValueFromMemory(rgb, [1, 3, 144, 256]);
        using var output = OrtValue.CreateTensorValueFromMemory(foreground, [1, 1, 144, 256]);
        _session.Run(_run, Inputs, [input], Outputs, [output]);
    }

    public void Dispose()
    {
        _session.Dispose();
        _run.Dispose();
    }
}
