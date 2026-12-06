// The run loop of a build with one thread (IL2WASM_NO_THREADS=1, `il2wasm --no-threads`): what the timer thread and the thread
// pool's workers do in a build with threads, the only thread does. Two ways, chosen at run time by the host's main_can_block:
//
// 1. A host whose main thread may block (Node): the loop runs inside the program's waits. Modelled on dotnet/runtime's
//    single-threaded variants (TimerQueue.Wasi.cs, ThreadPool.Wasi.cs: the timers' due times are kept, the work queued to the pool
//    runs on the one thread), with the host's one sleep import in place of the host's event loop. Every wait of the program
//    (Monitor.Wait, Task.Wait/GetResult and everything built on it, WaitHandle, Thread.Sleep, SemaphoreSlim) comes down to
//    Atomic.Wait32 on a word another thread would change: Wait32 here runs the due timers and the queued pool work, and sleeps
//    (the host's sleep) until the next timer is due or the wait's time is up. A wait with nothing that can end it sleeps without
//    end, as a .NET program that waits for what never comes hangs. Timers pending when Main returns do not run: as in .NET, a
//    timer does not keep a process alive.
//
// 2. A host whose main thread must not block (a browser page): the host's own event loop drives the program, as .NET's
//    single-threaded browser build (TimerQueue.Browser.cs, ThreadPool.Browser.cs, AsyncHelpers.Browser.cs) is driven by the page's
//    JavaScript. Main (an async Main too) returns to the host and the program lives on; the host calls the exports below:
//      il2wasm_timers()                         when the time the import schedule_timer(ms) asked for has come: fires the due
//                                               timers (inline, as TimerQueue.Browser's TimerHandler) and asks for the next;
//      il2wasm_work()                           when the host's callback that schedule_work() asked for runs (a macrotask:
//                                               setTimeout 0): runs the thread pool's queue (task continuations, Task.Run);
//      il2wasm_host_complete(op, result, len)   when a host operation (HostOps.cs: fetch) has ended (len -1: it succeeded with
//                                               result; else it failed, and the runtime reads its message of len chars with the
//                                               import host_completion_message).
//    An async Main calls the import main_async() before Main returns, and main_finished(exit code) when its task has ended (an
//    exception that ended it is reported first, through report_exception, as for a synchronous Main). Any export of the program
//    ([UnmanagedCallersOnly], a package's event) may be called between them; what it queues runs from the host's next callback.
//    No wait blocks: RuntimeFeature.IsMultithreadingSupported is false, so .NET 11's own single-threaded paths apply (a wait
//    that would block throws PlatformNotSupportedException: Task.Wait, ManualResetEventSlim.Wait, SemaphoreSlim.Wait,
//    Monitor.Wait, Thread.Start...), and what still waits (Thread.Sleep, a WaitHandle) holds the page for its time, running
//    nothing meanwhile, as the browser's does. The program ends when its host ends the instance (host/README.md).
using System;
using System.Threading;

namespace Il2Wasm.Runtime
{
    public static class EventLoop
    {
        static class Host
        {
            /// <summary>Calls il2wasm_timers after ms milliseconds, in place of the call asked for before (one at a time).</summary>
            [Import("il2wasm", "schedule_timer")] public static extern void ScheduleTimer(int ms);
            /// <summary>Calls il2wasm_work from the host's loop, soon (a macrotask), once however often it is asked before.</summary>
            [Import("il2wasm", "schedule_work")] public static extern void ScheduleWork();
            /// <summary>Main is async: it returns now, and main_finished says when its task has ended.</summary>
            [Import("il2wasm", "main_async")] public static extern void MainAsync();
            /// <summary>The async Main's task has ended, with this exit code.</summary>
            [Import("il2wasm", "main_finished")] public static extern void MainFinished(int exitCode);
        }

        static int s_hostDriven = -1;
        /// <summary>The host's event loop drives the program (a build with one thread on a host whose main thread must not block):
        /// false, as a constant, in every other build.</summary>
        public static bool HostDriven
        {
            get
            {
                if (!Rt.NoThreads()) return false;
                if (s_hostDriven < 0) s_hostDriven = Engine.MainCanBlock() == 0 ? 1 : 0;
                return s_hostDriven == 1;
            }
        }

        /// <summary>RuntimeFeature.ThrowIfMultithreadingIsNotSupported (the manifest's edit): a wait that would block throws, driven by the
        /// host, as in .NET's single-threaded browser build; nothing in every other build (a constant false, folded away).</summary>
        public static void ThrowIfHostDriven()
        {
            if (HostDriven) throw new PlatformNotSupportedException();
        }

        static bool s_workRequested;
        // (what the loop runs is registered by the first timer and the first request for work: a program that has neither does not
        // carry the timer queue or the pool's dispatch in its module for a wait or an export)
        static Action? s_dispatch;
        public delegate bool FireDueTimers(long nowMs, out long nextDueMs);
        static FireDueTimers? s_timers;
        static Func<long, long>? s_timersInline;
        static Action<int, int, int>? s_complete;

        /// <summary>The thread pool was asked for a worker: this thread runs its queue (dispatch) the next time it waits, or, driven
        /// by the host, from the host's callback (ThreadPool.Browser's EnsureWorkerRequested: one callback asked for at a time).</summary>
        public static void RequestWork(Action dispatch)
        {
            s_dispatch = dispatch;
            if (s_workRequested) return;
            s_workRequested = true;
            if (HostDriven) Host.ScheduleWork();
        }

