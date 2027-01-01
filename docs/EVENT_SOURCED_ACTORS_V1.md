# Event-sourced durable actors

`oresnet` compiles an actor that `implements EventSourced<State, Command, Event>` ahead
of time into an object file:

```bash
bash scripts/build-event-sourced-actor.sh bank_account.atto bank_account.o
```

The object has the same interface as those from atto-source.llvm and
atto-source.cranelift: one constant, `atto_event_sourced_program_v1`. The C++ runtime in
atto-source.llvm stores the events and runs the actor. That repository's
`docs/EVENT_SOURCED_ACTORS_V1.md` explains the language, the guarantees and the host code.
atto-spec's `architecture/event-sourced-storage-v2.md` describes the files.

The three compilers accept the same programs, and an actor can move between them with its
data. An owner only uses a saved state that the same compiler wrote. If another one
wrote it, the owner computes the state again from the events.

## How it works

1. `EventSourcedActorReader` reads and checks the source. It refuses everything that is
   not in the language of these actors.
2. `EventSourcedActorEmitter` writes C# functions that only compute. They allocate
   nothing, throw nothing and call nothing else. A small C file holds the constant.
3. The script compiles them as it compiles [actor images](ACTOR_IMAGES_V1.md): without the
   .NET class library, runtime or garbage collector. The build fails if anything is
   imported. The result is about 9 KB.

## Limits

- There is no C# interface yet, so a .NET program cannot run these actors by itself.
- Linux and macOS only. Build the object on the same system and processor type as the
  program.

## Tests

`dotnet run --project verification/Ores.Net.Tests -c Release -- --event-sourced-actors`
checks which programs are accepted, and the stored names and types. It is also part of
the full suite.

`bash ci/test-event-sourced-actors.sh LLVM PART` runs the tests of atto-source.llvm with
actors from this compiler. `LLVM` is a checkout of the commit in
`verification/fixtures/event-sourced-actor-v1/SOURCE`.

| Part | What it checks |
|---|---|
| `storage` | stored bytes, kills, replaced owners, damaged files |
| `syntax` | the same programs are accepted, and each one compiles |
| `service` | the actors on the actor runtime, with random kills |
| `compare` | the same results as atto-llvm on random values, and files that both use in turn |
| `power` | power cuts of a simulated disk (Linux, root) |
