using System.Runtime.InteropServices;
using Windows.Graphics;

namespace SupplierCatalog;

internal sealed partial class CatalogWindow
{
    private const uint EnterSizeMove = 0x0231;
    private const uint Moving = 0x0216;
    private const uint ExitSizeMove = 0x0232;
    private const nuint AmbientDragSubclassId = 1;
    private WindowSubclass? ambientDragSubclass;
    private PointInt32? dragOrigin;

    private void TrackWindowDrag()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WindowSubclass callback = OnWindowDragMessage;
        if (!SetWindowSubclass(hwnd, callback, AmbientDragSubclassId, 0)) return;
        ambientDragSubclass = callback;
        Closed += (_, _) => RemoveWindowSubclass(hwnd, ambientDragSubclass!, AmbientDragSubclassId);
    }

    private nint OnWindowDragMessage(nint hwnd, uint message, nuint wParam, nint lParam,
        nuint subclassId, nuint data)
    {
        switch (message)
        {
            case EnterSizeMove:
                dragOrigin = AppWindow.Position;
                break;
            case Moving when dragOrigin is { } origin && lParam != 0:
                // WM_MOVING supplies a screen-space RECT, starting with its left and top edges.
                var left = Marshal.ReadInt32(lParam);
                var top = Marshal.ReadInt32(lParam, sizeof(int));
                var travel = 120 * (root.XamlRoot?.RasterizationScale ?? 1);
                ambient.FollowMotion((left - origin.X) / travel, (top - origin.Y) / travel);
                break;
            case ExitSizeMove:
                dragOrigin = null;
                ambient.ResetPointer();
                break;
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowSubclass(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hwnd, WindowSubclass callback, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hwnd, WindowSubclass callback, nuint id);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
}
