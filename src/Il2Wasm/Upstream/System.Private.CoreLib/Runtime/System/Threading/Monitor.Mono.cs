// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// il2wasm: Mono's runtime half of Monitor. An object's lock state lives in a table in linear memory keyed by the
// object's address (il2wasm's object header has no sync word).
//   The threaded build (docs/design/SHIFT-3.md 2.4.1): a lock-free table of entries found by compare-and-swap, a thin
//   lock word per entry (one compare-and-swap to enter, one to exit), and waits per waiter (Boundary/Waits.cs): a
//   thread that waits sleeps on a word of its own and only the thread that hands it the lock wakes it. No runtime lock,
//   no wake of every waiter. A lock on an object only its thread reaches (Rt.LocalLock, Lower/MonitorElision.cs) takes
//   the thread's own table, with plain loads and stores.
//   A build without threads, and IL2WASM_OLD_MONITOR=1: the table under the runtime lock, where a thread that has to
//   wait sleeps on the runtime's generation counter (Il2Wasm.Runtime.Threads), which every exit and pulse bumps (the
//   code after each `if (New)`, unchanged). The engine thread never blocks: it spins (section 4.5).

using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Il2Wasm.Runtime;

namespace System.Threading
{
    public static partial class Monitor
    {
        // entry: [0] object address, [4] owner thread id, [8] depth, [12] first waiter, [16] last waiter. A waiter is a
        // record of its own, [0] the next, [4] pulsed: a pulse goes to the waiter that has waited longest, as .NET's
        // (a count of pulses any later wait could take let a thread that pulsed and then waited take its own pulse, and
        // the thread it was for wait on: PLINQ's ordered merge, its consumer and a producer on one lock, waited forever)
        const int EntrySize = 20;
        static int s_table, s_cap, s_used;

        /// <summary>The entry of an object (under the runtime lock); 0 when it has none and create is false.</summary>
        static int Find(int key, bool create)
        {
            if (s_cap == 0) { if (!create) return 0; Grow(); }
            while (true)
            {
                int mask = s_cap - 1;
                int i = (int)(((uint)key >> 3) * 2654435761u) & mask;
                while (true)
                {
                    int e = s_table + i * EntrySize;
                    int k = Mem.LoadI32(e);
                    if (k == key) return e;
                    if (k == 0) break;
                    i = (i + 1) & mask;
                }
                if (!create) return 0;
                if ((s_used + 1) * 2 > s_cap) { Grow(); continue; }
                int ne = s_table + i * EntrySize;
                Mem.StoreI32(ne, key);
                s_used++;
                return ne;
            }
        }

        /// <summary>Rehashes the entries in use (owned or waited on) into a table with room: idle ones are dropped (an
        /// object freed and another allocated at its address finds no stale state).</summary>
        static void Grow()
        {
            int oldTable = s_table, oldCap = s_cap, live = 0;
            for (int i = 0; i < oldCap; i++)
            {
                int e = oldTable + i * EntrySize;
                if (Mem.LoadI32(e) != 0 && InUse(e)) live++;
            }
            int cap = 16;
            while (cap < live * 4) cap *= 2;
            s_table = Rt.Alloc(cap * EntrySize);
            Mem.Fill(s_table, 0, cap * EntrySize);
            s_cap = cap;
            s_used = 0;
            for (int i = 0; i < oldCap; i++)
            {
                int e = oldTable + i * EntrySize;
                if (Mem.LoadI32(e) == 0 || !InUse(e)) continue;
                int ne = Find(Mem.LoadI32(e), true);
                Mem.Copy(ne + 4, e + 4, EntrySize - 4);
            }
            if (oldCap != 0) Rt.Free(oldTable, oldCap * EntrySize);
        }

        static bool InUse(int e) => Mem.LoadI32(e + 4) != 0 || Mem.LoadI32(e + 12) != 0;

