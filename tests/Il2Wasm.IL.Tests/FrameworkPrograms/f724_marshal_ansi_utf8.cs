// expect lines: .NET 11 on linux-x64. ANSI text in a marshalled structure is UTF-8 where Windows uses its code page, as
// on WebAssembly (CoreCLR's Unix StubHelpers): a one-byte char is the first byte of its UTF-8 (a lone surrogate's, the
// replacement character's) and reads back as UTF-8 decodes one byte; a ByValTStr is at most SizeConst - 1 characters in
// UTF-8 (ArgumentException, the structure left zero, when their bytes do not fit), then a terminator, the last byte when
// they fill the buffer; it reads back as UTF-8 up to the terminator. The Windows oracle of the IL tests uses code page
// 1252, so the output is Unix .NET's, recorded.
// expect: ansi char 0071: 010000007100000002000000 back 0071\n
// expect: wide char: 0100000071000000 back 0071\n
// expect: ansi char 007f: 010000007f00000002000000 back 007f\n
// expect: wide char: 010000007f000000 back 007f\n
// expect: ansi char 0080: 01000000c200000002000000 back fffd\n
// expect: wide char: 0100000080000000 back 0080\n
// expect: ansi char 00e9: 01000000c300000002000000 back fffd\n
// expect: wide char: 01000000e9000000 back 00e9\n
// expect: ansi char 00ff: 01000000c300000002000000 back fffd\n
// expect: wide char: 01000000ff000000 back 00ff\n
// expect: ansi char 0100: 01000000c400000002000000 back fffd\n
// expect: wide char: 0100000000010000 back 0100\n
// expect: ansi char 20ac: 01000000e200000002000000 back fffd\n
// expect: wide char: 01000000ac200000 back 20ac\n
// expect: ansi char d83d: 01000000ef00000002000000 back fffd\n
// expect: wide char: 010000003dd80000 back d83d\n
// expect: ansi char de00: 01000000ef00000002000000 back fffd\n
// expect: wide char: 0100000000de0000 back de00\n
// expect: ansi char ffff: 01000000ef00000002000000 back fffd\n
// expect: wide char: 01000000ffff0000 back ffff\n
// expect: ansi char 0000: 010000000000000002000000 back 0000\n
// expect: wide char: 0100000000000000 back 0000\n
// expect: inline 0068 0069 (2): 01000000686900000000000002000000 back 0068 0069 (2)\n
// expect: inline wide: 010000006800690000000000 back 0068 0069 (2)\n
// expect: inline 0068 00e9 (2): 0100000068c3a9000000000002000000 back 0068 00e9 (2)\n
// expect: inline wide: 010000006800e90000000000 back 0068 00e9 (2)\n
// expect: inline 0061 0062 0063 0064 0065 0066 0067 0068 0069 006a 006b (11): 01000000616263646566670002000000 back 0061 0062 0063 0064 0065 0066 0067 (7)\n
// expect: inline wide: 010000006100620063000000 back 0061 0062 0063 (3)\n
// expect: inline 00e9 00e9 00e9 (3): 01000000c3a9c3a9c3a9000002000000 back 00e9 00e9 00e9 (3)\n
// expect: inline wide: 01000000e900e900e9000000 back 00e9 00e9 00e9 (3)\n
// expect: inline 0061 0062 0063 0064 0065 00e9 (6): 010000006162636465c3a90002000000 back 0061 0062 0063 0064 0065 00e9 (6)\n
// expect: inline wide: 010000006100620063000000 back 0061 0062 0063 (3)\n
// expect: inline 0061 0062 0063 0064 0065 0066 00e9 (7): 01000000616263646566c30002000000 back 0061 0062 0063 0064 0065 0066 fffd (7)\n
// expect: inline wide: 010000006100620063000000 back 0061 0062 0063 (3)\n
// expect: inline 00e9 00e9 00e9 00e9 (4): 01000000c3a9c3a9c3a9c30002000000 back 00e9 00e9 00e9 fffd (4)\n
// expect: inline wide: 01000000e900e900e9000000 back 00e9 00e9 00e9 (3)\n
// expect: inline 20ac 20ac (2): 01000000e282ace282ac000002000000 back 20ac 20ac (2)\n
// expect: inline wide: 01000000ac20ac2000000000 back 20ac 20ac (2)\n
// expect: inline 20ac 20ac 20ac (3): System.ArgumentException: The output byte buffer is too small to contain the encoded data, encoding codepage '65001' and fallback 'System.Text.EncoderReplacementFallback'. (Parameter 'bytes') 00000000000000000000000000000000\n
// expect: inline wide: 01000000ac20ac20ac200000 back 20ac 20ac 20ac (3)\n
// expect: inline 0061 d83d de00 (3): 0100000061f09f988000000002000000 back 0061 d83d de00 (3)\n
// expect: inline wide: 0100000061003dd800de0000 back 0061 d83d de00 (3)\n
// expect: inline 0078 d83d (2): 0100000078efbfbd0000000002000000 back 0078 fffd (2)\n
// expect: inline wide: 0100000078003dd800000000 back 0078 d83d (2)\n
// expect: inline d83d de00 d83d de00 (4): 01000000f09f9880f09f980002000000 back d83d de00 fffd (3)\n
// expect: inline wide: 010000003dd800de3dd80000 back d83d de00 d83d (3)\n
// expect: inline (0): 01000000000000000000000002000000 back (0)\n
// expect: inline wide: 010000000000000000000000 back (0)\n
// expect: inline null: 01000000000000000000000002000000 back (0)\n
// expect: inline wide: 010000000000000000000000 back (0)\n
// expect: read 68-C3-A9-00: 0068 00e9 (2)\n
// expect: read char 68: 0068\n
// expect: read E9-41-00: fffd 0041 (2)\n
// expect: read char e9: fffd\n
// expect: read C3-00: fffd (1)\n
// expect: read char c3: fffd\n
// expect: read 61-62-63-64-65-66-67-68: 0061 0062 0063 0064 0065 0066 0067 0068 (8)\n
// expect: read char 61: 0061\n
// expect: read E2-82-AC-F0-9F-98-80-00: 20ac d83d de00 (3)\n
// expect: read char e2: fffd\n
// expect: read FF-FE-00: fffd fffd (2)\n
// expect: read char ff: fffd\n
// expect: ansi chars 0061 0062 0063 0064 (4): 0100000061626364 back 0061 0062 0063 0064 (4)\n
using System;
using System.Runtime.InteropServices;

