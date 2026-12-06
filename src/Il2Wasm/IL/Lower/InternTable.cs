using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.Wasm;

namespace Il2Wasm.IL.Lower;

// string.Intern's pool (Boundary/InternPool.cs): the module's IL string literals as one table, [count, then the literal
// objects' addresses, sorted ordinal by their text], made only when the runtime asks for it (InternPool.Literals), so a
// module that never interns is unchanged. Only the literals of ldstr are in it, as in .NET's pool: not the strings the
// compiler makes for itself (type and attribute names).
public sealed partial class IlCompiler
{
    readonly HashSet<string> _ilLiterals = new(StringComparer.Ordinal);
    bool _internWanted;
    Blob? _internTable;

    /// <summary>An ldstr's literal: StringLiteral's object (the same address), noted for the intern table.</summary>
    internal IAddress IlLiteral(string s)
    {
        _ilLiterals.Add(s);
        return StringLiteral(s);
    }

    void EmitInternTable()
    {
        if (!_internWanted) return;
        var texts = _ilLiterals.OrderBy(s => s, StringComparer.Ordinal).ToList();
        var words = new List<int> { texts.Count };
        var relocs = new List<(int, IAddress)>();
        foreach (var s in texts) { relocs.Add((words.Count * 4, StringLiteral(s))); words.Add(0); }
        _internTable = DataBlob([.. words.SelectMany(BitConverter.GetBytes)], 4, relocs);
    }
}
