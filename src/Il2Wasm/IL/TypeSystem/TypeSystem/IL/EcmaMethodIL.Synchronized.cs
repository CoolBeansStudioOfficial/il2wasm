// il2wasm: [MethodImpl(MethodImplOptions.Synchronized)] (ECMA-335 II.23.1.11). The runtime holds the method's lock while
// it runs: `this` for an instance method, the type's RuntimeType object for a static one, released on every exit,
// exceptions included. CoreCLR's JIT and NativeAOT add the monitor calls when they compile the method; here the body is
// rewritten once, where its IL is read, to what `lock` compiles to, so every pass (the importer, the memory analysis,
// the inliner, the interpreter of static constructors) sees the same body with Monitor's public entries in it:
//
//     object o = this;  (static: Type.GetTypeFromHandle(<the type>))     bool taken = false;
//     try { Monitor.Enter(o, ref taken); <the body, each ret a leave to the end> }
//     finally { if (taken) Monitor.Exit(o); }
//     end: return the saved value
//
// The body's own offsets move (its branches become long, its rets leaves); its exception regions and sequence points
// are moved with them. The added calls and the static method's type use tokens of their own (SyntheticToken).

using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

namespace Internal.IL
{
    public sealed partial class EcmaMethodIL
    {
        /// <summary>The table byte of the tokens the rewrite adds (none in ECMA-335); the row is an index into _synthetic.</summary>
        private const int SyntheticToken = 0x7F000000;

        private object[] _synthetic;
        private int[] _offsetMap; // (an offset of the original body, its end included, to the rewritten body's)
        private int _maxStack;

