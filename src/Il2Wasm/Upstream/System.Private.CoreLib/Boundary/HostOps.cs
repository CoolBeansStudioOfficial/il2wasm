// il2wasm: asynchronous operations of the host (its fetch and WebSocket: SPEC sections 8 and 9). An operation is started
// through an import with the id Begin gives; the host reports its end as a completion, which becomes the result of the
// operation's task (completed with RunContinuationsAsynchronously: what awaits it runs from the thread pool), by Deliver.
// Two ways the completion comes:
// - a build with threads, or a host whose main thread may block: the pump (a background thread, started with the first
//   operation) waits for it through the import host_next_completion (the host's own work never waits for a thread of the
//   module: host/io-core.mjs);
// - a build with one thread driven by the host's event loop (a browser page, EventLoop.cs): the host calls the export
//   il2wasm_host_complete(op, result, messageLength) when the operation has ended, from its own loop, never inside a call
//   into the module. messageLength -1: the operation succeeded with result; else it failed, and the runtime reads the
//   message (UTF-16, that many chars) at once with the import host_completion_message(op, buffer, length).
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Il2Wasm.Runtime
{
    public static unsafe class HostOps
    {
        static class Host
        {
            /// <summary>Waits for the next completion: its operation, with its result and its message's length (-1:
            /// none; else read it with CompletionMessage).</summary>
            [Import("il2wasm", "host_next_completion")] public static extern int NextCompletion(int* result, int* messageLength);
            /// <summary>A completion's message (UTF-16, the length NextCompletion gave) into the buffer.</summary>
            [Import("il2wasm", "host_completion_message")] public static extern void CompletionMessage(int op, char* buffer, int length);
        }

        /// <summary>An operation's task (its AsyncState is the operation, so Cancel finds it from the task) and how its
        /// failure is reported.</summary>
        sealed class Pending(int id, Func<string, Exception>? error)
        {
            public readonly int Id = id;
            public readonly Func<string, Exception>? Error = error;
            public TaskCompletionSource<int> Source = null!;
        }

        static readonly Dictionary<int, Pending> s_pending = [];
        static int s_next;
        static Thread? s_pump;

        /// <summary>A new operation: its id (for the import that starts it) and the task its completion completes. A
        /// completion with a message faults the task with error(message) (by default a HostOperationException).</summary>
        public static int Begin(out Task<int> task, Func<string, Exception>? error = null)
        {
            Pending p;
            lock (s_pending)
            {
                p = new Pending(++s_next, error);
                p.Source = new TaskCompletionSource<int>(p, TaskCreationOptions.RunContinuationsAsynchronously);
                s_pending[p.Id] = p;
                if (EventLoop.HostDriven) EventLoop.RegisterCompletions(static (op, result, length) => Complete(op, result, length));
                else if (s_pump == null)
                {
                    s_pump = new Thread(Pump) { IsBackground = true, Name = ".NET Host Operations" };
                    s_pump.Start();
                }
            }
            task = p.Source.Task;
            return p.Id;
        }

        /// <summary>Ends a pending operation's task now, as failed with the message (its completion, when it comes, is
        /// dropped): false when the task is no operation's or has already completed.</summary>
        public static bool Cancel(Task task, string message)
        {
            if (task.AsyncState is not Pending p) return false;
            lock (s_pending) { if (!s_pending.Remove(p.Id)) return false; }
            p.Source.SetException(p.Error?.Invoke(message) ?? new HostOperationException(message));
            return true;
        }

        /// <summary>Drops an operation the host never started (its import failed at once): its task never completes.</summary>
        public static void Forget(int op)
        {
            lock (s_pending) { s_pending.Remove(op); }
        }

        /// <summary>An operation's completion: its result, or its failure's message (null: none).</summary>
        public static void Deliver(int op, int result, string? message)
        {
            Pending? p;
            lock (s_pending) { s_pending.Remove(op, out p); }
            if (p == null) return;
            if (message != null) p.Source.SetException(p.Error?.Invoke(message) ?? new HostOperationException(message));
            else p.Source.SetResult(result);
        }

        static void Pump()
        {
            while (true)
            {
                int result, length;
                int op = Host.NextCompletion(&result, &length);
                Complete(op, result, length);
            }
        }

        /// <summary>An operation's end: its task completed with the result, or faulted with the host's message (length chars,
        /// read now; -1: none). An operation that is not pending (ended before) is ignored.</summary>
        static void Complete(int op, int result, int length)
        {
            string? message = null;
            if (length >= 0)
            {
                message = new string('\0', length);
                fixed (char* p = message) Host.CompletionMessage(op, p, length);
            }
            Deliver(op, result, message);
        }
    }

    /// <summary>A host operation that failed, with the host's message (a fetch's TypeError, AbortError...).</summary>
    public sealed class HostOperationException(string message) : System.Exception(message);
}
