using Ores.Net.Compiler;

internal static class OwnedNominalSuspendingLoanTests
{
    private const string Helpers = """
        define class Parcel as
          pub val int value;
          pub susp mtd later(self) -> int {
            await process.sleep_async(10);
            return self.value;
          }
        end
        susp fnc read_later(borrow! Parcel p) -> int {
          await process.sleep_async(10);
          return p.value;
        }
        susp fnc plain_later(Parcel p) -> int { return await read_later(p); }
        susp fnc take_later(take! Parcel p) -> int {
          await process.sleep_async(10);
          return p.value;
        }
        susp fnc wait_for(borrow! Parcel p) -> void {
          await process.sleep_async(p.value);
          return;
        }
        fnc both(borrow! Parcel p, int n) -> int { return p.value + n; }
        """;

    private static string Emit(string body) =>
        OresStructuredParser.EmitOwnedNominalCSharp(Helpers +
            "\npub susp fnc main() -> int { val p = new Parcel(21); " + body + " }");

    private static void Reject(string body)
    {
        try { Emit(body); }
        catch (FormatException e) when (e.Message.Contains("NET_NOMINAL_BORROW", StringComparison.Ordinal)) { return; }
        throw new Exception("Expected suspended loan rejection in " + body);
    }

    internal static void Run()
    {
        // The owner stays in the caller's frame until the directly awaited operation retires.
        Emit("val x = await read_later(p); val q = take! p; return x + q.value;");
        Emit("val x = await (plain_later(borrow! p)); return x + p.value;");
        Emit("val x = await p.later(); return x + p.value;");
        Emit("await wait_for(p); return p.value + p.value;");
        Emit("val pending = take_later(take! p); val x = await pending; return x + x;");

        Reject("val Future<int> pending = read_later(p); val q = take! p; return q.value + await pending;");
        Reject("val pending = plain_later(borrow! p); return await pending;");
        Reject("val pending = p.later(); return await pending;");
        Reject("read_later(p); return p.value;");
        Reject("wait_for(p); return p.value;");
        Reject("val pending = true ? read_later(p) : plain_later(p); return await pending;");
        Reject("val pending = trap! read_later(p); return p.value;");
        Reject("val view = borrow! p; await process.sleep_async(10); return view.value;");
        Reject("return both(p, await read_later(p));");
    }
}
