using Ores.Net.Compiler;

internal static class OwnedNominalLocalAuthorityTests
{
    private const string Definitions = """
        define class Boxed as
          pub let int value = 1;
          pub update(mut self)(): void { set self.value <- 42; }
        end
        fnc write(borrow! mut Boxed target): void { set target.value <- 42; }
        define class Holder as pub let mut Boxed item; end
        fnc forward(mut Boxed target): void { write(target); }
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
        RejectMissingMutableArgument("val x = new Boxed(); write(x); return x.value;");
        RejectMissingMutableArgument("val x = new Holder(new Boxed()); write(x.item); return x.item.value;");
        RejectMissingMutableArgument("write(new Boxed()); return 42;");
        RejectMissingMutableArgument("val x = new Boxed(); write(take! x); return 42;");
        Emit("val x = new Holder(new Boxed()); write(borrow! x.item); return x.item.value;");
        Emit("val x = new Boxed(); forward(borrow! x); return x.value;");
        Emit("val x = new Boxed(); val writer = borrow! mut x; write(writer); return writer.value;");
        Reject("val x = new Boxed(); val reader = borrow! x; write(reader); return reader.value;", "BORROW");
        ExplicitWorkersSelection();
    }

    private static void RejectMissingMutableArgument(string body)
    {
        try { Emit(body); }
        catch (FormatException e) when (e.Message.Contains("E_BORROW_MUT_REQUIRED", StringComparison.Ordinal)) { return; }
        throw new Exception("Expected explicit writable argument loan for " + body);
    }

    private static void ExplicitWorkersSelection()
    {
        const string actor = """
            define class Ping implements UnaryRequest<int> as
              pub val int n;
            end
            define serial actor Reader receives Ping sends int as
              receive(ActorMail<Ping> mail): void {
                mail.respond_with(mail.value.n).unwrap();
              }
            end
            """;
        string Source(string selection, string prefix = "") =>
            actor + "\npub susp fnc main(): int { " + prefix +
            " val reader = await spawn Reader()" + selection +
            "; val result = await reader.request(new Ping(42)); stop! reader; await reader.get_done(); return result.unwrap(); }";
        void RejectSelection(string selection, string diagnostic, string prefix = "")
        {
            try { OresStructuredParser.EmitOwnedNominalCSharp(Source(selection, prefix)); }
            catch (FormatException e) when (e.Message.Contains(diagnostic, StringComparison.Ordinal)) { return; }
            throw new Exception("Expected explicit worker rejection for " + selection);
        }

        const string flag = "ATTO_REQUIRE_EXPLICIT_SUPERVISOR";
        const string quota = "ATTO_WORKERS_MAX_CHILDREN";
        string? oldFlag = Environment.GetEnvironmentVariable(flag);
        string? oldQuota = Environment.GetEnvironmentVariable(quota);
        try
        {
            Environment.SetEnvironmentVariable(flag, "1");
            Environment.SetEnvironmentVariable(quota, "1");
            string direct = OresStructuredParser.EmitOwnedNominalCSharp(Source(" under workers"));
            string with = OresStructuredParser.EmitOwnedNominalCSharp(Source(
                " with { supervisor = workers; resources { mailbox_capacity = 1; } }"));
            if (!direct.Contains("supervised: true", StringComparison.Ordinal) ||
                !with.Contains("supervised: true, mailboxCapacity: 1", StringComparison.Ordinal))
                throw new Exception("compiled spawn lacks typed workers and mailbox selection");
            RejectSelection("", "E_SUPERVISOR_REQUIRED");
            RejectSelection(" under other", "E_SUPERVISOR_SELECTION");
            RejectSelection(" under workers", "E_SUPERVISOR_SELECTION", "val workers = 1;");
            RejectSelection(" under workers with { supervisor = workers; }", "E_SUPERVISOR_SELECTION");
            RejectSelection(" with { supervisor = workers; resources { mailbox_capacity = 0; } }", "E_SPAWN_POLICY");
            Environment.SetEnvironmentVariable(flag, "0");
            OresStructuredParser.EmitOwnedNominalCSharp(Source(""));
            Environment.SetEnvironmentVariable(quota, "01");
            try { OresStructuredParser.EmitOwnedNominalCSharp(Source(" under workers")); }
            catch (FormatException e) when (e.Message.Contains("E_SPAWN_POLICY", StringComparison.Ordinal)) { return; }
            throw new Exception("Expected malformed worker quota rejection");
        }
        finally
        {
            Environment.SetEnvironmentVariable(flag, oldFlag);
            Environment.SetEnvironmentVariable(quota, oldQuota);
        }
    }
}