        /// <summary>Takes the lock if it is free or ours; false if another thread holds it (its owner).</summary>
        static bool TryTake(object obj, out int owner)
        {
            // (the owner: the thread's id, or the finalizer thread's inside an inline finalizer, FinalizerThread)
            int me = FinalizerThread.MonitorOwner();
            Rt.RuntimeLock();
            int e = Find(Rt.AddressOf(obj), true);
            owner = Mem.LoadI32(e + 4);
            bool ok = owner == 0 || owner == me;
            if (ok) { Mem.StoreI32(e + 4, me); Mem.StoreI32(e + 8, Mem.LoadI32(e + 8) + 1); }
            Rt.RuntimeUnlock();
            return ok;
        }

        /// <summary>Waits until the lock is taken, or the timeout (ms, -1 forever) passes.</summary>
        static bool Take(object obj, int millisecondsTimeout)
        {
            // (with no other thread the lock is free or ours, but where a finalizer interrupted its holder: FinalizerThread.CheckBlock)
            if (Rt.SingleThreaded())
            {
                if (TryTake(obj, out int holder)) return true;
                if (millisecondsTimeout < 0) FinalizerThread.CheckBlock(holder);
                return false;
            }
            long end = millisecondsTimeout < 0 ? long.MaxValue : Engine.MonotonicNs() + (long)millisecondsTimeout * 1000000;
            while (true)
            {
                int g = Atomic.Load32(ref Threads.s_generation);
                if (TryTake(obj, out int owner)) return true;
                if (millisecondsTimeout == 0 || Engine.MonotonicNs() >= end) return false;
                // (a finalizer that waits for the thread whose code it interrupted would wait forever)
                if (millisecondsTimeout < 0) FinalizerThread.CheckBlock(owner);
                Threads.WaitGenerationHolding(g);
            }
        }

        public static void Enter(object obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            if (New) { if (Rt.LocalLock(obj)) LocalEnter(obj); else NewTake(obj, -1); return; }
            Take(obj, -1);
        }

        public static void Enter(object obj, ref bool lockTaken)
        {
            if (lockTaken)
                throw new ArgumentException(SR.Argument_MustBeFalse, nameof(lockTaken));

            ReliableEnterTimeout(obj, (int)Timeout.Infinite, ref lockTaken);
        }

        public static void Exit(object obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            if (New) { if (Rt.LocalLock(obj)) LocalExit(obj); else NewExit(obj); return; }
            int me = FinalizerThread.MonitorOwner();
            Rt.RuntimeLock();
            int e = Find(Rt.AddressOf(obj), false);
            if (e == 0 || Mem.LoadI32(e + 4) != me)
            {
                Rt.RuntimeUnlock();
                throw new SynchronizationLockException(SR.Lock_Exit_SynchronizationLockException);
            }
            int depth = Mem.LoadI32(e + 8) - 1;
            Mem.StoreI32(e + 8, depth);
            if (depth == 0) Mem.StoreI32(e + 4, 0);
            Rt.RuntimeUnlock();
            if (depth == 0 && !Rt.SingleThreaded()) Threads.WakeAll();
        }

        public static bool TryEnter(object obj)
        {
            bool lockTaken = false;
            TryEnter(obj, 0, ref lockTaken);
            return lockTaken;
        }

        public static void TryEnter(object obj, ref bool lockTaken)
        {
            if (lockTaken)
                throw new ArgumentException(SR.Argument_MustBeFalse, nameof(lockTaken));

            ReliableEnterTimeout(obj, 0, ref lockTaken);
        }

        public static bool TryEnter(object obj, int millisecondsTimeout)
        {
            bool lockTaken = false;
            TryEnter(obj, millisecondsTimeout, ref lockTaken);
            return lockTaken;
        }

        public static void TryEnter(object obj, int millisecondsTimeout, ref bool lockTaken)
        {
            if (lockTaken)
                throw new ArgumentException(SR.Argument_MustBeFalse, nameof(lockTaken));
            ReliableEnterTimeout(obj, millisecondsTimeout, ref lockTaken);
        }