public struct AnsiChar { public int A; public char C; public int B; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct WideChar { public int A; public char C; }
public struct InlineText { public int A; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)] public string Name; public int B; }
public struct AnsiChars { public int A; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public char[] C; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct InlineWide { public int A; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public string Name; }

static unsafe class Program
{
    static string Hex(IntPtr p, int n) { var s = ""; for (int i = 0; i < n; i++) s += ((byte*)p)[i].ToString("x2"); return s; }
    static string Chars(string s) { if (s == null) return "null"; var r = ""; foreach (var c in s) r += ((int)c).ToString("x4") + " "; return r + "(" + s.Length + ")"; }

    static void Main()
    {
        var p = Marshal.AllocHGlobal(64);
        foreach (var c in new[] { 'q', '\u007f', '\u0080', 'é', 'ÿ', 'Ā', '€', '\ud83d', '\ude00', '￿', '\0' })
        {
            new Span<byte>((void*)p, 64).Fill(0xAA);
            Marshal.StructureToPtr(new AnsiChar { A = 1, C = c, B = 2 }, p, false);
            var back = Marshal.PtrToStructure<AnsiChar>(p);
            Console.WriteLine("ansi char " + ((int)c).ToString("x4") + ": " + Hex(p, Marshal.SizeOf<AnsiChar>()) + " back " + ((int)back.C).ToString("x4"));
            Marshal.StructureToPtr(new WideChar { A = 1, C = c }, p, false);
            Console.WriteLine("wide char: " + Hex(p, Marshal.SizeOf<WideChar>()) + " back " + ((int)Marshal.PtrToStructure<WideChar>(p).C).ToString("x4"));
        }
        foreach (var s in new[] { "hi", "hé", "abcdefghijk", "ééé", "abcdeé", "abcdefé", "éééé", "€€", "€€€", "a😀", "x\ud83d", "😀😀", "", null })
        {
            new Span<byte>((void*)p, 64).Fill(0xAA);
            try
            {
                Marshal.StructureToPtr(new InlineText { A = 1, Name = s, B = 2 }, p, false);
                Console.WriteLine("inline " + Chars(s) + ": " + Hex(p, 16) + " back " + Chars(Marshal.PtrToStructure<InlineText>(p).Name));
            }
            catch (Exception e) { Console.WriteLine("inline " + Chars(s) + ": " + e.GetType() + ": " + e.Message + " " + Hex(p, 16)); }
            new Span<byte>((void*)p, 64).Fill(0xAA);
            Marshal.StructureToPtr(new InlineWide { A = 1, Name = s }, p, false);
            Console.WriteLine("inline wide: " + Hex(p, 12) + " back " + Chars(Marshal.PtrToStructure<InlineWide>(p).Name));
        }
        foreach (var bytes in new[] { new byte[] { 0x68, 0xc3, 0xa9, 0 }, new byte[] { 0xe9, 0x41, 0 }, new byte[] { 0xc3, 0 }, new byte[] { 0x61, 0x62, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68 }, new byte[] { 0xe2, 0x82, 0xac, 0xf0, 0x9f, 0x98, 0x80, 0 }, new byte[] { 0xff, 0xfe, 0 } })
        {
            new Span<byte>((void*)p, 64).Fill(0);
            *(int*)p = 1;
            bytes.CopyTo(new Span<byte>((byte*)p + 4, 8));
            Console.WriteLine("read " + BitConverter.ToString(bytes) + ": " + Chars(Marshal.PtrToStructure<InlineText>(p).Name));
            *((byte*)p + 4) = bytes[0];
            Console.WriteLine("read char " + bytes[0].ToString("x2") + ": " + ((int)Marshal.PtrToStructure<AnsiChar>(p).C).ToString("x4"));
        }
        foreach (var cs in new[] { "abcd" })
        {
            new Span<byte>((void*)p, 64).Fill(0xAA);
            Marshal.StructureToPtr(new AnsiChars { A = 1, C = cs.ToCharArray() }, p, false);
            Console.WriteLine("ansi chars " + Chars(cs) + ": " + Hex(p, Marshal.SizeOf<AnsiChars>()) + " back " + Chars(new string(Marshal.PtrToStructure<AnsiChars>(p).C)));
        }
        Marshal.FreeHGlobal(p);
    }
}
