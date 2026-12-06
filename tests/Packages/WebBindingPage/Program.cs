// tools/web-bindings-page-check.mjs: Web API bindings on a real page (Chromium, the page's main thread, the page's event
// loop driving the module: host/web/run-page.mjs). Real members of the DOM, fetch and TextEncoder: every kind, strings
// both ways, nullable values, a span of the module's shared memory, events calling back into C#, promises awaited (and
// one rejected), identity, release, a DOMException, JSBody. The expected output is the tool's.
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Il2Wasm.Interop;

var doc = Dom.Document();
var body = Dom.Body(doc);
var div = Dom.CreateElement(doc, "div");
Dom.SetAttribute(div, "id", "box");
Dom.SetTextContent(div, "héllo 😀");
Dom.Release(Dom.AppendChild(body, div));
Console.WriteLine("text: " + Dom.GetTextContent(div) + " (" + Dom.GetTagName(div) + ")");
Console.WriteLine("missing attribute: " + (Dom.GetAttribute(div, "title") ?? "(null)"));
var none = Dom.QuerySelector(doc, "#nothing");
Console.WriteLine("no match: " + none.IsNull);

// identity: the same node, the same handle while one is held
var q1 = Dom.QuerySelectorSame(doc, "#box");
var q2 = Dom.QuerySelectorSame(doc, "#box");
var q3 = Dom.QuerySelector(doc, "#box");
Console.WriteLine("identity: " + (q1 == q2) + " " + (q1 == q3) + " " + Dom.IsSameNode(q1, q3));
Dom.Release(q1); Dom.Release(q2); Dom.Release(q3);

// numbers: a static method, a static getter as long, a constructor
Console.WriteLine("max: " + Dom.Max(2.5, -1) + ", safe: " + Dom.MaxSafeInteger());

// a DOMException is a JSException with the error's name
try { Dom.QuerySelector(doc, "!!"); }
catch (JSException e) { Console.WriteLine("error: " + e.Message.Split(':')[0]); }

// events: a delegate as the listener; the same delegate is the same function (removeEventListener finds it)
int clicks = 0;
Action<JSHandle> onClick = e => { clicks++; Console.WriteLine("clicked: " + Dom.EventType(e) + " " + Dom.IsTrusted(e)); Dom.Release(e); };
Dom.AddEventListener(div, "click", onClick);
Dom.Click(div);
var ev = Dom.NewEvent("click");
Console.WriteLine("dispatched: " + Dom.DispatchEvent(div, ev));
Dom.Release(ev);
Dom.RemoveEventListener(div, "click", onClick);
Dom.Click(div);
Console.WriteLine("clicks: " + clicks);

// a span of the module's (shared) memory: TextEncoder.encodeInto writes into it
var encoder = Dom.NewTextEncoder();
var bytes = new byte[12];
var result = Dom.EncodeInto(encoder, "héllo", bytes.AsSpan(2));
Console.WriteLine("encoded: " + Dom.Written(result) + " " + string.Join(",", bytes));
Dom.Release(result);
Dom.Release(encoder);

// [AllowShared] (WebGL takes views of shared memory): the spans cross as views, no copy; the buffer read back into a span
var canvas = Dom.CreateElement(doc, "canvas");
var gl = Dom.GetContext(canvas, "webgl2");
var buffer = Dom.CreateBuffer(gl);
const int ArrayBuffer = 0x8892, StaticDraw = 0x88E4;
Dom.BindBuffer(gl, ArrayBuffer, buffer);
Dom.BufferData(gl, ArrayBuffer, new float[] { 1.5f, -2f, 3.25f, 4f }, StaticDraw);
var readBack = new float[4];
Dom.GetBufferSubData(gl, ArrayBuffer, 4, readBack.AsSpan(1, 3));
Console.WriteLine("webgl: " + Dom.GetError(gl) + " " + string.Join(",", readBack));
Dom.Release(buffer); Dom.Release(gl); Dom.Release(canvas);

// JSBody
Console.WriteLine("count: " + Dom.Count("div#box"));

// promises: fetch and the body, awaited on the page's event loop; a rejected one faults the task
var response = await Dom.Fetch("hello.txt");
Console.WriteLine("status: " + Dom.Status(response));
Console.WriteLine("body: " + (await Dom.Text(response)).Trim());
Dom.Release(response);
var again = await Dom.Fetch("hello.txt");
try { await Dom.Json(again); Console.WriteLine("json: no error"); }
catch (JSException e) { Console.WriteLine("json: " + e.Message.Split(':')[0]); }
Dom.Release(again);

Dom.SetTextContent(div, null);
Console.WriteLine("cleared: [" + Dom.GetTextContent(div) + "]");
Dom.SetTextContent(div, "done from C#");
Dom.Release(div);
Dom.Release(body);
Dom.Release(doc);
Console.WriteLine("done");
return 0;

static class Dom
{
    [DllImport("web", EntryPoint = "JSHandle.release"), WasmImportLinkage, WebMember(WebMemberKind.Release)]
    public static extern void Release(JSHandle h);

    [DllImport("web", EntryPoint = "globalThis.document"), WasmImportLinkage, WebMember(WebMemberKind.StaticGetter)]
    public static extern JSHandle Document();

