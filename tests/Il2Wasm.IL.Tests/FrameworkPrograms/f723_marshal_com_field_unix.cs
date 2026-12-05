// expect lines: .NET 11 on linux-x64 (CoreCLR on Unix, which has no COM). A field Windows marshals through COM (an object
// as a VARIANT, an array as a SAFEARRAY, a class or an interface as an interface pointer) cannot be marshalled where
// there is no COM, as on WebAssembly: SizeOf throws ArgumentException; StructureToPtr, PtrToStructure and
// DestroyStructure throw TypeLoadException naming the field, its declaring type and why. The Windows oracle of the IL
// tests marshals these, so the output is Unix .NET's, recorded. (f722 has the fields no platform marshals.)
// expect: SizeOf HoldsObject: System.ArgumentException: Type 'N.M.HoldsObject' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.\n
// expect: StructureToPtr HoldsObject: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsObject': Invalid managed/unmanaged type combination (Marshaling to and from COM VARIANTs isn't supported).\n
// expect: PtrToStructure HoldsObject: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsObject': Invalid managed/unmanaged type combination (Marshaling to and from COM VARIANTs isn't supported).\n
// expect: DestroyStructure HoldsObject: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsObject': Invalid managed/unmanaged type combination (Marshaling to and from COM VARIANTs isn't supported).\n
// expect: SizeOf HoldsArray: System.ArgumentException: Type 'N.M.HoldsArray' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.\n
// expect: StructureToPtr HoldsArray: System.TypeLoadException: Cannot marshal field 'Items' of type 'N.M.HoldsArray': Invalid managed/unmanaged type combination (Array fields must be paired with ByValArray).\n
// expect: PtrToStructure HoldsArray: System.TypeLoadException: Cannot marshal field 'Items' of type 'N.M.HoldsArray': Invalid managed/unmanaged type combination (Array fields must be paired with ByValArray).\n
// expect: DestroyStructure HoldsArray: System.TypeLoadException: Cannot marshal field 'Items' of type 'N.M.HoldsArray': Invalid managed/unmanaged type combination (Array fields must be paired with ByValArray).\n
// expect: SizeOf HoldsAuto: System.ArgumentException: Type 'N.M.HoldsAuto' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.\n
// expect: StructureToPtr HoldsAuto: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsAuto': Invalid managed/unmanaged type combination (Marshaling to and from COM interface pointers isn't supported).\n
// expect: PtrToStructure HoldsAuto: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsAuto': Invalid managed/unmanaged type combination (Marshaling to and from COM interface pointers isn't supported).\n
// expect: DestroyStructure HoldsAuto: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsAuto': Invalid managed/unmanaged type combination (Marshaling to and from COM interface pointers isn't supported).\n
// expect: SizeOf HoldsIface: System.ArgumentException: Type 'N.M.HoldsIface' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.\n
// expect: StructureToPtr HoldsIface: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsIface': Invalid managed/unmanaged type combination (Marshaling to and from COM interface pointers isn't supported).\n
// expect: PtrToStructure HoldsIface: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsIface': Invalid managed/unmanaged type combination (Marshaling to and from COM interface pointers isn't supported).\n
// expect: DestroyStructure HoldsIface: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsIface': Invalid managed/unmanaged type combination (Marshaling to and from COM interface pointers isn't supported).\n
// expect: SizeOf HoldsObjects: System.ArgumentException: Type 'N.M.HoldsObjects' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.\n
// expect: StructureToPtr HoldsObjects: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsObjects': Signature is not Interop compatible.\n
// expect: PtrToStructure HoldsObjects: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsObjects': Signature is not Interop compatible.\n
// expect: DestroyStructure HoldsObjects: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsObjects': Signature is not Interop compatible.\n
// expect: SizeOf Nested: System.ArgumentException: Type 'N.M.Outer+Nested' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.\n
// expect: StructureToPtr Nested: System.TypeLoadException: Cannot marshal field 'O' of type 'Nested': Invalid managed/unmanaged type combination (Marshaling to and from COM VARIANTs isn't supported).\n
// expect: PtrToStructure Nested: System.TypeLoadException: Cannot marshal field 'O' of type 'Nested': Invalid managed/unmanaged type combination (Marshaling to and from COM VARIANTs isn't supported).\n
// expect: DestroyStructure Nested: System.TypeLoadException: Cannot marshal field 'O' of type 'Nested': Invalid managed/unmanaged type combination (Marshaling to and from COM VARIANTs isn't supported).\n
// expect: SizeOf Derived2: System.ArgumentException: Type 'N.M.Derived2' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.\n
// expect: StructureToPtr Derived2: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.Base': Invalid managed/unmanaged type combination (Marshaling to and from COM VARIANTs isn't supported).\n
// expect: PtrToStructure Derived2: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.Base': Invalid managed/unmanaged type combination (Marshaling to and from COM VARIANTs isn't supported).\n
// expect: DestroyStructure Derived2: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.Base': Invalid managed/unmanaged type combination (Marshaling to and from COM VARIANTs isn't supported).\n
// expect: 12 4\n
// expect: SizeOf Holder: ok\n
// expect: StructureToPtr Holder: System.TypeLoadException: Cannot marshal field 'O' of type 'N.M.HoldsAuto': Invalid managed/unmanaged type combination (Marshaling to and from COM interface pointers isn't supported).\n
using System;
using System.Runtime.InteropServices;

namespace N.M
{
    public class Auto { public int Q; }
    public struct HoldsObject { public int A; public object O; }
    public struct HoldsArray { public int A; public int[] Items; }
    public struct HoldsAuto { public int A; public Auto O; }
    public struct HoldsIface { public int A; public IDisposable O; }
    public struct HoldsObjects { public int A; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public object[] O; }
    public static class Outer { public struct Nested { public int A; public object O; } }
    [StructLayout(LayoutKind.Sequential)] public class Base { public int A; public object O; }
    [StructLayout(LayoutKind.Sequential)] public class Derived2 : Base { public int B; }
    public struct Holder { public int X; public HoldsAuto In; }

    static class Program
    {
        static void T(string n, Action a)
        {
            try { a(); Console.WriteLine(n + ": ok"); }
            catch (Exception e) { Console.WriteLine(n + ": " + e.GetType() + ": " + e.Message); }
        }

        static void All<X>(X value, IntPtr p) where X : new()
        {
            string n = typeof(X).Name;
            T("SizeOf " + n, () => Marshal.SizeOf<X>());
            T("StructureToPtr " + n, () => Marshal.StructureToPtr(value, p, false));
            T("PtrToStructure " + n, () => Marshal.PtrToStructure<X>(p));
            T("DestroyStructure " + n, () => Marshal.DestroyStructure<X>(p));
        }

        static void Main()
        {
            var p = Marshal.AllocHGlobal(256);
            All(new HoldsObject { A = 1, O = 5 }, p);
            All(new HoldsArray { A = 1, Items = new[] { 1 } }, p);
            All(new HoldsAuto { A = 1, O = new Auto() }, p);
            All(new HoldsIface(), p);
            All(new HoldsObjects(), p);
            All(new Outer.Nested(), p);
            All(new Derived2(), p);
            T("SizeOf Holder", () => Console.WriteLine(Marshal.SizeOf<Holder>() + " " + Marshal.OffsetOf<Holder>("In")));
            T("StructureToPtr Holder", () => Marshal.StructureToPtr(new Holder(), p, false));
            Marshal.FreeHGlobal(p);
        }
    }
}
