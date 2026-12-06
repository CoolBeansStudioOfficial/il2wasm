// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// (the body of TimerQueue.Portable.cs's TimerThread, once, for a build with one thread: Il2Wasm.Runtime.EventLoop calls it where
// the timer thread would wake. Same due-time test, same order of the timers it queues, same queue: the thread pool's high priority.
// FireDueInline is TimerQueue.Browser.cs's PumpTimerQueue, for a build driven by the host's event loop: the due timers fire on the
// host's timer callback itself.)
using System.Collections.Generic;

namespace System.Threading
{
    internal sealed partial class TimerQueue
    {
        /// <summary>Queues the timers whose time has come to the thread pool; whether any was. nextDueMs: the next due time of the
        /// timers left (long.MaxValue: none).</summary>
        internal static bool FireDue(long currentTimeMs, out long nextDueMs)
        {
            nextDueMs = long.MaxValue;
            bool fired = false;
            lock (s_timerEventLock)
            {
                List<TimerQueue>? timers = s_scheduledTimers;
                if (timers == null) return false;
                List<TimerQueue> timersToFire = s_scheduledTimersToFire!;
                for (int i = timers.Count - 1; i >= 0; --i)
                {
                    TimerQueue timer = timers[i];
                    long waitDurationMs = timer._scheduledDueTimeMs - currentTimeMs;
                    if (waitDurationMs <= 0)
                    {
                        timer._isScheduled = false;
                        timersToFire.Add(timer);
                        int lastIndex = timers.Count - 1;
                        if (i != lastIndex) timers[i] = timers[lastIndex];
                        timers.RemoveAt(lastIndex);
                        continue;
                    }
                    if (timer._scheduledDueTimeMs < nextDueMs) nextDueMs = timer._scheduledDueTimeMs;
                }
                if (timersToFire.Count > 0)
                {
                    foreach (TimerQueue timerToFire in timersToFire) ThreadPool.UnsafeQueueHighPriorityWorkItemInternal(timerToFire);
                    timersToFire.Clear();
                    fired = true;
                }
            }
            return fired;
        }
        /// <summary>Fires the timers whose time has come, on this thread (TimerQueue.Browser.cs's PumpTimerQueue); the next due time
        /// of the timers left (long.MaxValue: none).</summary>
        internal static long FireDueInline(long currentTimeMs)
        {
            long shortestDueTimeMs = long.MaxValue;
            List<TimerQueue>? timers = s_scheduledTimers;
            if (timers == null) return shortestDueTimeMs;
            List<TimerQueue> timersToFire = s_scheduledTimersToFire!;
            lock (s_timerEventLock)
            {
                for (int i = timers.Count - 1; i >= 0; --i)
                {
                    TimerQueue timer = timers[i];
                    long waitDurationMs = timer._scheduledDueTimeMs - currentTimeMs;
                    if (waitDurationMs <= 0)
                    {
                        timer._isScheduled = false;
                        timersToFire.Add(timer);
                        int lastIndex = timers.Count - 1;
                        if (i != lastIndex) timers[i] = timers[lastIndex];
                        timers.RemoveAt(lastIndex);
                        continue;
                    }
                    if (timer._scheduledDueTimeMs < shortestDueTimeMs) shortestDueTimeMs = timer._scheduledDueTimeMs;
                }
            }
            if (timersToFire.Count > 0)
            {
                foreach (TimerQueue timerToFire in timersToFire) timerToFire.FireNextTimers();
                timersToFire.Clear();
            }
            return shortestDueTimeMs;
        }
    }
}
