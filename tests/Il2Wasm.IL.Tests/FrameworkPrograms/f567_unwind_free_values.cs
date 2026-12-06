// (rc-elision's f224, renumbered into shift 2 moves' range.) Unwinding only what a throw can find held (FunctionLowering.Plan.cs, FindUnwindFree): a value that holds its count at
// an operation that can throw (a division, a failing cast, a call) is released when the exception leaves the function
// or enters a handler; a value whose count is gone before any such operation is not, and its local is not zeroed. A
// cast of a counted value borrows its operand's count (Plan.cs, IL2WASM_NO_CAST_FORWARD). IL2WASM_UNWIND_ELIDE_BREAK=1
// unwinds nothing: the values held at the throws below leak and the heap check at exit fails.
using System;
using System.Collections.Generic;

class Shape { public int Id; public Shape? Next; public Shape(int id) { Id = id; } }
sealed class Square : Shape { public int Side; public Square(int id, int side) : base(id) { Side = side; } }
sealed class Circle : Shape { public Circle(int id) : base(id) { } }

static class Program
{
    static int s_zero;

    // held at the division: unwound by the function's cleanup
    static int HeldAtDivision(int i)
    {
        var a = new Shape(i);
        var b = new Square(i, i + 1) { Next = a };
        return b.Side / s_zero + a.Id;
    }

    // held at a failing cast (the cast borrows its operand's count)
    static int HeldAtCast(int i)
    {
        Shape s = new Circle(i) { Next = new Shape(i + 1) };
        object o = s;
        var q = (Square)o;
        return q.Side;
    }

    // released before the throw: nothing to unwind
    static int FreeBeforeThrow(int i)
    {
        var a = new Square(i, 3);
        int side = a.Side;
        if (i >= 0) throw new InvalidOperationException("side " + side);
        return side;
    }

    // held across a handler: the handler's entry releases it, then it is used again
    static int AcrossHandler(int i)
    {
        var keep = new List<Shape> { new Square(i, 2) };
        var tmp = new Shape(i);
        try { return tmp.Id / s_zero; }
        catch (DivideByZeroException) { return keep.Count + (keep[0] is Square sq ? sq.Side : 0); }
    }

    // casts forward their operand: isinst on a counted value and on an argument
    static int Casts(Shape s)
    {
        int n = 0;
        if (s is Square sq) n += sq.Side;
        if ((object)new Square(1, 7) is Square t) n += t.Side;
        if (s as Circle is { } c) n += c.Id;
        return n;
    }

    static void Main()
    {
        int caught = 0, sum = 0;
        for (int i = 0; i < 200; i++)
        {
            try { sum += HeldAtDivision(i); } catch (DivideByZeroException) { caught++; }
            try { sum += HeldAtCast(i); } catch (InvalidCastException e) { caught++; if (i == 0) Console.WriteLine(e.GetType().Name); }
            try { sum += FreeBeforeThrow(i); } catch (InvalidOperationException e) { caught++; if (i == 0) Console.WriteLine(e.Message); }
            sum += AcrossHandler(i);
            sum += Casts(i % 2 == 0 ? new Square(i, 5) : new Circle(i));
        }
        Console.WriteLine($"caught {caught} sum {sum}");
    }
}
