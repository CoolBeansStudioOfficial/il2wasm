using System;
using System.Runtime.InteropServices;

namespace BoundaryLib;

/// <summary>The host's functions the benchmark calls (boundary.imports.mjs), one per kind of crossing.</summary>
public static unsafe class Host
{
    // (1) numbers
    [DllImport("boundary", EntryPoint = "noop"), WasmImportLinkage] public static extern void Noop();
    [DllImport("boundary", EntryPoint = "add_i"), WasmImportLinkage] public static extern int AddI(int a, int b);
    [DllImport("boundary", EntryPoint = "add_d"), WasmImportLinkage] public static extern double AddD(double a, double b);
    [DllImport("boundary", EntryPoint = "mix"), WasmImportLinkage] public static extern int Mix(int a, double b, int c, double d);

    // (2) strings: the host only takes the pointer (the marshalling alone), or decodes it to a JavaScript string
    [DllImport("boundary", EntryPoint = "str_take"), WasmImportLinkage] public static extern int Utf8Take([MarshalAs(UnmanagedType.LPUTF8Str)] string s);
    [DllImport("boundary", EntryPoint = "str_take"), WasmImportLinkage] public static extern int Utf16Take([MarshalAs(UnmanagedType.LPWStr)] string s);
    [DllImport("boundary", EntryPoint = "utf8z_decode"), WasmImportLinkage] public static extern int Utf8Decode([MarshalAs(UnmanagedType.LPUTF8Str)] string s);
    [DllImport("boundary", EntryPoint = "utf16z_decode"), WasmImportLinkage] public static extern int Utf16Decode([MarshalAs(UnmanagedType.LPWStr)] string s);
    [DllImport("boundary", EntryPoint = "utf16_decode"), WasmImportLinkage] public static extern int CharsDecode(char* p, int length);
    [DllImport("boundary", EntryPoint = "utf8z_fast"), WasmImportLinkage] public static extern int Utf8Fast([MarshalAs(UnmanagedType.LPUTF8Str)] string s);
    [DllImport("boundary", EntryPoint = "utf16_fast"), WasmImportLinkage] public static extern int CharsFast(char* p, int length);

    // (3) a span or an array as a pointer and a length
    [DllImport("boundary", EntryPoint = "bytes"), WasmImportLinkage] public static extern int Bytes(byte* p, int length);
    [DllImport("boundary", EntryPoint = "bytes"), WasmImportLinkage] public static extern int BytesArray(byte[] a, int length);

    // (4) the host calls the export Export n times and returns the nanoseconds it took
    [DllImport("boundary", EntryPoint = "export_loop"), WasmImportLinkage] public static extern double ExportLoop(int n);

    [UnmanagedCallersOnly(EntryPoint = "boundary_export")]
    static int Export(int a, double b) => a + (int)b;

    // (5) a host handle
    [DllImport("boundary", EntryPoint = "handle_new"), WasmImportLinkage] public static extern int HandleNew();
    [DllImport("boundary", EntryPoint = "handle_free"), WasmImportLinkage] public static extern void HandleFree(int h);
    [DllImport("boundary", EntryPoint = "handles_live"), WasmImportLinkage] public static extern int HandlesLive();
}

/// <summary>A small wrapper of a host handle: freed by Dispose, or by its finalizer when it is dropped.</summary>
public sealed class HostHandle : IDisposable
{
    int _id = Host.HandleNew();
    public int Id => _id;
    ~HostHandle() => Host.HandleFree(_id);
    public void Dispose()
    {
        Host.HandleFree(_id);
        _id = 0;
        GC.SuppressFinalize(this);
    }
}
