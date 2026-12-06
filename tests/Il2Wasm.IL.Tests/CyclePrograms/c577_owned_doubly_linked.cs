// live: 0
// A doubly linked list (the Owned store's negative, docs/design/SHIFT-2.md 2.5): Prev and Next are both counted, so
// every link closes a real cycle; inserts at both ends and in the middle, removals, a splice of one list into another,
// and the lists let go. No Owned case may take the links as acyclic; every node is freed (the heap check), and the
// output is .NET's.
using System;

sealed class DN
{
    public DN? Prev, Next;
    public int V;
}

sealed class DList
{
    public DN? Head, Tail;
    public int Count;
    public void AddLast(int v)
    {
        var n = new DN { V = v, Prev = Tail };
        if (Tail != null) Tail.Next = n; else Head = n;
        Tail = n; Count++;
    }
    public void AddFirst(int v)
    {
        var n = new DN { V = v, Next = Head };
        if (Head != null) Head.Prev = n; else Tail = n;
        Head = n; Count++;
    }
    public void InsertAfter(DN at, int v)
    {
        var n = new DN { V = v, Prev = at, Next = at.Next };
        if (at.Next != null) at.Next.Prev = n; else Tail = n;
        at.Next = n; Count++;
    }
    public void Remove(DN n)
    {
        if (n.Prev != null) n.Prev.Next = n.Next; else Head = n.Next;
        if (n.Next != null) n.Next.Prev = n.Prev; else Tail = n.Prev;
        n.Prev = n.Next = null; Count--;
    }
    public void Splice(DList other)
    {
        if (other.Head == null) return;
        if (Tail == null) { Head = other.Head; Tail = other.Tail; }
        else { Tail.Next = other.Head; other.Head.Prev = Tail; Tail = other.Tail; }
        Count += other.Count;
        other.Head = other.Tail = null; other.Count = 0;
    }
    public long Sum() { long s = 0; int i = 1; for (var n = Head; n != null; n = n.Next) s += n.V * i++; for (var n = Tail; n != null; n = n.Prev) s -= n.V; return s; }
}

static class Program
{
    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 5; round++)
        {
            var a = new DList();
            var b = new DList();
            for (int i = 0; i < 20; i++) { a.AddLast(i); b.AddFirst(100 + i); }
            a.InsertAfter(a.Head!.Next!, 55);
            a.Remove(a.Head!.Next!.Next!);
            var keep = b.Tail!;
            b.Remove(b.Head!);
            a.Splice(b);
            sum += a.Sum() + a.Count + b.Count + keep.V;
            if (round == 3) { var mid = a.Head!.Next!.Next!; a.Remove(mid); sum += mid.V; }
        }
        Console.WriteLine(sum);
    }
}
