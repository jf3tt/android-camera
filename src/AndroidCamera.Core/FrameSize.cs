namespace AndroidCamera.Core;

/// <summary>An output size the virtual camera supports.</summary>
public readonly record struct FrameSize(int Width, int Height)
{
    public int FrameBytes => Width * Height * 3;

    public static bool TryParse(string? text, out FrameSize size)
    {
        switch (text)
        {
            case "1280x720": size = new(1280, 720); return true;
            case "1920x1080": size = new(1920, 1080); return true;
            default: size = default; return false;
        }
    }

    /// <summary>Accepts only the output sizes the virtual camera supports.</summary>
    public static FrameSize Parse(string? text) =>
        TryParse(text, out var size) ? size : throw new CameraException(CameraError.InvalidPrefs, $"unsupported size \"{text}\"");

    public override string ToString() => $"{Width}x{Height}";
}