        private void Synchronize()
        {
            TypeSystemContext ctx = _method.Context;
            MetadataType monitor = ctx.SystemModule.GetKnownType("System.Threading"u8, "Monitor"u8);
            MethodDesc enter = monitor.GetMethods().Single(m => m.GetName() == "Enter" && m.Signature.Length == 2 && m.Signature[1].IsByRef);
            MethodDesc exit = monitor.GetMethods().Single(m => m.GetName() == "Exit" && m.Signature.Length == 1);
            bool isStatic = _method.Signature.IsStatic;
            TypeDesc returnType = _method.Signature.ReturnType;
            bool returns = !returnType.IsVoid;

            var synthetic = new List<object> { enter, exit };
            int Token(object o) { synthetic.Add(o); return SyntheticToken | (synthetic.Count - 1); }

            LocalVariableDefinition[] locals = GetLocals();
            int lockLocal = locals.Length, takenLocal = locals.Length + 1, returnLocal = locals.Length + 2;
            var newLocals = new List<LocalVariableDefinition>(locals)
            {
                new LocalVariableDefinition(ctx.GetWellKnownType(WellKnownType.Object), false),
                new LocalVariableDefinition(ctx.GetWellKnownType(WellKnownType.Boolean), false),
            };
            if (returns) newLocals.Add(new LocalVariableDefinition(returnType, false));

            byte[] il = _methodBody.GetILBytes();
            var output = new List<byte>(il.Length + 64);
            void Op(ILOpcode op) { if ((int)op > 0xFF) output.Add(0xFE); output.Add((byte)op); }
            void U16(int v) { output.Add((byte)v); output.Add((byte)(v >> 8)); }
            void I32(int v) { output.Add((byte)v); output.Add((byte)(v >> 8)); output.Add((byte)(v >> 16)); output.Add((byte)(v >> 24)); }
            void Local(ILOpcode op, int index) { Op(op); U16(index); }

            // the lock object, and taken = false (the body's locals need not be zeroed: IsInitLocals is the body's)
            if (isStatic)
            {
                MethodDesc fromHandle = ctx.SystemModule.GetKnownType("System"u8, "Type"u8).GetMethods().Single(m => m.GetName() == "GetTypeFromHandle");
                Op(ILOpcode.ldtoken); I32(Token(_method.OwningType.InstantiateAsOpen()));
                Op(ILOpcode.call); I32(Token(fromHandle));
            }
            else
            {
                Op(ILOpcode.ldarg_0);
            }
            Local(ILOpcode.stloc, lockLocal);
            Op(ILOpcode.ldc_i4_0);
            Local(ILOpcode.stloc, takenLocal);
            int tryStart = output.Count;
            Local(ILOpcode.ldloc, lockLocal);
            Local(ILOpcode.ldloca, takenLocal);
            Op(ILOpcode.call); I32(SyntheticToken | 0);

            // the body: each instruction's new offset first (branches long, ret a leave), then the bytes
            int bodyStart = output.Count;
            var map = new int[il.Length + 1];
            Array.Fill(map, -1);
            var reader = new ILReader(il);
            int at = bodyStart;
            while (reader.HasNext)
            {
                map[reader.Offset] = at;
                int start = reader.Offset;
                ILOpcode op = reader.ReadILOpcode();
                if (op == ILOpcode.ret) { at += returns ? 9 : 5; continue; }
                if (op.IsBranch()) { reader.ReadBranchDestination(op); at += 5; continue; }
                reader.Skip(op);
                at += reader.Offset - start;
            }
            map[il.Length] = at;
            int tryEnd = at, handlerEnd = tryEnd + 16;

            reader = new ILReader(il);
            while (reader.HasNext)
            {
                int start = reader.Offset;
                ILOpcode op = reader.ReadILOpcode();
                if (op == ILOpcode.ret)
                {
                    if (returns) Local(ILOpcode.stloc, returnLocal);
                    Op(ILOpcode.leave); I32(handlerEnd - (output.Count + 4));
                }
                else if (op.IsBranch())
                {
                    int target = map[reader.ReadBranchDestination(op)];
                    ILOpcode wide = op == ILOpcode.leave_s ? ILOpcode.leave : op >= ILOpcode.br_s && op <= ILOpcode.blt_un_s ? op + (ILOpcode.br - ILOpcode.br_s) : op;
                    Op(wide); I32(target - (output.Count + 4));
                }
                else if (op == ILOpcode.switch_)
                {
                    uint count = reader.ReadILUInt32();
                    int end = reader.Offset + checked((int)count * 4), newEnd = map[start] + 5 + checked((int)count * 4);
                    Op(op); I32((int)count);
                    for (uint i = 0; i < count; i++) I32(map[end + (int)reader.ReadILUInt32()] - newEnd);
                }
                else if (op == ILOpcode.tail)
                {
                    // (a tail call cannot leave a try: the call is made as a plain one, as the JIT does in a synchronized method)
                    Op(ILOpcode.nop); Op(ILOpcode.nop);
                }
                else
                {
                    reader.Skip(op);
                    for (int i = start; i < reader.Offset; i++) output.Add(il[i]);
                }
            }

            // finally { if (taken) Monitor.Exit(o); }  end: return the saved value
            Local(ILOpcode.ldloc, takenLocal);
            Op(ILOpcode.brfalse_s); output.Add(9);
            Local(ILOpcode.ldloc, lockLocal);
            Op(ILOpcode.call); I32(SyntheticToken | 1);
            Op(ILOpcode.endfinally);
            if (returns) Local(ILOpcode.ldloc, returnLocal);
            Op(ILOpcode.ret);

            // the body's regions moved, then the new finally (outermost, so last)
            var regions = new List<ILExceptionRegion>();
            foreach (ILExceptionRegion r in GetExceptionRegions())
            {
                int tryOffset = map[r.TryOffset], handlerOffset = map[r.HandlerOffset];
                regions.Add(new ILExceptionRegion(r.Kind, tryOffset, map[r.TryOffset + r.TryLength] - tryOffset,
                    handlerOffset, map[r.HandlerOffset + r.HandlerLength] - handlerOffset, r.ClassToken,
                    r.Kind == ILExceptionRegionKind.Filter ? map[r.FilterOffset] : r.FilterOffset));
            }
            regions.Add(new ILExceptionRegion(ILExceptionRegionKind.Finally, tryStart, tryEnd - tryStart, tryEnd, handlerEnd - tryEnd, 0, -1));

            _ilBytes = output.ToArray();
            _locals = newLocals.ToArray();
            _ilExceptionRegions = regions.ToArray();
            _synthetic = synthetic.ToArray();
            _offsetMap = map;
            _maxStack = Math.Max(_methodBody.MaxStack, 2);
        }

        /// <summary>The debug information with the body's offsets moved as the rewrite moved them.</summary>
        private sealed class MovedDebugInformation : MethodDebugInformation
        {
            private readonly MethodDebugInformation _inner;
            private readonly int[] _map;

            public MovedDebugInformation(MethodDebugInformation inner, int[] map) { _inner = inner; _map = map; }

            public override bool IsStateMachineMoveNextMethod => _inner.IsStateMachineMoveNextMethod;
            public override IEnumerable<ILSequencePoint> GetSequencePoints() =>
                _inner.GetSequencePoints().Select(s => (uint)s.Offset < (uint)_map.Length && _map[s.Offset] >= 0 ? new ILSequencePoint(_map[s.Offset], s.Document, s.LineNumber) : s);
            public override IEnumerable<ILLocalVariable> GetLocalVariables() => _inner.GetLocalVariables();
            public override IEnumerable<string> GetParameterNames() => _inner.GetParameterNames();
        }
    }
}
