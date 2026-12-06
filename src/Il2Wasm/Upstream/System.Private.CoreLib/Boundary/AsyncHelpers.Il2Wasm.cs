// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// (dotnet/runtime v11.0.0, AsyncHelpers.NonBrowser.cs and AsyncHelpers.Browser.cs: an async Main is waited for, as the host of
// a native program runs Main to its end; in a build with one thread driven by the host's event loop (a browser page,
// Boundary/EventLoop.cs) Main returns at once and the host is told when the task has ended, as the browser file resolves
// the page's main promise.)

using System.Diagnostics;
using System.Threading.Tasks;

namespace System.Runtime.CompilerServices
{
    public static partial class AsyncHelpers
    {
        /// <summary>This method is intended to be used by a compiler-generated async entry point.</summary>
        [StackTraceHidden]
        public static void HandleAsyncEntryPoint(Task task)
        {
            if (Il2Wasm.Runtime.EventLoop.HostDriven) { Il2Wasm.Runtime.EventLoop.AsyncMain(task); return; }
            task.GetAwaiter().GetResult();
        }

        /// <summary>This method is intended to be used by a compiler-generated async entry point.</summary>
        [StackTraceHidden]
        public static int HandleAsyncEntryPoint(Task<int> task)
        {
            // (the browser file's dummy exit code: the real one is main_finished's)
            if (Il2Wasm.Runtime.EventLoop.HostDriven) { Il2Wasm.Runtime.EventLoop.AsyncMain(task); return 0x0BADF00D; }
            return task.GetAwaiter().GetResult();
        }
    }
}
