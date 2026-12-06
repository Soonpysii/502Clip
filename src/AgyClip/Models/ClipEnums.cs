namespace AgyClip.Models;

public enum ClipContentType
{
    Text = 0,
    Code = 1,
    Image = 2,
    Files = 3,
    RichText = 4,
    Custom = 5
}

public enum PinScope
{
    None = 0,
    AppPinned = 1,
    GlobalPinned = 2
}

public enum ViewScopeMode
{
    CurrentApp = 0,
    GlobalSnippets = 1,
    AllHistory = 2,
    ScreenshotHistory = 3
}

public enum DockEdge
{
    None = 0,
    Left = 1,
    Right = 2,
    Top = 3
}

public enum WindowDisplayMode
{
    Standard = 0,
    CompactHorizontal = 1,
    CompactVertical = 2
}
