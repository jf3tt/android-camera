namespace AndroidCamera.Core.Video;

/// <summary>
/// How the YCbCr samples of a stream turn into RGB: the matrix (BT.601 or BT.709) and whether the samples use the limited
/// (16-235/240) or the full (0-255) range. It comes from the stream's own SPS (VUI video signal type), never from what a decoder
/// happens to report, so every frame and every decoder converts the same way. Without VUI the default is BT.601 limited range,
/// which is also what ffmpeg (swscale) assumes for an untagged stream.
/// </summary>
public readonly record struct YuvColorSpace(bool Bt709, bool FullRange)
{
    public static readonly YuvColorSpace Default = new(false, false);

    /// <summary>
    /// The colour space a VUI describes. <paramref name="matrixCoefficients"/> is H.264 Table E-5: 1 is BT.709; 5 and 6 are BT.601;
    /// 7 (SMPTE 240M) and 9/10 (BT.2020) are closest to BT.709; anything else, 2 (unspecified) included, falls back to BT.601.
    /// </summary>
    public static YuvColorSpace FromVui(int? matrixCoefficients, bool fullRange) =>
        new(matrixCoefficients is 1 or 7 or 9 or 10, fullRange);

    public override string ToString() => (Bt709 ? "BT.709" : "BT.601") + (FullRange ? " full range" : " limited range");
}