        public static bool IsEntered(object obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            if (New) return Rt.LocalLock(obj) ? LocalFind(Rt.AddressOf(obj)) >= 0 : NewIsEntered(obj);
            Rt.RuntimeLock();
            int e = Find(Rt.AddressOf(obj), false);
            bool r = e != 0 && Mem.LoadI32(e + 4) == FinalizerThread.MonitorOwner();
            Rt.RuntimeUnlock();
            return r;
        }

        public static bool Wait(object obj, int millisecondsTimeout)
        {
            ArgumentNullException.ThrowIfNull(obj);
            ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeout, -1);
            if (New) return Rt.LocalLock(obj) ? LocalWait(obj, millisecondsTimeout) : NewWait(obj, millisecondsTimeout);
            int me = FinalizerThread.MonitorOwner(), key = Rt.AddressOf(obj);
            Rt.RuntimeLock();
            int e = Find(key, false);
            if (e == 0 || Mem.LoadI32(e + 4) != me)
            {
                Rt.RuntimeUnlock();
                throw new SynchronizationLockException();
            }
            // (Monitor.Mono.cs's ObjWait: a wait that may block needs threads; with one driven by the host it throws, Boundary/EventLoop.cs)
            if (millisecondsTimeout != 0 && Il2Wasm.Runtime.EventLoop.HostDriven)
            {
                Rt.RuntimeUnlock();
                RuntimeFeature.ThrowIfMultithreadingIsNotSupported();
            }
            // release the lock entirely, and wait for a pulse: at the end of the waiters
            int depth = Mem.LoadI32(e + 8);
            Mem.StoreI32(e + 4, 0);
            Mem.StoreI32(e + 8, 0);
            int node = Rt.Alloc(8);
            Mem.StoreI32(node, 0);
            Mem.StoreI32(node + 4, 0);
            int last = Mem.LoadI32(e + 16);
            if (last == 0) Mem.StoreI32(e + 12, node); else Mem.StoreI32(last, node);
            Mem.StoreI32(e + 16, node);
            Rt.RuntimeUnlock();
            Threads.WakeAll();
            long end = millisecondsTimeout < 0 ? long.MaxValue : Engine.MonotonicNs() + (long)millisecondsTimeout * 1000000;
            bool signaled = false;
            while (true)
            {
                int g = Atomic.Load32(ref Threads.s_generation);
                Rt.RuntimeLock();
                signaled = Mem.LoadI32(node + 4) != 0;
                bool done = signaled || Engine.MonotonicNs() >= end;
                // (the time is up: out of the waiters, so no pulse goes to it)
                if (!signaled && done) Unqueue(Find(key, false), node);
                Rt.RuntimeUnlock();
                if (done) break;
                Threads.WaitGeneration(g);
            }
            Rt.Free(node, 8);
            // take the lock back, at the depth it had
            Take(obj, -1);
            Rt.RuntimeLock();
            e = Find(key, false);
            Mem.StoreI32(e + 8, depth);
            Rt.RuntimeUnlock();
            return signaled;
        }

        public static void Pulse(object obj) => Signal(obj, false);

        public static void PulseAll(object obj) => Signal(obj, true);

        static void Signal(object obj, bool all)
        {
            ArgumentNullException.ThrowIfNull(obj);
            if (New) { if (Rt.LocalLock(obj)) LocalSignal(obj); else NewSignal(obj, all); return; }
            Rt.RuntimeLock();
            int e = Find(Rt.AddressOf(obj), false);
            if (e == 0 || Mem.LoadI32(e + 4) != FinalizerThread.MonitorOwner())
            {
                Rt.RuntimeUnlock();
                throw new SynchronizationLockException();
            }
            // the waiter that has waited longest (all of them), out of the waiters, pulsed
            do
            {
                int first = Mem.LoadI32(e + 12);
                if (first == 0) break;
                int next = Mem.LoadI32(first);
                Mem.StoreI32(e + 12, next);
                if (next == 0) Mem.StoreI32(e + 16, 0);
                Mem.StoreI32(first + 4, 1);
            } while (all);
            Rt.RuntimeUnlock();
            Threads.WakeAll();
        }

