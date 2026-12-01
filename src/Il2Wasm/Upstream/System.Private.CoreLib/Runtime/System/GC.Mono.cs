// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.Tracing;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace System
{
    public enum GCCollectionMode
    {
        Default = 0,
        Forced = 1,
        Optimized = 2,
        Aggressive = 3,
    }

    public enum GCNotificationStatus
    {
        Succeeded = 0,
        Failed = 1,
        Canceled = 2,
        Timeout = 3,
        NotApplicable = 4
    }

    public static partial class GC
    {
        // il2wasm: no collector; counting frees objects as they become unreachable. A "collection" here finds nothing
        // left to free, but it still counts as .NET's does: GC.Collect(n) raises the count of every generation <= n.
        // The counters live in a nested class with no initializers: touching a static field of GC itself would run
        // GC's static constructor (one more live object, which the IL tests' leak checks see).
        // .NET also collects generation 0 on its own as a program allocates, each time the allocations since the last
        // one pass its budget. Here that is a count of the bytes allocated (Rt.AllocatedBytesTotal: every object's
        // size, in program order) over a fixed budget, read when asked: the allocator does no more than add the size,
        // and the count depends on the program's allocations alone (section 7), never on time or threads' timing.
        private const int MaxGen = 2;
        private const int Gen0BudgetShift = 22; // 4 MiB, Mono's nursery
        // (the module's largest memory: WasmModule.MemoryMaxPages)
        private const long MemoryLimit = 16384L * 65536;
        private static class CollectionCounts
        {
            // the induced collections (GC.Collect and what counts as one)
            public static int Gen0, Gen1, Gen2, LastCollected;
            // the index (in generation 0's count) of the last collection of generation 1 or 2
            public static int LastHighIndex;
            // the allocation collections there had been at the last induced one, the index of the last allocation
            // collection before it, the last induced ephemeral collection's index and generation, the last full one's
            public static int TicksAtInduced;
            public static long LastTickIndex, LastEphemeralIndex, LastFullIndex;
            public static int LastEphemeralGen;
            // bytes allocated in no GC regions, which made no collection
            public static long Skipped;
            // the no GC region: on, its start (allocated bytes), its size
            public static int RegionOn;
            public static long RegionStart, RegionSize;
            public static Action? RegionCallback;
            public static long RegionCallbackSize;
            // full GC notification: registered
            public static int Notify;
            // GCSettings: the latency mode (Interactive, .NET's with its concurrent collector), the LOH compaction mode
            // was set to CompactOnce (until the next full blocking collection)
            // (no initializer, as above: the mode is kept as its value ^ 1, so 0 is Interactive)
            public static int LatencyModeX, CompactOnce;
        }

        internal static bool InNoGCRegion => CollectionCounts.RegionOn != 0 && !RegionExceeded();
        internal static int LatencyMode { get => CollectionCounts.LatencyModeX ^ 1; set => CollectionCounts.LatencyModeX = value ^ 1; }
        internal static bool CompactLohOnce { get => CollectionCounts.CompactOnce != 0; set => CollectionCounts.CompactOnce = value ? 1 : 0; }

        private static bool RegionExceeded() => Il2Wasm.Runtime.Rt.AllocatedBytesTotal() - CollectionCounts.RegionStart > CollectionCounts.RegionSize;

        /// <summary>The collections allocation has made (generation 0, none in a no GC region until it is exceeded).</summary>
        private static int AllocationCollections()
        {
            // (collection stress: each allocation is a collection)
            if (Il2Wasm.Runtime.Rt.GcStress()) return (int)Il2Wasm.Runtime.Rt.AllocationCount();
            long a = Il2Wasm.Runtime.Rt.AllocatedBytesTotal(), d = a - CollectionCounts.Skipped;
            if (CollectionCounts.RegionOn != 0)
            {
                long inRegion = a - CollectionCounts.RegionStart;
                // (allocating past the region's size makes a collection, which ends it, as .NET's)
                if (inRegion > CollectionCounts.RegionSize) return (int)((d - CollectionCounts.RegionSize) >> Gen0BudgetShift) + 1;
                d -= inRegion;
            }
            return (int)(d >> Gen0BudgetShift);
        }

        private static int GetCollectionCount(int generation)
        {
            switch (generation)
            {
                case 0: return System.Threading.Volatile.Read(ref CollectionCounts.Gen0) + AllocationCollections();
                case 1: return System.Threading.Volatile.Read(ref CollectionCounts.Gen1);
                case 2: return System.Threading.Volatile.Read(ref CollectionCounts.Gen2);
                default: return 0;
            }
        }

        private static int GetMaxGeneration() => MaxGen;

        private static void InternalCollect(int generation)
        {
            // .NET collects the oldest generation it has when asked for an older one
            int top = generation > MaxGen ? MaxGen : generation;
            // (a collection in a no GC region ends it, as .NET's)
            if (CollectionCounts.RegionOn != 0) CloseRegion();
            int ticks = AllocationCollections();
            long before = CollectionCounts.Gen0 + ticks;
            if (ticks > CollectionCounts.TicksAtInduced) CollectionCounts.LastTickIndex = before;
            CollectionCounts.TicksAtInduced = ticks;
            if (top >= 0) System.Threading.Interlocked.Increment(ref CollectionCounts.Gen0);
            if (top >= 1) { CollectionCounts.LastHighIndex = (int)before + 1; System.Threading.Interlocked.Increment(ref CollectionCounts.Gen1); }
            if (top >= 2) System.Threading.Interlocked.Increment(ref CollectionCounts.Gen2);
            if (top < 2) { CollectionCounts.LastEphemeralIndex = before + 1; CollectionCounts.LastEphemeralGen = top; }
            else { CollectionCounts.LastFullIndex = before + 1; CollectionCounts.CompactOnce = 0; }
            System.Threading.Volatile.Write(ref CollectionCounts.LastCollected, top);
        }

        /// <summary>Ends the no GC region: what was allocated in it made no collection (past its size, one).</summary>
        private static bool CloseRegion()
        {
            long inRegion = Il2Wasm.Runtime.Rt.AllocatedBytesTotal() - CollectionCounts.RegionStart;
            bool exceeded = inRegion > CollectionCounts.RegionSize;
            if (exceeded) { CollectionCounts.Skipped += CollectionCounts.RegionSize; CollectionCounts.Gen0++; }
            else CollectionCounts.Skipped += inRegion;
            CollectionCounts.RegionOn = 0;
            if (CollectionCounts.RegionCallback is Action callback)
            {
                CollectionCounts.RegionCallback = null;
                if (inRegion >= CollectionCounts.RegionCallbackSize) callback();
            }
            return exceeded;
        }

        // il2wasm: no collector; counting frees objects as they become unreachable
        private static void AddPressure(ulong bytesAllocated) { }

        // il2wasm: no collector; counting frees objects as they become unreachable
        private static void RemovePressure(ulong bytesRemoved) { }

        // TODO: Move following to ConditionalWeakTable
        // il2wasm: no collector; counting frees objects as they become unreachable
        internal static void register_ephemeron_array(Ephemeron[] array) { }

        // il2wasm: no collector; counting frees objects as they become unreachable
        private static object get_ephemeron_tombstone() => new object();

        internal static readonly object EPHEMERON_TOMBSTONE = get_ephemeron_tombstone();

        // il2wasm: the bytes of the objects the thread has made, as .NET's (an object's size is il2wasm's own)
        public static long GetAllocatedBytesForCurrentThread() => Il2Wasm.Runtime.Rt.AllocatedBytes();

        // il2wasm: the bytes of the objects every thread has made (precise or not: another thread's since its last
        // refill are not yet among them, as .NET's imprecise count leaves out what is in the threads' allocation contexts)
        public static long GetTotalAllocatedBytes(bool precise = false) => Il2Wasm.Runtime.Rt.AllocatedBytesTotal();

        public static void AddMemoryPressure(long bytesAllocated)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesAllocated);
            if (IntPtr.Size == 4)
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThan(bytesAllocated, int.MaxValue);
            }
            AddPressure((ulong)bytesAllocated);
        }

        public static void RemoveMemoryPressure(long bytesAllocated)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesAllocated);
            if (IntPtr.Size == 4)
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThan(bytesAllocated, int.MaxValue);
            }
            RemovePressure((ulong)bytesAllocated);
        }

        // il2wasm: an object of 85,000 bytes or more is generation 2 from the start, as on .NET's large object heap
        // (its size as on 32-bit .NET, the wasm32 semantics: an array's header 12 bytes, a string's 14). Any other is
        // 0: how many collections it has lived through would be a word of its own, written as it is made (.NET's
        // promotion is a move; nothing moves here).
        public static int GetGeneration(object obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            const long LohThreshold = 85000;
            if (obj is Array a && 12 + (long)a.Length * a.GetElementSize() >= LohThreshold) return MaxGen;
            if (obj is string s && 14 + 2L * s.Length >= LohThreshold) return MaxGen;
            // (a program that asks: the allocator recorded when each object was made, Rt.GenTable)
            if (Il2Wasm.Runtime.Rt.GenTrack())
            {
                int stamp = Il2Wasm.Runtime.Rt.GenStampOf(Il2Wasm.Runtime.Rt.AddressOf(obj));
                if (stamp >= 0)
                {
                    // (none since: generation 0; the first collection makes it 1; a collection of generation 1 or 2 after that one, 2)
                    if (GetCollectionCount(0) == stamp) return 0;
                    return CollectionCounts.LastHighIndex >= stamp + 2 ? MaxGen : 1;
                }
            }
            return 0;
        }

        /// <summary>The collections made so far (generation 0's count: every collection counts in it).</summary>
        internal static int CollectionsSoFar => GetCollectionCount(0);

        public static void Collect(int generation)
        {
            Collect(generation, GCCollectionMode.Default);
        }

        public static void Collect()
        {
            // (IL2WASM_ARENA_REPORT=1: what arenas are left, a diagnosis)
            if (Il2Wasm.Runtime.Rt.ArenaReportOn()) Il2Wasm.Runtime.Rt.ArenaReportNow();
            if (Il2Wasm.Runtime.Rt.FreshPagesOn()) Il2Wasm.Runtime.Rt.FreshPagesNow();
            InternalCollect(MaxGeneration);
        }

        public static void Collect(int generation, GCCollectionMode mode) => Collect(generation, mode, true);

        public static void Collect(int generation, GCCollectionMode mode, bool blocking) => Collect(generation, mode, blocking, false);

        public static void Collect(int generation, GCCollectionMode mode, bool blocking, bool compacting)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(generation);
            if ((mode < GCCollectionMode.Default) || (mode > GCCollectionMode.Aggressive))
                throw new ArgumentOutOfRangeException(nameof(mode), SR.ArgumentOutOfRange_Enum);

            InternalCollect(generation);
        }

        public static int CollectionCount(int generation)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(generation);
            return GetCollectionCount(generation);
        }

        [MethodImplAttribute(MethodImplOptions.NoInlining)] // disable optimizations
        public static void KeepAlive(object? obj)
        {
        }

        public static int GetGeneration(WeakReference wo)
        {
            object? obj = wo.Target;
            ArgumentNullException.ThrowIfNull(obj, nameof(wo));
            return GetGeneration(obj);
        }

        public static int MaxGeneration
        {
            get
            {
                return GetMaxGeneration();
            }
        }

        // il2wasm: no collector; counting frees objects as they become unreachable
        public static void WaitForPendingFinalizers() { }

        // il2wasm: no collector; counting frees objects as they become unreachable
        private static void _SuppressFinalize(object o) => Il2Wasm.Runtime.ObjectMarks.Set(o, Il2Wasm.Runtime.ObjectMarks.FinalizerSuppressed);

        public static void SuppressFinalize(object obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            _SuppressFinalize(obj);
        }

        // il2wasm: no collector; counting frees objects as they become unreachable
        private static void _ReRegisterForFinalize(object o)
        {
            Il2Wasm.Runtime.ObjectMarks.Clear(o, Il2Wasm.Runtime.ObjectMarks.FinalizerSuppressed);
            Il2Wasm.Runtime.Rt.ClearFinalized(o);
        }

        public static void ReRegisterForFinalize(object obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            _ReRegisterForFinalize(obj);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = nameof(Finalize))]
        private static extern void CallFinalize(object o);
        private static void GuardedFinalize(object o)
        {
            try
            {
                CallFinalize(o);
            }
            catch (Exception ex) when (ExceptionHandling.IsHandledByGlobalHandler(ex))
            {
                // the handler returned "true" means the exception is now "handled" and we should continue.
            }
        }

        // il2wasm: no collector; counting frees objects as they become unreachable
        public static long GetTotalMemory(bool forceFullCollection)
        {
            // a forced measurement is a full collection on .NET, so it counts as one
            if (forceFullCollection) InternalCollect(MaxGen);
            return Il2Wasm.Runtime.Rt.HeapUsed();
        }

        // il2wasm: a full GC notification is .NET's for the full blocking collections allocation makes; allocation
        // makes none here (its collections are of generation 0), so a registered wait sees none coming: it waits out
        // its timeout (an infinite one for ever, unless the notification is cancelled), as on .NET when none comes
        private static bool _RegisterForFullGCNotification(int maxGenerationPercentage, int largeObjectHeapPercentage)
        {
            System.Threading.Volatile.Write(ref CollectionCounts.Notify, 1);
            return true;
        }

        private static bool _CancelFullGCNotification()
        {
            System.Threading.Volatile.Write(ref CollectionCounts.Notify, 0);
            return true;
        }

        private static GCNotificationStatus WaitForFullGC(int millisecondsTimeout)
        {
            if (System.Threading.Volatile.Read(ref CollectionCounts.Notify) == 0) return GCNotificationStatus.NotApplicable;
            long start = Environment.TickCount64;
            while (true)
            {
                int left = millisecondsTimeout < 0 ? 10 : (int)Math.Min(10, millisecondsTimeout - (Environment.TickCount64 - start));
                if (left <= 0) return GCNotificationStatus.Timeout;
                System.Threading.Thread.Sleep(left);
                if (System.Threading.Volatile.Read(ref CollectionCounts.Notify) == 0) return GCNotificationStatus.Canceled;
            }
        }

        private static GCNotificationStatus _WaitForFullGCApproach(int millisecondsTimeout) => WaitForFullGC(millisecondsTimeout);

        private static GCNotificationStatus _WaitForFullGCComplete(int millisecondsTimeout) => WaitForFullGC(millisecondsTimeout);

        public static void RegisterForFullGCNotification(int maxGenerationThreshold, int largeObjectHeapThreshold)
        {
            if ((maxGenerationThreshold <= 0) || (maxGenerationThreshold >= 100))
                throw new ArgumentOutOfRangeException(nameof(maxGenerationThreshold),
                                                       SR.Format(SR.ArgumentOutOfRange_Bounds_Lower_Upper, 1, 99));
            if ((largeObjectHeapThreshold <= 0) || (largeObjectHeapThreshold >= 100))
                throw new ArgumentOutOfRangeException(nameof(largeObjectHeapThreshold),
                                                       SR.Format(SR.ArgumentOutOfRange_Bounds_Lower_Upper, 1, 99));

            if (!_RegisterForFullGCNotification(maxGenerationThreshold, largeObjectHeapThreshold))
                throw new InvalidOperationException(SR.InvalidOperation_NotWithConcurrentGC);
        }

        public static void CancelFullGCNotification()
        {
            if (!_CancelFullGCNotification())
                throw new InvalidOperationException(SR.InvalidOperation_NotWithConcurrentGC);
        }

        public static GCNotificationStatus WaitForFullGCApproach()
        {
            return (GCNotificationStatus)_WaitForFullGCApproach(-1);
        }

        public static GCNotificationStatus WaitForFullGCApproach(int millisecondsTimeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeout, -1);

            return _WaitForFullGCApproach(millisecondsTimeout);
        }

        public static GCNotificationStatus WaitForFullGCComplete()
        {
            return _WaitForFullGCComplete(-1);
        }

        public static GCNotificationStatus WaitForFullGCComplete(int millisecondsTimeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeout, -1);
            return _WaitForFullGCComplete(millisecondsTimeout);
        }

        // il2wasm: a no GC region as .NET's: no collection while the program allocates up to its size (allocation
        // makes none in it); a collection induced in it, allocating past its size, or asking for another ends it.
        // Starting one is a full blocking collection, as on .NET, which collects to make the room; a size the
        // module's memory cannot have is refused (false), as .NET refuses one it has no room for.
        private static bool StartNoGCRegion(long totalSize, bool hasLohSize, long lohSize, bool disallowFullBlockingGC)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalSize);
            if (hasLohSize)
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lohSize);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(lohSize, totalSize);
            }
            if (CollectionCounts.RegionOn != 0)
            {
                // (one that was exceeded has ended: a new one may start; asking while one is on ends it)
                bool on = !RegionExceeded();
                CloseRegion();
                if (on) throw new InvalidOperationException(SR.InvalidOperationException_AlreadyInNoGCRegion);
            }
            if (totalSize > MemoryLimit - (long)Il2Wasm.Runtime.Mem.Size() * 65536) return false;
            if (!disallowFullBlockingGC) InternalCollect(MaxGen);
            CollectionCounts.RegionSize = totalSize;
            CollectionCounts.RegionStart = Il2Wasm.Runtime.Rt.AllocatedBytesTotal();
            CollectionCounts.RegionOn = 1;
            return true;
        }

        public static bool TryStartNoGCRegion(long totalSize) => StartNoGCRegion(totalSize, false, 0, false);

        public static bool TryStartNoGCRegion(long totalSize, long lohSize) => StartNoGCRegion(totalSize, true, lohSize, false);

        public static bool TryStartNoGCRegion(long totalSize, bool disallowFullBlockingGC) => StartNoGCRegion(totalSize, false, 0, disallowFullBlockingGC);

        public static bool TryStartNoGCRegion(long totalSize, long lohSize, bool disallowFullBlockingGC) => StartNoGCRegion(totalSize, true, lohSize, disallowFullBlockingGC);

        public static void EndNoGCRegion()
        {
            // (one a collection or allocating past its size ended is not in progress, as on .NET)
            bool on = CollectionCounts.RegionOn != 0;
            if (on && CloseRegion()) on = false;
            if (!on) throw new InvalidOperationException(SR.InvalidOperationException_NoGCRegionNotInProgress);
        }

        internal static ulong GetSegmentSize()
        {
            // coreclr default
            return 1024 * 1024 * 16;
        }

        // il2wasm: no collector; counting frees objects as they become unreachable
        private static void _GetGCMemoryInfo(out long highMemoryLoadThresholdBytes,
                                        out long memoryLoadBytes,
                                        out long totalAvailableMemoryBytes,
                                        out long totalCommittedBytes,
                                        out long heapSizeBytes,
                                        out long fragmentedBytes) {
            // (the memory the module may have, as .NET's is the machine's; its load is the linear memory it has now, the
            // threshold .NET's 90 percent; the heap is all in use, freed blocks included: nothing is collected later)
            totalAvailableMemoryBytes = MemoryLimit;
            highMemoryLoadThresholdBytes = MemoryLimit / 100 * 90;
            memoryLoadBytes = totalCommittedBytes = (long)Il2Wasm.Runtime.Mem.Size() * 65536;
            heapSizeBytes = Il2Wasm.Runtime.Rt.HeapUsed();
            fragmentedBytes = 0;
        }

        public static GCMemoryInfo GetGCMemoryInfo() => GetGCMemoryInfo(GCKind.Any);

        public static GCMemoryInfo GetGCMemoryInfo(GCKind kind)
        {
            if ((kind < GCKind.Any) || (kind > GCKind.Background))
                throw new ArgumentOutOfRangeException(nameof(kind), SR.Format(SR.ArgumentOutOfRange_Bounds_Lower_Upper, GCKind.Any, GCKind.Background));

            // the last collection of the kind: its index (1 for the first collection; 0: there was none of the kind) and
            // the oldest generation it collected. An allocation collection is of generation 0; a background one there never is.
            int ticks = AllocationCollections();
            long total = System.Threading.Volatile.Read(ref CollectionCounts.Gen0) + ticks;
            bool tickLast = ticks > CollectionCounts.TicksAtInduced;
            long index = 0;
            int generation = 0;
            switch (kind)
            {
                case GCKind.Any:
                    index = total;
                    generation = tickLast ? 0 : System.Threading.Volatile.Read(ref CollectionCounts.LastCollected);
                    break;
                case GCKind.Ephemeral:
                    if (tickLast) index = total;
                    else if (CollectionCounts.LastEphemeralIndex > CollectionCounts.LastTickIndex) { index = CollectionCounts.LastEphemeralIndex; generation = CollectionCounts.LastEphemeralGen; }
                    else index = CollectionCounts.LastTickIndex;
                    break;
                case GCKind.FullBlocking:
                    index = CollectionCounts.LastFullIndex;
                    generation = index != 0 ? MaxGen : 0;
                    break;
            }

            var data = new GCMemoryInfoData();
            if (index != 0)
            {
                _GetGCMemoryInfo(out data._highMemoryLoadThresholdBytes,
                                 out data._memoryLoadBytes,
                                 out data._totalAvailableMemoryBytes,
                                 out data._totalCommittedBytes,
                                 out data._heapSizeBytes,
                                 out data._fragmentedBytes);
                data._index = index;
                data._generation = generation;
                // (a full blocking collection compacts on .NET; here nothing moves)
            }
            return new GCMemoryInfo(data);
        }


        public static T[] AllocateUninitializedArray<T>(int length, bool pinned = false)
        {
            // Mono only does explicit zeroing if the array is too big for the nursery, but less than 1 Mb - 4 kb.
            // If it is bigger than that, we grab memory directly from the OS which comes pre-zeroed.
            // Experimentation shows that if we just skip the zeroing in this case, we do not save a measurable
            // amount of time. So we just allocate the normal way here.
            // Revist if we change LOS implementation.
            return AllocateArray<T>(length, pinned);
        }

        public static T[] AllocateArray<T>(int length, bool pinned = false)
        {
            // il2wasm: no object ever moves, so every array is pinned
            return new T[length];
        }

        internal static ulong GetGenerationSize(int generation)
        {
            switch (generation) {
            case 0 :
                return EventPipeInternal.GetRuntimeCounterValue(EventPipeInternal.RuntimeCounters.GC_NURSERY_SIZE_BYTES);
            case 1 :
            case 2 :
                return EventPipeInternal.GetRuntimeCounterValue(EventPipeInternal.RuntimeCounters.GC_MAJOR_SIZE_BYTES);
            case 3 :
                return EventPipeInternal.GetRuntimeCounterValue(EventPipeInternal.RuntimeCounters.GC_LARGE_OBJECT_SIZE_BYTES);
            case 4:
                // Pinned object heap.
                return 0;
            default:
                return 0;
            }
        }

        internal static int GetLastGCPercentTimeInGC()
        {
            return (int)EventPipeInternal.GetRuntimeCounterValue(EventPipeInternal.RuntimeCounters.GC_LAST_PERCENT_TIME_IN_GC);
        }

        public static TimeSpan GetTotalPauseDuration()
        {
            return TimeSpan.Zero;
        }

        public static System.Collections.Generic.IReadOnlyDictionary<string, object> GetConfigurationVariables()
        {
            return new System.Collections.Generic.Dictionary<string, object>();
        }

        // il2wasm: the module's memory limit is fixed when it is compiled: nothing to read again
        public static void RefreshMemoryLimit()
        {
        }

        // il2wasm: .NET calls the callback on its finalizer thread once the region's allocations pass totalSize; here it
        // is called when the region ends (EndNoGCRegion, a collection, another region) having passed it
        public static void RegisterNoGCRegionCallback(long totalSize, Action callback)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalSize);
            ArgumentNullException.ThrowIfNull(callback);
            if (!InNoGCRegion) throw new InvalidOperationException(SR.InvalidOperationException_NoGCRegionNotInProgress);
            if (CollectionCounts.RegionCallback != null) throw new InvalidOperationException(SR.InvalidOperationException_NoGCRegionCallbackAlreadyRegistered);
            CollectionCounts.RegionCallbackSize = totalSize;
            CollectionCounts.RegionCallback = callback;
        }


        internal static long GetGenerationBudget(int generation)
        {
            // avoid IDE0060: Remove unused parameter 'generation'
            return -1 + 0 * generation;
        }
    }
}
