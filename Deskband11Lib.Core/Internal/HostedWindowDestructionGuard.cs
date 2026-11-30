using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32.Foundation;

namespace Deskband11Lib.Core.Internal;

// When Explorer terminates, the taskbar's child windows that belong to other processes receive WM_NCDESTROY without WM_DESTROY.
// UI frameworks release window state in WM_DESTROY (Tauri unregisters the window label, Chromium removes observers), so the guard
// delivers WM_DESTROY right before WM_NCDESTROY when the window did not receive it. Install and remove the guard on the thread that owns the window.
internal static unsafe partial class HostedWindowDestructionGuard
{
    private const uint DestroyMessage = 0x0002;
    private const uint NonClientDestroyMessage = 0x0082;
    private const nuint SubclassIdentifier = 0x44423131;
    private const nuint DestroyReceivedReferenceData = 1;

    public static void Install(HWND windowHandle) => _ = SetWindowSubclass((nint)windowHandle.Value, &SubclassProcedure, SubclassIdentifier, 0);

    public static void Remove(HWND windowHandle) => _ = RemoveWindowSubclass((nint)windowHandle.Value, &SubclassProcedure, SubclassIdentifier);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint SubclassProcedure(nint windowHandle, uint message, nint wParameter, nint lParameter, nuint subclassIdentifier, nuint referenceData)
    {
        if (message == DestroyMessage) _ = SetWindowSubclass(windowHandle, &SubclassProcedure, SubclassIdentifier, DestroyReceivedReferenceData);
        else if (message == NonClientDestroyMessage)
        {
            if (referenceData != DestroyReceivedReferenceData) _ = DefSubclassProc(windowHandle, DestroyMessage, 0, 0);
            _ = RemoveWindowSubclass(windowHandle, &SubclassProcedure, SubclassIdentifier);
        }

        return DefSubclassProc(windowHandle, message, wParameter, lParameter);
    }

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint windowHandle, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> subclassProcedure, nuint subclassIdentifier, nuint referenceData);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint windowHandle, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> subclassProcedure, nuint subclassIdentifier);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint windowHandle, uint message, nint wParameter, nint lParameter);
}
