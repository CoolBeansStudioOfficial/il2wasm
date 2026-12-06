using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Il2Wasm.Runtime
{
    /// <summary>string.Intern and string.IsInterned (String.Mono.cs's internal calls, substituted by the manifest), as .NET's
    /// pool: one per process, holding every string literal of the module (immortal objects, Lower/InternTable.cs's sorted
    /// table) and every string given to Intern whose text is no literal's (kept for the process in a table under a lock).
    /// Intern gives the pooled object, IsInterned gives it or null. The literals need no start-up: they are searched in place.</summary>
    internal static class InternPool
    {
        /// <summary>The literal table: [count, the literals' addresses...], sorted ordinal by text.</summary>
        [Intrinsic] static extern int Literals();

        static readonly object s_lock = new object();
        static Dictionary<string, string>? s_added;

        public static string Intern(string str)
        {
            if (Literal(str) is { } lit) return lit;
            lock (s_lock)
            {
                s_added ??= new Dictionary<string, string>();
                if (s_added.TryGetValue(str, out var known)) return known;
                s_added.Add(str, str);
                return str;
            }
        }

        public static string IsInterned(string str)
        {
            if (Literal(str) is { } lit) return lit;
            lock (s_lock) return s_added != null && s_added.TryGetValue(str, out var known) ? known : null!;
        }

        static string? Literal(string s)
        {
            int table = Literals(), lo = 0, hi = Meta.I(table, 0) - 1;
            while (lo <= hi)
            {
                int mid = (int)((uint)(lo + hi) >> 1);
                string m = Meta.S(Meta.I(table, 1 + mid));
                int c = string.CompareOrdinal(m, s);
                if (c == 0) return m;
                if (c < 0) lo = mid + 1; else hi = mid - 1;
            }
            return null;
        }
    }
}
