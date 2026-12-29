namespace RemoteAdminTool.Viewer.RemoteDesktop;

/// <summary>
/// Pure aspect-ratio-preserving coordinate mapper for the Remote Desktop viewport.
/// Given a Uniform-stretched image inside an arbitrary Viewer viewport, computes the rendered
/// rectangle (accounting for horizontal or vertical letterboxing) and maps Viewer pointer
/// coordinates accurately to remote desktop pixel coordinates.
/// </summary>
public static class RemoteDesktopViewportMapper
{
    public readonly record struct RenderedRect(double OffsetX, double OffsetY, double Width, double Height);

    public static RenderedRect ComputeUniformRect(
        double viewportWidth,
        double viewportHeight,
        int desktopWidth,
        int desktopHeight)
    {
        if (viewportWidth <= 0 || viewportHeight <= 0 || desktopWidth <= 0 || desktopHeight <= 0)
            return new RenderedRect(0, 0, 0, 0);

        double viewAspect = viewportWidth / viewportHeight;
        double deskAspect = (double)desktopWidth / desktopHeight;

        double renderW, renderH, offsetX, offsetY;
        if (viewAspect > deskAspect)
        {
            // Pillarbox (bars on left/right)
            renderH = viewportHeight;
            renderW = viewportHeight * deskAspect;
            offsetX = (viewportWidth - renderW) * 0.5;
            offsetY = 0;
        }
        else
        {
            // Letterbox (bars on top/bottom)
            renderW = viewportWidth;
            renderH = viewportWidth / deskAspect;
            offsetX = 0;
            offsetY = (viewportHeight - renderH) * 0.5;
        }

        return new RenderedRect(offsetX, offsetY, renderW, renderH);
    }

    /// <summary>
    /// Maps a Viewer point relative to the viewport container into remote desktop pixel coordinates.
    /// Returns false if the point lies outside the rendered desktop image (e.g., in letterbox bars).
    /// </summary>
    public static bool TryMapPoint(
        double viewX,
        double viewY,
        double viewportWidth,
        double viewportHeight,
        int desktopWidth,
        int desktopHeight,
        out int remoteX,
        out int remoteY)
    {
        remoteX = 0;
        remoteY = 0;

        var rect = ComputeUniformRect(viewportWidth, viewportHeight, desktopWidth, desktopHeight);
        if (rect.Width <= 0 || rect.Height <= 0)
            return false;

        double relX = viewX - rect.OffsetX;
        double relY = viewY - rect.OffsetY;
        if (relX < 0 || relY < 0 || relX > rect.Width || relY > rect.Height)
            return false;

        remoteX = Math.Clamp((int)Math.Round(relX / rect.Width * (desktopWidth - 1)), 0, desktopWidth - 1);
        remoteY = Math.Clamp((int)Math.Round(relY / rect.Height * (desktopHeight - 1)), 0, desktopHeight - 1);
        return true;
    }
}
