namespace AgyClip.Models;

public readonly record struct OcrRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

public sealed record OcrWordBox(string Text, OcrRect Bounds);

public sealed record OcrLineBox(string Text, OcrRect Bounds, IReadOnlyList<OcrWordBox> Words);

public sealed record OcrRecognitionResult(
    bool IsAvailable,
    string? ErrorKey,
    IReadOnlyList<OcrLineBox> Lines);

public sealed record BigBangToken(
    int Index,
    int LineIndex,
    string Text,
    bool IsCjk,
    OcrRect Bounds);
