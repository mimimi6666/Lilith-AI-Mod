using System;

namespace LilithTextInjector;

// Work-area coordinates are already in Unity client pixels (bottom left origin).
// Keep the background fullscreen, but measure the text and controls on one monitor.
internal readonly record struct ConversationHistoryFrame(
    int ScreenWidth, int ScreenHeight, float Left, float Bottom, float Right, float Top, float Scale)
{
    internal static ConversationHistoryFrame Resolve(
        int screenWidth, int screenHeight, float left, float bottom, float width, float height,
        bool fullMonitor = false)
    {
        screenWidth = Math.Max(1, screenWidth);
        screenHeight = Math.Max(1, screenHeight);
        // RequestFullMonitor takes effect on a later native frame. While the
        // window is still cropped, the requested monitor can extend beyond
        // both edges. Do not let that temporary crop define the font scale.
        var right = left + width;
        var top = bottom + height;
        if (!fullMonitor)
        {
            left = Math.Clamp(left, 0f, screenWidth);
            bottom = Math.Clamp(bottom, 0f, screenHeight);
            right = Math.Clamp(right, 0f, screenWidth);
            top = Math.Clamp(top, 0f, screenHeight);
        }
        if (!float.IsFinite(right - left) || !float.IsFinite(top - bottom)
            || right - left < 1f || top - bottom < 1f)
        {
            left = bottom = 0f;
            right = screenWidth;
            top = screenHeight;
        }

        width = right - left;
        height = top - bottom;
        // Match the old 1920x1080 geometric mean on larger displays. Avoid
        // reducing an 18-unit font to 12 px on laptops. Keep at least 800x540
        // logical units for the title, paging buttons and square close target.
        var scale = Math.Max(1f, (float)Math.Sqrt(width / 1920f * (height / 1080f)));
        scale = Math.Min(scale, Math.Min(width / 800f, height / 540f));
        return new ConversationHistoryFrame(
            screenWidth, screenHeight, left / screenWidth, bottom / screenHeight,
            right / screenWidth, top / screenHeight, scale);
    }

    internal static float PreserveScroll(float position, float oldContentHeight, float oldViewportHeight)
        => oldContentHeight > oldViewportHeight && float.IsFinite(position)
            ? Math.Clamp(position, 0f, 1f)
            : 0f;
}

internal readonly struct ConversationHistoryViewportLayout
{
    internal const float MaximumContentWidth = 1120f;
    internal const float MaximumContentFraction = 0.82f;
    internal const float MaximumCloseButtonSize = 44f;
    internal const float CloseButtonCenterY = 0.9325f;
    private const float FallbackCanvasWidth = 1920f;

    internal float ContentLeft { get; }
    internal float ContentRight { get; }
    internal float TitleRight { get; }
    internal float NewerButtonRight { get; }
    internal float OlderButtonLeft { get; }
    internal float CloseButtonLeft { get; }
    internal float CloseButtonSize { get; }
    internal float CloseButtonFontSize => CloseButtonSize * (24f / MaximumCloseButtonSize);
    internal float FooterLeft { get; }
    internal float FooterRight { get; }

    private ConversationHistoryViewportLayout(
        float contentLeft,
        float contentRight,
        float titleRight,
        float newerButtonRight,
        float olderButtonLeft,
        float closeButtonLeft,
        float closeButtonSize,
        float footerLeft,
        float footerRight)
    {
        ContentLeft = contentLeft;
        ContentRight = contentRight;
        TitleRight = titleRight;
        NewerButtonRight = newerButtonRight;
        OlderButtonLeft = olderButtonLeft;
        CloseButtonLeft = closeButtonLeft;
        CloseButtonSize = closeButtonSize;
        FooterLeft = footerLeft;
        FooterRight = footerRight;
    }

    internal static ConversationHistoryViewportLayout Resolve(float canvasWidth)
    {
        var safeCanvasWidth = float.IsFinite(canvasWidth) && canvasWidth >= 1f
            ? canvasWidth
            : FallbackCanvasWidth;
        var contentFraction = Math.Min(
            MaximumContentFraction,
            MaximumContentWidth / safeCanvasWidth);
        var contentLeft = (1f - contentFraction) * 0.5f;
        var contentRight = 1f - contentLeft;
        var gap = Math.Min(0.012f, contentFraction * 0.02f);
        var primaryButtonWidth = Math.Min(0.185f, contentFraction * 0.24f);
        // Size in canvas units, not a screen percentage: the close target must
        // stay square and proportionate on wide monitors. Bound tiny canvases.
        var closeButtonWidth = Math.Min(
            MaximumCloseButtonSize / safeCanvasWidth,
            contentFraction * 0.10f);

        return new ConversationHistoryViewportLayout(
            contentLeft,
            contentRight,
            contentRight - closeButtonWidth - gap,
            contentLeft + primaryButtonWidth,
            contentRight - primaryButtonWidth,
            contentRight - closeButtonWidth,
            closeButtonWidth * safeCanvasWidth,
            contentLeft + primaryButtonWidth + gap,
            contentRight - primaryButtonWidth - gap);
    }
}
