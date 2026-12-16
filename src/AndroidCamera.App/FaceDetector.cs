using AndroidCamera.Core.Video;
using Microsoft.ML.OnnxRuntime;

namespace AndroidCamera.App;

/// <summary>
/// The Ultra-Light-Fast-Generic-Face-Detector RFB-320 model (MIT) on the CPU, one thread: about 5 ms per detection.
/// Its output already holds the decoded boxes; <see cref="FaceDetection"/> keeps the confident ones.
/// </summary>
internal sealed class FaceDetector : IFaceDetector
{
    private static readonly string[] Inputs = ["input"], Outputs = ["scores", "boxes"];
    private static readonly long[] InputShape = [1, 3, FaceDetection.InputHeight, FaceDetection.InputWidth];
    private static readonly long[] ScoresShape = [1, FaceDetection.Anchors, 2], BoxesShape = [1, FaceDetection.Anchors, 4];
    private readonly InferenceSession _session;
    private readonly RunOptions _run = new();

    public FaceDetector()
    {
        using var options = new SessionOptions
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            // The model lists its weights as optional inputs too; ONNX Runtime warns about that once per weight.
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        _session = new InferenceSession(Path.Combine(AppContext.BaseDirectory, "Models", "face-detection-rfb-320.onnx"), options);
    }

    public void Detect(float[] input, float[] scores, float[] boxes)
    {
        using var image = OrtValue.CreateTensorValueFromMemory(input, InputShape);
        using var scoreValues = OrtValue.CreateTensorValueFromMemory(scores, ScoresShape);
        using var boxValues = OrtValue.CreateTensorValueFromMemory(boxes, BoxesShape);
        _session.Run(_run, Inputs, [image], Outputs, [scoreValues, boxValues]);
    }

    public void Dispose()
    {
        _session.Dispose();
        _run.Dispose();
    }
}