    [DllImport("web", EntryPoint = "Document.body"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern JSHandle Body(JSHandle self);

    [DllImport("web", EntryPoint = "Document.createElement"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle CreateElement(JSHandle self, string localName);

    [DllImport("web", EntryPoint = "Element.setAttribute"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void SetAttribute(JSHandle self, string name, string value);

    [DllImport("web", EntryPoint = "Element.getAttribute"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern string? GetAttribute(JSHandle self, string name);

    [DllImport("web", EntryPoint = "Element.tagName"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern string GetTagName(JSHandle self);

    [DllImport("web", EntryPoint = "Node.textContent"), WasmImportLinkage, WebMember(WebMemberKind.Setter)]
    public static extern void SetTextContent(JSHandle self, string? value);

    [DllImport("web", EntryPoint = "Node.textContent"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern string? GetTextContent(JSHandle self);

    [DllImport("web", EntryPoint = "Node.appendChild"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle AppendChild(JSHandle self, JSHandle node);

    [DllImport("web", EntryPoint = "Node.isSameNode"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern bool IsSameNode(JSHandle self, JSHandle other);

    [DllImport("web", EntryPoint = "ParentNode.querySelector"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle QuerySelector(JSHandle self, string selectors);

    [DllImport("web", EntryPoint = "ParentNode.querySelector"), WasmImportLinkage, WebMember(WebMemberKind.Method, Identity = true)]
    public static extern JSHandle QuerySelectorSame(JSHandle self, string selectors);

    [DllImport("web", EntryPoint = "Math.max"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern double Max(double a, double b);

    [DllImport("web", EntryPoint = "Number.MAX_SAFE_INTEGER"), WasmImportLinkage, WebMember(WebMemberKind.StaticGetter)]
    public static extern long MaxSafeInteger();

    [DllImport("web", EntryPoint = "EventTarget.addEventListener"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void AddEventListener(JSHandle self, string type, Action<JSHandle> callback);

    [DllImport("web", EntryPoint = "EventTarget.removeEventListener"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void RemoveEventListener(JSHandle self, string type, Action<JSHandle> callback);

    [DllImport("web", EntryPoint = "EventTarget.dispatchEvent"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern bool DispatchEvent(JSHandle self, JSHandle @event);

    [DllImport("web", EntryPoint = "HTMLElement.click"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void Click(JSHandle self);

    [DllImport("web", EntryPoint = "Event.constructor"), WasmImportLinkage, WebMember(WebMemberKind.Constructor)]
    public static extern JSHandle NewEvent(string type);

    [DllImport("web", EntryPoint = "Event.type"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern string EventType(JSHandle self);

    [DllImport("web", EntryPoint = "Event.isTrusted"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern bool IsTrusted(JSHandle self);

    [DllImport("web", EntryPoint = "TextEncoder.constructor"), WasmImportLinkage, WebMember(WebMemberKind.Constructor)]
    public static extern JSHandle NewTextEncoder();

    [DllImport("web", EntryPoint = "TextEncoder.encodeInto"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle EncodeInto(JSHandle self, string source, Span<byte> destination);

    [DllImport("web", EntryPoint = "TextEncoderEncodeIntoResult.written"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern int Written(JSHandle self);

    [DllImport("web", EntryPoint = "globalThis.fetch"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern Task<JSHandle> Fetch(string input);

    [DllImport("web", EntryPoint = "Response.status"), WasmImportLinkage, WebMember(WebMemberKind.Getter)]
    public static extern int Status(JSHandle self);

    [DllImport("web", EntryPoint = "Body.text"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern Task<string> Text(JSHandle self);

    [DllImport("web", EntryPoint = "Body.json"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern Task<JSHandle> Json(JSHandle self);

    [DllImport("web", EntryPoint = "HTMLCanvasElement.getContext"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle GetContext(JSHandle self, string contextId);

    [DllImport("web", EntryPoint = "WebGL2RenderingContext.createBuffer"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle CreateBuffer(JSHandle self);

    [DllImport("web", EntryPoint = "WebGL2RenderingContext.bindBuffer"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void BindBuffer(JSHandle self, int target, JSHandle buffer);

    [DllImport("web", EntryPoint = "WebGL2RenderingContext.bufferData"), WasmImportLinkage, WebMember(WebMemberKind.Method, AllowShared = true)]
    public static extern void BufferData(JSHandle self, int target, ReadOnlySpan<float> data, int usage);

    [DllImport("web", EntryPoint = "WebGL2RenderingContext.getBufferSubData"), WasmImportLinkage, WebMember(WebMemberKind.Method, AllowShared = true)]
    public static extern void GetBufferSubData(JSHandle self, int target, int srcByteOffset, Span<float> dstBuffer);

    [DllImport("web", EntryPoint = "WebGL2RenderingContext.getError"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern int GetError(JSHandle self);

    [DllImport("web", EntryPoint = "page.count"), WasmImportLinkage, JSBody("return document.querySelectorAll(selectors).length;")]
    public static extern int Count(string selectors);
}
