using System.Runtime.InteropServices;

namespace Maestro;

/// <summary>What MediaControls and MediaKeys need to call WinRT's COM interfaces in combase.dll by hand.</summary>
static unsafe class WinRt
{
    public static IntPtr* Vtbl(IntPtr obj) => *(IntPtr**)obj;

    public static void Release(ref IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        Marshal.Release(obj);
        obj = IntPtr.Zero;
    }

    public static int GetFactory(string className, Guid iid, out IntPtr factory)
    {
        factory = IntPtr.Zero;
        var hs = MakeHString(className);
        try { return RoGetActivationFactory(hs, ref iid, out factory); }
        finally { FreeHString(hs); }
    }

    public static IntPtr MakeHString(string s) =>
        s.Length == 0 ? IntPtr.Zero : WindowsCreateString(s, s.Length, out var hs) == 0 ? hs : IntPtr.Zero;

    public static void FreeHString(IntPtr hs)
    {
        if (hs != IntPtr.Zero) WindowsDeleteString(hs);
    }

    public static string HStringToString(IntPtr hs)
    {
        if (hs == IntPtr.Zero) return "";
        var p = WindowsGetStringRawBuffer(hs, out var len);
        return p == IntPtr.Zero ? "" : new string((char*)p, 0, (int)len);
    }

    [DllImport("combase.dll")]
    static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
