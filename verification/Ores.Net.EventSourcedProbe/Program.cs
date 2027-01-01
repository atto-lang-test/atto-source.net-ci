// The same host as tests/event_sourced_c_host.cpp in atto-source.llvm, so its storage tests
// can run actors in a .NET program.
//   probe DATABASE TENANT KEY   then the lines that event_sourced_actor_v1_host.cpp describes
using System.Runtime.InteropServices;
using System.Text;
using Ores.Net.Runtime.EventSourcing;

if (args.Length != 3) return 64;
string[] names = ["COMMITTED", "REFUSED", "CONFLICT", "FAULT", "STALE", "OUTCOME_UNKNOWN", "UNAVAILABLE"];
try
{
    using var store = new EventSourcedStoreV1(args[0], args[1]);
    using var actor = new EventSourcedActorV1(store, Actor.Program, args[2]);
    Say($"ready {actor.Version} {Hex(actor.State)} {actor.Replayed} {actor.Epoch}");
    while (Console.ReadLine() is { } line)
    {
        var words = line.Split(' ');
        switch (words[0])
        {
            case "save":
                actor.Save();
                Console.WriteLine("saved");
                continue;
            case "lose" or "hide":
                Faults.Fail(int.Parse(words[1]), words[0] == "hide" ? 1 : 0);
                Console.WriteLine("armed");
                continue;
        }
        Faults.Hold(words[0] switch { "hold-before" => "before-append", "hold-after" => "after-commit", _ => "" });
        var reply = words[0] == "confirm" ? actor.Confirm(new("", words[1], long.Parse(words[2]), "", []))
            : actor.Submit(words[1], words[2] == "-" ? [] : Convert.FromHexString(words[2]));
        Say($"{names[(int)reply.Status]} {reply.Version} {(reply.Duplicate ? "duplicate" : "new")} {(reply.State is null ? "-" : Hex(reply.State))} " +
            (reply.Detail.Length == 0 ? "-" : Hex(Encoding.UTF8.GetBytes(reply.Detail))));
    }
    return 0;

    void Say(string answer) => Console.WriteLine(answer + string.Concat(actor.TakeEffects().Select(effect =>
        $" {effect.Id}:{effect.Operation}:{effect.Position}:{Hex(Encoding.UTF8.GetBytes(effect.Type))}:{Hex(effect.Value)}")));
}
catch (EventSourcedExceptionV1 error)
{
    Console.WriteLine("failed " + error.Code);
    return 1;
}

static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

/// <summary>What tests/event_sourced_host_library.cpp adds to the library.</summary>
internal static partial class Faults
{
    [LibraryImport("atto_event_sourced", EntryPoint = "atto_event_sourced_test_fail")]
    internal static partial void Fail(int count, int hide);
    [LibraryImport("atto_event_sourced", EntryPoint = "atto_event_sourced_test_hold", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void Hold(string when);
}
