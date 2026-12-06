// The runtime's side of Web API bindings (docs/WEB-BINDINGS.md; the compiler's side is src/Il2Wasm/IL/Lower/WebBindings.cs):
// what the stubs and the exports the binding backend makes call. Strings the host gives the module, and the promises a
// bound member returns, each tracked as a task until the host settles it.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Il2Wasm.Runtime
{
    public static class WebBinding
    {
        /// <summary>A new string of the length, its chars to be written by the host (the export il2wasm_web_string).</summary>
        public static string NewString(int length) => length <= 0 ? string.Empty : string.FastAllocateString(length);

        /// <summary>The current thread's id, for the host's check that a handle is used on the thread that made it.</summary>
        public static int ThreadId() => Environment.CurrentManagedThreadId;

        abstract class Pending
        {
            public abstract void Fail(Exception e);
        }

        // (continuations run asynchronously, as .NET's JavaScript interop completes a promise's task: what awaits it goes
        // on from the thread pool, on a page's main thread from the host's next il2wasm_work, never inside the settle export)
        sealed class PendingVoid : Pending
        {
            public readonly TaskCompletionSource Source = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public override void Fail(Exception e) => Source.SetException(e);
        }

        sealed class Pending<T> : Pending
        {
            public readonly TaskCompletionSource<T> Source = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public override void Fail(Exception e) => Source.SetException(e);
        }

        // (a promise id is the host's, per thread: each thread has its own glue)
        [ThreadStatic] static Dictionary<int, Pending>? t_pending;

        static Dictionary<int, Pending> Table => t_pending ??= new Dictionary<int, Pending>();

        /// <summary>The task of the promise the host gave the id.</summary>
        public static Task Track(int id)
        {
            var p = new PendingVoid();
            Table.Add(id, p);
            return p.Source.Task;
        }

        /// <summary>The task of the promise the host gave the id, with the promise's result.</summary>
        public static Task<T> Track<T>(int id)
        {
            var p = new Pending<T>();
            Table.Add(id, p);
            return p.Source.Task;
        }

        static Pending Take(int id)
        {
            var table = Table;
            var p = table[id];
            table.Remove(id);
            return p;
        }

        /// <summary>The promise of the id resolved (a Task without a result).</summary>
        public static void Resolve(int id) => ((PendingVoid)Take(id)).Source.SetResult();

        /// <summary>The promise of the id resolved with the value.</summary>
        public static void Resolve<T>(int id, T value) => ((Pending<T>)Take(id)).Source.SetResult(value);

        /// <summary>The promise of the id rejected: its task faults with the exception.</summary>
        public static void Reject(int id, Exception e) => Take(id).Fail(e);
    }
}
