# Event-sourced durable actors

An event-sourced actor keeps every change as an event in SQLite, and comes back with the
same state after a crash. `oresnet` compiles it ahead of time, without a JIT.

The C++ runtime in atto-source.llvm stores the events. That repository's
`docs/EVENT_SOURCED_ACTORS_V1.md` explains the language and the guarantees. atto-spec's
`architecture/event-sourced-storage-v2.md` describes the files.

## In a .NET program

```bash
oresnet emit-event-sourced-actor-v1 bank_account.atto --out BankAccount.g.cs
bash scripts/build-event-sourced-runtime.sh path/to/atto-source.llvm path/to/program
```

The first command writes C# that belongs in your project. The second one builds the
native library `atto_event_sourced`, which must be next to your program. It needs SQLite.

```csharp
using Ores.Net.Runtime.EventSourcing;

using var store = new EventSourcedStoreV1("/var/lib/bank/bank.db", "tenant-a");
using var account = new EventSourcedActorV1(store, EventSourced_BankAccount.Program, "account-42");
EventSourcedReplyV1 reply = account.Submit("operation-1", command);
```

- The class is called `EventSourced_` and the name of the actor, in `Atto.Generated`.
- Opening an actor makes you its only owner. The owner before you gets `Stale`.
- To retry, send the same operation ID with the same command. It is stored once.
- `Refused` is stored and final. `Fault` means that nothing was stored.
- After `OutcomeUnknown` the actor is stopped. Open it again and retry.
- Every method waits for the disk on the thread that calls it. Do not call them from an
  actor's turn.

If the actor `Publishes` effects, send them after each command and after opening:

```csharp
foreach (EventSourcedEffectV1 effect in account.TakeEffects())
{
    receiver.Submit(effect.Id, CommandFor(effect)); // The ID makes a repeat harmless.
    account.Confirm(effect);                        // Once the receiver has stored it.
}
```

## As an object file

```bash
bash scripts/build-event-sourced-actor.sh bank_account.atto bank_account.o
```

The object is for C++ programs and has the same interface as those from atto-source.llvm
and atto-source.cranelift. It is compiled as an [actor image](ACTOR_IMAGES_V1.md) is, so it
has no .NET runtime in it and imports nothing. Its size is about 9 KB.

## Other compilers

The LLVM, Cranelift and .NET compilers accept the same programs, and an actor can move
between them with its data. An owner only uses a saved state that the same compiler
wrote. If another one wrote it, the owner computes the state again from the events.

## Limits

- Commands, states and effects are encoded bytes in C#. There are no typed records yet.
- Each call blocks its thread. There is no service on the .NET actor runtime yet.
- The data is in a SQLite file on one computer. Journals on several computers work only
  in C++ programs.
- Linux and macOS only. Build everything on the same system and processor type.

## Tests

`dotnet run --project verification/Ores.Net.Tests -c Release -- --event-sourced-actors`
checks which programs are accepted, and the stored names and types. It is also part of
the full suite.

`bash ci/test-event-sourced-actors.sh LLVM PART` runs the tests of atto-source.llvm with
actors from this compiler. `LLVM` is a checkout of the commit in
`verification/fixtures/event-sourced-actor-v1/SOURCE`.

| Part | What it checks |
|---|---|
| `host` | stored bytes, kills, replaced owners and damaged files, in .NET programs |
| `native` | kills, unknown outcomes and effects, in .NET programs that were compiled ahead of time |
| `storage` | the same as `host`, in C++ programs |
| `syntax` | the same programs are accepted, and each one compiles |
| `service` | the actors on the C++ actor runtime, with random kills |
| `compare` | the same results as atto-llvm on random values, and files that both use in turn |
| `power` | power cuts of a simulated disk (Linux, root) |
