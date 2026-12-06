// string.Intern and string.IsInterned as .NET's pool (Boundary/InternPool.cs): text equal to a literal's interns to the
// literal object itself; other text joins the pool on its first Intern and is that object afterwards; IsInterned of text
// nobody interned and no literal has is null. A literal only a static initializer loads is pooled too (the preinitialized
// statics); a string the compiler folds (a type's name) is not a literal, so it is not.
using System;
using System.Text;

sealed class NamedOnlyByItsType { }

static class Program
{
    static readonly string s_pre = "intern-only-in-a-static-initializer";

    static string Make(params string[] parts) => string.Concat(parts);

    static void Main()
    {
        string lit = "intern-me-literal";
        string built = Make("intern-", "me-", "literal");
        Console.WriteLine("built is the literal: " + ReferenceEquals(built, lit));
        Console.WriteLine("Intern gives the literal: " + ReferenceEquals(string.Intern(built), lit));
        Console.WriteLine("IsInterned gives the literal: " + ReferenceEquals(string.IsInterned(built), lit));

        string fresh = new StringBuilder().Append("never-").Append("seen-").Append(42).ToString();
        Console.WriteLine("IsInterned of unseen text: " + (string.IsInterned(fresh) == null));
        string pooled = string.Intern(fresh);
        Console.WriteLine("Intern of unseen text gives it: " + ReferenceEquals(pooled, fresh));
        string again = Make("never-", "seen-", "42");
        Console.WriteLine("a second copy interns to the first: " + ReferenceEquals(string.Intern(again), fresh));
        Console.WriteLine("IsInterned now: " + ReferenceEquals(string.IsInterned(again), fresh));
        Console.WriteLine("Intern of a literal is itself: " + ReferenceEquals(string.Intern("intern-me-literal"), lit));
        Console.WriteLine("empty: " + ReferenceEquals(string.Intern(Make("", "")), string.Empty) + " " + ReferenceEquals(string.IsInterned(new string('x', 0)), ""));
        Console.WriteLine("a static initializer's literal: " + ReferenceEquals(string.Intern(Make("intern-only-in-", "a-static-initializer")), s_pre));
        string typeName = typeof(NamedOnlyByItsType).Name;
        Console.WriteLine("a type's name: " + typeName + " " + (string.IsInterned(Make("NamedOnly", "ByItsType")) == null));
        Console.WriteLine("a type's name interns to itself: " + ReferenceEquals(string.Intern(typeName), typeName));
        try { string.Intern(null!); } catch (ArgumentNullException e) { Console.WriteLine("null: " + e.ParamName); }
        try { string.IsInterned(null!); } catch (ArgumentNullException e) { Console.WriteLine("null: " + e.ParamName); }
    }
}