        /// <summary>The first timer: fire queues the due ones to the pool (the timer thread's way, for a loop inside waits);
        /// fireInline fires them and gives the next due time (TimerQueue.Browser's PumpTimerQueue, for the host's loop).</summary>
        public static void RegisterTimers(FireDueTimers fire, Func<long, long> fireInline)
        {
            s_timers ??= fire;
            s_timersInline ??= fireInline;
        }

        static long s_shortestDueMs = long.MaxValue;

        /// <summary>A timer is due at dueMs (Environment.TickCount64's clock): driven by the host, the host's timer is moved
        /// earlier when this one is due before it (TimerQueue.Browser's ReplaceNextTimer).</summary>
        public static void TimerScheduled(long dueMs)
        {
            if (!HostDriven || dueMs == long.MaxValue || dueMs >= s_shortestDueMs) return;
            s_shortestDueMs = dueMs;
            Host.ScheduleTimer((int)Math.Clamp(dueMs - Environment.TickCount64, 0, int.MaxValue));
        }

        /// <summary>A host operation's completion handler (HostOps.cs, driven by the host).</summary>
        public static void RegisterCompletions(Action<int, int, int> complete) => s_complete ??= complete;

        /// <summary>The host's timer has come (TimerQueue.Browser's TimerHandler).</summary>
        [System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "il2wasm_timers")]
        static void HostTimers()
        {
            s_shortestDueMs = long.MaxValue;
            if (s_timersInline == null) return;
            TimerScheduled(s_timersInline(Environment.TickCount64));
        }

        /// <summary>The host's callback for the pool's work (ThreadPool.Browser's BackgroundJobHandler).</summary>
        [System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "il2wasm_work")]
        static void HostWork()
        {
            s_workRequested = false;
            s_dispatch?.Invoke();
        }

        /// <summary>A host operation has ended (HostOps.cs): result, or (messageLength &gt;= 0) a failure whose message the
        /// runtime reads with host_completion_message.</summary>
        [System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "il2wasm_host_complete")]
        static void HostComplete(int op, int result, int messageLength) => s_complete?.Invoke(op, result, messageLength);

        /// <summary>An async Main, driven by the host (AsyncHelpers.Browser's HandleAsyncEntryPoint): Main returns, and the host
        /// is told when the task has ended. Its end is what the end of Main would be: an exception that escapes is reported to the
        /// host (as GetResult would throw it out of Main), and the exit code is the int Main's result or Environment.ExitCode.</summary>
        public static void AsyncMain(System.Threading.Tasks.Task task)
        {
            Host.MainAsync();
            task.ContinueWith(static t =>
            {
                int code;
                try
                {
                    t.GetAwaiter().GetResult();
                    code = t is System.Threading.Tasks.Task<int> ti ? ti.Result : Environment.ExitCode;
                }
                catch (Exception e)
                {
                    Rt.ReportUnhandled(e);
                    code = 0; // (the host reports the exception and sets the exit code, as for a synchronous Main)
                }
                Host.MainFinished(code);
            }, System.Threading.Tasks.TaskScheduler.Default);
        }

        /// <summary>Runs what is due now: the timers whose time has come (queued to the pool as .NET's timer thread does, in the order
        /// the timer thread would) and the pool's queue; whether anything ran. nextDueMs: the due time of the next timer (long.MaxValue
        /// when there is none).</summary>
        static bool Pump(out long nextDueMs)
        {
            bool ran = false;
            nextDueMs = long.MaxValue;
            if (s_timers != null && s_timers(Environment.TickCount64, out nextDueMs)) ran = true;
            while (s_workRequested)
            {
                s_workRequested = false;
                s_dispatch!();
                ran = true;
            }
            if (ran && s_timers != null) s_timers(Environment.TickCount64, out nextDueMs);
            return ran;
        }

        /// <summary>Atomic.Wait32 in a build with one thread: 0 the location changed while it waited, 1 it differed at the start,
        /// 2 the time (nanoseconds; negative: none) is up.</summary>
        public static int Wait32(ref int location, int expected, long timeoutNs)
        {
            if (Atomic.Load32(ref location) != expected) return 1;
            long end = timeoutNs < 0 ? long.MaxValue : Engine.MonotonicNs() + timeoutNs;
            // (driven by the host, nothing runs inside a wait: the wait holds the thread for its time, as on the browser's page)
            bool pump = !HostDriven;
            for (;;)
            {
                long nextDueMs = long.MaxValue;
                bool ran = pump && Pump(out nextDueMs);
                if (Atomic.Load32(ref location) != expected) return 0;
                if (ran) continue;
                long now = Engine.MonotonicNs();
                if (now >= end) return 2;
                // sleep until the next timer is due or the wait is over, whichever is first (at most a second at a time when there
                // is neither: the wait that never ends)
                long wakeNs = end;
                if (nextDueMs != long.MaxValue)
                {
                    long dueNs = now + Math.Max(nextDueMs - Environment.TickCount64, 0) * 1000000L;
                    if (dueNs < wakeNs) wakeNs = dueNs;
                }
                long waitNs = wakeNs - now;
                if (waitNs > 1000000000L) waitNs = 1000000000L;
                // (a started millisecond is slept whole: the timers' due times are in milliseconds)
                int ms = (int)((waitNs + 999999) / 1000000);
                if (ms > 0) Engine.SleepMs(ms);
            }
        }
    }
}
