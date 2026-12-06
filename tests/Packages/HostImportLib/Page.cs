using System.Runtime.InteropServices;

namespace HostImportLib;

public static class Page
{
    [DllImport("page", EntryPoint = "set_title"), WasmImportLinkage]
    static extern void SetTitleCore([MarshalAs(UnmanagedType.LPUTF8Str)] string title);

    [DllImport("page", EntryPoint = "add"), WasmImportLinkage]
    public static extern int Add(int a, int b);

    [DllImport("page", EntryPoint = "fire"), WasmImportLinkage]
    public static extern void Fire(int id);

    /// <summary>The host calls the export page_later(id) after ms milliseconds, from its own event loop (a page's setTimeout).</summary>
    [DllImport("page", EntryPoint = "after"), WasmImportLinkage]
    public static extern void After(int id, int ms);

    public static void SetTitle(string title) => SetTitleCore(title);

    /// <summary>What page_later does with its id.</summary>
    public static System.Action<int>? Later;

    [UnmanagedCallersOnly(EntryPoint = "page_later")]
    static void OnLater(int id) => Later?.Invoke(id);

    public static int Events;

    [UnmanagedCallersOnly(EntryPoint = "page_event")]
    static void OnEvent(int id) { Events += id; System.Console.WriteLine("event " + id); }
}