        /// <summary>A waiter out of the entry's waiters (under the runtime lock).</summary>
        static void Unqueue(int e, int node)
        {
            int prev = 0;
            for (int w = Mem.LoadI32(e + 12); w != 0; prev = w, w = Mem.LoadI32(w))
            {
                if (w != node) continue;
                int next = Mem.LoadI32(w);
                if (prev == 0) Mem.StoreI32(e + 12, next); else Mem.StoreI32(prev, next);
                if (Mem.LoadI32(e + 16) == w) Mem.StoreI32(e + 16, prev);
                return;
            }
        }

        private static void ReliableEnterTimeout(object obj, int timeout, ref bool lockTaken)
        {
            ArgumentNullException.ThrowIfNull(obj);

            ArgumentOutOfRangeException.ThrowIfLessThan(timeout, -1, "millisecondsTimeout");
            if (New) { lockTaken = Rt.LocalLock(obj) ? LocalEnter(obj) : NewTake(obj, timeout); return; }

            lockTaken = Take(obj, timeout);
        }

        // ---------------- the threaded build: entries found by compare-and-swap, waits per waiter ----------------

        /// <summary>The new table (folded at import: a build without threads and IL2WASM_OLD_MONITOR=1 have none of it).</summary>
        static bool New => Rt.ThreadMode() && !Rt.OldMonitor();

        // An entry (32 bytes, 8-aligned): [0] key, the object's address, and [4] state, which change together by one
        // 64-bit compare-and-swap (so an idle entry taken for another address can never be mistaken for the old one's);
        // [8] depth (the owner's alone: plain); [12] the queue lock (Waits.Lock), under which the two queues and the
        // waiters' flags change; [16]/[20] the first and last thread waiting to enter; [24]/[28] the first and last thread
        // in Wait. state: the owner's thread id (0 free), CondWaiters while a thread is in Wait, EnterWaiters while a
        // thread sleeps to enter. An entry whose state is 0 is idle: the same as no entry (an object freed and another
        // made at its address finds no stale state), and it may be taken for another address.
        const int NEntry = 32, NDepth = 8, NQLock = 12, NEnterHead = 16, NEnterTail = 20, NCondHead = 24, NCondTail = 28;
        const int OwnerMask = 0x1FFFFFFF, CondWaiters = 1 << 29, EnterWaiters = 1 << 30;
        // A table: [0] its capacity (a power of two), [4] the next table, then its entries. A key goes in one of the
        // Window entries after its hash's, in the first table with room; keys are only ever set (never cleared), so a
        // lookup stops at a never-used entry. A table whose window is full of entries in use chains a larger one (no
        // entry in use ever moves).
        const int Window = 16, TableHeader = 32, FirstCap = 256;
        // (the new table's statics in a class of their own: a build without threads reaches none of it, so its statics,
        // and so its bytes, are as before)
        static class NewTable
        {
            internal static int s_tables;
            // (insertions and the taking of idle entries for another address, one at a time: so a key is in one entry)
            internal static int s_insertLock;
        }
        // (a contended enter's spins before it sleeps)
        const int Spins = 64;

        static int Hash(int key) { uint h = (uint)key * 2654435761u; return (int)(h ^ (h >> 15)); }
        static unsafe ref int I32(int addr) => ref *(int*)addr;
        static unsafe ref long I64(int addr) => ref *(long*)addr;
        static long Pack(int key, int state) => (uint)key | ((long)state << 32);
        static int StateOf(long w) => (int)(w >> 32);
        static int KeyOf(long w) => (int)w;

        /// <summary>The entry of an address, or 0 (no entry: the object is not locked and nobody waits on it).</summary>
        static int Lookup(int key)
        {
            int h = Hash(key);
            for (int t = Atomic.Load32(ref NewTable.s_tables); t != 0; t = Atomic.Load32(ref I32(t + 4)))
            {
                int mask = Mem.LoadI32(t) - 1;
                for (int p = 0; p < Window; p++)
                {
                    int e = t + TableHeader + ((h + p) & mask) * NEntry;
                    int k = Atomic.Load32(ref I32(e));
                    if (k == key) return e;
                    if (k == 0) return 0;
                }
            }
            return 0;
        }

