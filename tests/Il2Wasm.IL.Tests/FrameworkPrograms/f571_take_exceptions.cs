// Takes and exceptions (docs/design/SHIFT-2.md 2.4, piece moves): a take's window may hold nothing that can throw, so
// a push-front whose fields are computed by a call that throws keeps the list in its static; a take inside a try with
// a finally, a take in a handler, a pop whose popped value is then lost to a throw, and a filter. Every path must free
// each object once. IL2WASM_TAKES_BREAK=1: the window rule off and the load's count kept: a double free or a leak.
using System;
using System.Collections.Generic;

sealed class Link { public Link? Next; public int V; public string? Tag; }

static class Program
{
    static Link? s_head;
    static int s_count;
    static int Compute(int i) => i % 7 == 6 ? throw new InvalidOperationException("compute " + i) : i * 3;
    static int Len(Link? l) { int n = 0; for (; l != null; l = l.Next) n++; return n; }

    // the store of the take sits before a call that may throw: the window is made after it
    static void Push(int i)
    {
        var it = new Link { Next = s_head, V = Compute(i), Tag = i % 2 == 0 ? "even" : null };
        s_head = it;
        s_count++;
    }

    // a take inside a try, the overwrite before a throw in the same try, a finally that reads the slot
    static int PopThrow(bool fail)
    {
        int seen = 0;
        try
        {
            var x = s_head;
            s_head = x?.Next;
            seen = x?.V ?? -1;
            if (fail) throw new ArgumentException("pop " + seen);
        }
        finally { seen += Len(s_head) * 1000; }
        return seen;
    }

    // a take in a handler
    static int PopInHandler(int i)
    {
        try { return Compute(i); }
        catch (InvalidOperationException)
        {
            var x = s_head;
            s_head = null;
            return Len(x);
        }
    }

    // a take under a filter
    static int Filtered(int i)
    {
        try { return Compute(i); }
        catch (InvalidOperationException e) when (Len(s_head) > i % 3)
        {
            var x = s_head;
            s_head = x!.Next;
            return e.Message.Length + x.V;
        }
    }

    static void Main()
    {
        int fails = 0;
        for (int i = 0; i < 40; i++) { try { Push(i); } catch (InvalidOperationException) { fails++; } }
        Console.WriteLine($"pushed {s_count}, failed {fails}, len {Len(s_head)}");
        int sum = 0;
        for (int i = 0; i < 10; i++) { try { sum += PopThrow(i % 3 == 0); } catch (ArgumentException e) { sum += e.Message.Length; } }
        Console.WriteLine($"pop throw: {sum}, len {Len(s_head)}");
        sum = 0;
        for (int i = 0; i < 14; i++) { if (i % 7 == 0) Push(i + 1); sum += PopInHandler(i); }
        Console.WriteLine($"handler: {sum}, len {Len(s_head)}");
        for (int i = 0; i < 20; i++) Push(i * 7 % 6);
        sum = 0;
        for (int i = 0; i < 30; i++) { try { sum += Filtered(i); } catch (InvalidOperationException) { sum -= 1; } }
        Console.WriteLine($"filter: {sum}, len {Len(s_head)}");
        s_head = null;
        Console.WriteLine("done");
    }
}
