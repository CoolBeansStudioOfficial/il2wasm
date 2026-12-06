// tools/web-bindings-check.mjs: Web API bindings (docs/WEB-BINDINGS.md) over the fake web of fake-web.mjs. Every member
// kind and marshalled type, nullable strings, spans, callbacks, promises, identity, release, JSBody, errors and the
// thread check. The expected output is the tool's.
using System;
using System.Threading;
using System.Threading.Tasks;
using Il2Wasm.Interop;
using WebBindingLib;

// (the page variant, `-- page`: built with --no-threads and run as on a browser page's main thread, host/run.mjs --no-block)
bool page = args.Length > 0 && args[0] == "page";

// kinds: static getter on the global scope, method, constructor, getter, setter
var doc = new Document();
Console.WriteLine("document: " + doc.TagName);
var div = doc.CreateElement("div");
div.SetAttribute("class", "box");
Console.WriteLine("class: " + div.GetAttribute("class") + ", title: " + (div.GetAttribute("title") ?? "(null)"));
div.Id = "main";
Console.WriteLine("id: " + div.Id + ", tag: " + div.TagName);
div.Hidden = true;
Console.WriteLine("hidden: " + div.Hidden);
var made = new Element("p");
Console.WriteLine("constructed: " + made.TagName);
div.AppendChild(made);
Console.WriteLine("children: " + div.ChildCount);
Native.SetCounter(41);
Native.SetCounter(Native.GetCounter() + 1);
Console.WriteLine("counter: " + Native.GetCounter());

// numbers
Console.WriteLine("add: " + Native.Add(40, 2));
Console.WriteLine("mix: " + Native.Mix(-5, 250, -300, 60000, 4000000000, 0.5f, 0.25));
Console.WriteLine("twice: " + Native.Twice(1L << 40));
Console.WriteLine("unsigned: " + Native.Unsigned(4000000000));
Console.WriteLine("ulong: " + Native.ULongText(18000000000000000000UL));
Console.WriteLine("not: " + Native.Not(false) + " " + Native.Not(true));
Console.WriteLine("half: " + Native.Half(5f));
Console.WriteLine("mode: " + Native.NextMode(Mode.On) + " " + Native.NextMode(Mode.Auto));

// strings: empty, past ASCII, surrogates, null, long (past the short path and past a chunk)
Console.WriteLine("upper: " + Native.Upper("héllo wörld"));
Console.WriteLine("upper empty: [" + Native.Upper("") + "]");
Console.WriteLine("describe: " + Native.Describe("a😀b") + " " + Native.Describe(null));
Console.WriteLine("orNull: " + (Native.OrNull("") ?? "(null)") + " " + Native.OrNull("x"));
var big = Native.Repeat("abc😀", 3000);
Console.WriteLine("repeat: " + big.Length + " " + big.Substring(0, 6) + " " + (big == string.Concat(System.Linq.Enumerable.Repeat("abc😀", 3000))));
Console.WriteLine("length: " + Native.Length(big) + " " + Native.Length(new string('x', 70)));

// spans and arrays (the host writes into a span of the module's memory)
Console.WriteLine("sum: " + Native.Sum(new byte[] { 1, 2, 3, 250 }) + " " + Native.Sum(ReadOnlySpan<byte>.Empty));
var ints = new int[5];
Native.Fill(ints.AsSpan(1, 3), 7);
Console.WriteLine("fill: " + string.Join(",", ints));
Console.WriteLine("total: " + Native.Total(new[] { 1.5, 2.5, 3.0 }));
Console.WriteLine("kind: " + Native.Kind(new short[] { -1, 2, 300 }));
// (the memory grows: the host's views are made again)
var hold = new byte[48 << 20];
hold[^1] = 1;
Console.WriteLine("after growth: " + Native.Upper("grown") + " " + Native.Sum(new byte[] { 9, 9 }) + " " + hold[^1]);