        static int MakeTable(int cap)
        {
            int raw = Rt.Alloc(TableHeader + cap * NEntry + 8);
            int t = (raw + 7) & ~7;
            Mem.Fill(t, 0, TableHeader + cap * NEntry);
            Mem.StoreI32(t, cap);
            return t;
        }

        /// <summary>Puts the address in an entry, owned by me (a never-used entry, or an idle one taken over); or finds the
        /// entry another thread put it in meanwhile. Returns the entry; acquired says whether it is mine.</summary>
        static int Insert(int key, int me, out bool acquired)
        {
            Waits.Lock(ref NewTable.s_insertLock);
            acquired = false;
            int e = Lookup(key);
            if (e == 0)
            {
                if (Atomic.Load32(ref NewTable.s_tables) == 0) Atomic.Store32(ref NewTable.s_tables, MakeTable(FirstCap));
                int h = Hash(key), last = 0;
                for (int t = Atomic.Load32(ref NewTable.s_tables); t != 0 && e == 0; t = Atomic.Load32(ref I32(t + 4)))
                {
                    last = t;
                    int mask = Mem.LoadI32(t) - 1;
                    for (int p = 0; p < Window; p++)
                    {
                        int c = t + TableHeader + ((h + p) & mask) * NEntry;
                        long w = Atomic.Load64(ref I64(c));
                        // (never used, or idle: no owner, nobody waits; only this thread changes keys)
                        if (StateOf(w) != 0) continue;
                        if (Atomic.CompareExchange64(ref I64(c), w, Pack(key, me)) == w) { e = c; acquired = true; break; }
                    }
                }
                if (e == 0)
                {
                    int t = MakeTable(Mem.LoadI32(last) * 4);
                    e = t + TableHeader + (Hash(key) & (Mem.LoadI32(t) - 1)) * NEntry;
                    Mem.StoreI64(e, Pack(key, me));
                    Atomic.Store32(ref I32(last + 4), t);
                    acquired = true;
                }
                if (acquired) Mem.StoreI32(e + NDepth, 1);
            }
            Waits.Unlock(ref NewTable.s_insertLock);
            return e;
        }

        /// <summary>Takes the lock (reentrant), waiting at most the timeout (ms, -1 forever, 0 not at all).</summary>
        static bool NewTake(object obj, int millisecondsTimeout)
        {
            int key = Rt.AddressOf(obj), me = FinalizerThread.MonitorOwner();
            int e = Lookup(key);
            if (e != 0)
            {
                long w = Atomic.Load64(ref I64(e));
                int st = StateOf(w);
                if (KeyOf(w) == key)
                {
                    if ((st & OwnerMask) == 0)
                    {
                        if (Atomic.CompareExchange64(ref I64(e), w, Pack(key, st | me)) == w) { Mem.StoreI32(e + NDepth, 1); return true; }
                    }
                    else if ((st & OwnerMask) == me) { Mem.StoreI32(e + NDepth, Mem.LoadI32(e + NDepth) + 1); return true; }
                }
            }
            else
            {
                Insert(key, me, out bool acquired);
                if (acquired) return true;
            }
            return TakeContended(key, me, millisecondsTimeout);
        }

        /// <summary>A record of a waiting thread: [0] the next in its queue, [4] its word (1 once a thread handed it the
        /// lock's turn), [8] 1 once pulsed (a Wait's record moved to the queue of those waiting to enter).</summary>
        const int WaiterSize = 12;

        static int NewWaiter()
        {
            int r = Rt.Alloc(WaiterSize);
            Mem.StoreI32(r, 0); Mem.StoreI32(r + 4, 0); Mem.StoreI32(r + 8, 0);
            return r;
        }

        static void Append(int e, int headOff, int r)
        {
            Mem.StoreI32(r, 0);
            int last = Mem.LoadI32(e + headOff + 4);
            if (last == 0) Mem.StoreI32(e + headOff, r); else Mem.StoreI32(last, r);
            Mem.StoreI32(e + headOff + 4, r);
        }

