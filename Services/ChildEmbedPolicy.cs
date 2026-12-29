namespace JuChuang.Services;

/// <summary>
/// Pure Win32 style and message-packing policy for true cross-process
/// SetParent + WS_CHILD hosting (eliminating floating top-level overlays,
/// GDI hole-punching, and inactive grey WeChat 4.x chrome).
/// </summary>
public static class ChildEmbedPolicy
{
    public static IntPtr CreateChildStyle(IntPtr originalStyle)
    {
        var raw = originalStyle.ToInt64();
        const long strip = NativeMethods.WS_POPUP
            | NativeMethods.WS_CAPTION
            | NativeMethods.WS_THICKFRAME
            | NativeMethods.WS_SYSMENU
            | NativeMethods.WS_MINIMIZEBOX
            | NativeMethods.WS_BORDER
            | NativeMethods.WS_DLGFRAME
            | NativeMethods.WS_MINIMIZE
            | NativeMethods.WS_MAXIMIZE;
        var child = (raw & ~strip)
            | NativeMethods.WS_CHILD
            | NativeMethods.WS_VISIBLE
            | NativeMethods.WS_MAXIMIZEBOX;
        return new IntPtr(unchecked((nint)child));
    }

    public static IntPtr CreateChildExtendedStyle(IntPtr originalExStyle)
    {
        var raw = originalExStyle.ToInt64();
        const long strip = NativeMethods.WS_EX_APPWINDOW
            | NativeMethods.WS_EX_WINDOWEDGE
            | NativeMethods.WS_EX_CLIENTEDGE
            | NativeMethods.WS_EX_DLGMODALFRAME
            | NativeMethods.WS_EX_STATICEDGE
            | NativeMethods.WS_EX_TOPMOST;
        return new IntPtr(unchecked((nint)(raw & ~strip)));
    }

    public static IntPtr CreateRestoredTopLevelStyle(IntPtr originalStyle)
    {
        var raw = originalStyle.ToInt64();
        const long strip = NativeMethods.WS_CHILD
            | NativeMethods.WS_MINIMIZE
            | NativeMethods.WS_MAXIMIZE;
        return new IntPtr(unchecked((nint)((raw & ~strip) | NativeMethods.WS_VISIBLE)));
    }

    public static IntPtr PackScreenPoint(int x, int y)
    {
        var packed = ((uint)(ushort)(short)y << 16) | (ushort)(short)x;
        return new IntPtr(unchecked((nint)(nuint)packed));
    }
}
