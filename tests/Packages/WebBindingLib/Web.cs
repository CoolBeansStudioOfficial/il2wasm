using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Il2Wasm.Interop;

namespace WebBindingLib;

/// <summary>The declarations, as a generator writes them: one P/Invoke per member, target-neutral.</summary>
public static class Native
{
    // ---- handles
    [DllImport("web", EntryPoint = "JSHandle.release"), WasmImportLinkage, WebMember(WebMemberKind.Release)]
    public static extern void Release(JSHandle h);

    // ---- static getter on the global scope, constructor
    [DllImport("web", EntryPoint = "globalThis.document"), WasmImportLinkage, WebMember(WebMemberKind.StaticGetter)]
    public static extern JSHandle Document();

    [DllImport("web", EntryPoint = "Element.constructor"), WasmImportLinkage, WebMember(WebMemberKind.Constructor)]
    public static extern JSHandle NewElement(string tagName);

    // ---- methods, getters, setters
    [DllImport("web", EntryPoint = "Document.createElement"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle CreateElement(JSHandle self, string tagName);

    [DllImport("web", EntryPoint = "Element.setAttribute"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void SetAttribute(JSHandle self, string name, string value);

    [DllImport("web", EntryPoint = "Element.getAttribute"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern string? GetAttribute(JSHandle self, string name);

    [DllImport("web", EntryPoint = "Element.id"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern string GetId(JSHandle self);

    [DllImport("web", EntryPoint = "Element.id"), WasmImportLinkage, WebMember(WebMemberKind.Setter)]
    public static extern void SetId(JSHandle self, string value);

    [DllImport("web", EntryPoint = "Element.tagName"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern string GetTagName(JSHandle self);

    [DllImport("web", EntryPoint = "Element.appendChild"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void AppendChild(JSHandle self, JSHandle child);

    [DllImport("web", EntryPoint = "Element.childCount"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern int ChildCount(JSHandle self);

    [DllImport("web", EntryPoint = "Element.firstChild"), WasmImportLinkage, WebMember(WebMemberKind.Getter, Identity = true)]
    public static extern JSHandle FirstChildSame(JSHandle self);

    [DllImport("web", EntryPoint = "Element.firstChild"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern JSHandle FirstChild(JSHandle self);

    [DllImport("web", EntryPoint = "Element.isSameNode"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern bool IsSameNode(JSHandle self, JSHandle other);

    [DllImport("web", EntryPoint = "Element.hidden"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern bool GetHidden(JSHandle self);

    [DllImport("web", EntryPoint = "Element.hidden"), WasmImportLinkage, WebMember(WebMemberKind.Setter)]
    public static extern void SetHidden(JSHandle self, bool value);

    [DllImport("web", EntryPoint = "Element.fail"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void Fail(JSHandle self, string message);

    // ---- static members, numbers
    [DllImport("web", EntryPoint = "Calc.add"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern int Add(int a, int b);

    [DllImport("web", EntryPoint = "Calc.mix"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern double Mix(sbyte a, byte b, short c, ushort d, uint e, float f, double g);

    [DllImport("web", EntryPoint = "Calc.twice"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern long Twice(long a);

    [DllImport("web", EntryPoint = "Calc.unsigned"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern uint Unsigned(uint a);

    [DllImport("web", EntryPoint = "Calc.ulongText"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern string ULongText(ulong a);

    [DllImport("web", EntryPoint = "Calc.not"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern bool Not(bool a);

    [DllImport("web", EntryPoint = "Calc.half"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern float Half(float a);

    [DllImport("web", EntryPoint = "Calc.mode"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern Mode NextMode(Mode m);

    [DllImport("web", EntryPoint = "Calc.counter"), WasmImportLinkage, WebMember(WebMemberKind.StaticGetter)]
    public static extern int GetCounter();

    [DllImport("web", EntryPoint = "Calc.counter"), WasmImportLinkage, WebMember(WebMemberKind.StaticSetter)]
    public static extern void SetCounter(int value);

    // ---- strings
    [DllImport("web", EntryPoint = "Text.upper"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern string Upper(string s);

    [DllImport("web", EntryPoint = "Text.describe"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern string Describe(string? s);

    [DllImport("web", EntryPoint = "Text.orNull"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern string? OrNull(string s);

    [DllImport("web", EntryPoint = "Text.repeat"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern string Repeat(string s, int times);

    [DllImport("web", EntryPoint = "Text.length"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern int Length(string s);

    // ---- spans and arrays
    [DllImport("web", EntryPoint = "Bytes.sum"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern int Sum(ReadOnlySpan<byte> data);

    [DllImport("web", EntryPoint = "Bytes.fill"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern void Fill(Span<int> data, int value);

    [DllImport("web", EntryPoint = "Bytes.total"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern double Total(double[] data);

    [DllImport("web", EntryPoint = "Bytes.kind"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern string Kind(ReadOnlySpan<short> data);

    // ---- callbacks
    [DllImport("web", EntryPoint = "Element.addEventListener"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void AddEventListener(JSHandle self, string type, Action<JSHandle> listener);

    [DllImport("web", EntryPoint = "Element.removeEventListener"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void RemoveEventListener(JSHandle self, string type, Action<JSHandle> listener);

    [DllImport("web", EntryPoint = "Element.dispatch"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern int Dispatch(JSHandle self, string type, string detail);

    [DllImport("web", EntryPoint = "Calc.apply"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern int Apply(Func<int, int, int> f, int a, int b);

    [DllImport("web", EntryPoint = "Calc.map"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern string Map(Func<string, string?> f, string s);

    [DllImport("web", EntryPoint = "Calc.pick"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern bool Pick(Picker f, double x, long y);

    [DllImport("web", EntryPoint = "Calc.makeChild"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern string MakeChild(Func<string, JSHandle> f);

    [DllImport("web", EntryPoint = "Calc.callThrowing"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern int CallThrowing(Func<int, int> f);

    // ---- promises
    [DllImport("web", EntryPoint = "Timer.later"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern Task<string> Later(string value);

    [DllImport("web", EntryPoint = "Timer.laterNumber"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern Task<int> LaterNumber(int value);

    [DllImport("web", EntryPoint = "Timer.laterElement"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern Task<JSHandle> LaterElement(string tag);

    [DllImport("web", EntryPoint = "Timer.tick"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern Task Tick();

    [DllImport("web", EntryPoint = "Timer.refuse"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern Task<string> Refuse(string why);

    // (true once the export that settled the last promise has returned: a microtask queued after the settle)
    [DllImport("web", EntryPoint = "Timer.settled"), WasmImportLinkage, WebMember(WebMemberKind.StaticGetter)]
    public static extern bool Settled();

    // ---- the escape hatch
    [DllImport("web", EntryPoint = "probe.add3"), WasmImportLinkage, JSBody("return a + b + c;")]
    public static extern int Add3(int a, int b, int c);

    [DllImport("web", EntryPoint = "probe.tagOf"), WasmImportLinkage, JSBody("return element.tagName + ':' + suffix;")]
    public static extern string TagOf(JSHandle element, string suffix);

    // ---- declared, never called: in neither the module's imports nor the glue
    [DllImport("web", EntryPoint = "Element.neverCalled"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void NeverCalled(JSHandle self);

    // ---- not bindable: a build warning, NotSupportedException at the call
    [DllImport("web", EntryPoint = "Calc.object"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern void TakesObject(object o);
}

public enum Mode { Off = 0, On = 1, Auto = 2 }

public delegate bool Picker(double x, long y);

/// <summary>A wrapper, as a generator writes it: it holds a handle and releases it, in Dispose or at its last release.</summary>
public class Element : IDisposable
{
    public JSHandle Handle { get; private set; }
    public Element(JSHandle h) => Handle = h;
    public Element(string tag) : this(Native.NewElement(tag)) { }
    public string TagName => Native.GetTagName(Handle);
    public string Id { get => Native.GetId(Handle); set => Native.SetId(Handle, value); }
    public bool Hidden { get => Native.GetHidden(Handle); set => Native.SetHidden(Handle, value); }
    public void SetAttribute(string name, string value) => Native.SetAttribute(Handle, name, value);
    public string? GetAttribute(string name) => Native.GetAttribute(Handle, name);
    public void AppendChild(Element child) => Native.AppendChild(Handle, child.Handle);
    public int ChildCount => Native.ChildCount(Handle);
    public void Dispose() { Release(); GC.SuppressFinalize(this); }
    ~Element() => Release();
    void Release() { if (!Handle.IsNull) { Native.Release(Handle); Handle = default; } }
}

public sealed class Document : Element
{
    public Document() : base(Native.Document()) { }
    public Element CreateElement(string tag) => new(Native.CreateElement(Handle, tag));
}