        /// <summary>The first of a queue, out of it (0 when it is empty).</summary>
        static int PopFirst(int e, int headOff)
        {
            int first = Mem.LoadI32(e + headOff);
            if (first == 0) return 0;
            int next = Mem.LoadI32(first);
            Mem.StoreI32(e + headOff, next);
            if (next == 0) Mem.StoreI32(e + headOff + 4, 0);
            return first;
        }

        /// <summary>A record out of a queue; false when it is not in it.</summary>
        static bool Remove(int e, int headOff, int r)
        {
            int prev = 0;
            for (int w = Mem.LoadI32(e + headOff); w != 0; prev = w, w = Mem.LoadI32(w))
            {
                if (w != r) continue;
                int next = Mem.LoadI32(w);
                if (prev == 0) Mem.StoreI32(e + headOff, next); else Mem.StoreI32(prev, next);
                if (Mem.LoadI32(e + headOff + 4) == w) Mem.StoreI32(e + headOff + 4, prev);
                return true;
            }
            return false;
        }

        /// <summary>Sets or clears flags of the state (under the queue lock; the owner and the key may change meanwhile only
        /// by the owner's own compare-and-swap, so this retries).</summary>
        static void SetFlags(int e, int set, int clear)
        {
            while (true)
            {
                long w = Atomic.Load64(ref I64(e));
                long n = Pack(KeyOf(w), (StateOf(w) | set) & ~clear);
                if (n == w || Atomic.CompareExchange64(ref I64(e), w, n) == w) return;
            }
        }

        /// <summary>The lock is another thread's: spin a little, then sleep in the queue until an exit hands this thread
        /// its turn, and try again (an exit lets the lock go and wakes the first waiter, which takes it unless a thread
        /// came first: so a lock taken and let go often is not handed through a sleeping thread each time).</summary>
        static bool TakeContended(int key, int me, int millisecondsTimeout)
        {
            if (millisecondsTimeout == 0)
                return false;
            long end = millisecondsTimeout < 0 ? long.MaxValue : Engine.MonotonicNs() + (long)millisecondsTimeout * 1000000;
            int spins = 0;
            while (true)
            {
                int e = Lookup(key);
                if (e == 0)
                {
                    e = Insert(key, me, out bool acquired);
                    if (acquired) return true;
                }
                long w = Atomic.Load64(ref I64(e));
                int st = StateOf(w);
                if (KeyOf(w) != key) continue;
                if ((st & OwnerMask) == 0)
                {
                    if (Atomic.CompareExchange64(ref I64(e), w, Pack(key, st | me)) == w) { Mem.StoreI32(e + NDepth, 1); return true; }
                    continue;
                }
                if (spins < Spins) { spins++; continue; }
                if (millisecondsTimeout < 0) FinalizerThread.CheckBlock(st & OwnerMask); // (a finalizer waiting for the code it interrupted: never ends)
                long left = millisecondsTimeout < 0 ? -1 : end - Engine.MonotonicNs();
                if (millisecondsTimeout >= 0 && left <= 0) return false;
                // into the queue: the flag tells the owner's exit to wake the first waiter (set with the key and an owner
                // still there, so the exit that clears the owner cannot miss it)
                Waits.Lock(ref I32(e + NQLock));
                w = Atomic.Load64(ref I64(e));
                st = StateOf(w);
                if (KeyOf(w) != key || (st & OwnerMask) == 0
                    || (st & EnterWaiters) == 0 && Atomic.CompareExchange64(ref I64(e), w, Pack(key, st | EnterWaiters)) != w)
                {
                    Waits.Unlock(ref I32(e + NQLock));
                    continue;
                }
                int r = NewWaiter();
                Append(e, NEnterHead, r);
                Waits.Unlock(ref I32(e + NQLock));
                bool woken = Waits.AwaitHand(ref I32(r + 4), left, false);
                if (!woken)
                {
                    // the time is up: out of the queue, unless an exit took it out just now (then its turn is this thread's)
                    Waits.Lock(ref I32(e + NQLock));
                    if (Atomic.Load32(ref I32(r + 4)) != 1)
                    {
                        Remove(e, NEnterHead, r);
                        if (Mem.LoadI32(e + NEnterHead) == 0) SetFlags(e, 0, EnterWaiters);
                        Waits.Unlock(ref I32(e + NQLock));
                        Rt.Free(r, WaiterSize);
                        return false;
                    }
                    Waits.Unlock(ref I32(e + NQLock));
                }
                Rt.Free(r, WaiterSize);
                spins = Spins / 2;
            }
        }

