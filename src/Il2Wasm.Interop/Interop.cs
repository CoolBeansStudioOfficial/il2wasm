// il2wasm's Web API bindings (docs/WEB-BINDINGS.md): what a package's declarations use. The compiler recognizes these
// by full name in the namespace Il2Wasm.Interop, as NativeAOT recognizes attributes by name, so a package may define
// them itself instead of referencing this assembly (keep the names, the namespace, the kinds' values and JSHandle's
// one int field).
using System;

namespace Il2Wasm.Interop
{
    /// <summary>What kind of Web API member a P/Invoke is. Entry points are <c>Interface.member</c>.</summary>
    public enum WebMemberKind
    {
        /// <summary><c>self.member(args)</c>: the first parameter is <c>self</c>.</summary>
        Method = 0,
        /// <summary><c>self.member</c>.</summary>
        Getter = 1,
        /// <summary><c>self.member = value</c>.</summary>
        Setter = 2,
        /// <summary><c>new Interface(args)</c>.</summary>
        Constructor = 3,
        /// <summary><c>Interface.member(args)</c>.</summary>
        StaticMethod = 4,
        /// <summary><c>Interface.member</c> (<c>globalThis.document</c>: a name of the global scope).</summary>
        StaticGetter = 5,
        /// <summary><c>Interface.member = value</c>.</summary>
        StaticSetter = 6,
        /// <summary>Lets go of the host's reference a <see cref="JSHandle"/> holds (one JSHandle parameter, no result).</summary>
        Release = 7,
    }

    /// <summary>Marks a <c>[DllImport, WasmImportLinkage]</c> P/Invoke as a Web API member, bound by the build's binding backend.</summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class WebMemberAttribute : Attribute
    {
        public WebMemberAttribute(WebMemberKind kind) => Kind = kind;
        public WebMemberKind Kind { get; }
        /// <summary>A <see cref="JSHandle"/> result is the same handle for the same host object while one is held.</summary>
        public bool Identity { get; set; }
        /// <summary>The member accepts typed arrays over shared memory (WebIDL's <c>[AllowShared]</c>): its span and array
        /// parameters are passed as views of the module's memory, never copied, even when the memory is shared.</summary>
        public bool AllowShared { get; set; }
    }

    /// <summary>The JavaScript body of a <c>[DllImport, WasmImportLinkage]</c> P/Invoke that is not a Web API member; its
    /// parameters are the C# parameters' names. Only the JavaScript binding backend reads it.</summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class JSBodyAttribute : Attribute
    {
        public JSBodyAttribute(string body) => Body = body;
        public string Body { get; }
    }

    /// <summary>An opaque reference to a host object, held by the thread that made it; 0 is null. Release it through
    /// the package's <see cref="WebMemberKind.Release"/> member.</summary>
    public readonly struct JSHandle : IEquatable<JSHandle>
    {
        readonly int _value;
        public JSHandle(int value) => _value = value;
        public int Value => _value;
        public bool IsNull => _value == 0;
        public static JSHandle Null => default;
        public bool Equals(JSHandle other) => _value == other._value;
        public override bool Equals(object? obj) => obj is JSHandle h && h._value == _value;
        public override int GetHashCode() => _value;
        public static bool operator ==(JSHandle a, JSHandle b) => a._value == b._value;
        public static bool operator !=(JSHandle a, JSHandle b) => a._value != b._value;
        public override string ToString() => "JSHandle(" + _value + ")";
    }

    /// <summary>A JavaScript exception thrown by a bound member (its message is the error's <c>name: message</c>).</summary>
    public class JSException : Exception
    {
        public JSException(string message) : base(message) { }
    }
}
