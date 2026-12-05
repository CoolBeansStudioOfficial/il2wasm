// A field the marshaller cannot marshal on any platform (a StringBuilder, a generic class): SizeOf and OffsetOf throw
// ArgumentException naming the type, while StructureToPtr, PtrToStructure and DestroyStructure throw TypeLoadException
// naming the field, its declaring type and why, before anything is written. The type's own fields are checked first,
// then a base's and the structures it holds. A structure that only holds such a structure is laid out (the bad field
// four bytes, whatever the pointer size); a class without layout has CoreCLR's own messages. StructureToPtr checks a
// structure it holds only when it reaches it: the fields before it stay written; a formatted class it holds is checked
// only when not null, and its failure leaves zeros. OffsetOf names the type that declares the field. (The fields only
// Windows marshals, through COM, are f723's.)
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace N.M
{
    public class Auto { public int Q; }
    public struct HoldsBuilder { public int A; public StringBuilder B; }
    public struct HoldsList { public int A; public List<int> O; }
    public static class Outer { public struct Nested { public int A; public StringBuilder O; } }
    [StructLayout(LayoutKind.Sequential)] public class Base { public int A; public StringBuilder O; }
    [StructLayout(LayoutKind.Sequential)] public class Derived : Base { public int B; public List<int> S; }
    [StructLayout(LayoutKind.Sequential)] public class Derived2 : Base { public int B; }
    [StructLayout(LayoutKind.Explicit)] public class XBase { [FieldOffset(0)] public int A; [FieldOffset(8)] public StringBuilder O; }
    [StructLayout(LayoutKind.Explicit)] public class XDerived : XBase { [FieldOffset(16)] public int B; }
    public struct Late { public int A; public HoldsList P; public StringBuilder O; }
    public struct Holder { public int X; public HoldsBuilder In; }
    public struct HoldsBuilderLong { public StringBuilder O; public long L; }
    public struct Holder2 { public byte X; public HoldsBuilderLong In; }
    [StructLayout(LayoutKind.Sequential)] public class HoldsBase { public int A; public Base B; }
    public struct Partial { public int X; public HoldsBuilder In; public int Y; }
    [StructLayout(LayoutKind.Sequential)] public class InnerBad { public int A; public StringBuilder O; }
    public struct PartialClass { public int X; public InnerBad In; public int Y; }

    static class Program
    {
        static void T(string n, Action a)
        {
            try { a(); Console.WriteLine(n + ": ok"); }
            catch (Exception e) { Console.WriteLine(n + ": " + e.GetType() + ": " + e.Message); }
        }

        static unsafe void Partly(string n, IntPtr p, Action a)
        {
            new Span<byte>((void*)p, 64).Fill(0xAA);
            T(n, a);
            var s = "";
            for (int i = 0; i < 24; i++) s += ((byte*)p)[i].ToString("x2");
            Console.WriteLine(s);
        }

        static void All<X>(X value, IntPtr p) where X : new()
        {
            string n = typeof(X).Name;
            T("SizeOf " + n, () => Marshal.SizeOf<X>());
            T("OffsetOf " + n, () => Marshal.OffsetOf<X>("A"));
            T("StructureToPtr " + n, () => Marshal.StructureToPtr(value, p, false));
            T("StructureToPtr old " + n, () => Marshal.StructureToPtr(value, p, true));
            T("PtrToStructure " + n, () => Marshal.PtrToStructure<X>(p));
            T("DestroyStructure " + n, () => Marshal.DestroyStructure<X>(p));
        }

        static unsafe void Main()
        {
            var p = Marshal.AllocHGlobal(256);
            new Span<byte>((void*)p, 256).Fill(0xAA);
            All(new HoldsBuilder { A = 1, B = new StringBuilder("x") }, p);
            All(new HoldsBuilder { A = 1 }, p);
            All(new HoldsList { A = 1, O = new List<int>() }, p);
            All(new Outer.Nested(), p);
            All(new Derived(), p);
            All(new Derived2(), p);
            All(new XDerived(), p);
            All(new Late(), p);
            T("PtrToStructure existing", () => Marshal.PtrToStructure(p, new Derived2()));
            T("SizeOf Holder", () => Console.WriteLine(Marshal.SizeOf<Holder>() + " " + Marshal.OffsetOf<Holder>("In")));
            T("SizeOf Holder2", () => Console.WriteLine(Marshal.SizeOf<Holder2>() + " " + Marshal.OffsetOf<Holder2>("In")));
            T("SizeOf HoldsBase", () => Console.WriteLine(Marshal.SizeOf<HoldsBase>()));
            T("SizeOf Auto", () => Marshal.SizeOf<Auto>());
            T("SizeOf Auto object", () => Marshal.SizeOf((object)new Auto()));
            T("OffsetOf Auto", () => Marshal.OffsetOf<Auto>("Q"));
            T("StructureToPtr Auto", () => Marshal.StructureToPtr(new Auto(), p, false));
            T("PtrToStructure Auto", () => Marshal.PtrToStructure<Auto>(p));
            T("PtrToStructure Auto existing", () => Marshal.PtrToStructure(p, new Auto()));
            T("DestroyStructure Auto", () => Marshal.DestroyStructure<Auto>(p));
            T("OffsetOf Derived own", () => Marshal.OffsetOf<Derived>("B"));
            T("OffsetOf Derived missing", () => Marshal.OffsetOf<Derived>("Nope"));
            // (nothing was written so far)
            bool untouched = true;
            for (int i = 0; i < 256; i++) untouched &= ((byte*)p)[i] == 0xAA;
            Console.WriteLine("untouched " + untouched);
            Partly("Partial", p, () => Marshal.StructureToPtr(new Partial { X = 0x11223344, In = new HoldsBuilder { A = 0x55667788 }, Y = 0x99 }, p, false));
            Partly("Partial old", p, () => Marshal.StructureToPtr(new Partial { X = 0x11223344, In = new HoldsBuilder { A = 0x55667788 }, Y = 0x99 }, p, true));
            Partly("PartialClass", p, () => Marshal.StructureToPtr(new PartialClass { X = 0x11223344, In = new InnerBad { A = 5 }, Y = 0x99 }, p, false));
            Partly("PartialClass null", p, () => Marshal.StructureToPtr(new PartialClass { X = 0x11223344, Y = 0x99 }, p, false));
            Partly("PtrToStructure Partial", p, () => Marshal.PtrToStructure<Partial>(p));
            Partly("DestroyStructure Partial", p, () => Marshal.DestroyStructure<Partial>(p));
            Marshal.FreeHGlobal(p);
        }
    }
}
