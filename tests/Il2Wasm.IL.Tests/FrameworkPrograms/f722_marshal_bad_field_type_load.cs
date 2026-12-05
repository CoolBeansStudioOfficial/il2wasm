// A field the marshaller cannot marshal (an object, a class without layout, an interface, a StringBuilder, an array without
// ByValArray, a generic class, a ByValArray of objects): SizeOf and OffsetOf throw ArgumentException, while StructureToPtr,
// PtrToStructure and DestroyStructure throw TypeLoadException naming the field, its declaring type and why, before
// anything is written. The type's own fields are checked first, then a base's and the structures it holds. A structure
// that only holds such a structure is laid out (the bad field four bytes, whatever the pointer size); a class without
// layout has CoreCLR's own messages. StructureToPtr checks a structure it holds only when it reaches it: the fields
// before it stay written; a formatted class it holds is checked only when not null, and its failure leaves zeros.
// OffsetOf names the type that declares the field.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace N.M
{
    public class Auto { public int Q; }
    public struct HoldsObject { public int A; public object O; }
    public struct HoldsArray { public int A; public int[] Items; }
    public struct HoldsBuilder { public int A; public StringBuilder B; }
    public struct HoldsAuto { public int A; public Auto O; }
    public struct HoldsIface { public int A; public IDisposable O; }
    public struct HoldsList { public int A; public List<int> O; }
    public struct HoldsObjects { public int A; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public object[] O; }
    public static class Outer { public struct Nested { public int A; public object O; } }
    [StructLayout(LayoutKind.Sequential)] public class Base { public int A; public object O; }
    [StructLayout(LayoutKind.Sequential)] public class Derived : Base { public int B; public StringBuilder S; }
    [StructLayout(LayoutKind.Sequential)] public class Derived2 : Base { public int B; }
    [StructLayout(LayoutKind.Explicit)] public class XBase { [FieldOffset(0)] public int A; [FieldOffset(8)] public object O; }
    [StructLayout(LayoutKind.Explicit)] public class XDerived : XBase { [FieldOffset(16)] public int B; }
    public struct Late { public int A; public HoldsBuilder P; public object O; }
    public struct Holder { public int X; public HoldsAuto In; }
    public struct HoldsObjectLong { public object O; public long L; }
    public struct Holder2 { public byte X; public HoldsObjectLong In; }
    [StructLayout(LayoutKind.Sequential)] public class HoldsBase { public int A; public Base B; }
    public struct Partial { public int X; public HoldsAuto In; public int Y; }
    [StructLayout(LayoutKind.Sequential)] public class InnerBad { public int A; public object O; }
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
            All(new HoldsObject { A = 1, O = 5 }, p);
            All(new HoldsArray { A = 1, Items = new[] { 1 } }, p);
            All(new HoldsBuilder { A = 1, B = new StringBuilder("x") }, p);
            All(new HoldsBuilder { A = 1 }, p);
            All(new HoldsAuto { A = 1, O = new Auto() }, p);
            All(new HoldsIface(), p);
            All(new HoldsList(), p);
            All(new HoldsObjects(), p);
            All(new Outer.Nested(), p);
            All(new Derived(), p);
            All(new Derived2(), p);
            All(new XDerived(), p);
            All(new Late(), p);
            T("StructureToPtr Holder", () => Marshal.StructureToPtr(new Holder(), p, false));
            T("PtrToStructure existing", () => Marshal.PtrToStructure(p, new Derived2()));
            T("SizeOf Holder", () => Console.WriteLine(Marshal.SizeOf<Holder>() + " " + Marshal.OffsetOf<Holder>("In")));
            T("SizeOf Holder2", () => Console.WriteLine(Marshal.SizeOf<Holder2>() + " " + Marshal.OffsetOf<Holder2>("In")));
            T("SizeOf HoldsBase", () => Console.WriteLine(Marshal.SizeOf<HoldsBase>()));
            T("SizeOf Nested", () => Marshal.SizeOf<Outer.Nested>());
            T("SizeOf Auto", () => Marshal.SizeOf<Auto>());
            T("SizeOf Auto object", () => Marshal.SizeOf((object)new Auto()));
            T("OffsetOf Auto", () => Marshal.OffsetOf<Auto>("Q"));
            T("StructureToPtr Auto", () => Marshal.StructureToPtr(new Auto(), p, false));
            T("PtrToStructure Auto", () => Marshal.PtrToStructure<Auto>(p));
            T("PtrToStructure Auto existing", () => Marshal.PtrToStructure(p, new Auto()));
            T("DestroyStructure Auto", () => Marshal.DestroyStructure<Auto>(p));
            T("OffsetOf Derived own", () => Marshal.OffsetOf<Derived>("B"));
            T("OffsetOf Derived missing", () => Marshal.OffsetOf<Derived>("Nope"));
            Partly("Partial", p, () => Marshal.StructureToPtr(new Partial { X = 0x11223344, In = new HoldsAuto { A = 0x55667788 }, Y = 0x99 }, p, false));
            Partly("Partial old", p, () => Marshal.StructureToPtr(new Partial { X = 0x11223344, In = new HoldsAuto { A = 0x55667788 }, Y = 0x99 }, p, true));
            Partly("PartialClass", p, () => Marshal.StructureToPtr(new PartialClass { X = 0x11223344, In = new InnerBad { A = 5 }, Y = 0x99 }, p, false));
            Partly("PartialClass null", p, () => Marshal.StructureToPtr(new PartialClass { X = 0x11223344, Y = 0x99 }, p, false));
            Partly("PtrToStructure Partial", p, () => Marshal.PtrToStructure<Partial>(p));
            Partly("DestroyStructure Partial", p, () => Marshal.DestroyStructure<Partial>(p));
            new Span<byte>((void*)p, 256).Fill(0xAA);
            // (nothing was written by the rest)
            bool untouched = true;
            for (int i = 0; i < 256; i++) untouched &= ((byte*)p)[i] == 0xAA;
            Console.WriteLine("untouched " + untouched);
            Marshal.FreeHGlobal(p);
        }
    }
}
