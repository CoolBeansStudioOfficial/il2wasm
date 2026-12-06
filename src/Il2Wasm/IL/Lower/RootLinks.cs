#nullable enable
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Memory;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// Shift 2 piece 4b, step 1 (SHIFT-2.md 5.8): a store through an address that can land in an Inside slot (StoreKind.LinkAt)
// asks the run time for the slot's object (Rt.ArenaLinkAt: Rt.SlotOwner's page lookup, then Rt.ArenaIsSlot). Where the
// address is directly a field or element address of an object in hand (Memory/StoreKinds.cs DirectSlot), that object
// is the slot's, and the store links on it as a store through it does (Rt.ArenaLink, the element's slot 0):
//   - a field the groups call Inside: Inside for every cycle-capable type that has it (StoreKinds.cs's contract), so
//     the run time would find this object whenever its type is a member's. When it is not (a subclass that is not
//     cycle-capable), Rt.ArenaLink's CanLink is false and the store is a plain counted one, as Rt.SlotOwner's 0 makes
//     it, and as `o.f = v` on such a subclass is today;
//   - an array: Rt.SlotOwner gives the array whenever its type is cycle-capable (an array type is exactly when its
//     elements are Inside), and Rt.ArenaLink on an array of another group, or of none, is the plain store again. So
//     the array's dynamic type (a covariant Base[] that is a Derived[]) does not matter.
// A field the groups do not call Inside is no slot of any member: such a store is Plain (Memory/Groups.cs KindOf);
// under IL2WASM_VERIFY_ROOT_LINKS=1 or the checked build it stays LinkAt here, after Rt.VerifyRootPlain's assertion.
// The threads build's store region still locks at the address (StoreLockAtIf, which finds the same object).
// IL2WASM_NO_ROOT_LINKS=1: off.
sealed partial class FunctionLowering
{
    partial void RootLink(Node site, ref Node? root, ref bool element)
    {
        if (StoreKinds.DirectSlot(site) is not { } d) return;
        bool member = d.Element ? ArrayMayLink(d.Root.Type) : C.Groups.IsInsideField(d.Field!);
        if (!member)
        {
            if (!StoreKinds.VerifyRootLinks) return;
            // (the slot's address, as the store computes it: the address operand, a struct field's offset added)
            Get(site.A[0]);
            if (site.Op == Opc.StFld && site.X is FieldDesc f && Types.IlContext.FieldOffset(f) is var off and not 0) { E.I32(off); E.Op(WOp.I32Add); }
            E.Call(C.CoreFn("Rt", "VerifyRootPlain"));
            return;
        }
        root = d.Root;
        element = d.Element;
    }

    /// <summary>Some cycle-capable array type is one an array of this static type can be (Memory/Groups.cs's ArrayMayLink).</summary>
    bool ArrayMayLink(TypeDesc? staticType) => C.ArrayMayLink(staticType);
}