        /// <summary>The entry of an object this thread owns, or 0.</summary>
        static int Owned(object obj, out int key)
        {
            key = Rt.AddressOf(obj);
            int e = Lookup(key);
            if (e == 0) return 0;
            long w = Atomic.Load64(ref I64(e));
            return KeyOf(w) == key && (StateOf(w) & OwnerMask) == FinalizerThread.MonitorOwner() ? e : 0;
        }

        static void NewExit(object obj)
        {
            int e = Owned(obj, out int key);
            if (e == 0) throw new SynchronizationLockException(SR.Lock_Exit_SynchronizationLockException);
            int depth = Mem.LoadI32(e + NDepth) - 1;
            Mem.StoreI32(e + NDepth, depth);
            if (depth != 0) return;
            // nobody sleeps to enter: let go (a Wait's timeout may change the flags meanwhile: retry)
            while (true)
            {
                long w = Atomic.Load64(ref I64(e));
                int st = StateOf(w);
                if ((st & EnterWaiters) != 0) break;
                if (Atomic.CompareExchange64(ref I64(e), w, Pack(key, st & ~OwnerMask)) == w) return;
            }
            Waits.Lock(ref I32(e + NQLock));
            int wake = LetGo(e);
            Waits.Unlock(ref I32(e + NQLock));
            if (wake != 0) Waits.Wake(ref I32(wake + 4));
        }

        /// <summary>Lets go of an owned lock (under the queue lock) and takes the first thread waiting to enter out of
        /// its queue, its turn handed: the caller wakes it once the queue lock is free. Returns it when it sleeps, or 0.</summary>
        static int LetGo(int e)
        {
            int first = PopFirst(e, NEnterHead);
            long w = Atomic.Load64(ref I64(e));
            int st = StateOf(w) & ~OwnerMask;
            if (Mem.LoadI32(e + NEnterHead) == 0) st &= ~EnterWaiters;
            // (nobody else changes the state now: the owner is this thread, and the flags change under the queue lock)
            Atomic.Store64(ref I64(e), Pack(KeyOf(w), st));
            // (0: nobody to wake, or it is still looking at its word)
            return first != 0 && Waits.Hand(ref I32(first + 4)) ? first : 0;
        }

        static bool NewIsEntered(object obj) => Owned(obj, out _) != 0;

        static bool NewWait(object obj, int millisecondsTimeout)
        {
            int e = Owned(obj, out int key);
            if (e == 0) throw new SynchronizationLockException();
            int depth = Mem.LoadI32(e + NDepth);
            int r = NewWaiter();
            // into the waiters (a pulse goes to the one that has waited longest), and let go of the lock entirely
            Waits.Lock(ref I32(e + NQLock));
            Append(e, NCondHead, r);
            SetFlags(e, CondWaiters, 0);
            Mem.StoreI32(e + NDepth, 0);
            int wake = LetGo(e);
            Waits.Unlock(ref I32(e + NQLock));
            if (wake != 0) Waits.Wake(ref I32(wake + 4));
            // a pulse moves the record to the queue of those waiting to enter (no wake: the pulser holds the lock); the exit
            // that lets the lock go then wakes it
            long ns = millisecondsTimeout < 0 ? -1 : (long)millisecondsTimeout * 1000000;
            bool signaled = true;
            if (!Waits.AwaitHand(ref I32(r + 4), ns, true))
            {
                Waits.Lock(ref I32(e + NQLock));
                if (Mem.LoadI32(r + 8) == 0)
                {
                    // the time is up and no pulse came: out of the waiters
                    Remove(e, NCondHead, r);
                    if (Mem.LoadI32(e + NCondHead) == 0) SetFlags(e, 0, CondWaiters);
                    signaled = false;
                    Waits.Unlock(ref I32(e + NQLock));
                }
                else
                {
                    // pulsed meanwhile: its turn to enter comes with an exit (the timeout counts only to the pulse)
                    Waits.Unlock(ref I32(e + NQLock));
                    Waits.AwaitHand(ref I32(r + 4), -1, true);
                }
            }
            Rt.Free(r, WaiterSize);
            // take the lock back, at the depth it had
            NewTake(obj, -1);
            e = Owned(obj, out _);
            Mem.StoreI32(e + NDepth, depth);
            return signaled;
        }