// callbacks: the same delegate is the same function (removeEventListener finds it); arguments and results both ways
int clicks = 0;
Action<JSHandle> onClick = e => { clicks++; Native.Release(e); };
Native.AddEventListener(div.Handle, "click", onClick);
Native.AddEventListener(div.Handle, "click", onClick);
Console.WriteLine("dispatch: " + Native.Dispatch(div.Handle, "click", "1") + " clicks " + clicks);
Native.RemoveEventListener(div.Handle, "click", onClick);
Console.WriteLine("after remove: " + Native.Dispatch(div.Handle, "click", "2") + " clicks " + clicks);
int offset = 100;
Console.WriteLine("apply: " + Native.Apply((a, b) => a * b + offset, 6, 7));
Console.WriteLine("map: " + Native.Map(s => s + "/" + s.Length, "héllo") + " " + Native.Map(s => null, "x"));
Console.WriteLine("pick: " + Native.Pick((x, y) => x > 1.5 && y == 1L << 33, 2.5, 1L << 33));
Console.WriteLine("makeChild: " + Native.MakeChild(tag => Native.CreateElement(doc.Handle, tag)));
// (an exception that escapes a callback is unhandled, as an export's: on a page it ends the program, so only off the page)
if (!page) Console.WriteLine("callThrowing: " + Native.CallThrowing(x => throw new InvalidOperationException("from the callback")));

// identity: the same object is the same handle while one is held, without it a new handle each time
var c1 = Native.FirstChildSame(div.Handle);
var c2 = Native.FirstChildSame(div.Handle);
var c3 = Native.FirstChild(div.Handle);
Console.WriteLine("identity: " + (c1 == c2) + " " + (c1 == c3) + " " + Native.IsSameNode(c1, c3) + " " + (c1 == made.Handle));
Native.Release(c1);
Console.WriteLine("still held: " + Native.GetTagName(c2));
Native.Release(c2);
Native.Release(c3);

// release: a released slot is the next one given out; a wrapper's finalizer releases at its last release
var a = doc.CreateElement("a");
int slot = a.Handle.Value;
a.Dispose();
var b = doc.CreateElement("b");
Console.WriteLine("reused after Dispose: " + (b.Handle.Value == slot));
slot = b.Handle.Value;
Drop(b);
b = null;
var c = doc.CreateElement("c");
Console.WriteLine("reused after finalizer: " + (c.Handle.Value == slot));
c.Dispose();
try { Native.GetTagName(new JSHandle(slot)); }
catch (JSException e) { Console.WriteLine("released handle: " + e.GetType().Name + " " + e.Message.StartsWith("TypeError")); }

// errors: a JavaScript exception is a managed one, thrown at the call
try { Native.Fail(div.Handle, "no such thing"); }
catch (JSException e) { Console.WriteLine("error: " + e.Message); }
try { Native.TakesObject(new object()); }
catch (NotSupportedException) { Console.WriteLine("not bindable: NotSupportedException"); }

// JSBody
Console.WriteLine("add3: " + Native.Add3(1, 2, 3));
Console.WriteLine("tagOf: " + Native.TagOf(div.Handle, "x"));

// threads: a handle belongs to the thread that made it (not on a page's main thread: it has one thread)
if (!page)
{
    string? fromThread = null;
    var t = new Thread(() =>
    {
        try { Native.GetTagName(div.Handle); fromThread = "no exception"; }
        catch (InvalidOperationException e) { fromThread = "InvalidOperationException " + e.Message.Contains("belongs to thread"); }
    });
    t.Start();
    t.Join();
    Console.WriteLine("other thread: " + fromThread);
}

// promises (a page's main thread: the host's event loop settles them after Main returns, and what awaits a promise goes on
// from the loop's next il2wasm_work, never inside the export that settled it, as .NET's interop completes a promise's task
// with RunContinuationsAsynchronously)
if (page) _ = Later();
Console.WriteLine("main returns");
GC.KeepAlive(made);
GC.KeepAlive(div);

static void Drop(Element e) => e.Id = "dropped";

static async Task Later()
{
    Console.WriteLine("later: " + await Native.Later("hi") + " after the settle: " + Native.Settled());
    Console.WriteLine("laterNumber: " + await Native.LaterNumber(4));
    var e = new Element(await Native.LaterElement("li"));
    Console.WriteLine("laterElement: " + e.TagName);
    e.Dispose();
    await Native.Tick();
    Console.WriteLine("tick");
    try { await Native.Refuse("nope"); }
    catch (JSException x) { Console.WriteLine("refused: " + x.Message); }
}
