namespace JuChuang.Services;

/// <summary>
/// Pure geometry policy for the experimental non-SetParent Sidecar Dock mode.
/// Keeps the JNest sidebar magnetically aligned to the active native client's
/// visible DWM frame without reparenting, clipping, or hole-punching.
/// </summary>
public static class SidecarDockPolicy
{
    public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Math.Max(0, Right - Left);
        public int Height => Math.Max(0, Bottom - Top);
    }

    /// <summary>
    /// Computes the sidecar window's physical pixel rectangle docked cleanly to
    /// the left of <paramref name="clientVisibleFrame"/> (flipping to the right
    /// edge if docking on the left would push the sidecar off the monitor).
    /// </summary>
    public static PixelRect ComputeDockBounds(
        PixelRect clientVisibleFrame,
        int sidecarWidthPx,
        int gapPx,
        PixelRect monitorWorkArea,
        int minHeightPx = 360)
    {
        var width = Math.Max(48, sidecarWidthPx);
        var gap = Math.Max(0, gapPx);
        var workW = Math.Max(width, monitorWorkArea.Width);
        var workH = Math.Max(minHeightPx, monitorWorkArea.Height);

        var left = clientVisibleFrame.Left - gap - width;
        if (left < monitorWorkArea.Left)
        {
            var rightCandidate = clientVisibleFrame.Right + gap;
            if (rightCandidate + width <= monitorWorkArea.Right)
            {
                left = rightCandidate;
            }
            else
            {
                left = monitorWorkArea.Left;
            }
        }
        else if (left + width > monitorWorkArea.Right)
        {
            left = Math.Max(monitorWorkArea.Left, monitorWorkArea.Right - width);
        }

        var desiredHeight = Math.Clamp(clientVisibleFrame.Height, Math.Min(minHeightPx, workH), workH);
        var top = Math.Clamp(clientVisibleFrame.Top, monitorWorkArea.Top, Math.Max(monitorWorkArea.Top, monitorWorkArea.Bottom - desiredHeight));
        return new PixelRect(left, top, left + width, top + desiredHeight);
    }

    /// <summary>
    /// Computes the outer Win32 window rect (including invisible DWM resize borders)
    /// needed so that <paramref name="nextWindowRect"/> aligns its visible frame
    /// seamlessly with <paramref name="targetVisibleFrame"/> during in-place account switching.
    /// </summary>
    public static PixelRect ComputeAlignedWindowRect(
        PixelRect targetVisibleFrame,
        PixelRect nextWindowRect,
        PixelRect nextVisibleFrame)
    {
        var insetL = Math.Max(0, nextVisibleFrame.Left - nextWindowRect.Left);
        var insetT = Math.Max(0, nextVisibleFrame.Top - nextWindowRect.Top);
        var insetR = Math.Max(0, nextWindowRect.Right - nextVisibleFrame.Right);
        var insetB = Math.Max(0, nextWindowRect.Bottom - nextVisibleFrame.Bottom);

        var left = targetVisibleFrame.Left - insetL;
        var top = targetVisibleFrame.Top - insetT;
        var right = targetVisibleFrame.Right + insetR;
        var bottom = targetVisibleFrame.Bottom + insetB;
        return new PixelRect(left, top, Math.Max(left + 200, right), Math.Max(top + 200, bottom));
    }
}