        static void NewSignal(object obj, bool all)
        {
            int e = Owned(obj, out _);
            if (e == 0) throw new SynchronizationLockException();
            Waits.Lock(ref I32(e + NQLock));
            bool moved = false;
            do
            {
                int r = PopFirst(e, NCondHead);
                if (r == 0) break;
                Mem.StoreI32(r + 8, 1);
                Append(e, NEnterHead, r);
                moved = true;
            } while (all);
            if (moved) SetFlags(e, EnterWaiters, Mem.LoadI32(e + NCondHead) == 0 ? CondWaiters : 0);
            Waits.Unlock(ref I32(e + NQLock));
        }

        // ---------------- locks on objects only this thread reaches (Rt.LocalLock): the thread's own table ----------------

        // pairs of (address, depth), plain: no other thread ever looks at them
        static class LocalTable
        {
            [ThreadStatic] internal static int[]? t_local;
            [ThreadStatic] internal static int t_localCount;
        }

        static int LocalFind(int key)
        {
            int[]? a = LocalTable.t_local;
            for (int i = 0; i < LocalTable.t_localCount; i++) if (a![2 * i] == key) return i;
            return -1;
        }

        static bool LocalEnter(object obj)
        {
            int key = Rt.AddressOf(obj);
            int i = LocalFind(key);
            if (i >= 0) { LocalTable.t_local![2 * i + 1]++; return true; }
            int[]? a = LocalTable.t_local;
            int n = LocalTable.t_localCount;
            if (a == null || 2 * n == a.Length)
            {
                var b = new int[a == null ? 8 : a.Length * 2];
                if (a != null) Array.Copy(a, b, 2 * n);
                LocalTable.t_local = a = b;
            }
            a[2 * n] = key;
            a[2 * n + 1] = 1;
            LocalTable.t_localCount = n + 1;
            return true;
        }

        static void LocalExit(object obj)
        {
            int i = LocalFind(Rt.AddressOf(obj));
            if (i < 0) throw new SynchronizationLockException(SR.Lock_Exit_SynchronizationLockException);
            int[] a = LocalTable.t_local!;
            if (--a[2 * i + 1] != 0) return;
            int n = --LocalTable.t_localCount;
            a[2 * i] = a[2 * n];
            a[2 * i + 1] = a[2 * n + 1];
        }

        /// <summary>A Wait on an object no other thread reaches: no pulse can come, so it waits out the timeout (forever:
        /// forever, as .NET's would) and takes the lock back.</summary>
        static bool LocalWait(object obj, int millisecondsTimeout)
        {
            int i = LocalFind(Rt.AddressOf(obj));
            if (i < 0) throw new SynchronizationLockException();
            int never = 0;
            Waits.Park(ref never, 0, millisecondsTimeout < 0 ? -1 : (long)millisecondsTimeout * 1000000, true);
            return false;
        }

        static void LocalSignal(object obj)
        {
            if (LocalFind(Rt.AddressOf(obj)) < 0) throw new SynchronizationLockException();
        }

        public static long LockContentionCount => Lock.ContentionCount;
    }
}
