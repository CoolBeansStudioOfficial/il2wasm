using System;
using System.Runtime.InteropServices;

namespace Il2Wasm.Samples
{
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Box { public double W, H, D; }
    [StructLayout(LayoutKind.Sequential)] public struct Wrap { public float V; }

    /// <summary>nativelib's functions: DllImport with the runtime's marshalling, and LibraryImport with the source
    /// generator's.</summary>
    public static unsafe partial class NativeLib
    {
        const string Lib = "nativelib";

        [DllImport(Lib)] public static extern int nl_add(int a, int b);
        [DllImport(Lib)] public static extern long nl_mul64(long a, long b);
        [DllImport(Lib)] public static extern double nl_scale(double x, float f);
        [DllImport(Lib)] public static extern byte nl_byte_sum(byte a, byte b);
        [DllImport(Lib)] public static extern int nl_sum(int[] values, int n);
        [DllImport(Lib)] public static extern void nl_fill(int[] values, int n, int v);
        [DllImport(Lib)] public static extern void nl_inc(ref int x);
        [DllImport(Lib)] public static extern int nl_strlen8(string s);
        [DllImport(Lib, CharSet = CharSet.Unicode)] public static extern int nl_strlen16(string s);
        [DllImport(Lib, EntryPoint = "nl_bytes8")] public static extern int Utf8ByteSum([MarshalAs(UnmanagedType.LPUTF8Str)] string s);
        [DllImport(Lib, EntryPoint = "nl_strlen8")] public static extern int Utf8Length([MarshalAs(UnmanagedType.LPUTF8Str)] string s);
        [DllImport(Lib, EntryPoint = "nl_strlen16")] public static extern int Utf16Length([MarshalAs(UnmanagedType.LPWStr)] string s);
        [DllImport(Lib)] public static extern bool nl_is_even(int x);
        [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool nl_is_odd(int x);
        [DllImport(Lib, CharSet = CharSet.Unicode)] public static extern char nl_upper(char c);
        [DllImport(Lib)] public static extern int nl_point_sum(Point p);
        [DllImport(Lib)] public static extern Point nl_make_point(int x, int y);
        [DllImport(Lib)] public static extern double nl_box_volume(Box b);
        [DllImport(Lib)] public static extern Box nl_make_box(double s);
        [DllImport(Lib)] public static extern float nl_wrap_twice(Wrap w);
        [DllImport(Lib)] public static extern Wrap nl_make_wrap(float v);
        [DllImport(Lib)] public static extern void nl_move_point(ref Point p, int dx);
        [DllImport(Lib)] public static extern void nl_move_point(Point* p, int dx);
        [DllImport(Lib)] public static extern int nl_next_id();
        [DllImport(Lib)] public static extern IntPtr nl_greeting();
        [DllImport(Lib)] public static extern IntPtr nl_echo(string s);

        [LibraryImport(Lib, EntryPoint = "nl_strlen8", StringMarshalling = StringMarshalling.Utf8)] public static partial int Strlen8Generated(string s);
        [LibraryImport(Lib, EntryPoint = "nl_is_even")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsEvenGenerated(int x);
        [LibraryImport(Lib, EntryPoint = "nl_sum")] public static partial int SumGenerated(int[] values, int n);

        [DllImport(Lib)] public static extern int nl_not_there(int x);
        [DllImport("nosuchlib")] public static extern int nsl_anything(int x);
    }
}
