// il2wasm runtime boundary: the finalizer thread's identity (SPEC 4.4, docs/MEMORY-IR.md 6.9).
#pragma warning disable CS0626, CS0436
using System;

namespace Il2Wasm.Runtime
{
    /// <summary>A finalizer runs inline, at the release that frees its object (Lower/Finalizers.cs, Lower/Groups.cs), but
    /// as .NET's finalizer thread: the generated code calls Enter before it and Leave after it. Inside, the thread
    /// statics of the program and the libraries are the finalizer thread's own (Rt.FinSwap exchanges them with a block of
    /// its own in the statics, kept from one finalizer to the next as a thread's are), so Thread.CurrentThread is the
    /// finalizer thread (ManagedThreadId 1, Name null, IsBackground true: Thread.InitializeCurrentThread), with its own
    /// ExecutionContext (AsyncLocal) and [ThreadStatic] values. The runtime's own thread statics (Il2Wasm.Runtime's)
    /// stay the real thread's: the code the finalizer interrupted is still under way there.
    /// There is one finalizer thread, as in .NET: with threads, a thread whose release runs a finalizer while another
    /// thread runs one waits for it. Monitor and Lock see the finalizer as an owner of its own (id 1), so the locks the
    /// interrupted code holds are not its own: a finalizer that would block on one can never go on (the code that holds
    /// it waits for the finalizer to return), which is reported to the host and ends the instance (CheckBlock), as an
    /// exception that escapes a finalizer does (Escaped; under .NET it ends the process).</summary>
    public static partial class Rt
    {
        /// <summary>Exchanges the thread statics of the program and the libraries (not Il2Wasm.Runtime's) with the
        /// finalizer thread's block (generated: Lower/Finalizers.cs).</summary>
        [Intrinsic] internal static extern void FinSwap();
    }

    public static class FinalizerThread
    {
        /// <summary>The finalizer thread's managed id (.NET 11's: the finalizer thread is 1, the main thread 2; a thread
        /// the program starts is 3 or more, Threads.NewId).</summary>
        public const int Id = 1;

        /// <summary>The main thread's managed id (.NET 11's). Its engine thread id (Rt.ThreadId) is 1; a worker's engine id is its
        /// managed id (Threads.NewId, 3 or more).</summary>
        public const int MainId = 2;

        /// <summary>The managed id of the engine thread <paramref name="threadId"/> (Rt.ThreadId).</summary>
        public static int ManagedId(int threadId) => threadId == 1 ? MainId : threadId;

        // The real thread (its Rt.ThreadId) that runs the finalizer thread's code now, 0 when none does, and how deep
        // finalizers nest there (a finalizer's release that runs another finalizer).
        static int s_host, s_depth;

        /// <summary>Before a finalizer (generated code).</summary>
        public static void Enter()
        {
            int me = Rt.ThreadId();
            if (Rt.ThreadMode())
            {
                if (Atomic.Load32(ref s_host) == me) { s_depth++; return; }
                while (true)
                {
                    int g = Atomic.Load32(ref Threads.s_generation);
                    if (Atomic.CompareExchange32(ref s_host, 0, me) == 0) break;
                    // (a release is no safe point: the code around keeps what it borrowed while it waits)
                    Threads.WaitGenerationHolding(g);
                }
            }
            else
            {
                if (s_host == me) { s_depth++; return; }
                s_host = me;
            }
            s_depth = 1;
            Rt.FinSwap();
        }

        /// <summary>After a finalizer that returned (generated code).</summary>
        public static void Leave()
        {
            if (--s_depth != 0) return;
            Rt.FinSwap();
            if (Rt.ThreadMode()) { Atomic.Store32(ref s_host, 0); Threads.WakeAll(); }
            else s_host = 0;
        }

        /// <summary>An exception escaped a finalizer (generated code): reported to the host, and the instance ends.</summary>
        public static void Escaped(object ex)
        {
            Rt.ReportUnhandled(ex);
            Rt.Unreachable();
        }

        /// <summary>This thread runs the finalizer thread's code now.</summary>
        public static bool Running() => s_host != 0 && Atomic.Load32(ref s_host) == Rt.ThreadId();

        /// <summary>The owner id Monitor records for the current thread: the finalizer thread's inside a finalizer.</summary>
        public static int MonitorOwner() => Running() ? Id : ManagedId(Rt.ThreadId());

        /// <summary>The current thread is about to wait for a lock that the thread of this owner id holds (Monitor: its
        /// record's owner; Lock: its owning managed id, which is the thread id). A finalizer waiting for the thread
        /// whose code it interrupted, or any wait where no other thread can ever run, would wait forever: reported to
        /// the host, and the instance ends.</summary>
        public static void CheckBlock(int owner)
        {
            if (owner == 0) return;
            bool forever = Rt.SingleThreaded() ? owner != MonitorOwner() : Running() && owner == ManagedId(Rt.ThreadId());
            if (!forever) return;
            var ex = new InvalidOperationException(Running()
                ? "A finalizer would block on a lock that the code it interrupted holds (the finalizer runs inline, at the release that freed its object)."
                : "A wait for a lock that no other thread can release.");
            Rt.ReportUnhandled(ex);
            Rt.Unreachable();
        }
    }
}
