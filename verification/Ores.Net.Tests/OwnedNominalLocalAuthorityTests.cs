using Ores.Net.Compiler;

internal static class OwnedNominalLocalAuthorityTests
{
    private const string Definitions = """
        define class Boxed as
          pub let int value = 1;
          pub update(mut self)(): void { set self.value <- 42; }
        end
        fnc write(borrow! mut Boxed target): void { set target.value <- 42; }
        """;

    private static void Emit(string body) => OresStructuredParser.EmitOwnedNominalCSharp(
        Definitions + "\npub fnc main(): int { " + body + " }");

    private static void Reject(string body, string code)
    {
        try { Emit(body); }
        catch (FormatException e) when (e.Message.StartsWith("NET_NOMINAL_" + code + ":", StringComparison.Ordinal))
        {
            return;
        }
        throw new Exception("Expected local authority rejection in " + body);
    }

    internal static void Run()
    {
        foreach (string qualifier in new[] { "const", "let" })
        {
            string declaration = qualifier + " Boxed x = new Boxed(); ";
            Reject(declaration + "set x.value <- 42; return x.value;", "MUTABILITY");
            Reject(declaration + "x.update(); return x.value;", "BORROW");
            Reject(declaration + "write(borrow! x); return x.value;", "BORROW");
            Reject(declaration + "val alias = borrow! mut x; return alias.value;", "BORROW");
            Emit(declaration + "return x.value;");
        }
        foreach (string qualifier in new[] { "val", "val mut", "const mut", "let mut" })
        {
            string declaration = qualifier + " Boxed x = new Boxed(); ";
            Emit(declaration + "set x.value <- 42; x.update(); write(borrow! x); return x.value;");
            Reject(declaration + "val view = borrow! x; set x.value <- 42; return view.value;", "BORROW");
            Reject(declaration + "val view = borrow! x; write(borrow! view); return view.value;", "BORROW");
        }
        Emit("let x = new Boxed(); set x <- new Boxed(); return x.value;");
        Reject("let x = new Boxed(); set x <- new Boxed(); set x.value <- 42; return 42;", "MUTABILITY");
        Reject("val x = new Boxed(); set x <- new Boxed(); return x.value;", "OWNERSHIP");
        Emit("const mut int x = 42; return x;");
    }
}
