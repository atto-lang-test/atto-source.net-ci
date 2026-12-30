using Ores.Net.Compiler;

internal static class OwnedNominalLifetimeTests
{
    private const string Class = "define class Item as pub val int value; end\n";
    private const string One = "fnc pick<lt! a>(bool flag, Borrow<Item, lt=a> x, Borrow<Item, lt=a> y) -> Borrow<Item, lt=a> { if flag do return x; fi return y; }\n";
    private const string Two = "fnc pick<lt! a, lt! b>(bool flag, Borrow<Item, lt=a> x, Borrow<Item, lt=b> y) -> Borrow<Item, lt=a> { if flag do return x; fi return x; }\n";
    private const string Locals = "val x = new Item(21); val y = new Item(21); val flag = true; ";

    private static string Emit(string helper, string body, string? definition = null) =>
        OresStructuredParser.EmitOwnedNominalCSharp((definition ?? Class) + helper +
            "pub fnc main() -> int { " + Locals + body + " }");

    private static void Reject(string helper, string body, string code = "LIFETIME", string? definition = null)
    {
        try { Emit(helper, body, definition); }
        catch (FormatException e) when (e.Message.Contains("NET_NOMINAL_" + code + ":", StringComparison.Ordinal))
        {
            return;
        }
        throw new Exception("Expected named lifetime rejection in " + helper + body);
    }

    internal static void Run()
    {
        const string Read = "return pick(flag, x, y).value + pick(false, x, y).value;";
        string one = Emit(One, Read);
        string two = Emit(Two, Read);
        if (!one.Contains(".Field_value", StringComparison.Ordinal) || !two.Contains(".Field_value", StringComparison.Ordinal))
            throw new Exception("Named lifetime selector did not lower as a real scalar field projection");
        Emit(One.Replace("lt! a", "lifetime! a", StringComparison.Ordinal), Read);
        Emit(One, "return pick(flag, x, x).value + x.value;");
        // All return paths must have the promised provenance, even a branch
        // known to be unselected at a particular invocation.
        Reject(Two.Replace("fi return x;", "fi return y;", StringComparison.Ordinal), Read);
        Reject(One.Replace("lt=a", "lt=missing", StringComparison.Ordinal), Read);
        Reject(Two.Replace("lt! b", "lt! a", StringComparison.Ordinal), Read);
        Reject(One.Replace("lt=a", "a", StringComparison.Ordinal), Read);
        Reject(One.Replace("lt! a", "lt ! a", StringComparison.Ordinal), Read);
        Reject(One.Replace("lt! a", "lt!a", StringComparison.Ordinal), Read);
        Reject(One.Replace("fnc pick", "pub fnc pick", StringComparison.Ordinal), Read);
        Reject(One.Replace("fnc pick", "susp fnc pick", StringComparison.Ordinal), Read);
        Reject(One.Replace("return y;", "return flag;", StringComparison.Ordinal), Read);
        Reject(One.Replace("return y;", "return new Item(7);", StringComparison.Ordinal), Read);
        Reject(One, "val escaped = pick(flag, x, y); return escaped.value;");
        Reject(One, "val borrowed = borrow! x; return pick(flag, borrowed, y).value;");
        Reject(One, "val moved = take! x; return pick(flag, x, y).value;", "MOVED");
        Reject(One, "val alias = borrow! mut x; return pick(flag, x, y).value;", "BORROW");
        Reject(One, "return pick(flag, x, y).value;", definition: Class.Replace("val int", "let int", StringComparison.Ordinal));
        Reject(One, "set pick(flag, x, y).value <- 1; return 42;", "OWNERSHIP");
        ReturnedFieldLoans();
    }

    private static void ReturnedFieldLoans()
    {
        const string definitions = """
            define class Child as pub let int value = 21; end
            define class Parent as pub let mut Child child; end
            fnc get_child(Parent p): Borrow<Child> { return p.child; }
            fnc update(mut Parent p): void { set p.child.value <- p.child.value + 1; return; }
            """;
        string EmitField(string body, string? source = null) =>
            OresStructuredParser.EmitOwnedNominalCSharp((source ?? definitions) +
                "\npub fnc main(): int { val p = new Parent(new Child()); " + body + " }");
        void RejectField(string body, string error, string? source = null)
        {
            try { EmitField(body, source); }
            catch (FormatException e) when (e.Message.Contains("NET_NOMINAL_" + error + ":", StringComparison.Ordinal)) { return; }
            throw new Exception("Expected returned field loan rejection for " + body);
        }

        EmitField("val view = get_child(p); val old = view.value; update(borrow! p); return old + p.child.value - 1;");
        EmitField("val view = get_child(borrow! p); val alias = borrow! view; val old = alias.value; update(borrow! p); return old + p.child.value - 1;");
        EmitField("return get_child(p).value + get_child(borrow! p).value;");
        RejectField("val view = get_child(p); update(borrow! p); return view.value;", "BORROW");
        RejectField("val view = get_child(p); val alias = borrow! view; update(borrow! p); return alias.value;", "BORROW");
        RejectField("val view = get_child(p); val moved = take! p; return view.value;", "BORROW");
        RejectField("val view = get_child(p); val owned = take! view; return owned.value;", "OWNERSHIP");
        RejectField("val mut view = get_child(p); return view.value;", "BORROW");
        RejectField("update(borrow! p); return p.child.value;", "MUTABILITY",
            definitions.Replace("let mut Child child", "let Child child", StringComparison.Ordinal));
        EmitField("update(borrow! p); return p.child.value;",
            definitions.Replace("let mut Child child", "let Child child", StringComparison.Ordinal)
                .Replace("set p.child.value <- p.child.value + 1;", "set p.child <- new Child();", StringComparison.Ordinal));
        RejectField("return get_child(p).value;", "LIFETIME", definitions.Replace(
            "return p.child;", "return new Child();", StringComparison.Ordinal));
        RejectField("return get_child(p).value;", "LIFETIME", definitions.Replace(
            "get_child(Parent p)", "get_child(Parent p, Parent other)", StringComparison.Ordinal));
        RejectField("return get_child(p).value;", "LIFETIME", definitions.Replace(
            "fnc get_child", "pub fnc get_child", StringComparison.Ordinal));
    }
}
