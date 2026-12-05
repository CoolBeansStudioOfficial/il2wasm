// il2wasm runtime boundary: a string argument of a P/Invoke as UTF-8 (LPStr, LPUTF8Str), written by the stub the
// compiler generates (src/Il2Wasm/IL/Lower/NativeLibraries.cs) into a buffer on the module's stack, as the CLR's stubs
// use a stack buffer for a short string, in place of Marshal.StringToCoTaskMemUTF8's heap block.
using System.Text;

namespace Il2Wasm.Runtime
{
    public static class PInvokeStrings
    {
        /// <summary>The longest string (in chars) whose UTF-8 goes on the stack: (n + 1) * 3 + 1 bytes at most.</summary>
        public const int StackChars = 256;

        /// <summary>The bytes Marshal.StringToCoTaskMemUTF8 writes for <paramref name="s"/> (not null, at most StackChars
        /// chars), and the terminating 0, at <paramref name="dst"/>, which holds (s.Length + 1) * 3 + 1 bytes. ASCII
        /// is copied here; from the first char past it the rest is Encoding.UTF8's (no ASCII char is half of a
        /// surrogate pair, so the bytes are the same as one conversion's).</summary>
        public static unsafe void Write(string s, int dst)
        {
            int n = s.Length, i = 0;
            byte* d = (byte*)dst;
            fixed (char* p = s)
            {
                // (four chars at a time while they are ASCII, then one at a time up to the first that is not)
                for (; i + 4 <= n; i += 4)
                {
                    ulong v = *(ulong*)(p + i);
                    if ((v & 0xFF80FF80FF80FF80UL) != 0) break;
                    *(uint*)(d + i) = (uint)(v & 0xFF) | (uint)((v >> 8) & 0xFF00) | (uint)((v >> 16) & 0xFF0000) | (uint)((v >> 24) & 0xFF000000);
                }
                for (; i < n; i++)
                {
                    char c = p[i];
                    if (c >= 0x80) break;
                    d[i] = (byte)c;
                }
                if (i < n) i += Encoding.UTF8.GetBytes(p + i, n - i, d + i, (n + 1) * 3 - i);
            }
            d[i] = 0;
        }
    }
}
